using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using LiveWall.Models;

namespace LiveWall.Services;

/// <summary>
/// Proceso de fondo (el que arranca con Windows): bandeja, gestor de fondos (mpv), programación y rotación.
/// No usa WPF: solo el Dispatcher de WindowsBase para los temporizadores y WinForms para la bandeja. La ventana de
/// ajustes es otro proceso (LiveWall.exe --ui) que se lanza al abrirla y termina del todo al cerrarla.
/// </summary>
internal static class BackgroundHost
{
    private static Mutex? _mutex;
    private static EventWaitHandle? _showEvent;
    private static EventWaitHandle? _uiShowEvent;
    private static Dispatcher _dispatcher = null!;
    private static AppSettings _settings = new();
    private static WallpaperManager _manager = null!;
    private static TrayService? _tray;
    private static ControlServer? _server;
    private static Process? _ui;
    private static volatile bool _exiting;

    public static int Run(string[] args)
    {
        _mutex = new Mutex(true, @"Local\LiveWall.SingleInstance", out bool created);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LiveWall.ShowEvent");
        if (!created)
        {
            // Ya hay un LiveWall en marcha: se le pide que muestre su ventana.
            _showEvent.Set();
            return 0;
        }

        _dispatcher = Dispatcher.CurrentDispatcher;
        _dispatcher.UnhandledException += (_, e) =>
        {
            Logger.Write("Excepción no controlada: " + e.Exception);
            e.Handled = true;
        };

        // Todo el arranque se hace dentro del bucle del Dispatcher (así las continuaciones async vuelven a este hilo).
        _dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                Start(args);
            }
            catch (Exception ex)
            {
                // Sin bandeja ni ventana quedaría un proceso invisible: mejor cerrar y dejar el motivo en el log.
                Logger.Write("No se pudo arrancar el proceso de fondo: " + ex);
                try { _manager?.Stop(); } catch { }
                _dispatcher.InvokeShutdown();
            }
        }));
        Dispatcher.Run();

        try { _mutex.ReleaseMutex(); } catch { }
        return 0;
    }

    private static void Start(string[] args)
    {
        bool background = args.Contains("--background");

        _settings = SettingsService.Load();
        Loc.SetLanguage(_settings.Language);
        ThemeService.Select(_settings.Theme);
        // La casilla está en settings.json. Windows solo arranca lo que hay en el Registro,
        // y el instalador borra esa entrada al actualizar. Se reescribe siempre con la ruta actual.
        StartupService.Set(_settings.StartWithWindows);

        var icon = TrayService.CreateIcon();
        _manager = new WallpaperManager(_settings);
        _manager.Start();

        _uiShowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, IpcNames.UiShowEvent);

        _tray = new TrayService(
            icon,
            open: LaunchUi,
            togglePause: () => _manager.ManualPause = !_manager.ManualPause,
            isPaused: () => _manager.ManualPause,
            stop: () => _manager.Apply(null),
            exit: Exit);

        _manager.StatusChanged += status =>
        {
            _tray?.SetTooltip("LiveWall - " + status);
            _tray?.SetState(_manager.PlayState);
        };
        _manager.ErrorOccurred += message => _tray?.Balloon("LiveWall", message);

        _server = new ControlServer(_manager, _settings, AfterAdopt, Exit);
        _server.Start();

        var showEvent = _showEvent!;
        new Thread(() =>
        {
            try
            {
                while (!_exiting)
                {
                    if (showEvent.WaitOne(500))
                        _dispatcher.BeginInvoke(new Action(LaunchUi));
                }
            }
            catch (ObjectDisposedException) { }
        })
        { IsBackground = true, Name = "livewall-show-listener" }.Start();

        bool nothingConfigured = _settings.Library.Count == 0;
        if (!background || !_settings.StartMinimized || nothingConfigured)
            LaunchUi();   // la ventana ofrece los fondos de ejemplo en el primer arranque

        _manager.CheckSchedule(force: true); // si hay programación, pone el vídeo que toca a esta hora
        _manager.Rebuild(); // arranca el vídeo guardado, si lo hay
        _manager.SweepCaches(); // borra restos de vídeos que ya no están en la biblioteca
    }

    /// <summary>Muestra la ventana: si ya hay un proceso de ventana, se le pide que se ponga delante; si no, se lanza.</summary>
    private static void LaunchUi()
    {
        try
        {
            if (_ui != null && !_ui.HasExited)
            {
                _uiShowEvent?.Set();
                return;
            }
        }
        catch (Exception)
        {
            // proceso ya liberado: se lanza uno nuevo
        }

        _ui = Launcher.Spawn("--ui");
    }

    /// <summary>La ventana cambió ajustes que afectan a este proceso (idioma, tema de la bandeja).</summary>
    private static void AfterAdopt()
    {
        Loc.SetLanguage(_settings.Language);

        if (!string.Equals(ThemeService.Current.Id, ThemeService.Find(_settings.Theme).Id, StringComparison.Ordinal))
        {
            ThemeService.Select(_settings.Theme);
            _tray?.ApplyTheme();
            _tray?.RefreshIcon();
        }
    }

    private static void Exit()
    {
        if (_exiting) return;
        _exiting = true;

        try { _server?.Stop(); } catch { }   // avisa a la ventana para que se cierre
        try { _manager.Stop(); } catch { }
        try { SettingsService.Save(_settings); } catch { }
        try { _tray?.Dispose(); } catch { }
        _dispatcher.InvokeShutdown();
    }
}
