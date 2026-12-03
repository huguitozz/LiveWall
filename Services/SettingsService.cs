using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using LiveWall.Models;

namespace LiveWall.Services;

public static class SettingsService
{
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveWall");

    private static string FilePath => Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // JSON en una sola línea para la tubería entre procesos.
    private static readonly JsonSerializerOptions PipeJson = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string ToJson(AppSettings settings) => JsonSerializer.Serialize(settings, PipeJson);

    public static AppSettings? FromJson(string? json)
    {
        try
        {
            return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<AppSettings>(json, PipeJson);
        }
        catch (Exception ex)
        {
            Logger.Write("Ajustes recibidos no válidos: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// En el proceso de la ventana, los ajustes no se escriben en disco: se envían al proceso de fondo, que es el único
    /// que guarda settings.json (así nunca se pisan dos copias).
    /// </summary>
    public static Action<AppSettings>? Remote { get; set; }

    /// <summary>
    /// Lectura ligera y de solo lectura del indicador SingleProcess, para elegir el modo de arranque sin migrar ni
    /// escribir nada (varias copias pueden arrancar a la vez y no deben pisarse el archivo).
    /// </summary>
    public static bool ReadSingleProcessFlag()
    {
        try
        {
            string? text = ReadFileShared();
            if (text == null) return false;
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("SingleProcess", out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Lee settings.json permitiendo que otro proceso lo tenga abierto; reintenta un momento si está en uso.</summary>
    private static string? ReadFileShared()
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                return sr.ReadToEnd();
            }
            catch (IOException)
            {
                System.Threading.Thread.Sleep(60);
            }
        }
        return null;
    }

    public static AppSettings Load()
    {
        AppSettings settings;
        bool existed = File.Exists(FilePath);
        try
        {
            string? text = existed ? ReadFileShared() : null;
            if (existed && text == null)
                throw new IOException("settings.json está en uso por otro proceso");

            settings = text != null
                ? JsonSerializer.Deserialize<AppSettings>(text, Options) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo leer settings.json: " + ex.Message);
            // Antes de que se sobrescriba con los valores por defecto, se guarda una copia para poder recuperarlo.
            try { if (existed) File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch { }
            settings = new AppSettings();
        }

        Migrate(settings, existed);
        return settings;
    }

    /// <summary>
    /// Al actualizar la app se aplican una sola vez los nuevos valores recomendados (aunque el usuario ya tuviera
    /// ajustes guardados). Después se guarda la versión y lo que el usuario cambie se respeta.
    /// </summary>
    private static void Migrate(AppSettings s, bool existed)
    {
        if (s.SettingsVersion >= AppSettings.CurrentVersion) return;

        if (s.SettingsVersion < 2)
        {
            // v2: límite de 30 FPS y reducción a la resolución de la pantalla activados por defecto.
            s.FpsLimit = 30;
            s.ShrinkToScreen = true;
        }

        if (s.SettingsVersion < 3)
        {
            // v3: «Pausar al funcionar con batería» desactivado por defecto (una sola vez al actualizar).
            s.PauseOnBattery = false;
        }

        if (s.SettingsVersion < 4)
        {
            // v4: «Iniciar con Windows» activado por defecto (una sola vez al actualizar).
            s.StartWithWindows = true;
        }

        if (s.SettingsVersion < 5 && existed)
        {
            // v5: los ejemplos del primer arranque solo se ofrecen en instalaciones nuevas, no al actualizar.
            s.FirstRunDone = true;
        }

        s.SettingsVersion = AppSettings.CurrentVersion;
        Save(s);
        Logger.Write($"Ajustes actualizados a la versión {s.SettingsVersion}.");
    }

    public static void Save(AppSettings settings)
    {
        var remote = Remote;
        if (remote != null)
        {
            try { remote(settings); }
            catch (Exception ex) { Logger.Write("No se pudieron enviar los ajustes: " + ex.Message); }
            return;
        }

        try
        {
            Directory.CreateDirectory(Dir);
            // Se escribe en un archivo temporal y se renombra: nadie puede leer nunca un settings.json a medias.
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo guardar settings.json: " + ex.Message);
        }
    }
}

public static class Logger
{
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(SettingsService.Dir, "livewall.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(SettingsService.Dir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 1_000_000) fi.Delete();
                // Dos procesos (fondo y ventana) escriben en el mismo log: se abre permitiendo escritura compartida.
                using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var sw = new StreamWriter(fs);
                sw.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}");
            }
        }
        catch
        {
            // el log nunca debe romper la app
        }
    }
}
