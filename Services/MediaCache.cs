using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LiveWall.Services;

/// <summary>
/// Todo lo que LiveWall guarda en disco por cada vídeo: miniatura (thumbs), copia optimizada (cache) y datos de
/// FPS/resolución (video-info.json). Aquí se borra todo junto cuando el vídeo sale de la biblioteca.
/// </summary>
internal static class MediaCache
{
    /// <summary>Identificador estable del vídeo (ruta + fecha + tamaño), usado en los nombres de miniatura y copia.</summary>
    public static string Hash(string video)
    {
        string key = video;
        try
        {
            var fi = new FileInfo(video);
            key += "|" + fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
        }
        catch { }

        using var sha = SHA1.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash, 0, 10);
    }

    /// <summary>Borra el archivo; si está en uso (mpv acaba de soltarlo) reintenta unas veces.</summary>
    public static void DeleteFile(string file)
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }
            catch
            {
                Thread.Sleep(400);
            }
        }
    }

    /// <summary>Borra miniatura, copias optimizadas (de cualquier perfil) y datos de FPS/resolución de ese vídeo.</summary>
    public static void Purge(string video)
    {
        ThumbnailService.Purge(video);
        FpsOptimizer.Purge(video);
        MpvPlayback.PurgeInfo(video);
    }

    /// <summary>
    /// Limpia lo que ya no pertenece a ningún vídeo de la biblioteca (restos de vídeos quitados, modificados o
    /// borrados). Si algún vídeo no está accesible (unidad desconectada) no toca nada, para no perder sus copias.
    /// </summary>
    public static void SweepOrphans(IEnumerable<string> library, string? current)
    {
        var videos = library.ToList();
        if (!string.IsNullOrEmpty(current)) videos.Add(current);
        if (videos.Any(v => !File.Exists(v))) return;

        var keep = videos.Select(Hash).ToHashSet();
        ThumbnailService.Sweep(keep);
        FpsOptimizer.Sweep(keep);
        MpvPlayback.SweepInfo(videos, FpsOptimizer.IsCacheFile);
    }
}
