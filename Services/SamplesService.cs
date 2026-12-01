using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiveWall.Models;

namespace LiveWall.Services;

/// <summary>Fondos de ejemplo que vienen con el instalador (carpeta Samples junto a LiveWall.exe).</summary>
public static class SamplesService
{
    public static string SourceDir => Path.Combine(AppContext.BaseDirectory, "Samples");

    /// <summary>Carpeta donde se copian al importarlos, para que sigan funcionando aunque se mueva o reinstale la app.</summary>
    public static string TargetDir => Path.Combine(SettingsService.Dir, "ejemplos");

    public static List<string> Available()
    {
        try
        {
            return Directory.Exists(SourceDir)
                ? Directory.GetFiles(SourceDir, "*.mp4").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>¿Es una copia de ejemplo que gestiona LiveWall (y que se borra del todo al quitarla)?</summary>
    public static bool IsImportedSample(string path)
    {
        try
        {
            string dir = Path.GetFullPath(TargetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Copia los ejemplos a <see cref="TargetDir"/> y devuelve las rutas copiadas (bloquea: usar en otro hilo).</summary>
    public static List<string> CopyAll(IEnumerable<string> sources)
    {
        var result = new List<string>();
        Directory.CreateDirectory(TargetDir);
        foreach (var src in sources)
        {
            try
            {
                string dest = Path.Combine(TargetDir, Path.GetFileName(src));
                var fi = new FileInfo(dest);
                if (!fi.Exists || fi.Length != new FileInfo(src).Length)
                    File.Copy(src, dest, overwrite: true);
                result.Add(dest);
            }
            catch (Exception ex)
            {
                Logger.Write($"Ejemplos: no se pudo copiar «{Path.GetFileName(src)}»: {ex.Message}");
            }
        }
        return result;
    }

    /// <summary>Borra la carpeta Samples del directorio de la aplicación.</summary>
    public static void DeleteSourceDir()
    {
        try
        {
            if (Directory.Exists(SourceDir))
                Directory.Delete(SourceDir, recursive: true);
        }
        catch (Exception ex)
        {
            Logger.Write($"Ejemplos: no se pudo borrar «{SourceDir}»: {ex.Message}");
        }
    }
}
