using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LiveWall.Services;

/// <summary>
/// Prepara una copia ligera del vídeo recodificándola una sola vez con mpv: menos fotogramas por segundo
/// (p. ej. 60 → 30) y/o a la resolución de la pantalla. La copia se reproduce con decodificación por hardware sin
/// filtros ni copias a RAM, que es lo más barato posible. El vídeo original no se toca (las copias se hacen siempre
/// desde el original). Las copias viven en %AppData%\LiveWall\cache.
/// </summary>
/// <summary>Qué copia se quiere: límite de FPS (0 = sin límite) y recuadro de pantalla (0x0 = no reducir).</summary>
internal readonly record struct CopyProfile(int FpsLimit, int BoxW, int BoxH)
{
    public bool Active => FpsLimit > 0 || (BoxW > 0 && BoxH > 0);
    public string Tag => $"{FpsLimit}fps-{BoxW}x{BoxH}";
}

internal static class FpsOptimizer
{
    private static readonly string Dir = Path.Combine(SettingsService.Dir, "cache");
    private const int MaxCachedFiles = 8;

    private static string CachePath(string video, CopyProfile profile) =>
        Path.Combine(Dir, MediaCache.Hash(video) + $"-{profile.Tag}.mp4");

    public static bool IsCacheFile(string path)
    {
        try
        {
            return path.StartsWith(Dir, StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        }
        catch { return false; }
    }

    /// <summary>Borra todas las copias de ese vídeo (de cualquier perfil) y sus datos de FPS/resolución.</summary>
    public static void Purge(string video)
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            string prefix = MediaCache.Hash(video) + "-";
            foreach (var f in Directory.GetFiles(Dir, prefix + "*"))
            {
                MediaCache.DeleteFile(f);
                MpvPlayback.PurgeInfo(f);
            }
        }
        catch { }
    }

    /// <summary>Borra las copias que no corresponden a ningún vídeo de la biblioteca (no toca las que se están creando).</summary>
    public static void Sweep(HashSet<string> keep)
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            foreach (var f in Directory.GetFiles(Dir))
            {
                string name = Path.GetFileName(f);
                if (name.Contains(".part", StringComparison.OrdinalIgnoreCase)) continue;
                int dash = name.IndexOf('-');
                string hash = dash > 0 ? name[..dash] : name;
                if (keep.Contains(hash)) continue;
                MediaCache.DeleteFile(f);
                MpvPlayback.PurgeInfo(f);
            }
        }
        catch { }
    }

    /// <summary>Copia ya preparada para este vídeo y este límite, si existe.</summary>
    public static string? TryGetCached(string video, CopyProfile profile)
    {
        try
        {
            string file = CachePath(video, profile);
            var fi = new FileInfo(file);
            return fi.Exists && fi.Length > 0 ? file : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Recodifica el vídeo. <paramref name="targetFps"/> = 0 mantiene los FPS; <paramref name="targetW"/> y
    /// <paramref name="targetH"/> = 0 mantienen la resolución. Bloquea hasta terminar; null si falla o se cancela.
    /// </summary>
    public static string? Build(string exe, string video, CopyProfile profile, int targetFps, int targetW, int targetH,
        CancellationToken token)
    {
        string target = CachePath(video, profile);
        string part = target + ".part.mp4";

        Directory.CreateDirectory(Dir);
        string what = (targetFps > 0 ? $"{targetFps} FPS" : "") +
                      (targetFps > 0 && targetW > 0 ? " y " : "") +
                      (targetW > 0 ? $"{targetW}x{targetH}" : "");
        Logger.Write($"Optimización: preparando copia a {what} de {Path.GetFileName(video)} (puede tardar unos minutos).");

        // Primero con el audio recodificado a AAC; si falla, sin audio.
        bool ok = Encode(exe, video, targetFps, targetW, targetH, part, withAudio: true, token);
        if (!ok && !token.IsCancellationRequested)
        {
            Logger.Write("Optimización: reintentando sin audio.");
            ok = Encode(exe, video, targetFps, targetW, targetH, part, withAudio: false, token);
        }

        if (!ok || token.IsCancellationRequested)
        {
            TryDelete(part);
            return null;
        }

        try
        {
            File.Move(part, target, true);
        }
        catch (Exception ex)
        {
            Logger.Write("Optimización: no se pudo guardar la copia: " + ex.Message);
            TryDelete(part);
            return null;
        }

        // Deja anotados los datos de la copia para que al reproducirla no haya que volver a leerlos.
        try { MpvPlayback.GetSourceInfo(exe, target); } catch { }

        Prune(target);
        Logger.Write($"Optimización: copia lista ({new FileInfo(target).Length / (1024 * 1024)} MB): {target}");
        return target;
    }

    private static bool Encode(string exe, string video, int fps, int w, int h, string output, bool withAudio, CancellationToken token)
    {
        string log = Path.Combine(Path.GetTempPath(), "livewall-enc-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            TryDelete(output);

            var filters = new System.Collections.Generic.List<string>();
            if (fps > 0) filters.Add($"fps={fps}");
            if (w > 0 && h > 0) filters.Add($"scale=w={w}:h={h}:flags=lanczos");
            filters.Add("format=yuv420p");

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var args = new System.Collections.Generic.List<string>
            {
                "--no-config", "--no-terminal", "--idle=no", "--loop-file=no", "--hwdec=no",
                "--vf=" + string.Join(",", filters),
                "--of=mp4", "--ovc=libx264", "--ovcopts=crf=20,preset=faster"
            };
            if (withAudio)
            {
                // El modo de codificación de mpv no admite "copy": el audio se recodifica a AAC.
                args.Add("--oac=aac");
                args.Add("--oacopts=b=128k");
            }
            else
            {
                args.Add("--no-audio");
            }
            args.Add("--log-file=" + log);
            args.Add("--o=" + output);

            foreach (var a in args)
                psi.ArgumentList.Add(a);
            psi.ArgumentList.Add(video);

            using var p = Process.Start(psi);
            if (p == null) return false;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

            using var reg = token.Register(() =>
            {
                try { if (!p.HasExited) p.Kill(true); } catch { }
            });

            p.WaitForExit();
            if (token.IsCancellationRequested) return false;

            var fi = new FileInfo(output);
            if (p.ExitCode == 0 && fi.Exists && fi.Length > 0) return true;

            Logger.Write($"Optimización: mpv terminó con código {p.ExitCode}. " + LogTail(log));
            return false;
        }
        catch (Exception ex)
        {
            Logger.Write("Optimización: " + ex.Message);
            return false;
        }
        finally
        {
            TryDelete(log);
        }
    }

    /// <summary>Últimas líneas relevantes del log de mpv (p. ej. «codec no encontrado») para el log de la app.</summary>
    private static string LogTail(string logFile)
    {
        try
        {
            var lines = File.ReadAllLines(logFile)
                .Where(l => l.Contains("rror", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("fatal", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("not found", StringComparison.OrdinalIgnoreCase))
                .TakeLast(4);
            return string.Join(" | ", lines);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Mantiene la carpeta de copias acotada: borra las más antiguas (nunca la recién creada).</summary>
    private static void Prune(string keep)
    {
        try
        {
            var old = new DirectoryInfo(Dir).GetFiles("*.mp4")
                .Where(f => !string.Equals(f.FullName, keep, StringComparison.OrdinalIgnoreCase) &&
                            !f.Name.EndsWith(".part.mp4", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxCachedFiles - 1);
            foreach (var f in old)
                TryDelete(f.FullName);
        }
        catch { }
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }
}
