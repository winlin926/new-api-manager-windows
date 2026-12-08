using System.IO;
using Microsoft.Win32;

namespace NewApiManager.Infrastructure;

internal static class WindowsStartupManager
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "NewApiManager";

    public static string BuildCommand(string executablePath, bool startMinimized)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        var trimmed = executablePath.Trim();
        return startMinimized
            ? $"\"{trimmed}\" --minimized"
            : $"\"{trimmed}\"";
    }

    public static bool Sync(bool enabled, bool startMinimized, string? executablePath = null)
    {
        try
        {
            var resolvedPath = executablePath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(resolvedPath))
            {
                return false;
            }

            var fileName = Path.GetFileName(resolvedPath);
            if (string.Equals(fileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Avoid registering the .NET CLI host when running via dotnet run / verification tests.
                return false;
            }

            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                key.SetValue(ValueName, BuildCommand(resolvedPath, startMinimized), RegistryValueKind.String);
            }
            else if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
