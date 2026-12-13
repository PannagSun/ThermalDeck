using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace ThermalDeck;

internal static class StartupSettings
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "ThermalDeck";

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
            var exePath = Assembly.GetExecutingAssembly().Location;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                exePath = Process.GetCurrentProcess().MainModule?.FileName ?? "";
            }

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
}