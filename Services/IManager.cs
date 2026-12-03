using System;

namespace LiveWall.Services;

/// <summary>
/// Lo que la ventana necesita del gestor de fondos. Lo implementa <see cref="WallpaperManager"/> (modo de un solo
/// proceso) y <see cref="ControlClient"/> (la ventana en su propio proceso, hablando con el proceso de fondo).
/// </summary>
public interface IManager
{
    string Status { get; }
    bool HasWallpaper { get; }
    bool ManualPause { get; set; }

    event Action<string>? StatusChanged;
    event Action<string>? ErrorOccurred;
    event Action? LibraryChanged;

    void Apply(string? videoPath);
    void Rebuild(bool force = false);
    void RotateNow();
    void RefreshStatus();
    string? GetPreviewSource(string video);
    void ForgetVideo(string path);
    void CheckSchedule(bool force = false);
    void ApplySettings();
}
