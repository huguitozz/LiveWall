using System;
using System.Linq;
using System.Runtime.CompilerServices;
using LiveWall.Services;

namespace LiveWall;

/// <summary>
/// Punto de entrada. Por defecto hay dos procesos: el de fondo (sin WPF, siempre en marcha) y el de la ventana
/// («--ui», solo mientras está abierta). Con "SingleProcess": true en settings.json (o «--single») todo va en uno.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.Contains("--ui"))
                return RunWindow(AppMode.Ui);

            if (args.Contains("--single") || SettingsService.ReadSingleProcessFlag())
                return RunWindow(AppMode.Legacy);

            // El proceso de fondo no carga WPF (que ya es sensible a la escala), así que sin esto Windows lo trata como
            // «sin soporte de DPI» y le da tamaños virtualizados: con escala del 125 % el fondo salía a 1536x864.
            MakeDpiAware();
            return BackgroundHost.Run(args);
        }
        catch (Exception ex)
        {
            Logger.Write("Fallo fatal: " + ex);
            return 1;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    private static void MakeDpiAware()
    {
        try
        {
            // PER_MONITOR_AWARE_V2 (-4); si el sistema no lo admite, SYSTEM_AWARE (-2).
            if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
                SetProcessDpiAwarenessContext(new IntPtr(-2));
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo activar la sensibilidad a DPI: " + ex.Message);
        }
    }

    // En un método aparte y sin inlining: el proceso de fondo no debe cargar WPF, y solo este método toca la clase App.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWindow(AppMode mode)
    {
        App.Mode = mode;

        // La conexión con el proceso de fondo se hace mientras WPF arranca (son los ~1-2 s de carga):
        // así cuando la ventana está lista los ajustes ya han llegado.
        if (mode == AppMode.Ui)
        {
            var client = new ControlClient();
            App.PendingClient = client;
            App.PendingConnect = System.Threading.Tasks.Task.Run(() => client.Connect(TimeSpan.FromSeconds(2)));
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
