using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LiveWall.Models;

namespace LiveWall.Services;

public readonly record struct CropRegion(double X, double Y, double W, double H);

/// <summary>
/// Reproduce con mpv.exe en un proceso separado usando --wid (anclado al anfitrión nativo)
/// y decodificación por hardware (--hwdec=auto-safe). Se controla por tubería con nombre (IPC).
/// </summary>
public sealed class MpvPlayback : IPlayback
{
    private readonly IntPtr _hwnd;
    private readonly CropRegion? _crop;
    private Process? _process;
    private string? _pipeName;
    private bool _paused;

    public bool IsLoaded => _process != null && !_process.HasExited;

    /// <summary>
    /// Se produce (en un hilo secundario) cuando alguien pausa o reanuda mpv desde fuera de la app, por ejemplo con el
    /// panel multimedia de Windows o las teclas multimedia en versiones de mpv que lo muestran.
    /// </summary>
    public event Action<bool>? ExternalPauseChanged;

    public MpvPlayback(IntPtr hostHandle, CropRegion? crop = null)
    {
        _hwnd = hostHandle;
        _crop = crop;
    }

    private static bool? _mediaControlsOpt;

    /// <summary>La opción --media-controls existe desde mpv 0.37; con versiones anteriores mpv no arrancaría.</summary>
    private static bool SupportsMediaControlsOption(string exe)
    {
        if (_mediaControlsOpt.HasValue) return _mediaControlsOpt.Value;
        bool ok = true;   // si no se puede saber, se asume una versión reciente
        try
        {
            var psi = new ProcessStartInfo(exe, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            if (p != null)
            {
                string first = p.StandardOutput.ReadLine() ?? "";
                p.WaitForExit(2000);
                var m = Regex.Match(first, @"mpv\s+v?0\.(\d+)");
                if (m.Success) ok = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) >= 37;
                Logger.Write($"mpv: versión «{first}»; --media-controls {(ok ? "disponible" : "no disponible")}.");
            }
        }
        catch { }
        _mediaControlsOpt = ok;
        return ok;
    }

    /// <summary>Busca mpv.exe junto al ejecutable (mpv\mpv.exe o mpv.exe) o en el PATH.</summary>
    public static string? FindExecutable()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "mpv", "mpv.exe"),
            Path.Combine(baseDir, "mpv.exe")
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string p = Path.Combine(dir.Trim(), "mpv.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        }

        return null;
    }

    public static bool IsAvailable(out string error)
    {
        if (FindExecutable() != null)
        {
            error = "";
            return true;
        }
        error = "No se encontró mpv.exe (ni en la carpeta mpv\\ junto a LiveWall.exe ni en el PATH).";
        return false;
    }

    // ------------------------------------------------------------------ Datos del vídeo (FPS y resolución)

    /// <summary>FPS del contenedor y tamaño del vídeo (0 si no se pudo leer el tamaño).</summary>
    public readonly record struct SourceInfo(double Fps, int Width, int Height);

    private static readonly ConcurrentDictionary<string, Lazy<SourceInfo?>> InfoCache = new();

    /// <summary>
    /// Devuelve los FPS y la resolución del vídeo, o null si no se pudieron leer. Se calcula una sola vez por
    /// archivo (caché en disco y en memoria); si otro hilo ya lo está calculando, espera a ese resultado.
    /// </summary>
    public static SourceInfo? GetSourceInfo(string exe, string path)
    {
        string key;
        try { key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks; }
        catch { key = path; }

        // 1) Caché en disco: evita lanzar mpv (≈2 s) en cada arranque de LiveWall.
        if (TryGetDisk(key, out var cached)) return cached;

        // 2) Caché en memoria + lectura real (una sola vez aunque la pidan varios hilos a la vez).
        var lazy = InfoCache.GetOrAdd(key, _ => new Lazy<SourceInfo?>(() =>
        {
            var probed = ProbeInfo(exe, path);
            if (probed != null) StoreDisk(key, probed.Value);
            return probed;
        }, LazyThreadSafetyMode.ExecutionAndPublication));

        var info = lazy.Value;
        if (info == null) InfoCache.TryRemove(key, out _);   // un fallo no se guarda: se reintenta la próxima vez
        return info;
    }

    public static double? GetSourceFps(string exe, string path) => GetSourceInfo(exe, path)?.Fps;

    // ------------------------------------------------------------------ caché en disco

    private static readonly object DiskGate = new();
    private static Dictionary<string, string>? _disk;
    private static string DiskFile => Path.Combine(SettingsService.Dir, "video-info.json");

    private static Dictionary<string, string> ReadDisk()
    {
        try
        {
            if (File.Exists(DiskFile))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(DiskFile)) ?? new();
        }
        catch
        {
            // archivo dañado: se empieza de cero
        }
        return new();
    }

    private static bool TryGetDisk(string key, out SourceInfo? info)
    {
        info = null;
        lock (DiskGate)
        {
            _disk ??= ReadDisk();
            if (!_disk.TryGetValue(key, out var raw)) return false;

            var parts = raw.Split(';');
            if (parts.Length == 3 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) && fps > 0 &&
                int.TryParse(parts[1], out int w) && int.TryParse(parts[2], out int h))
            {
                info = new SourceInfo(fps, w, h);
                return true;
            }
            return false;
        }
    }

    private static bool KeyPathEquals(string key, string path)
    {
        int i = key.LastIndexOf('|');
        return string.Equals(i >= 0 ? key[..i] : key, path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Olvida los datos de FPS/resolución de ese archivo (en memoria y en video-info.json).</summary>
    public static void PurgeInfo(string path) => RemoveInfo(k => KeyPathEquals(k, path));

    /// <summary>Olvida los datos de archivos que ya no están en la biblioteca ni son copias existentes.</summary>
    public static void SweepInfo(IEnumerable<string> keepPaths, Func<string, bool> isLiveCopy)
    {
        var keep = new HashSet<string>(keepPaths, StringComparer.OrdinalIgnoreCase);
        RemoveInfo(k =>
        {
            int i = k.LastIndexOf('|');
            string p = i >= 0 ? k[..i] : k;
            return !keep.Contains(p) && !isLiveCopy(p);
        });
    }

    private static void RemoveInfo(Func<string, bool> match)
    {
        foreach (var k in InfoCache.Keys.Where(match).ToList())
            InfoCache.TryRemove(k, out _);

        lock (DiskGate)
        {
            _disk ??= ReadDisk();
            var rm = _disk.Keys.Where(match).ToList();
            if (rm.Count == 0) return;
            foreach (var k in rm) _disk.Remove(k);
            try { File.WriteAllText(DiskFile, JsonSerializer.Serialize(_disk)); }
            catch (Exception ex) { Logger.Write("mpv: no se pudo actualizar la caché de datos del vídeo: " + ex.Message); }
        }
    }

    private static void StoreDisk(string key, SourceInfo info)
    {
        lock (DiskGate)
        {
            _disk ??= ReadDisk();
            _disk[key] = string.Create(CultureInfo.InvariantCulture, $"{info.Fps};{info.Width};{info.Height}");
            while (_disk.Count > 200)                      // no crece sin límite
                _disk.Remove(_disk.Keys.First());

            try
            {
                Directory.CreateDirectory(SettingsService.Dir);
                File.WriteAllText(DiskFile, JsonSerializer.Serialize(_disk));
            }
            catch (Exception ex)
            {
                Logger.Write("mpv: no se pudo guardar la caché de datos del vídeo: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Lanza mpv una vez, sin ventana, para que imprima los FPS y el tamaño al empezar a reproducir. La salida se
    /// lee de un archivo de log (--log-file), que no depende de cómo mpv.exe maneje la consola en Windows.
    /// </summary>
    private static SourceInfo? ProbeInfo(string exe, string path)
    {
        string log = Path.Combine(Path.GetTempPath(), $"livewall-probe-{Guid.NewGuid():N}.log");
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--no-config");
            psi.ArgumentList.Add("--no-terminal");
            psi.ArgumentList.Add("--vo=null");
            psi.ArgumentList.Add("--ao=null");
            psi.ArgumentList.Add("--hwdec=no");
            psi.ArgumentList.Add("--frames=1");
            psi.ArgumentList.Add("--idle=no");
            psi.ArgumentList.Add("--loop-file=no");
            // Cadena normal (no interpolada): ${...} lo expande mpv, no C#. ":0" = valor si la propiedad no existe.
            psi.ArgumentList.Add("--term-playing-msg=LWINFO=${container-fps};${current-tracks/video/demux-w:0};${current-tracks/video/demux-h:0}");
            psi.ArgumentList.Add($"--log-file={log}");
            psi.ArgumentList.Add(path);

            using var p = Process.Start(psi);
            if (p == null) return null;

            if (!p.WaitForExit(6000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                Logger.Write("mpv: la lectura de datos del vídeo tardó demasiado.");
                return null;
            }

            if (!File.Exists(log)) return null;

            string text;
            using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs))
                text = sr.ReadToEnd();

            var m = Regex.Match(text, @"LWINFO=(\d+(?:\.\d+)?);(\d+);(\d+)");
            if (m.Success &&
                double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) &&
                fps > 0 &&
                int.TryParse(m.Groups[2].Value, out int w) &&
                int.TryParse(m.Groups[3].Value, out int h))
                return new SourceInfo(fps, w, h);

            return null;
        }
        catch (Exception ex)
        {
            Logger.Write("mpv: no se pudieron leer los datos del vídeo: " + ex.Message);
            return null;
        }
        finally
        {
            try { File.Delete(log); } catch { }
        }
    }

    public void Load(string path, AppSettings s)
    {
        Unload();

        string? exe = FindExecutable();
        if (exe == null)
            throw new FileNotFoundException("No se encontró mpv.exe.");

        // Límite de FPS: solo se aplica si el vídeo va a MÁS FPS que el límite. El filtro "fps" de mpv también
        // SUBE la tasa duplicando fotogramas, así que con un vídeo de 24 fps y límite 30 empeoraría las cosas.
        bool needFps = false;
        if (s.FpsLimit > 0)
        {
            double? src = GetSourceFps(exe, path);
            if (src == null)
                Logger.Write($"mpv: no se pudieron leer los FPS del vídeo; NO se aplica el límite de {s.FpsLimit} para no empeorarlo.");
            else if (src.Value > s.FpsLimit * 1.05)
            {
                needFps = true;
                Logger.Write($"mpv: el vídeo va a {src.Value:0.##} fps; se limita a {s.FpsLimit}.");
            }
            else
                Logger.Write($"mpv: el vídeo va a {src.Value:0.##} fps (no supera el límite de {s.FpsLimit}); no se limita.");
        }

        // Solo el recorte del modo "Extender" necesita filtro (--vf), y los filtros requieren decodificación por
        // hardware que copia los fotogramas a memoria ("-copy"). Sin filtros se mantiene la variante sin copia.
        // El límite de FPS nunca usa filtro: se aplica descartando fotogramas al presentarlos (ver más abajo).
        bool fpsByDisplay = needFps;
        bool needFilters = _crop != null;

        string pipeName = $"livewall-mpv-{Environment.ProcessId}-{Guid.NewGuid():N}";
        string pipePath = $@"\\.\pipe\{pipeName}";

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add($"--wid={_hwnd.ToInt64()}");
        psi.ArgumentList.Add(needFilters ? "--hwdec=auto-copy-safe" : "--hwdec=auto-safe");
        psi.ArgumentList.Add("--loop-file=inf");
        psi.ArgumentList.Add("--no-osc");
        if (SupportsMediaControlsOption(exe))
            psi.ArgumentList.Add("--media-controls=no");   // sin el panel multimedia de Windows (SMTC)
        psi.ArgumentList.Add("--no-osd-bar");
        psi.ArgumentList.Add("--no-input-default-bindings");
        psi.ArgumentList.Add("--input-vo-keyboard=no");
        psi.ArgumentList.Add("--no-input-cursor");
        psi.ArgumentList.Add("--cursor-autohide=no");
        psi.ArgumentList.Add("--idle=no");
        // Dibujado barato: en GPU integradas lo que pesa es escalar y "mejorar" cada fotograma. Se pide el
        // renderizador clásico (si no existe, mpv sigue con el que tenga) y se apagan mejoras que no aportan nada
        // visible en vídeo SDR de 8 bits. Los escaladores de reducción se dejan como vienen (no se degrada la imagen).
        psi.ArgumentList.Add("--vo=gpu,");
        psi.ArgumentList.Add("--scale=bilinear");
        psi.ArgumentList.Add("--cscale=bilinear");
        psi.ArgumentList.Add("--sigmoid-upscaling=no");
        psi.ArgumentList.Add("--correct-downscaling=no");
        psi.ArgumentList.Add("--deband=no");
        psi.ArgumentList.Add("--dither-depth=no");
        psi.ArgumentList.Add("--interpolation=no");
        psi.ArgumentList.Add("--demuxer-max-bytes=16M");
        psi.ArgumentList.Add("--demuxer-max-back-bytes=4M");
        psi.ArgumentList.Add($"--input-ipc-server={pipePath}");

        if (s.Muted)
            psi.ArgumentList.Add("--no-audio");
        else
            psi.ArgumentList.Add($"--volume={Math.Round(Math.Clamp(s.Volume, 0.0, 1.0) * 100)}");

        psi.ArgumentList.Add($"--speed={Math.Clamp(s.Speed, 0.25, 4.0).ToString("0.##", CultureInfo.InvariantCulture)}");

        var vfParts = new System.Collections.Generic.List<string>(2);
        if (_crop is { } c)
        {
            string w = c.W.ToString("0.######", CultureInfo.InvariantCulture);
            string h = c.H.ToString("0.######", CultureInfo.InvariantCulture);
            string x = c.X.ToString("0.######", CultureInfo.InvariantCulture);
            string y = c.Y.ToString("0.######", CultureInfo.InvariantCulture);
            vfParts.Add($"crop=iw*{w}:ih*{h}:iw*{x}:ih*{y}");
        }
        if (fpsByDisplay)
        {
            psi.ArgumentList.Add($"--override-display-fps={s.FpsLimit}");
            psi.ArgumentList.Add("--video-sync=display-vdrop");
            psi.ArgumentList.Add("--framedrop=vo");
            Logger.Write($"mpv: límite de {s.FpsLimit} fps por sincronización de pantalla (sin filtro, sin copia a RAM).");
        }

        if (vfParts.Count > 0)
            psi.ArgumentList.Add($"--vf={string.Join(",", vfParts)}");

        switch (s.Fit)
        {
            case FitMode.Fill:
                psi.ArgumentList.Add("--keepaspect=yes");
                psi.ArgumentList.Add("--panscan=1.0");
                break;
            case FitMode.Fit:
                psi.ArgumentList.Add("--keepaspect=yes");
                psi.ArgumentList.Add("--panscan=0.0");
                break;
            case FitMode.Stretch:
                psi.ArgumentList.Add("--keepaspect=no");
                psi.ArgumentList.Add("--panscan=0.0");
                break;
            default: // Center
                psi.ArgumentList.Add("--keepaspect=yes");
                psi.ArgumentList.Add("--video-unscaled=yes");
                break;
        }

        psi.ArgumentList.Add(path);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar mpv.exe.");
        _process = proc;
        _pipeName = pipeName;
        _paused = false;

        Logger.Write($"mpv: iniciado PID {proc.Id} para {path} (anfitrión 0x{_hwnd.ToInt64():X}).");
        Task.Run(() => WatchPause(proc, pipeName));
    }

    /// <summary>Escucha los cambios de «pause» de mpv; si no coinciden con lo que ha pedido la app, es un cambio externo.</summary>
    private void WatchPause(Process proc, string pipeName)
    {
        try
        {
            NamedPipeClientStream? client = null;
            for (int i = 0; i < 40 && client == null; i++)
            {
                if (proc.HasExited) return;
                var c = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
                try { c.Connect(250); client = c; }
                catch { c.Dispose(); }
            }
            if (client == null) return;

            using (client)
            using (var reader = new StreamReader(client, Encoding.UTF8))
            {
                byte[] req = Encoding.UTF8.GetBytes("{\"command\":[\"observe_property\",1,\"pause\"]}\n");
                client.Write(req, 0, req.Length);
                client.Flush();

                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (!line.Contains("property-change")) continue;
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("name", out var n) || n.GetString() != "pause") continue;
                    if (!root.TryGetProperty("data", out var d) || d.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;

                    bool paused = d.GetBoolean();
                    if (ReferenceEquals(_process, proc) && paused != _paused)
                    {
                        _paused = paused;
                        ExternalPauseChanged?.Invoke(paused);
                    }
                }
            }
        }
        catch
        {
            // mpv se cerró: se termina la escucha
        }
    }

    public void Unload()
    {
        var proc = _process;
        var pipe = _pipeName;
        _process = null;
        _pipeName = null;
        _paused = false;

        if (proc == null) return;

        Task.Run(() =>
        {
            try
            {
                if (!proc.HasExited)
                {
                    if (pipe != null) SendIpcSync(pipe, new object[] { "quit" });
                    if (!proc.WaitForExit(300))
                        proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        });
    }

    /// <summary>Fuerza el estado de pausa (reenviándolo a mpv aunque la app crea que ya está así).</summary>
    public void ForcePaused(bool paused)
    {
        if (!IsLoaded) return;
        _paused = paused;
        SendCommand("set_property", "pause", paused);
    }

    /// <summary>Olvida el estado de pausa conocido: la siguiente llamada a SetPaused lo reenvía a mpv.</summary>
    public void ForgetPauseState() => _paused = !_paused;

    public void SetPaused(bool paused)
    {
        if (!IsLoaded || paused == _paused) return;
        _paused = paused;
        SendCommand("set_property", "pause", paused);
    }

    public void Configure(AppSettings s)
    {
        if (!IsLoaded) return;

        SendCommand("set_property", "mute", s.Muted);
        SendCommand("set_property", "volume", Math.Round(Math.Clamp(s.Volume, 0.0, 1.0) * 100));
        SendCommand("set_property", "speed", Math.Clamp(s.Speed, 0.25, 4.0));

        switch (s.Fit)
        {
            case FitMode.Fill:
                SendCommand("set_property", "video-unscaled", false);
                SendCommand("set_property", "keepaspect", true);
                SendCommand("set_property", "panscan", 1.0);
                break;
            case FitMode.Fit:
                SendCommand("set_property", "video-unscaled", false);
                SendCommand("set_property", "keepaspect", true);
                SendCommand("set_property", "panscan", 0.0);
                break;
            case FitMode.Stretch:
                SendCommand("set_property", "video-unscaled", false);
                SendCommand("set_property", "keepaspect", false);
                SendCommand("set_property", "panscan", 0.0);
                break;
            default:
                SendCommand("set_property", "keepaspect", true);
                SendCommand("set_property", "panscan", 0.0);
                SendCommand("set_property", "video-unscaled", true);
                break;
        }
    }

    private void SendCommand(params object[] args)
    {
        string? pipe = _pipeName;
        if (pipe == null) return;
        Task.Run(() => SendIpcSync(pipe, args));
    }

    private static void SendIpcSync(string pipeName, object[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(150);
            string json = JsonSerializer.Serialize(new { command = args }) + "\n";
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch
        {
            // si mpv aún está arrancando o ya se cerró, se ignora
        }
    }
}
