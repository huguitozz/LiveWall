using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using LiveWall.Models;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace LiveWall.Services;

/// <summary>
/// Crea los anfitriones de fondo (uno por monitor), el motor de vídeo, decide cuándo pausar o
/// descargar el vídeo y aplica los ajustes. Todo se ejecuta en el hilo de la interfaz.
/// </summary>
public sealed class WallpaperManager : IManager, IDisposable
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow",
        "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland"
    };
    private static readonly int MonitorInfoSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>();

    private readonly AppSettings _s;
    private readonly List<WallpaperSurface> _windows = new();
    private readonly List<IPlayback> _playbacks = new();
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _displayTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private readonly DispatcherTimer _diagTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private string? _scheduleKey;   // franja ya aplicada: un cambio manual de fondo se respeta hasta la siguiente franja
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly StringBuilder _classNameBuf = new(256);
    private readonly StringBuilder _titleBuf = new(256);
    private HashSet<string> _ignoredSet = new(StringComparer.OrdinalIgnoreCase);
    private WindowWatcher? _watcher;

    private bool _locked;
    private bool _manualPause;
    private DateTime _ignoreExternalUntil = DateTime.MinValue;   // tras reanudar el equipo se ignoran pausas «externas»
    private bool _stopped;
    private bool _waitingForDesktop;
    private bool _loadFailed;
    private int _builtFpsLimit;
    private bool _builtMuted;
    private string _builtProfileTag = "";
    private MonitorMode _builtMonitors;
    private int _rebuildId;
    private DateTime _lastRebuild = DateTime.MinValue;
    private string _lastCoverSig = "";
    private string _builtKey = "";
    private string _monitorSig = "";
    private string _pendingMonitorSig = "";
    private bool _rebuilding;
    private bool _displayPending;
    private bool _loggedSkipRebuild;
    private bool _loggedSameDisplay;

    public string Status { get; private set; } = "Sin fondo animado";
    public bool HasWallpaper => _windows.Count > 0;

    private bool _lastPaused;

    /// <summary>Estado para el icono de la bandeja: sin fondo / reproduciendo / en pausa.</summary>
    public PlayState PlayState =>
        !HasWallpaper || _loadFailed ? PlayState.None : (_lastPaused ? PlayState.Paused : PlayState.Playing);

    public event Action<string>? StatusChanged;
    public event Action<string>? ErrorOccurred;

    /// <summary>Se dispara cuando el gestor quita vídeos de la biblioteca (p. ej. porque ya no existen).</summary>
    public event Action? LibraryChanged;

    // Copia del vídeo con menos FPS (ver FpsOptimizer): se reproduce en lugar del original cuando está lista.
    private string? _playPath;
    private string? _optimizeKey;
    private System.Threading.CancellationTokenSource? _optimizeCts;
    private string _baseStatus = Loc.T("Sin fondo animado", "No live wallpaper");
    private readonly HashSet<string> _optimizeSkip = new();   // vídeo|límite que ya fallaron o no necesitan copia (en esta sesión)

    // Marcas de tiempo de los arranques de mpv: si se reinicia sin parar, se deja de reintentar.
    private readonly List<DateTime> _loadStamps = new();

    public bool ManualPause
    {
        get => _manualPause;
        set
        {
            _manualPause = value;
            Evaluate();
        }
    }

    public WallpaperManager(AppSettings settings)
    {
        _s = settings;
    }

    public void Start()
    {
        _timer.Interval = CurrentInterval();
        _timer.Tick += (_, _) => Evaluate();
        _timer.Start();

        // Reacciona al instante al maximizar/restaurar/cerrar ventanas (el sondeo queda como respaldo).
        _watcher = new WindowWatcher();
        _watcher.Changed += Evaluate;

        _displayTimer.Tick += (_, _) =>
        {
            _displayTimer.Stop();
            if (_rebuilding)
            {
                _displayPending = true;
                return;
            }

            if (!HasWallpaper) return;

            // Crear la ventana anclada a Progman hace que Windows avise de un "cambio de pantalla"
            // aunque los monitores sigan igual. Reconstruir ahí recarga mpv en bucle (el parpadeo).
            string sig = CaptureMonitors();
            if (sig == _monitorSig)
            {
                _pendingMonitorSig = "";
                if (!_loggedSameDisplay)
                {
                    _loggedSameDisplay = true;
                    Logger.Write("Aviso de cambio de pantalla ignorado: los monitores no han cambiado.");
                }
                return;
            }

            // Se confirma en el siguiente aviso para no reaccionar a un glitch de un solo tick.
            if (sig != _pendingMonitorSig)
            {
                _pendingMonitorSig = sig;
                Logger.Write("Posible cambio de monitores; se confirma antes de recargar el vídeo.");
                _displayTimer.Start();
                return;
            }

            _pendingMonitorSig = "";
            _loggedSameDisplay = false;
            Logger.Write("La disposición de monitores cambió. Reconstruyendo.");
            Rebuild();
        };

        // Una sola vez tras cargar: deja en el log cómo ha quedado cada anfitrión.
        _diagTimer.Tick += (_, _) =>
        {
            _diagTimer.Stop();
            foreach (var w in _windows) Logger.Write("Diagnóstico: " + w.Describe());
        };

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.PowerModeChanged += OnPowerChanged;
        SystemEvents.TimeChanged += OnTimeChanged;
        BatterySaver.Changed += OnBatterySaverChanged;
        BatterySaver.Start();

        _scheduleTimer.Tick += (_, _) => CheckSchedule();
        _scheduleTimer.Start();

        RefreshIgnoredSet();
    }

    // ---------------------------------------------------------------- API pública

    /// <summary>Establece (o quita, con null) el vídeo de fondo.</summary>
    public void Apply(string? videoPath)
    {
        _s.CurrentVideo = videoPath;
        SettingsService.Save(_s);
        Rebuild(force: true);
    }

    /// <summary>
    /// Programación por horas: si ha cambiado la franja (o se fuerza), pone el vídeo que le toca.
    /// Un cambio manual de fondo se mantiene hasta que empiece la siguiente franja.
    /// </summary>
    public void CheckSchedule(bool force = false)
    {
        if (!_s.ScheduleEnabled)
        {
            _scheduleKey = null;
            return;
        }

        if (_s.ScheduleMode == ScheduleMode.Rotation)
        {
            if (DateTime.Now >= _s.RotationNextChange) RotateDue();
            return;
        }

        var active = ScheduleHelper.GetActive(_s.Schedule, DateTime.Now.TimeOfDay);
        if (active == null) return;

        var (slot, start) = active.Value;
        string key = ScheduleHelper.Format(start) + "|" + slot.Video;
        if (!force && key == _scheduleKey) return;
        _scheduleKey = key;

        string video = slot.Video!;
        if (!File.Exists(video))
        {
            Logger.Write($"Programación: el vídeo de la franja {slot.Start} no existe: {video}");
            return;
        }

        if (HasWallpaper && string.Equals(_s.CurrentVideo, video, StringComparison.OrdinalIgnoreCase)) return;

        Logger.Write($"Programación: franja {slot.Start}, cambiando a {Path.GetFileName(video)}.");
        Apply(video);
        LibraryChanged?.Invoke();   // refresca el vídeo marcado como activo en la biblioteca
    }

    /// <summary>
    /// Rotación aleatoria: saca el siguiente vídeo de la «bolsa». Cuando se vacía se rellena con toda la
    /// biblioteca barajada (el primero nunca es el que ya está puesto), así no se repite ninguno hasta que salen todos.
    /// </summary>
    public void RotateNow() => Rotate(1, DateTime.Now.AddHours(Math.Clamp(_s.RotationHours, 0.25, 168)));

    /// <summary>
    /// Rotación que se pone al día: si el portátil estuvo suspendido/apagado y han pasado varios intervalos,
    /// avanza en la bolsa tantos vídeos como intervalos pasaron (como si hubiera estado encendido) y pone el que
    /// tocaría ahora. El siguiente cambio se alinea con la cuadrícula original, no con «ahora + X horas».
    /// </summary>
    private void RotateDue()
    {
        double hours = Math.Clamp(_s.RotationHours, 0.25, 168);
        DateTime now = DateTime.Now;
        int steps = 1;
        DateTime next = now.AddHours(hours);

        if (_s.RotationNextChange > DateTime.MinValue && _s.RotationNextChange <= now)
        {
            steps = (int)Math.Min(10000, Math.Floor((now - _s.RotationNextChange).TotalHours / hours) + 1);
            next = _s.RotationNextChange.AddHours(steps * hours);
            if (next <= now) next = now.AddHours(hours);
        }

        Rotate(steps, next);
    }

    private void Rotate(int steps, DateTime nextChange)
    {
        var library = _s.Library.Where(File.Exists).ToList();
        if (_s.RotationUsePool)
            library = library.Where(v => _s.RotationPool.Contains(v, StringComparer.OrdinalIgnoreCase)).ToList();
        if (library.Count == 0)
        {
            Logger.Write("Rotación: no hay vídeos elegidos para rotar.");
            return;
        }

        _s.RotationNextChange = nextChange;

        var queue = _s.RotationQueue
            .Where(v => library.Contains(v, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        string? last = _s.CurrentVideo;
        string video = last ?? library[0];
        for (int i = 0; i < Math.Max(1, steps); i++)
        {
            if (queue.Count == 0)
            {
                queue = library.OrderBy(_ => Random.Shared.Next()).ToList();
                if (queue.Count > 1 && string.Equals(queue[0], last, StringComparison.OrdinalIgnoreCase))
                {
                    int j = Random.Shared.Next(1, queue.Count);
                    (queue[0], queue[j]) = (queue[j], queue[0]);
                }
            }

            video = queue[0];
            queue.RemoveAt(0);
            last = video;
        }
        _s.RotationQueue = queue;

        if (HasWallpaper && string.Equals(_s.CurrentVideo, video, StringComparison.OrdinalIgnoreCase))
        {
            SettingsService.Save(_s);
            return;
        }

        Logger.Write($"Rotación: cambiando a {Path.GetFileName(video)} (avance de {steps} intervalo(s); quedan {queue.Count} en el ciclo).");
        Apply(video);   // guarda los ajustes
        LibraryChanged?.Invoke();
    }

    private void OnTimeChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(new Action(() => CheckSchedule(force: true)));

    /// <summary>Recrea los anfitriones de fondo con el vídeo actual.</summary>
    public void Rebuild(bool force = false)
    {
        string key = BuildKey();
        if (!force && key == _builtKey && HasWallpaper && !_loadFailed && _windows.All(w => !w.IsDead))
        {
            if (!_loggedSkipRebuild)
            {
                _loggedSkipRebuild = true;
                Logger.Write("Reconstrucción omitida: el fondo ya está reproduciendo este vídeo.");
            }
            return;
        }

        if (_rebuilding)
        {
            Logger.Write("Reconstrucción reentrante ignorada.");
            return;
        }

        _rebuilding = true;
        _loggedSkipRebuild = false;
        try
        {
            RebuildCore();
        }
        finally
        {
            _rebuilding = false;
            _builtKey = key;
            _monitorSig = CaptureMonitors();
            _pendingMonitorSig = "";
            if (_displayPending)
            {
                _displayPending = false;
                _displayTimer.Stop();
                _displayTimer.Start();
            }
        }
    }

    private void RebuildCore()
    {
        _waitingForDesktop = false;
        _stopped = false;
        _loadFailed = false;
        _lastRebuild = DateTime.Now;
        _lastCoverSig = "";
        _loadStamps.Clear();

        CloseAll();

        string? path = _s.CurrentVideo;
        _playPath = null;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            CancelOptimize();

        if (string.IsNullOrEmpty(path))
        {
            DesktopHost.RefreshDesktopWallpaper();
            SetStatus(Loc.T("Sin fondo animado", "No live wallpaper"));
            ApplyPriority();
            return;
        }

        if (!File.Exists(path))
        {
            HandleMissingVideo(path);
            DesktopHost.RefreshDesktopWallpaper();
            SetStatus(Loc.T("Sin fondo animado", "No live wallpaper"));
            ApplyPriority();
            return;
        }

        // Motor: siempre mpv (proceso separado con decodificación por hardware).
        if (!MpvPlayback.IsAvailable(out string mpvError))
        {
            Fail(mpvError);
            SetStatus(Loc.T("Sin fondo animado", "No live wallpaper"));
            ApplyPriority();
            return;
        }

        // Copia ligera (menos FPS y/o resolución de la pantalla): si ya existe se reproduce esa; si no, se prepara en
        // segundo plano (mientras tanto suena el original) y al terminar se cambia sola. Si cambia el monitor o su
        // resolución, el perfil cambia y la copia se vuelve a preparar para el tamaño nuevo.
        string? mpvExe = MpvPlayback.FindExecutable();
        var profile = CurrentProfile();
        string okey = $"{path}|{profile.Tag}";
        if (_optimizeKey != null && _optimizeKey != okey)
            CancelOptimize();

        if (profile.Active && mpvExe != null)
        {
            _playPath = FpsOptimizer.TryGetCached(path, profile);
            if (_playPath != null)
                Logger.Write($"Se reproduce la copia ligera ({profile.Tag}): {_playPath}");
            else if (!_optimizeSkip.Contains(okey))
                StartOptimize(mpvExe, path, profile, okey);
        }
        else
        {
            CancelOptimize();
        }

        _builtProfileTag = profile.Tag;
        _builtFpsLimit = _s.FpsLimit;
        _builtMuted = _s.Muted;
        _builtMonitors = _s.Monitors;
        Logger.Write($"Reconstruyendo con mpv ({_s.Monitors}). Vídeo: {path}");

        var screens = _s.Monitors == MonitorMode.Span ? Forms.Screen.AllScreens : GetTargetScreens();
        Dictionary<string, CropRegion>? crops = _s.Monitors == MonitorMode.Span ? ComputeSpanCrops(screens) : null;

        foreach (var screen in screens)
        {
            var window = new WallpaperSurface(screen.Bounds, screen.DeviceName, _s.Embed);
            _windows.Add(window);

            if (!window.Attached)
            {
                CloseAll();
                if (NativeMethods.FindWindow("Progman", null) == IntPtr.Zero)
                {
                    _waitingForDesktop = true;
                    SetStatus(Loc.T("Esperando al escritorio", "Waiting for desktop"));
                    Logger.Write("Si usas Rusty Files, activa Desktop > Live wallpaper apps.");
                    ApplyPriority();
                    return;
                }
                Fail(Loc.T("No se pudo anclar el fondo al escritorio. Revisa el log en la carpeta de datos.",
                           "Could not attach wallpaper to the desktop. Check the log in the data folder."));
                SetStatus(Loc.T("Sin fondo animado", "No live wallpaper"));
                ApplyPriority();
                return;
            }

            CropRegion? crop = crops != null && crops.TryGetValue(screen.DeviceName, out var c) ? c : null;
            var mpv = new MpvPlayback(window.Handle, crop);
            // Si se pausa/reanuda desde fuera (panel multimedia de Windows), la app lo refleja como pausa manual.
            mpv.ExternalPauseChanged += paused => _dispatcher.BeginInvoke(new Action(() =>
            {
                if (DateTime.UtcNow < _ignoreExternalUntil)
                {
                    // Tras suspender/hibernar, mpv puede pausarse solo: no cuenta como pausa del usuario; se corrige.
                    Logger.Write($"mpv cambió de pausa por su cuenta tras reanudar el equipo (pause={paused}); se restablece.");
                    mpv.ForcePaused(!paused);
                    Evaluate();
                    return;
                }
                if (_manualPause == paused) return;
                Logger.Write($"Pausa externa en mpv (pause={paused}); se refleja en la app.");
                _manualPause = paused;
                Evaluate();
            }));
            _playbacks.Add(mpv);
        }

        Evaluate();
        ApplyPriority();
    }

    /// <summary>Aplica cambios de ajustes sin recargar el vídeo (salvo que cambien los FPS o el nº de monitores).</summary>
    public void ApplySettings()
    {
        RefreshIgnoredSet();
        ApplyPriority();
        _timer.Interval = CurrentInterval();

        if (HasWallpaper && (_s.Monitors != _builtMonitors ||
                             (_s.Monitors != MonitorMode.Span && GetTargetScreens().Length != _windows.Count) ||
                             _s.FpsLimit != _builtFpsLimit ||
                             CurrentProfile().Tag != _builtProfileTag))
        {
            Rebuild();
            return;
        }

        // Si mpv arrancó sin audio (--no-audio) no se puede activar por IPC: hay que recargar una vez.
        if (HasWallpaper && _builtMuted && !_s.Muted)
        {
            Rebuild(force: true);
            return;
        }

        foreach (var p in _playbacks) p.Configure(_s);
        Evaluate();
    }

    /// <summary>
    /// Proceso de fondo: la ventana (otro proceso) envía sus ajustes y aquí se adoptan. Los datos que cambia el propio
    /// gestor (vídeo en uso, bolsa de la rotación y próximo cambio) se conservan; solo se rehacen en los casos en que
    /// la ventana los cambiaba a mano en el modo de un solo proceso (cambiar el intervalo o el grupo de la rotación).
    /// </summary>
    public void AdoptSettings(AppSettings incoming)
    {
        var queue = _s.RotationQueue;
        var next = _s.RotationNextChange;
        var current = _s.CurrentVideo;
        double oldHours = _s.RotationHours;
        bool poolChanged = _s.RotationUsePool != incoming.RotationUsePool ||
                           !_s.RotationPool.SequenceEqual(incoming.RotationPool, StringComparer.OrdinalIgnoreCase);

        _s.CopyFrom(incoming);

        _s.RotationQueue = poolChanged ? new List<string>() : queue;
        _s.RotationNextChange = next;
        _s.CurrentVideo = current;
        if (Math.Abs(_s.RotationHours - oldHours) > 1e-9 && next > DateTime.Now)
            _s.RotationNextChange = DateTime.Now.AddHours(_s.RotationHours);

        SettingsService.Save(_s);
        Evaluate();
    }

    /// <summary>Cierra el fondo animado y devuelve el fondo estático de Windows.</summary>
    public void Stop()
    {
        if (_stopped) return;
        _waitingForDesktop = false;
        _stopped = true;
        _rebuildId++;
        CancelOptimize();
        CloseAll();
        DesktopHost.RefreshDesktopWallpaper();
        SetStatus("Sin fondo animado");
    }

    public void Dispose()
    {
        _timer.Stop();
        _displayTimer.Stop();
        _diagTimer.Stop();
        _scheduleTimer.Stop();
        _watcher?.Dispose();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        SystemEvents.PowerModeChanged -= OnPowerChanged;
        SystemEvents.TimeChanged -= OnTimeChanged;
        BatterySaver.Changed -= OnBatterySaverChanged;
        BatterySaver.Stop();
        CancelOptimize();
        Stop();
    }

    // ---------------------------------------------------------------- Pausa inteligente

    private void Evaluate()
    {
        if (_waitingForDesktop)
        {
            if (!_rebuilding && !_stopped && NativeMethods.FindWindow("Progman", null) != IntPtr.Zero)
                Rebuild(force: true);
            return;
        }
        if (_windows.Count == 0)
        {
            SetStatus(Loc.T("Sin fondo animado", "No live wallpaper"));
            return;
        }

        // Si explorer.exe se reinició, las ventanas hijas mueren con su padre: se reconstruyen.
        if (_windows.Any(w => w.IsDead))
        {
            if ((DateTime.Now - _lastRebuild).TotalSeconds > 3)
            {
                Logger.Write("Un anfitrión de fondo fue destruido (¿reinicio del Explorador?). Reconstruyendo.");
                Rebuild();
            }
            return;
        }

        foreach (var w in _windows) w.EnsureAttached();
        if (_windows.Any(w => !w.Attached))
        {
            if (!_rebuilding && (DateTime.Now - _lastRebuild).TotalSeconds > 3)
                Rebuild(force: true);
            return;
        }

        string? globalReason = null;
        if (_manualPause)
            globalReason = Loc.T("Pausado manualmente", "Paused manually");
        else if (_s.PauseOnLock && _locked)
            globalReason = Loc.T("Pausado (sesión bloqueada)", "Paused (session locked)");
        else if (_s.PauseOnBatterySaver && BatterySaver.IsOn)
            globalReason = Loc.T("Pausado (ahorro de batería)", "Paused (battery saver)");
        else if (_s.PauseOnBattery &&
                 Forms.SystemInformation.PowerStatus.PowerLineStatus == Forms.PowerLineStatus.Offline)
            globalReason = Loc.T("Pausado (funcionando con batería)", "Paused (on battery)");

        var reasons = new List<string>();
        HashSet<string> covered = globalReason == null
            ? FindCoveredMonitors(reasons)
            : new HashSet<string>();

        if (globalReason == null)
        {
            string sig = string.Join(" | ", reasons);
            if (sig != _lastCoverSig)
            {
                _lastCoverSig = sig;
                Logger.Write(sig.Length == 0
                    ? "Ninguna ventana tapa el fondo."
                    : "Ventanas que tapan el fondo: " + sig);
            }
        }

        // Los monitores tapados se ocultan para que no se compongan.
        foreach (var w in _windows)
            w.SetActive(globalReason != null || !covered.Contains(w.DeviceName));

        bool allCovered = globalReason == null && covered.Count >= _windows.Count;
        bool playing = globalReason == null && !allCovered;
        int coveredCount = _windows.Count(w => covered.Contains(w.DeviceName));
        string original = _s.CurrentVideo ?? "";
        string path = _playPath ?? original;

        if (allCovered)
        {
            foreach (var p in _playbacks)
            {
                if (p.IsLoaded) p.SetPaused(true);
            }
        }
        else
        {
            if (!_loadFailed)
            {
                var pending = _playbacks.Where(x => !x.IsLoaded).ToList();
                if (pending.Count > 0)
                {
                    if (!File.Exists(original))
                    {
                        // El archivo desapareció con el fondo en marcha (borrado, movido, unidad desconectada).
                        Logger.Write("El vídeo en uso ya no existe: " + original);
                        Rebuild(force: true);
                        return;
                    }

                    if (_playPath != null && !File.Exists(_playPath))
                    {
                        Logger.Write("La copia optimizada ya no existe; se vuelve al original.");
                        Rebuild(force: true);
                        return;
                    }

                    if (!AllowLoad())
                    {
                        _loadFailed = true;
                        Logger.Write("mpv se cerró varias veces seguidas con este vídeo; se deja de reintentar.");
                        Fail(Loc.T(
                            "El reproductor se cierra al abrir este vídeo (puede estar dañado o en un formato no compatible). " +
                            "Elige otro o pulsa «Usar como fondo» para reintentarlo.",
                            "The player closes when opening this video (it may be damaged or in an unsupported format). " +
                            "Choose another one or click \"Use as wallpaper\" to retry."));
                    }
                    else
                    {
                        foreach (var p in pending)
                        {
                            // Mientras se prepara la copia ligera, el original suena sin límite de FPS.
                            int savedLimit = _s.FpsLimit;
                            if (_optimizeKey != null && _playPath == null) _s.FpsLimit = 0;
                            try
                            {
                                p.Load(path, _s);
                                _diagTimer.Stop();
                                _diagTimer.Start();
                            }
                            catch (Exception ex)
                            {
                                _loadFailed = true;
                                Logger.Write("No se pudo cargar el vídeo: " + ex);
                                Fail(Loc.T("No se pudo cargar el vídeo: ", "Could not load video: ") + ex.Message);
                                break;
                            }
                            finally
                            {
                                _s.FpsLimit = savedLimit;
                            }
                        }
                    }
                }
            }

            for (int i = 0; i < _playbacks.Count; i++)
            {
                bool pause = globalReason != null || covered.Contains(_windows[i].DeviceName);
                _playbacks[i].SetPaused(pause);
            }
        }

        _lastPaused = globalReason != null || allCovered;

        if (_loadFailed)
            SetStatus(Loc.T("Error al cargar el vídeo", "Error loading video"));
        else if (playing && coveredCount == 0)
            SetStatus(Loc.T("Reproduciendo", "Playing"));
        else if (globalReason != null)
            SetStatus(globalReason);
        else if (allCovered)
            SetStatus(Loc.T("Pausado (ventana maximizada)", "Paused (maximized window)"));
        else
            SetStatus(Loc.T(
                $"Reproduciendo (pausado en {coveredCount} de {_windows.Count} monitores)",
                $"Playing (paused on {coveredCount} of {_windows.Count} monitors)"));
    }

    /// <summary>Devuelve los monitores (por nombre de dispositivo) tapados por una ventana maximizada o a pantalla completa.</summary>
    private HashSet<string> FindCoveredMonitors(List<string> reasons)
    {
        var covered = new HashSet<string>();
        uint self = (uint)Environment.ProcessId;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) return true;
            if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero) return true;

            int ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            if ((ex & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT)) != 0) return true;

            // Ventanas "ocultas" (otro escritorio virtual, apps UWP suspendidas…)
            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                && cloaked != 0) return true;

            _classNameBuf.Clear();
            NativeMethods.GetClassName(hwnd, _classNameBuf, _classNameBuf.Capacity);
            if (IgnoredClasses.Contains(_classNameBuf.ToString())) return true;

            IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var info = new NativeMethods.MONITORINFOEX { cbSize = MonitorInfoSize };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return true;
            if (covered.Contains(info.szDevice)) return true;

            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return true;

            bool maximized = NativeMethods.IsZoomed(hwnd);
            bool fullscreen = r.Left <= info.rcMonitor.Left && r.Top <= info.rcMonitor.Top &&
                              r.Right >= info.rcMonitor.Right && r.Bottom >= info.rcMonitor.Bottom;

            bool hit = (_s.PauseOnMaximized && maximized) || (_s.PauseOnFullscreen && fullscreen);
            if (!hit) return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == self) return true;
            if (IsIgnoredProcess(pid, out string procName)) return true;
            if (fullscreen && RustyFiles.IsOverlay(procName, maximized,
                    NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE))) return true;

            _titleBuf.Clear();
            NativeMethods.GetWindowText(hwnd, _titleBuf, _titleBuf.Capacity);
            reasons.Add($"{info.szDevice} <- {procName} / {_classNameBuf} / '{_titleBuf}' (maximizada={maximized}, pantalla completa={fullscreen})");

            covered.Add(info.szDevice);
            return true;
        }, IntPtr.Zero);

        return covered;
    }

    private void RefreshIgnoredSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in _s.IgnoredProcesses)
        {
            string name = raw.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            if (name.Length > 0) set.Add(name);
        }
        _ignoredSet = set;
    }

    private bool IsIgnoredProcess(uint pid, out string name)
    {
        name = "?";

        try
        {
            using var p = Process.GetProcessById((int)pid);
            name = p.ProcessName;
        }
        catch
        {
            return false;
        }

        return _ignoredSet.Count > 0 && _ignoredSet.Contains(name);
    }

    // ---------------------------------------------------------------- Utilidades

    private Dictionary<string, CropRegion> ComputeSpanCrops(Forms.Screen[] screens)
    {
        var rects = new Dictionary<string, MonitorRect>(screens.Length);
        foreach (var s in screens)
        {
            if (_s.MonitorLayout.TryGetValue(s.DeviceName, out var r) && r.Width > 0 && r.Height > 0)
                rects[s.DeviceName] = r;
            else
                rects[s.DeviceName] = new MonitorRect { X = s.Bounds.X, Y = s.Bounds.Y, Width = s.Bounds.Width, Height = s.Bounds.Height };
        }

        int minX = rects.Values.Min(r => r.X);
        int minY = rects.Values.Min(r => r.Y);
        int maxX = rects.Values.Max(r => r.X + r.Width);
        int maxY = rects.Values.Max(r => r.Y + r.Height);
        double totalW = Math.Max(1, maxX - minX);
        double totalH = Math.Max(1, maxY - minY);

        var result = new Dictionary<string, CropRegion>(screens.Length);
        foreach (var (name, r) in rects)
        {
            result[name] = new CropRegion(
                (r.X - minX) / totalW,
                (r.Y - minY) / totalH,
                r.Width / totalW,
                r.Height / totalH);
        }
        return result;
    }

    private Forms.Screen[] GetTargetScreens()
    {
        if (_s.Monitors == MonitorMode.Primary)
            return new[] { Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0] };
        return Forms.Screen.AllScreens;
    }

    private string BuildKey() =>
        $"{_s.CurrentVideo}|{_s.Monitors}|{_s.FpsLimit}|{_s.Embed}|{CaptureMonitors()}|{LayoutKey()}|{CurrentProfile().Tag}";

    private string LayoutKey() =>
        string.Join(";", _s.MonitorLayout
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key}:{kv.Value.X},{kv.Value.Y},{kv.Value.Width},{kv.Value.Height}"));

    private string CaptureMonitors()
    {
        try
        {
            return string.Join("|", Forms.Screen.AllScreens
                .OrderBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase)
                .Select(s =>
                {
                    var b = s.Bounds;
                    return $"{s.DeviceName},{b.X},{b.Y},{b.Width},{b.Height},{(s.Primary ? 1 : 0)}";
                }));
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo leer la disposición de monitores: " + ex.Message);
            return _monitorSig;
        }
    }

    private TimeSpan CurrentInterval() =>
        TimeSpan.FromMilliseconds(Math.Clamp(_s.CheckIntervalMs, 250, 10000));

    private void ApplyPriority()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.PriorityClass = _s.Priority switch
            {
                PriorityMode.Idle => ProcessPriorityClass.Idle,
                PriorityMode.BelowNormal => ProcessPriorityClass.BelowNormal,
                _ => ProcessPriorityClass.Normal
            };
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo cambiar la prioridad: " + ex.Message);
        }
    }

    /// <summary>Detiene los reproductores y destruye los anfitriones (en este orden).</summary>
    private void CloseAll()
    {
        foreach (var p in _playbacks)
        {
            try { p.Unload(); } catch { }
        }
        _playbacks.Clear();

        var old = _windows.ToList();
        _windows.Clear();
        foreach (var w in old)
        {
            try { w.Dispose(); } catch { }
        }
    }

    public void RefreshStatus()
    {
        if (_waitingForDesktop) Evaluate();
        else if (!HasWallpaper)
            SetStatus(Loc.T("Sin fondo animado", "No live wallpaper"));
        else
            Evaluate();
    }

    private void SetStatus(string status)
    {
        _baseStatus = status;
        PublishStatus();
    }

    /// <summary>Estado visible: el base + un aviso mientras se prepara la copia optimizada.</summary>
    private void PublishStatus()
    {
        string full = _optimizeKey != null
            ? $"{_baseStatus} · {Loc.T("optimizando el vídeo…", "optimizing video…")}"
            : _baseStatus;

        if (full == Status) return;
        Status = full;
        Logger.Write("Estado: " + full);
        StatusChanged?.Invoke(full);
    }

    private void StartOptimize(string exe, string video, CopyProfile profile, string key)
    {
        if (_optimizeKey == key) return;   // ya en marcha para este vídeo y este perfil

        CancelOptimize();
        var cts = new System.Threading.CancellationTokenSource();
        _optimizeCts = cts;
        _optimizeKey = key;
        PublishStatus();

        System.Threading.Tasks.Task.Run(() =>
        {
            string? result = null;
            bool failed = false;
            try
            {
                var info = MpvPlayback.GetSourceInfo(exe, video);
                if (info == null)
                {
                    Logger.Write("Optimización: no se pudieron leer los datos del vídeo; no se prepara copia.");
                }
                else
                {
                    var src = info.Value;
                    string srcText = $"{src.Width}x{src.Height} a {src.Fps:0.##} fps";

                    int targetFps = profile.FpsLimit > 0 && src.Fps > profile.FpsLimit * 1.05 ? profile.FpsLimit : 0;

                    // Reducir solo si el vídeo es claramente mayor que la pantalla (nunca se amplía). Se escala para
                    // CUBRIR el recuadro (el modo "Rellenar" recorta), con medidas pares como pide el códec.
                    int targetW = 0, targetH = 0;
                    if (profile.BoxW > 0 && profile.BoxH > 0 && src.Width > 0 && src.Height > 0)
                    {
                        double scale = Math.Max((double)profile.BoxW / src.Width, (double)profile.BoxH / src.Height);
                        if (scale < 0.95)
                        {
                            targetW = EvenCeil(src.Width * scale);
                            targetH = EvenCeil(src.Height * scale);
                        }
                    }

                    if (targetFps == 0 && targetW == 0)
                    {
                        Logger.Write($"Optimización: el vídeo ({srcText}) no supera el límite ni la pantalla; no hace falta copia.");
                    }
                    else
                    {
                        Logger.Write($"Optimización: origen {srcText} → copia " +
                                     (targetW > 0 ? $"{targetW}x{targetH}" : "misma resolución") + " a " +
                                     (targetFps > 0 ? $"{targetFps} fps" : "mismos fps") + ".");
                        result = FpsOptimizer.Build(exe, video, profile, targetFps, targetW, targetH, cts.Token);
                        failed = result == null && !cts.IsCancellationRequested;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Write("Optimización: " + ex.Message);
            }
            finally
            {
                _dispatcher.BeginInvoke(new Action(() => OnOptimizeDone(key, cts, result, failed)));
            }
        });
    }

    private static int EvenCeil(double value)
    {
        int v = (int)Math.Ceiling(value);
        return v % 2 == 0 ? v : v + 1;
    }

    /// <summary>
    /// Fuente para la previsualización de la biblioteca: la copia ligera si ya existe; el original si es ligero
    /// o si no hay límites activos; null si el original es pesado y aún no hay copia (se queda la miniatura).
    /// Puede tardar (lee los datos del vídeo), así que se llama fuera del hilo de la interfaz.
    /// </summary>
    public string? GetPreviewSource(string video)
    {
        try
        {
            var profile = CurrentProfile();
            if (!profile.Active) return video;

            var cached = FpsOptimizer.TryGetCached(video, profile);
            if (cached != null) return cached;

            string? exe = MpvPlayback.FindExecutable();
            var info = exe != null ? MpvPlayback.GetSourceInfo(exe, video) : null;
            if (info == null) return video;

            bool heavy = (_s.FpsLimit > 0 && info.Value.Fps > _s.FpsLimit + 1) ||
                         (profile.BoxW > 0 && (info.Value.Width > profile.BoxW + 8 || info.Value.Height > profile.BoxH + 8)) ||
                         info.Value.Width * (long)info.Value.Height > 1920L * 1080;
            return heavy ? null : video;
        }
        catch
        {
            return video;
        }
    }

    /// <summary>
    /// Copia que se quiere para la configuración y los monitores actuales. Sin "reducir a la pantalla" (o con el
    /// ajuste "Centrar", que muestra el vídeo a tamaño real) el recuadro es 0x0 y solo cuenta el límite de FPS.
    /// </summary>
    private CopyProfile CurrentProfile()
    {
        int boxW = 0, boxH = 0;

        if (_s.ShrinkToScreen && _s.Fit != FitMode.Center)
        {
            try
            {
                var all = Forms.Screen.AllScreens;
                if (_s.Monitors == MonitorMode.Span)
                {
                    var union = System.Drawing.Rectangle.Empty;
                    foreach (var scr in all)
                        union = union.IsEmpty ? scr.Bounds : System.Drawing.Rectangle.Union(union, scr.Bounds);
                    boxW = union.Width;
                    boxH = union.Height;
                }
                else
                {
                    foreach (var scr in GetTargetScreens())
                    {
                        boxW = Math.Max(boxW, scr.Bounds.Width);
                        boxH = Math.Max(boxH, scr.Bounds.Height);
                    }
                }
            }
            catch
            {
                boxW = boxH = 0;
            }
        }

        return new CopyProfile(_s.FpsLimit, boxW, boxH);
    }

    private void CancelOptimize()
    {
        var cts = _optimizeCts;
        if (cts == null && _optimizeKey == null) return;

        _optimizeCts = null;
        _optimizeKey = null;
        try { cts?.Cancel(); } catch { }
        PublishStatus();
    }

    private void OnOptimizeDone(string key, System.Threading.CancellationTokenSource cts, string? result, bool failed)
    {
        if (!ReferenceEquals(cts, _optimizeCts)) return;   // cancelada o sustituida: se ignora

        _optimizeCts = null;
        _optimizeKey = null;

        // Sin copia (no hacía falta, no se pudieron leer los FPS o falló): no se vuelve a intentar en esta sesión.
        if (result == null) _optimizeSkip.Add(key);
        PublishStatus();

        if (!HasWallpaper || key != $"{_s.CurrentVideo}|{CurrentProfile().Tag}") return;

        if (result != null)
        {
            Logger.Write("Optimización terminada: cambiando a la copia ligera.");
            Rebuild(force: true);
        }
        else if (failed)
        {
            // El original sonaba sin límite mientras tanto: se recarga para aplicar el límite por sincronización de pantalla.
            Logger.Write("La copia no se pudo preparar; se recarga el fondo con el límite por sincronización de pantalla.");
            Rebuild(force: true);
        }
    }

    /// <summary>Máximo 4 arranques de mpv por minuto: evita bucles de reinicio con vídeos que no se pueden abrir.</summary>
    private bool AllowLoad()
    {
        var now = DateTime.Now;
        _loadStamps.RemoveAll(t => (now - t).TotalSeconds > 60);
        if (_loadStamps.Count >= 4) return false;
        _loadStamps.Add(now);
        return true;
    }

    /// <summary>
    /// El vídeo ya no está en su ruta. Si la carpeta o unidad existe, el archivo se borró o se movió y se quita
    /// de la biblioteca. Si la unidad no está disponible (USB, red) se conserva por si vuelve a conectarse.
    /// </summary>
    /// <summary>
    /// Un vídeo ha salido de la biblioteca: se quita de la programación y se borra todo rastro suyo en disco
    /// (miniatura, copias optimizadas, datos de FPS/resolución). Llamar después de quitarlo de la biblioteca.
    /// </summary>
    public void ForgetVideo(string path)
    {
        bool changed = _s.RotationQueue.RemoveAll(v => string.Equals(v, path, StringComparison.OrdinalIgnoreCase)) > 0;
        changed |= _s.RotationPool.RemoveAll(v => string.Equals(v, path, StringComparison.OrdinalIgnoreCase)) > 0;
        foreach (var slot in _s.Schedule.Where(x => string.Equals(x.Video, path, StringComparison.OrdinalIgnoreCase)))
        {
            slot.Video = null;
            changed = true;
        }
        if (changed)
        {
            SettingsService.Save(_s);
            LibraryChanged?.Invoke();   // la ventana (si es otro proceso) recibe las franjas y el grupo ya limpios
        }

        if (_optimizeKey != null && _optimizeKey.StartsWith(path + "|", StringComparison.OrdinalIgnoreCase))
            CancelOptimize();

        var library = _s.Library.ToList();
        string? current = _s.CurrentVideo;
        System.Threading.Tasks.Task.Run(() =>
        {
            MediaCache.Purge(path);   // antes de borrar el vídeo: el identificador de la caché usa su fecha y tamaño
            if (SamplesService.IsImportedSample(path)) MediaCache.DeleteFile(path);   // copia de ejemplo: se borra del todo
            MediaCache.SweepOrphans(library, current);
            Logger.Write($"Se han borrado los datos guardados de «{Path.GetFileName(path)}» (miniatura, copias y datos del vídeo).");
        });
    }

    /// <summary>Al arrancar: borra restos de vídeos que ya no están en la biblioteca.</summary>
    public void SweepCaches()
    {
        var library = _s.Library.ToList();
        string? current = _s.CurrentVideo;
        System.Threading.Tasks.Task.Run(() => MediaCache.SweepOrphans(library, current));
    }

    private void HandleMissingVideo(string path)
    {
        bool driveAvailable = true;
        try
        {
            string? root = Path.GetPathRoot(path);
            driveAvailable = string.IsNullOrEmpty(root) || Directory.Exists(root);
        }
        catch
        {
            // ruta no válida: se trata como archivo inexistente
        }

        string name = Path.GetFileName(path);

        if (!driveAvailable)
        {
            Fail(Loc.T(
                $"No se puede acceder a la unidad de «{name}». Se mantiene en la biblioteca por si vuelves a conectarla.",
                $"Cannot access the drive for «{name}». Keeping it in the library in case you reconnect it."));
            return;
        }

        _s.Library.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
        if (string.Equals(_s.CurrentVideo, path, StringComparison.OrdinalIgnoreCase))
            _s.CurrentVideo = null;
        SettingsService.Save(_s);
        ForgetVideo(path);

        Fail(Loc.T(
            $"«{name}» ya no existe en su ubicación, así que se ha quitado de la biblioteca.",
            $"«{name}» no longer exists at its location, so it was removed from the library."));
        LibraryChanged?.Invoke();
    }

    private void Fail(string message)
    {
        Logger.Write(message);
        ErrorOccurred?.Invoke(message);
    }

    // ---------------------------------------------------------------- Eventos del sistema
    // SystemEvents se dispara en otro hilo: se pasa al hilo de la interfaz.

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) _locked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock) _locked = false;
            else return;
            Evaluate();
        }));
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            _displayTimer.Stop();
            _displayTimer.Start();
        }));
    }

    private void OnBatterySaverChanged()
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            Logger.Write(BatterySaver.IsOn
                ? "Windows activó el ahorro de batería."
                : "Windows desactivó el ahorro de batería.");
            Evaluate();
        }));
    }

    private void OnPowerChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        _ignoreExternalUntil = DateTime.UtcNow.AddSeconds(30);
        _dispatcher.BeginInvoke(new Action(() =>
        {
            // Las reglas de pausa se reevalúan unos segundos después, cuando el sistema ya está estable.
            foreach (int ms in new[] { 4000, 12000 })
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    Logger.Write($"Tras reanudar: manual={_manualPause}, bloqueada={_locked}.");
                    foreach (var p in _playbacks) if (p is MpvPlayback mp && mp.IsLoaded) mp.ForgetPauseState();
                    Evaluate();
                };
                t.Start();
            }

            // Tras suspender, la programación se pone al día (franja que toque / rotaciones pendientes).
            string? before = _s.CurrentVideo;
            CheckSchedule();
            if (HasWallpaper && string.Equals(before, _s.CurrentVideo, StringComparison.OrdinalIgnoreCase))
                Rebuild(force: true);   // si cambió de vídeo, Apply ya lo ha recargado
        }));
    }
}
