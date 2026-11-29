using System;
using System.Runtime.InteropServices;

namespace LiveWall.Services;

/// <summary>
/// Vigila el modo «Ahorro de batería» de Windows. No es lo mismo que estar desenchufado:
/// solo está activo cuando el usuario o Windows enciende ese modo.
/// </summary>
internal static class BatterySaver
{
    private const int BatterySaverMode = 0; // EffectivePowerModeBatterySaver
    private const int BetterBatteryMode = 1; // EffectivePowerModeBetterBattery («Mejor eficiencia energética»)

    private delegate void ModeCallback(int mode, IntPtr context);

    [DllImport("powrprof.dll")]
    private static extern int PowerRegisterForEffectivePowerModeNotifications(
        uint version, ModeCallback callback, IntPtr context, out IntPtr registration);

    [DllImport("powrprof.dll")]
    private static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr registration);

    private static ModeCallback? _callback;
    private static IntPtr _handle;
    private static volatile bool _isOn;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag; // 1 = ahorro de batería activado
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>
    /// Se consulta el estado real de Windows en cada llamada (el aviso de cambio de modo no siempre llega,
    /// p. ej. en Windows 11 con «Ahorro de energía»); el aviso solo sirve para reaccionar antes.
    /// </summary>
    private static int _lastFlag = -1;

    public static bool IsOn
    {
        get
        {
            try
            {
                if (GetSystemPowerStatus(out var st))
                {
                    // Deja constancia en el log cuando cambia el valor que informa Windows (para diagnosticar).
                    if (st.SystemStatusFlag != _lastFlag)
                    {
                        _lastFlag = st.SystemStatusFlag;
                        Logger.Write($"Estado de energía de Windows: ahorro de batería={st.SystemStatusFlag}, " +
                                     $"red eléctrica={st.ACLineStatus}, batería={st.BatteryLifePercent}%.");
                    }
                    if (st.SystemStatusFlag == 1) return true;
                    if (WinRtSaverOn()) return true;
                }
                else
                {
                    if (_lastFlag != -2)
                    {
                        _lastFlag = -2;
                        Logger.Write("GetSystemPowerStatus falló (error " + Marshal.GetLastWin32Error() + ").");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_lastFlag != -3)
                {
                    _lastFlag = -3;
                    Logger.Write("Ahorro de batería: " + ex.Message);
                }
            }
            return _isOn;
        }
    }

    private static int _lastWinRt = -1;

    /// <summary>API oficial de Windows 10/11 (EnergySaverStatus); cubre equipos donde el otro indicador no cambia.</summary>
    private static bool WinRtSaverOn()
    {
        try
        {
            var st = Windows.System.Power.PowerManager.EnergySaverStatus;
            int v = (int)st;
            if (v != _lastWinRt)
            {
                _lastWinRt = v;
                Logger.Write("EnergySaverStatus de Windows: " + st + ".");
            }
            return st == Windows.System.Power.EnergySaverStatus.On;
        }
        catch (Exception ex)
        {
            if (_lastWinRt != -2)
            {
                _lastWinRt = -2;
                Logger.Write("EnergySaverStatus no disponible: " + ex.Message);
            }
            return false;
        }
    }

    public static event Action? Changed;

    public static void Start()
    {
        if (_callback != null) return;

        _callback = OnMode;
        // V2 incluye los modos nuevos; si Windows no lo acepta, V1 también distingue el ahorro.
        int hr = PowerRegisterForEffectivePowerModeNotifications(2, _callback, IntPtr.Zero, out _handle);
        if (hr != 0)
            hr = PowerRegisterForEffectivePowerModeNotifications(1, _callback, IntPtr.Zero, out _handle);

        if (hr != 0)
        {
            _callback = null;
            _handle = IntPtr.Zero;
            Logger.Write("No se pudo vigilar el ahorro de batería (código " + hr + ").");
        }
    }

    public static void Stop()
    {
        if (_handle != IntPtr.Zero)
        {
            try { PowerUnregisterFromEffectivePowerModeNotifications(_handle); } catch { }
            _handle = IntPtr.Zero;
        }
        _callback = null;
    }

    private static void OnMode(int mode, IntPtr context)
    {
        Logger.Write("Modo de energía efectivo de Windows: " + mode + ".");
        bool on = mode <= BetterBatteryMode; // 0 = ahorro de batería, 1 = «mejor eficiencia energética»
        if (on == _isOn) return;
        _isOn = on;
        Changed?.Invoke();
    }
}
