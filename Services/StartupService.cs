using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace LiveWall.Services;

public static class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "LiveWall";

    // El Administrador de tareas guarda aparte si la entrada está permitida.
    // 0x02 = habilitada. 0x03 = deshabilitada (y entonces Windows no la arranca).
    private static readonly byte[] ApprovedEnabled = { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key == null)
            {
                Logger.Write("No se pudo abrir la clave de inicio de Windows.");
                return;
            }

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                ClearApproval();
                Logger.Write("Inicio con Windows desactivado.");
                return;
            }

            string? exe = ExecutablePath();
            if (exe == null)
            {
                Logger.Write("Inicio con Windows no registrado: hace falta LiveWall.exe. Con 'dotnet run' no hay ejecutable que Windows pueda arrancar.");
                return;
            }

            string command = $"\"{exe}\" --background";
            key.SetValue(ValueName, command, RegistryValueKind.String);
            AllowStartup();
            Logger.Write("Inicio con Windows activado: " + command);
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo cambiar el inicio con Windows: " + ex.Message);
        }
    }

    private static void AllowStartup()
    {
        try
        {
            using var approved = Registry.CurrentUser.CreateSubKey(ApprovedKey);
            approved?.SetValue(ValueName, ApprovedEnabled, RegistryValueKind.Binary);
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo marcar el inicio como permitido: " + ex.Message);
        }
    }

    private static void ClearApproval()
    {
        try
        {
            using var approved = Registry.CurrentUser.CreateSubKey(ApprovedKey);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Logger.Write("No se pudo quitar la aprobación de inicio: " + ex.Message);
        }
    }

    private static string? ExecutablePath()
    {
        string? path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            try { path = Process.GetCurrentProcess().MainModule?.FileName; }
            catch { path = null; }
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        if (path.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase)) return null;
        return path;
    }
}