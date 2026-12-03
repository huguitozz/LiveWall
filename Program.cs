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

            if (args.Contains("--single") || SettingsService.Load().SingleProcess)
                return RunWindow(AppMode.Legacy);

            return BackgroundHost.Run(args);
        }
        catch (Exception ex)
        {
            Logger.Write("Fallo fatal: " + ex);
            return 1;
        }
    }

    // En un método aparte y sin inlining: el proceso de fondo no debe cargar WPF, y solo este método toca la clase App.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWindow(AppMode mode)
    {
        App.Mode = mode;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
