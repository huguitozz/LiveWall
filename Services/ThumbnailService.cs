using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace LiveWall.Services;

/// <summary>
/// Miniaturas de la biblioteca. Se genera un fotograma del vídeo con mpv (una sola vez) y se guarda en
/// %AppData%\LiveWall\thumbs; a partir de ahí solo se lee un JPG pequeño. Sin mpv, la interfaz usa un degradado.
/// </summary>
internal static class ThumbnailService
{
    private static readonly string Dir = Path.Combine(SettingsService.Dir, "thumbs");
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static string CachePath(string video) => Path.Combine(Dir, MediaCache.Hash(video) + ".jpg");

    /// <summary>Borra la miniatura de ese vídeo.</summary>
    public static void Purge(string video)
    {
        try { MediaCache.DeleteFile(CachePath(video)); } catch { }
    }

    /// <summary>Borra las miniaturas que no corresponden a ningún vídeo de la biblioteca.</summary>
    public static void Sweep(HashSet<string> keep)
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            foreach (var f in Directory.GetFiles(Dir, "*.jpg"))
                if (!keep.Contains(Path.GetFileNameWithoutExtension(f))) MediaCache.DeleteFile(f);
        }
        catch { }
    }

    /// <summary>Miniatura ya generada (lectura rápida de disco), o null.</summary>
    public static BitmapImage? TryLoad(string video)
    {
        try
        {
            string file = CachePath(video);
            return File.Exists(file) ? Load(file) : null;
        }
        catch { return null; }
    }

    /// <summary>Genera la miniatura con mpv si hace falta. Devuelve null si no se pudo.</summary>
    public static async Task<BitmapImage?> GenerateAsync(string video)
    {
        string? exe = MpvPlayback.FindExecutable();
        if (exe == null || !File.Exists(video)) return null;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                string target = CachePath(video);
                if (File.Exists(target)) return Load(target);

                Directory.CreateDirectory(Dir);
                if (!Capture(exe, video, "10%", target))
                    Capture(exe, video, null, target);

                return File.Exists(target) ? Load(target) : null;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Write("Miniatura: " + ex.Message);
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static bool Capture(string exe, string video, string? start, string target)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "livewall-thumb-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var a in new[]
            {
                "--no-config", "--no-terminal", "--idle=no", "--loop-file=no",
                "--vo=image", "--vo-image-format=jpg", "--vo-image-jpeg-quality=82",
                "--vo-image-outdir=" + tmp,
                "--ao=null", "--hwdec=no", "--frames=1", "--vf=scale=480:-2"
            })
                psi.ArgumentList.Add(a);

            if (start != null) psi.ArgumentList.Add("--start=" + start);
            psi.ArgumentList.Add(video);

            using var p = Process.Start(psi);
            if (p == null) return false;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

            if (!p.WaitForExit(15000))
            {
                try { p.Kill(true); } catch { }
                return false;
            }

            var jpg = Directory.GetFiles(tmp, "*.jpg").OrderBy(f => f).FirstOrDefault();
            if (jpg == null) return false;

            File.Move(jpg, target, true);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static BitmapImage? Load(string file)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;   // no dejar los mapas en la caché de imágenes de WPF
            bmp.DecodePixelWidth = 360;
            bmp.UriSource = new Uri(file);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
