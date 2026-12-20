using System;
using System.Diagnostics;

namespace LiveWall.Services;

internal static class RustyFiles
{
    // ProcessName no incluye la extensión. No ignorar todo el proceso:
    // el gestor de archivos maximizado sí debe pausar el vídeo.
    private static bool IsApp(string name) =>
        string.Equals(name, "rustyfiles", StringComparison.OrdinalIgnoreCase);

    internal static bool IsOverlay(string name, bool maximized, int style) =>
        IsApp(name) && !maximized &&
        (style & (NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME |
                  NativeMethods.WS_MAXIMIZEBOX)) == 0;

    internal static bool OwnsDesktop(IntPtr progman, out uint pid)
    {
        NativeMethods.GetWindowThreadProcessId(progman, out pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return IsApp(process.ProcessName);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // Con Explorer activo se usa el anclaje normal. Solo el shell de Rusty Files
    // garantiza que WorkerW está reservado para las aplicaciones de fondos.
    internal static HostInfo FindHost(IntPtr progman, uint pid)
    {
        NativeMethods.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1),
            0x0002 /* SMTO_ABORTIFHUNG */, 1000, out _);

        // 24H2+: hijo de Progman. Antes: ventana independiente del mismo proceso.
        // En este último caso el otro WorkerW contiene los iconos y se descarta.
        foreach (var parent in new[] { progman, IntPtr.Zero })
        {
            IntPtr worker = IntPtr.Zero;
            for (int i = 0; i < 64; i++)
            {
                worker = NativeMethods.FindWindowEx(parent, worker, "WorkerW", null);
                if (worker == IntPtr.Zero) break;
                NativeMethods.GetWindowThreadProcessId(worker, out uint owner);
                if (owner != pid || !NativeMethods.IsWindowVisible(worker)) continue;
                if (NativeMethods.FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                    continue;
                return new HostInfo(worker, NativeMethods.HWND_TOP, false, "Rusty Files (WorkerW)");
            }
        }
        return default;
    }

    internal static bool IsRunning()
    {
        try
        {
            var processes = Process.GetProcessesByName("rustyfiles");
            foreach (var process in processes) process.Dispose();
            return processes.Length > 0;
        }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
