using LiveWall.Models;

namespace LiveWall.Services;

/// <summary>Un motor de reproducción de vídeo (VLC o el reproductor integrado de Windows).</summary>
public interface IPlayback
{
    bool IsLoaded { get; }
    void Load(string path, AppSettings settings);

    /// <summary>Descarga el vídeo (se usa al cambiar de vídeo, de motor o al cerrar).</summary>
    void Unload();

    void SetPaused(bool paused);
    void Configure(AppSettings settings);
}
