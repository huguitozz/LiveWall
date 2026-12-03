using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LiveWall.Models;
using LiveWall.Services;
using LiveWall.Views;

namespace LiveWall;

/// <summary>Ui: solo la ventana (habla con el proceso de fondo). Legacy: todo en un solo proceso (SingleProcess).</summary>
public enum AppMode { Legacy, Ui }

public partial class App : Application
{
    /// <summary>Lo fija Program antes de arrancar.</summary>
    public static AppMode Mode { get; set; } = AppMode.Legacy;

    public static App Instance => (App)Current;
    public static AppSettings Settings { get; private set; } = new();
    public static IManager Manager { get; private set; } = null!;
    public static ImageSource? AppIcon { get; private set; }
    public static bool IsExiting { get; private set; }

    /// <summary>Lo fija Program: cliente ya conectándose (en paralelo al arranque de WPF) y su tarea.</summary>
    public static ControlClient? PendingClient { get; set; }
    public static System.Threading.Tasks.Task<bool>? PendingConnect { get; set; }

    private MainWindow? _main;

    // Modo de un solo proceso
    private WallpaperManager? _legacyManager;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showEvent;
    private TrayService? _tray;

    // Modo ventana
    private ControlClient? _client;
    private Mutex? _uiMutex;
    private bool _ownsUiMutex;
    private EventWaitHandle? _uiShowEvent;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Logger.Write("Excepción no controlada: " + args.Exception);
            args.Handled = true;
        };

        if (Mode == AppMode.Ui)
        {
            try
            {
                StartWindowProcess();
            }
            catch (Exception ex)
            {
                // Sin esto quedaría un proceso de ventana invisible que impediría abrir otro.
                Logger.Write("No se pudo abrir la ventana: " + ex);
                IsExiting = true;
                Shutdown();
            }
        }
        else
        {
            StartSingleProcess(e);
        }
    }

    // ================================================================== Dos procesos: la ventana

    private void StartWindowProcess()
    {
        // Una sola ventana: si ya hay otra, se le pide que se ponga delante y esta termina.
        _uiMutex = new Mutex(true, IpcNames.UiMutex, out bool created);
        _ownsUiMutex = created;
        _uiShowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, IpcNames.UiShowEvent);
        if (!created)
        {
            _uiShowEvent.Set();
            Shutdown();
            return;
        }

        ListenForShow(_uiShowEvent);

        _client = PendingClient ?? new ControlClient();
        bool connected = PendingConnect != null ? PendingConnect.GetAwaiter().GetResult() : _client.Connect(TimeSpan.FromSeconds(2));
        if (!connected)
        {
            // No hay proceso de fondo (se cerró o falló): se arranca y se reintenta.
            Logger.Write("La ventana no encontró el proceso de fondo; se arranca uno.");
            Launcher.Spawn("--background");
            if (!_client.Connect(TimeSpan.FromSeconds(20)))
            {
                Logger.Write("La ventana no pudo conectar con el proceso de fondo.");
                System.Windows.MessageBox.Show(
                    "No se pudo conectar con LiveWall en segundo plano. Ciérralo desde el Administrador de tareas y ábrelo de nuevo.",
                    "LiveWall", MessageBoxButton.OK, MessageBoxImage.Warning);
                IsExiting = true;
                Shutdown();
                return;
            }
        }

        Logger.Write("Ventana conectada con el proceso de fondo.");
        _client.Start(Dispatcher);
        Settings = _client.Settings;
        Manager = _client;
        Loc.SetLanguage(Settings.Language);
        ThemeService.Apply(Settings.Theme);
        SettingsService.Remote = _client.PushSettings;   // el proceso de fondo es el único que escribe settings.json

        _client.ExitRequested += () =>
        {
            IsExiting = true;
            Shutdown();
        };
        _client.Disconnected += () =>
        {
            Logger.Write("Se perdió la conexión con el proceso de fondo; se cierra la ventana.");
            IsExiting = true;
            Shutdown();
        };

        CreateAppIcon();
        ThemeService.Changed += UpdateWindowIcons;

        OfferSamples();
        ShowMain();
    }

    // ================================================================== Un solo proceso (SingleProcess)

    private void StartSingleProcess(StartupEventArgs e)
    {
        // Instancia única: si ya hay una abierta, se le pide que muestre su ventana y esta termina.
        _mutex = new Mutex(true, @"Local\LiveWall.SingleInstance", out bool created);
        _ownsMutex = created;
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LiveWall.ShowEvent");
        if (!created)
        {
            _showEvent.Set();
            Shutdown();
            return;
        }

        ListenForShow(_showEvent);

        Settings = SettingsService.Load();
        Loc.SetLanguage(Settings.Language);
        ThemeService.Apply(Settings.Theme);
        // La casilla está en settings.json. Windows solo arranca lo que hay en el Registro,
        // y el instalador borra esa entrada al actualizar. Se reescribe siempre con la ruta actual.
        StartupService.Set(Settings.StartWithWindows);
        bool background = e.Args.Contains("--background");

        // Icono de bandeja y de ventana (se dibuja por código).
        var icon = TrayService.CreateIcon();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            AppIcon = source;
        }
        catch { }

        var manager = new WallpaperManager(Settings);
        _legacyManager = manager;
        Manager = manager;
        manager.Start();

        _tray = new TrayService(
            icon,
            open: ShowMain,
            togglePause: () => manager.ManualPause = !manager.ManualPause,
            isPaused: () => manager.ManualPause,
            stop: () => manager.Apply(null),
            exit: ExitApp);

        ThemeService.Changed += () =>
        {
            _tray?.ApplyTheme();
            _tray?.RefreshIcon();   // bandeja: icono del tema con su insignia de estado
            UpdateWindowIcons();
        };

        manager.StatusChanged += status =>
        {
            _tray?.SetTooltip("LiveWall - " + status);
            _tray?.SetState(manager.PlayState);
        };
        manager.ErrorOccurred += message => _tray?.Balloon("LiveWall", message);

        bool nothingConfigured = Settings.Library.Count == 0;
        OfferSamples();
        if (!background || !Settings.StartMinimized || nothingConfigured)
            ShowMain();

        manager.CheckSchedule(force: true); // si hay programación, pone el vídeo que toca a esta hora
        manager.Rebuild(); // arranca el vídeo guardado, si lo hay
        manager.SweepCaches(); // borra restos de vídeos que ya no están en la biblioteca
    }

    // ================================================================== Común

    private void ListenForShow(EventWaitHandle showEvent)
    {
        new Thread(() =>
        {
            try
            {
                while (!IsExiting)
                {
                    if (showEvent.WaitOne(500))
                        Dispatcher.BeginInvoke(new Action(ShowMain));
                }
            }
            catch (ObjectDisposedException) { }
        })
        { IsBackground = true, Name = "livewall-show-listener" }.Start();
    }

    /// <summary>Icono de la ventana (se dibuja por código, con los colores del tema).</summary>
    private void CreateAppIcon()
    {
        try
        {
            using var icon = TrayService.CreateIcon();
            var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            AppIcon = source;
        }
        catch { }
    }

    /// <summary>Al cambiar de tema, el icono de las ventanas se vuelve a dibujar (sin insignia de estado).</summary>
    private void UpdateWindowIcons()
    {
        try
        {
            using var plain = TrayService.CreateIcon();
            var src = Imaging.CreateBitmapSourceFromHIcon(plain.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            AppIcon = src;
            foreach (Window w in Windows) w.Icon = src;
        }
        catch { }
    }

    /// <summary>Primera vez que se abre la app (instalación nueva): ofrece importar los fondos de ejemplo.</summary>
    private void OfferSamples()
    {
        if (Settings.FirstRunDone) return;

        var samples = SamplesService.Available();
        if (samples.Count > 0)
        {
            try { new Views.SamplesDialog(Settings, samples).ShowDialog(); }
            catch (Exception ex) { Logger.Write("Ejemplos: " + ex.Message); }
        }

        Settings.FirstRunDone = true;
        SettingsService.Save(Settings);
    }

    public void ShowMain()
    {
        // La ventana principal se destruye al cerrarla (va a la bandeja) para liberar toda su memoria de WPF.
        if (_main == null)
        {
            var window = new MainWindow(Settings, Manager);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_main, window)) _main = null;

                // Con el proceso de ventana aparte, cerrar la ventana termina el proceso: libera toda su memoria.
                if (Mode == AppMode.Ui)
                {
                    IsExiting = true;
                    Shutdown();
                }
            };
            _main = window;
        }
        if (!_main.IsVisible) _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    public void ExitApp()
    {
        if (IsExiting) return;
        IsExiting = true;

        if (Mode == AppMode.Ui)
        {
            // Primero se cierra la ventana (envía sus últimos ajustes) y después se pide al proceso de fondo que salga.
            _main?.Close();
            _client?.RequestExit();
            Shutdown();
            return;
        }

        _legacyManager?.Stop();
        SettingsService.Save(Settings);
        _tray?.Dispose();
        _main?.Close();
        Shutdown();
    }

    private void ReleaseMutexes()
    {
        if (_mutex != null && _ownsMutex)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            _ownsMutex = false;
        }

        if (_uiMutex != null && _ownsUiMutex)
        {
            try { _uiMutex.ReleaseMutex(); } catch { }
            _ownsUiMutex = false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        _client?.Dispose();   // envía lo pendiente (últimos ajustes) antes de cerrar la tubería
        ReleaseMutexes();
        _mutex?.Dispose();
        _uiMutex?.Dispose();
        _showEvent?.Dispose();
        _uiShowEvent?.Dispose();
        base.OnExit(e);
    }
}
