using LiveWall.Models;

namespace LiveWall.Services;

/// <summary>Un motor de reproducción de vídeo (mpv).</summary>
public interface IPlayback
{
    bool IsLoaded { get; }
    void Load(string path, AppSettings settings);

    /// <summary>Descarga el vídeo (se usa al cambiar de vídeo o al cerrar).</summary>
    void Unload();

    void SetPaused(bool paused);
    void Configure(AppSettings settings);
}
