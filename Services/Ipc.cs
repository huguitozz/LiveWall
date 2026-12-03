using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace LiveWall.Services;

/// <summary>Mensaje de la tubería entre el proceso de fondo y el de la ventana (una línea JSON por mensaje).</summary>
public sealed class IpcMessage
{
    /// <summary>Tipo: hello, welcome, settings, apply, pause, rebuild, rotate, refresh, check, applyset, forget,
    /// preview, exit, state, error, library.</summary>
    public string T { get; set; } = "";
    public int Id { get; set; }
    public string? S { get; set; }
    public string? D { get; set; }
    public bool A { get; set; }
    public bool B { get; set; }

    public string ToLine() => JsonSerializer.Serialize(this);

    public static IpcMessage? Parse(string line)
    {
        try { return JsonSerializer.Deserialize<IpcMessage>(line); }
        catch { return null; }
    }
}

public static class IpcNames
{
    public const string Pipe = "LiveWall.Control";
    public const string UiMutex = @"Local\LiveWall.UiInstance";
    public const string UiShowEvent = @"Local\LiveWall.UiShowEvent";
}

public static class Launcher
{
    /// <summary>Lanza otra copia de LiveWall con los argumentos indicados (null si no se pudo).</summary>
    public static Process? Spawn(string arguments)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe == null) return null;

            // Ejecutando con "dotnet LiveWall.dll": hay que pasar también la DLL.
            if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string? dll = Assembly.GetEntryAssembly()?.Location;
                if (string.IsNullOrEmpty(dll)) return null;
                arguments = $"\"{dll}\" {arguments}";
            }

            return Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo lanzar LiveWall: " + ex.Message);
            return null;
        }
    }
}
