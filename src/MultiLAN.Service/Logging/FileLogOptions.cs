using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace MultiLAN.Service.Logging;

/// <summary>
/// Settings of the structured file log ("MultiLANService:FileLog"). Reading them never throws:
/// a bad logging setting falls back to its default and is reported, it does not stop the service.
/// </summary>
internal sealed record FileLogOptions(string Directory, long MaxFileBytes, int MaxFiles)
{
    public const string SectionPath = "MultiLANService:FileLog";

    public const long DefaultMaxFileBytes = 5 * 1024 * 1024;
    public const long MinMaxFileBytes = 64 * 1024;
    public const long MaxMaxFileBytes = 100 * 1024 * 1024;

    public const int DefaultMaxFiles = 10;
    public const int MinMaxFiles = 2;
    public const int MaxMaxFiles = 100;

    /// <summary><c>%ProgramData%\VELOCIX\logs</c>; the MSI creates it (installer/wix/Service.wxs).</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VELOCIX", "logs");

    /// <summary>
    /// Returns the settings, or null when no file log is written: it is disabled, or this is
    /// console mode without an explicit directory (development runs must not touch the
    /// machine-wide log of an installed service).
    /// </summary>
    public static FileLogOptions? Load(IConfiguration configuration, bool windowsServiceMode, ICollection<string> problems)
    {
        IConfigurationSection section = configuration.GetSection(SectionPath);

        string? enabled = section["Enabled"];
        if (!string.IsNullOrWhiteSpace(enabled))
        {
            if (!bool.TryParse(enabled, out bool value))
                problems.Add($"{SectionPath}:Enabled is not true/false; using true");
            else if (!value)
                return null;
        }

        string? directory = null;
        string? configured = section["Directory"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            directory = Environment.ExpandEnvironmentVariables(configured.Trim());
            if (!Path.IsPathFullyQualified(directory))
            {
                problems.Add($"{SectionPath}:Directory is not an absolute path; ignoring it");
                directory = null;
            }
        }
        directory ??= windowsServiceMode ? DefaultDirectory : null;
        if (directory is null) return null;

        return new FileLogOptions(
            directory,
            ReadNumber(section, "MaxFileBytes", DefaultMaxFileBytes, MinMaxFileBytes, MaxMaxFileBytes, problems),
            (int)ReadNumber(section, "MaxFiles", DefaultMaxFiles, MinMaxFiles, MaxMaxFiles, problems));
    }

    private static long ReadNumber(
        IConfigurationSection section, string key, long fallback, long min, long max, ICollection<string> problems)
    {
        string? text = section[key];
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) && value >= min && value <= max)
            return value;
        problems.Add($"{SectionPath}:{key} must be a number in {min}..{max}; using {fallback}");
        return fallback;
    }
}
