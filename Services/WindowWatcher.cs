using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace LiveWall.Services;

/// <summary>
/// Avisa al instante de cambios en las ventanas (primer plano, minimizar/restaurar, mover/maximizar,
/// mostrar/ocultar/cerrar) con hooks de eventos de Windows. Así el fondo se pausa y se reanuda
/// al momento, sin esperar al siguiente sondeo. Los avisos se agrupan (debounce) para no saturar.
/// </summary>
internal sealed class WindowWatcher : IDisposable
{
    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild,
        uint eventThread, uint eventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private readonly WinEventProc _proc;               // se guarda en un campo para que el GC no lo recoja
    private readonly List<IntPtr> _hooks = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(120) };

    public event Action? Changed;

    public WindowWatcher()
    {
        _proc = OnEvent;

        Hook(0x0003, 0x0003);   // EVENT_SYSTEM_FOREGROUND
        Hook(0x0016, 0x0017);   // MINIMIZESTART / MINIMIZEEND
        Hook(0x8001, 0x8003);   // OBJECT_DESTROY / SHOW / HIDE
        Hook(0x800B, 0x800B);   // OBJECT_LOCATIONCHANGE (maximizar, restaurar, mover)

        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Changed?.Invoke();
        };

        if (_hooks.Count == 0)
            Logger.Write("No se pudieron registrar los eventos de ventana; se usará solo el sondeo periódico.");
    }

    private void Hook(uint min, uint max)
    {
        IntPtr h = SetWinEventHook(min, max, IntPtr.Zero, _proc, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        if (h != IntPtr.Zero) _hooks.Add(h);
    }

    private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Solo ventanas completas (no cursor, caret, menús, controles hijos…).
        if (hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;

        _debounce.Stop();
        _debounce.Start();
    }

    public void Dispose()
    {
        _debounce.Stop();
        foreach (var h in _hooks)
        {
            try { UnhookWinEvent(h); } catch { }
        }
        _hooks.Clear();
    }
}
