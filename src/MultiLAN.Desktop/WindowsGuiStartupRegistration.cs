using System.IO;
using Microsoft.Win32;
using MultiLAN.Presentation.Settings;

namespace MultiLAN.Desktop;

internal static class WindowsGuiStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "VELOCIX Dashboard";
    // Windows documents a 260-character limit for Run command lines.
    private const int MaxCommandLength = 260;

    public static GuiStartupRegistration Create()
    {
        // This is the app host shipped in the MSI, next to the managed GUI assembly.
        string executablePath = Path.Combine(AppContext.BaseDirectory, "MultiLAN.Desktop.exe");
        return new GuiStartupRegistration(executablePath, ReadValue, command => WriteValue(command, executablePath));
    }

    private static object? ReadValue()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    private static void WriteValue(string? command, string executablePath)
    {
        if (command is null)
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        if (command.Length > MaxCommandLength || !File.Exists(executablePath))
            throw new IOException("The VELOCIX Dashboard executable cannot be registered for Windows sign-in.");

        using RegistryKey keyToWrite = Registry.CurrentUser.CreateSubKey(RunKey);
        keyToWrite.SetValue(ValueName, command, RegistryValueKind.String);
    }
}
