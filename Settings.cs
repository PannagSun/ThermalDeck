using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace ThermalDeck;

internal static class StartupSettings
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "ThermalDeck";
    private const string SettingsKeyPath = @"Software\ThermalDeck";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            if (key == null) return false;
            var value = key.GetValue(AppName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key == null) return;

        if (enabled)
        {
            var exePath = GetExecutablePath();
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                key.SetValue(AppName, $"\"{exePath}\" --minimized");
            }
        }
        else
        {
            key.DeleteValue(AppName, false);
        }
    }

    public static string LoadTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath);
            if (key == null) return "ThemeDark";
            return key.GetValue("Theme") as string ?? "ThemeDark";
        }
        catch
        {
            return "ThemeDark";
        }
    }

    public static void SaveTheme(string themeKey)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath);
            key?.SetValue("Theme", themeKey);
        }
        catch
        {
            // Ignore registry errors
        }
    }

    private static string GetExecutablePath()
    {
        // In single-file apps, Assembly.Location returns empty string
        // Use AppContext.BaseDirectory which works in both regular and single-file modes
        var baseDir = AppContext.BaseDirectory;
        var exeName = Process.GetCurrentProcess().ProcessName + ".exe";
        var exePath = Path.Combine(baseDir, exeName);

        if (File.Exists(exePath))
            return exePath;

        // Fallback for regular builds
        var asmPath = Assembly.GetExecutingAssembly().Location;
        if (!string.IsNullOrWhiteSpace(asmPath) && File.Exists(asmPath))
            return asmPath;

        // Last resort
        return Process.GetCurrentProcess().MainModule?.FileName ?? "";
    }
}