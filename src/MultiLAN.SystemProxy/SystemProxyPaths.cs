namespace MultiLAN.SystemProxy;

/// <summary>
/// File locations VELOCIX uses for the system-proxy backup and its own state log (VELO-54,
/// docs/adr/0014). Per-user data lives under the user's application-data root, never under
/// Program Files, and the MSI never creates or touches these paths (design section 4 of
/// docs/RELEASE_AND_INSTALL.md keeps them as the per-user data root).
///
/// The backup file is the durable record of "what the user's WinINET settings were before
/// VELOCIX changed them"; it survives crashes and reboots so the next GUI start can restore
/// (or at least report) it. The log records state transitions only — never payload, headers
/// or credentials (ProxyServer values are masked before they reach the log).
/// </summary>
public sealed class SystemProxyPaths
{
    /// <summary>File name of the backup record inside <see cref="RootDirectory"/>.</summary>
    public const string BackupFileName = "system-proxy-backup.json";

    /// <summary>Directory name of the state log inside <see cref="RootDirectory"/>.</summary>
    public const string LogDirectoryNames = "logs";

    /// <summary>File name of the state log inside <see cref="LogDirectory"/>.</summary>
    public const string LogFileName = "system-proxy.log";

    public SystemProxyPaths(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = rootDirectory;
    }

    /// <summary>
    /// The production root: <c>%LOCALAPPDATA%\VELOCIX</c> on Windows, <c>~/.velocix</c>
    /// elsewhere (the library is cross-platform; only the real store is Windows-only).
    /// </summary>
    public static SystemProxyPaths Default
    {
        get
        {
            string root = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VELOCIX")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".velocix");
            return new SystemProxyPaths(root);
        }
    }

    /// <summary>Root of all VELOCIX per-user system-proxy data.</summary>
    public string RootDirectory { get; }

    /// <summary>Full path of the backup record file.</summary>
    public string BackupFile => Path.Combine(RootDirectory, BackupFileName);

    /// <summary>Directory of the state log.</summary>
    public string LogDirectory => Path.Combine(RootDirectory, LogDirectoryNames);

    /// <summary>Full path of the state log file.</summary>
    public string LogFile => Path.Combine(LogDirectory, LogFileName);
}