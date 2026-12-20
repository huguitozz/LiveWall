using System;
using LiveWall.Models;
using Forms = System.Windows.Forms;

namespace LiveWall.Services;

/// <summary>
/// Ventana nativa Win32 (STATIC) que hace de anfitrión anclado al escritorio. No es una ventana WPF:
/// en el escritorio "raised" de Windows 11 una ventana WPF top-level a la que se le fuerza WS_EX_LAYERED
/// no se compone y queda invisible.
/// </summary>
internal sealed class HostWindow : Forms.NativeWindow
{
    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;

    protected override void WndProc(ref Forms.Message m)
    {
        if (m.Msg == WM_ERASEBKGND)
        {
            m.Result = (IntPtr)1;   // se pinta todo en WM_PAINT: sin parpadeos
            return;
        }

        if (m.Msg == WM_PAINT)
        {
            Paint();
            m.Result = IntPtr.Zero;
            return;
        }

        base.WndProc(ref m);
    }

    private bool _cleared;

    private void Paint()
    {
        IntPtr hdc = NativeMethods.BeginPaint(Handle, out var ps);
        try
        {
            // Solo el primer pintado: mpv dibuja en esta misma ventana y un Clear negro
            // en cada WM_PAINT tapa el fotograma y se ve como un parpadeo.
            if (!_cleared)
            {
                using var g = System.Drawing.Graphics.FromHdc(hdc);
                g.Clear(System.Drawing.Color.Black);
                _cleared = true;
            }
        }
        catch
        {
            // un fallo de pintado no debe tumbar la aplicación
        }
        finally
        {
            NativeMethods.EndPaint(Handle, ref ps);
        }
    }

    public void Create(System.Drawing.Rectangle bounds)
    {
        var cp = new Forms.CreateParams
        {
            ClassName = "STATIC",
            Style = NativeMethods.WS_POPUP | NativeMethods.WS_CLIPCHILDREN,
            ExStyle = NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE,
            X = bounds.X,
            Y = bounds.Y,
            Width = bounds.Width,
            Height = bounds.Height
        };
        CreateHandle(cp);
    }
}

/// <summary>Un fondo por monitor: anfitrión nativo anclado al escritorio. mpv pinta directamente en él.</summary>
public sealed class WallpaperSurface : IDisposable
{
    private readonly System.Drawing.Rectangle _bounds;
    private readonly EmbedMode _mode;
    private readonly HostWindow _host = new();
    private HostInfo _info;
    private bool _disposed;

    public bool Attached { get; private set; }
    public string DeviceName { get; }
    public IntPtr Handle => _host.Handle;

    public bool IsDead =>
        _disposed || _host.Handle == IntPtr.Zero || !NativeMethods.IsWindow(_host.Handle);

    public WallpaperSurface(System.Drawing.Rectangle bounds, string deviceName, EmbedMode mode)
    {
        _bounds = bounds;
        DeviceName = deviceName;
        _mode = mode;

        try
        {
            _host.Create(bounds);
            if (!Attach()) return;

            Logger.Write($"Superficie creada ({bounds.Width}x{bounds.Height}, motor nativo mpv). " +
                         "Hijos de Progman: " + DesktopHost.DescribeChildren(_info.Parent));
        }
        catch (Exception ex)
        {
            Logger.Write("Error creando la superficie del fondo: " + ex);
            Attached = false;
        }
    }

    private bool Attach()
    {
        var info = DesktopHost.FindHost(_mode);
        if (info.Parent == IntPtr.Zero)
        {
            Logger.Write("No se encontró la ventana del escritorio (Progman/WorkerW).");
            Attached = false;
            return false;
        }

        if (!DesktopHost.Embed(_host.Handle, info, _bounds))
        {
            Logger.Write("SetParent falló en " + info.Layout);
            Attached = false;
            return false;
        }
        _info = info;

        bool parentOk = NativeMethods.GetParent(_host.Handle) == info.Parent;
        Logger.Write($"Windows {Environment.OSVersion.Version}: anfitrión en {DeviceName}, layout {info.Layout}, " +
                     $"padre 0x{info.Parent.ToInt64():X}, layered={info.Layered}, reparentado={(parentOk ? "sí" : "NO")}, " +
                     $"visible={(NativeMethods.IsWindowVisible(_host.Handle) ? "sí" : "NO")}.");
        Attached = parentOk;
        return parentOk;
    }

    private DateTime _lastZFix = DateTime.MinValue;

    /// <summary>Comprueba el anclaje (p. ej. tras reiniciarse explorer.exe) y el orden Z, y lo repara si hace falta.</summary>
    public void EnsureAttached()
    {
        if (!Attached || IsDead) return;

        if (!DesktopHost.IsStillAttached(_host.Handle, _info))
        {
            Logger.Write("El fondo perdió su ancla; reanclando.");
            Attach();
            return;
        }

        // SetWindowPos en cada sondeo (y en cada evento de mpv) invalida la ventana y parpadea.
        if ((DateTime.Now - _lastZFix).TotalMilliseconds < 1500) return;
        if (DesktopHost.IsZOrderOk(_host.Handle, _info)) return;

        _lastZFix = DateTime.Now;
        DesktopHost.Place(_host.Handle, _info, _bounds, frameChanged: false);
    }

    /// <summary>Resumen del estado real de la ventana, para el log de diagnóstico.</summary>
    public string Describe()
    {
        if (IsDead) return $"{DeviceName}: anfitrión destruido";
        NativeMethods.GetWindowRect(_host.Handle, out var r);
        return $"{DeviceName}: visible={(NativeMethods.IsWindowVisible(_host.Handle) ? 1 : 0)} " +
               $"{r.Right - r.Left}x{r.Bottom - r.Top} hijos del anfitrión: {DesktopHost.DescribeChildren(_host.Handle)}";
    }

    /// <summary>Mantenido por compatibilidad; mpv se pausa directamente por IPC sin ocultar la ventana anfitriona.</summary>
    public void SetActive(bool active) { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { if (_host.Handle != IntPtr.Zero) _host.DestroyHandle(); } catch { }
    }
}
