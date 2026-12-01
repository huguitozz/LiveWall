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

    public static AppSettings Load()
    {
        AppSettings settings;
        bool existed = File.Exists(FilePath);
        try
        {
            settings = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo leer settings.json: " + ex.Message);
            try { if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".bak", overwrite: true); } catch { }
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
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, Options));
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
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // el log nunca debe romper la app
        }
    }
}
