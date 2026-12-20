using System;
using System.Text;
using System.Threading;
using LiveWall.Models;

namespace LiveWall.Services;

internal readonly struct HostInfo
{
    public HostInfo(IntPtr parent, IntPtr insertAfter, bool layered, string layout)
    {
        Parent = parent;
        InsertAfter = insertAfter;
        Layered = layered;
        Layout = layout;
    }

    public IntPtr Parent { get; }
    /// <summary>Ventana tras la que se coloca la nuestra en el orden Z (justo por debajo de los iconos).</summary>
    public IntPtr InsertAfter { get; }
    /// <summary>En el escritorio "raised" (Windows 11 24H2+) el anfitrión debe ser layered con alpha 255.</summary>
    public bool Layered { get; }
    public string Layout { get; }
}

/// <summary>
/// Ancla una ventana Win32 nativa al escritorio, por detrás de los iconos.
///
/// Clásico (Windows 10 / Windows 11 hasta 23H2): hija del WorkerW que aparece tras mandar 0x052C a Progman.
///
/// "Raised" (Windows 11 24H2 y posteriores; Progman tiene WS_EX_NOREDIRECTIONBITMAP y los iconos son
/// hijos suyos): el anfitrión es una ventana layered (alpha 255) hija de Progman, justo debajo de
/// SHELLDLL_DefView y por encima del WorkerW del fondo de Explorer. El contenido de vídeo va en una
/// ventana HIJA de ese anfitrión (así es como lo hace mpv).
/// </summary>
internal static class DesktopHost
{
    public static HostInfo FindHost(EmbedMode mode)
    {
        IntPtr progman = NativeMethods.FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return default;

        if (mode == EmbedMode.Auto && RustyFiles.OwnsDesktop(progman, out uint pid))
            return RustyFiles.FindHost(progman, pid);

        IntPtr defViewInProgman = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        int progmanEx = NativeMethods.GetWindowLong(progman, NativeMethods.GWL_EXSTYLE);
        bool raised = defViewInProgman != IntPtr.Zero ||
                      (progmanEx & NativeMethods.WS_EX_NOREDIRECTIONBITMAP) != 0;

        if (mode == EmbedMode.Progman || (mode == EmbedMode.Auto && raised))
        {
            // Si no existe la capa WorkerW del fondo, se pide una sola vez (repetirlo puede deshacerla).
            if (NativeMethods.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null) == IntPtr.Zero)
            {
                NativeMethods.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 0, 1000, out _);
                Thread.Sleep(150);
                defViewInProgman = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            }

            return new HostInfo(progman,
                defViewInProgman != IntPtr.Zero ? defViewInProgman : NativeMethods.HWND_BOTTOM,
                layered: true, layout: "raised (hija de Progman)");
        }

        IntPtr worker = FindClassicWorker();
        if (worker == IntPtr.Zero)
        {
            NativeMethods.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 0, 1000, out _);
            for (int i = 0; i < 30 && worker == IntPtr.Zero; i++)
            {
                Thread.Sleep(50);
                worker = FindClassicWorker();
            }
        }

        if (worker != IntPtr.Zero)
            return new HostInfo(worker, NativeMethods.HWND_TOP, layered: false, layout: "clásico (WorkerW)");

        if (mode == EmbedMode.Classic) return default;

        IntPtr defView = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        return new HostInfo(progman,
            defView != IntPtr.Zero ? defView : NativeMethods.HWND_BOTTOM,
            layered: true, layout: "respaldo (Progman)");
    }

    private static IntPtr FindClassicWorker()
    {
        IntPtr worker = IntPtr.Zero;
        NativeMethods.EnumWindows((top, _) =>
        {
            IntPtr defView = NativeMethods.FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
                worker = NativeMethods.FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
            return true;
        }, IntPtr.Zero);
        return worker;
    }

    /// <summary>Convierte el anfitrión (ventana popup nativa) en hija del escritorio.</summary>
    public static bool Embed(IntPtr hwnd, HostInfo host, System.Drawing.Rectangle screenBounds)
    {
        int ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        ex &= ~NativeMethods.WS_EX_APPWINDOW;
        if (host.Layered) ex |= NativeMethods.WS_EX_LAYERED;
        else ex &= ~NativeMethods.WS_EX_LAYERED;
        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, ex);

        // Totalmente opaca: sin esto DWM no compone la ventana en el escritorio "raised".
        if (host.Layered)
            NativeMethods.SetLayeredWindowAttributes(hwnd, 0, 255, NativeMethods.LWA_ALPHA);

        NativeMethods.SetParent(hwnd, host.Parent);

        // SetParent no cambia WS_POPUP/WS_CHILD: hay que hacerlo después.
        int style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
        style &= ~(NativeMethods.WS_POPUP | NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME |
                   NativeMethods.WS_SYSMENU | NativeMethods.WS_MINIMIZEBOX | NativeMethods.WS_MAXIMIZEBOX);
        style |= NativeMethods.WS_CHILD | NativeMethods.WS_CLIPCHILDREN;
        NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_STYLE, style);

        // GetParent devuelve el propietario mientras la ventana siga siendo WS_POPUP.
        // Place la muestra solo después de comprobar el anclaje.
        if (NativeMethods.GetParent(hwnd) != host.Parent) return false;
        Place(hwnd, host, screenBounds);

        if (host.Layered) PushExplorerLayersToBottom(host.Parent);
        return true;
    }

    public static void Place(IntPtr hwnd, HostInfo host, System.Drawing.Rectangle screenBounds, bool frameChanged = true)
    {
        // Pantalla -> coordenadas del padre (con varios monitores pueden ser negativas).
        var p = new NativeMethods.POINT { X = screenBounds.Left, Y = screenBounds.Top };
        NativeMethods.MapWindowPoints(IntPtr.Zero, host.Parent, ref p, 1);

        uint flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW;
        if (frameChanged) flags |= NativeMethods.SWP_FRAMECHANGED;

        NativeMethods.SetWindowPos(hwnd, host.InsertAfter, p.X, p.Y, screenBounds.Width, screenBounds.Height, flags);
    }

    /// <summary>Deja las capas WorkerW de Explorer por debajo de la nuestra.</summary>
    private static void PushExplorerLayersToBottom(IntPtr progman)
    {
        IntPtr w = IntPtr.Zero;
        for (int i = 0; i < 16; i++)
        {
            w = NativeMethods.FindWindowEx(progman, w, "WorkerW", null);
            if (w == IntPtr.Zero) break;
            NativeMethods.SetWindowPos(w, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    public static bool IsStillAttached(IntPtr hwnd, HostInfo host)
    {
        if (!NativeMethods.IsWindow(host.Parent) || NativeMethods.GetParent(hwnd) != host.Parent)
            return false;

        bool realRef = host.InsertAfter != IntPtr.Zero && host.InsertAfter != NativeMethods.HWND_BOTTOM;
        return !realRef || NativeMethods.IsWindow(host.InsertAfter);
    }

    /// <summary>Comprueba que seguimos justo debajo de los iconos (Explorer puede recolocar sus ventanas).</summary>
    public static bool IsZOrderOk(IntPtr hwnd, HostInfo host)
    {
        bool realRef = host.InsertAfter != IntPtr.Zero && host.InsertAfter != NativeMethods.HWND_BOTTOM;
        if (!realRef) return true;

        // De arriba a abajo: los iconos tienen que aparecer antes que el vídeo, y el WorkerW
        // opaco de Explorer no puede quedar entre los dos (taparía el vídeo).
        IntPtr child = NativeMethods.GetWindow(host.Parent, NativeMethods.GW_CHILD);
        bool sawIcons = false;
        for (int i = 0; i < 32 && child != IntPtr.Zero; i++)
        {
            if (child == hwnd)
                return sawIcons;

            if (child == host.InsertAfter)
                sawIcons = true;
            else if (sawIcons && IsExplorerWorker(child))
                return false;

            child = NativeMethods.GetWindow(child, NativeMethods.GW_HWNDNEXT);
        }

        return true;
    }

    private static bool IsExplorerWorker(IntPtr hwnd)
    {
        var cls = new StringBuilder(32);
        NativeMethods.GetClassName(hwnd, cls, cls.Capacity);
        return cls.ToString() == "WorkerW";
    }

    /// <summary>Lista los hijos de una ventana en orden Z (de arriba a abajo) para el log de diagnóstico.</summary>
    public static string DescribeChildren(IntPtr parent)
    {
        var sb = new StringBuilder();
        var cls = new StringBuilder(128);
        IntPtr c = NativeMethods.GetWindow(parent, NativeMethods.GW_CHILD);

        for (int i = 0; i < 20 && c != IntPtr.Zero; i++)
        {
            cls.Clear();
            NativeMethods.GetClassName(c, cls, cls.Capacity);
            NativeMethods.GetWindowRect(c, out var r);
            sb.Append($"[{cls} 0x{c.ToInt64():X} vis={(NativeMethods.IsWindowVisible(c) ? 1 : 0)} {r.Right - r.Left}x{r.Bottom - r.Top}] ");
            c = NativeMethods.GetWindow(c, NativeMethods.GW_HWNDNEXT);
        }

        return sb.ToString();
    }

    /// <summary>Hace que Windows repinte el fondo estático original.</summary>
    public static void RefreshDesktopWallpaper()
    {
        // SPI_SETDESKWALLPAPER con NULL recarga el fondo actual.
        NativeMethods.SystemParametersInfo(0x0014, 0, null, 0x0001 | 0x0002);
    }
}
