using System.Collections.Generic;

namespace LiveWall.Models;

public enum FitMode { Fill, Fit, Stretch, Center }
public enum MonitorMode { All, Primary, Span }
public enum PriorityMode { Normal, BelowNormal, Idle }

/// <summary>Slots: franjas con hora exacta. Rotation: cambia de vídeo cada X horas en orden aleatorio.</summary>
public enum ScheduleMode { Slots, Rotation }

/// <summary>Cómo se ancla la ventana al escritorio. Auto funciona en Windows 10 y 11 (incluida 24H2).</summary>
public enum EmbedMode { Auto, Classic, Progman }

public class MonitorRect
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

/// <summary>Una franja del horario: desde <see cref="Start"/> (HH:mm) hasta el inicio de la siguiente franja.</summary>
public class ScheduleSlot
{
    public string Start { get; set; } = "08:00";
    public string? Video { get; set; }
}

public class AppSettings
{
    /// <summary>Versión de los ajustes guardados; permite migrar valores por defecto al actualizar la app.</summary>
    public const int CurrentVersion = 5;
    public int SettingsVersion { get; set; } = 0;

    /// <summary>Ya se ofreció (o no hacía falta ofrecer) la importación de fondos de ejemplo del primer arranque.</summary>
    public bool FirstRunDone { get; set; } = false;

    // Biblioteca
    public List<string> Library { get; set; } = new();
    public string? CurrentVideo { get; set; }

    // Reproducción
    public bool Muted { get; set; } = true;
    public double Volume { get; set; } = 0.3;
    public double Speed { get; set; } = 1.0;
    public FitMode Fit { get; set; } = FitMode.Fill;
    public MonitorMode Monitors { get; set; } = MonitorMode.All;
    public Dictionary<string, MonitorRect> MonitorLayout { get; set; } = new();

    // Programación: cambia de fondo según la hora (cada franja dura hasta el inicio de la siguiente, dando la vuelta a medianoche)
    public bool ScheduleEnabled { get; set; } = false;
    public List<ScheduleSlot> Schedule { get; set; } = new();
    public ScheduleMode ScheduleMode { get; set; } = ScheduleMode.Slots;
    /// <summary>Cada cuántas horas cambia en modo rotación (admite decimales: 0,5 = 30 min).</summary>
    public double RotationHours { get; set; } = 3;
    /// <summary>Vídeos que aún no han salido en el ciclo actual (no se repite ninguno hasta que salen todos).</summary>
    public List<string> RotationQueue { get; set; } = new();
    /// <summary>false = la rotación usa toda la biblioteca; true = solo los vídeos de <see cref="RotationPool"/>.</summary>
    public bool RotationUsePool { get; set; } = false;
    public List<string> RotationPool { get; set; } = new();
    public System.DateTime RotationNextChange { get; set; } = System.DateTime.MinValue;

    // Rendimiento
    /// <summary>0 = sin límite. Limita los FPS del vídeo (por defecto 30).</summary>
    public int FpsLimit { get; set; } = 30;
    /// <summary>Prepara una copia del vídeo a la resolución de la pantalla (si el vídeo es mayor). Se rehace si cambia el monitor.</summary>
    public bool ShrinkToScreen { get; set; } = true;
    public PriorityMode Priority { get; set; } = PriorityMode.BelowNormal;
    public int CheckIntervalMs { get; set; } = 1000;

    // Pausa automática
    public bool PauseOnMaximized { get; set; } = true;
    public bool PauseOnFullscreen { get; set; } = true;
    public bool PauseOnBattery { get; set; } = false;
    /// <summary>Pausa cuando Windows tiene activado el ahorro de batería (no basta con estar desenchufado).</summary>
    public bool PauseOnBatterySaver { get; set; } = false;
    public bool PauseOnLock { get; set; } = true;
    public List<string> IgnoredProcesses { get; set; } = new()
    {
        "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost"
    };

    // General
    public string Language { get; set; } = "es";
    public bool StartWithWindows { get; set; } = true;
    public bool StartMinimized { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public EmbedMode Embed { get; set; } = EmbedMode.Auto;

    /// <summary>Tema de color: violet, ocean, forest, sunset, midnight.</summary>
    public string Theme { get; set; } = "violet";

    /// <summary>
    /// Avanzado (se edita a mano en settings.json). false = dos procesos: uno pequeño en segundo plano (bandeja, programación,
    /// mpv) y la ventana en otro que se cierra del todo al cerrarla. true = todo en un solo proceso, como en versiones antiguas.
    /// </summary>
    public bool SingleProcess { get; set; } = false;

    /// <summary>Copia todos los ajustes de <paramref name="other"/> en este objeto (conserva la instancia).</summary>
    public void CopyFrom(AppSettings other)
    {
        foreach (var p in typeof(AppSettings).GetProperties())
        {
            if (p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                p.SetValue(this, p.GetValue(other));
        }
    }
}
