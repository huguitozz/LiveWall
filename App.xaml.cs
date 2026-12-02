using System;
using System.Diagnostics;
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

public partial class App : Application
{
    public static App Instance => (App)Current;
    public static AppSettings Settings { get; private set; } = new();
    public static WallpaperManager Manager { get; private set; } = null!;
    public static ImageSource? AppIcon { get; private set; }
    public static bool IsExiting { get; private set; }

    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showEvent;
    private TrayService? _tray;
    private MainWindow? _main;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Logger.Write("Excepción no controlada: " + args.Exception);
            args.Handled = true;
        };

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

        var showEvent = _showEvent;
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

        Manager = new WallpaperManager(Settings);
        Manager.Start();

        _tray = new TrayService(
            icon,
            open: ShowMain,
            togglePause: () => Manager.ManualPause = !Manager.ManualPause,
            isPaused: () => Manager.ManualPause,
            stop: () => Manager.Apply(null),
            exit: ExitApp);

        // Al cambiar de tema se repinta el menú de la bandeja y se regenera el icono (bandeja y ventana).
        ThemeService.Changed += () =>
        {
            _tray?.ApplyTheme();
            _tray?.RefreshIcon();   // bandeja: icono del tema con su insignia de estado
            try
            {
                using var plain = TrayService.CreateIcon();   // ventana: icono del tema sin insignia
                var src = Imaging.CreateBitmapSourceFromHIcon(plain.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                AppIcon = src;
                foreach (Window w in Windows) w.Icon = src;
            }
            catch { }
        };

        Manager.StatusChanged += status =>
        {
            _tray?.SetTooltip("LiveWall - " + status);
            _tray?.SetState(Manager.PlayState);
        };
        Manager.ErrorOccurred += message => _tray?.Balloon("LiveWall", message);

        bool nothingConfigured = Settings.Library.Count == 0;
        OfferSamples();
        if (!background || !Settings.StartMinimized || nothingConfigured)
            ShowMain();

        Manager.CheckSchedule(force: true); // si hay programación, pone el vídeo que toca a esta hora
        Manager.Rebuild(); // arranca el vídeo guardado, si lo hay
        Manager.SweepCaches(); // borra restos de vídeos que ya no están en la biblioteca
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

        Manager.Stop();
        SettingsService.Save(Settings);
        _tray?.Dispose();
        _main?.Close();
        Shutdown();
    }

    /// <summary>Reinicia la aplicación (necesario para el modo de renderizado y el límite de FPS).</summary>
    public void Restart()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe == null || string.Equals(System.IO.Path.GetFileNameWithoutExtension(exe), "dotnet",
                    StringComparison.OrdinalIgnoreCase))
            {
                // Ejecutando con "dotnet run": no hay .exe propio que relanzar.
                Logger.Write("Reinicio automático no disponible con 'dotnet run'; ciérrala y ábrela a mano.");
                return;
            }

            SettingsService.Save(Settings);
            Manager.Stop();
            ReleaseMutex();
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo reiniciar: " + ex.Message);
        }
        ExitApp();
    }

    private void ReleaseMutex()
    {
        if (_mutex != null && _ownsMutex)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            _ownsMutex = false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsExiting = true;
        ReleaseMutex();
        _mutex?.Dispose();
        _showEvent?.Dispose();
        base.OnExit(e);
    }
}