using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiLAN.SystemProxy;

/// <summary>
/// The durable record of the user's WinINET proxy settings BEFORE VELOCIX changed them
/// (VELO-54, docs/adr/0014). Written atomically to
/// <see cref="SystemProxyPaths.BackupFile"/> right before the registry is touched and
/// deleted only after a verified successful restore — so a crash, a service stop or an
/// uninstall can still recover the original settings.
///
/// The file stores the raw ProxyServer value (restore must reproduce it exactly, including
/// any per-protocol form). It is a settings file with the same protection as the registry
/// key itself — it is NEVER copied into logs or GUI text (those mask credentials).
///
/// JSON layout is versioned; an unknown/newer version or a corrupt file loads as null
/// (treated as "no usable backup"), never as an exception that could brick the GUI.
/// </summary>
public sealed class SystemProxyBackup
{
    /// <summary>Schema version of the JSON layout written by this build.</summary>
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Schema version; backups of other versions are refused (load returns null).</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>When the backup was taken (UTC) — shown as the "settings change time".</summary>
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Loopback port VELOCIX applied (for display and the orphan-state check).</summary>
    public int AppliedPort { get; init; }

    /// <summary>The exact ProxyServer value VELOCIX applied (e.g. "127.0.0.1:18080").</summary>
    public string AppliedServer { get; init; } = string.Empty;

    /// <summary>The original WinINET values, presence included, to restore exactly.</summary>
    public WinINETProxySnapshot Original { get; init; } = WinINETProxySnapshot.Empty;

    /// <summary>
    /// Loads a backup from <paramref name="path"/>. Returns null when the file is missing,
    /// unreadable, corrupt, or of an unsupported version — callers treat null as "no backup".
    /// </summary>
    public static SystemProxyBackup? TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            SystemProxyBackup? backup = JsonSerializer.Deserialize<SystemProxyBackup>(json, JsonOptions);
            if (backup is null || backup.Version != CurrentVersion) return null;
            if (backup.Original is null) return null;
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves the backup atomically: writes <c>&lt;path&gt;.tmp</c> then replaces
    /// <paramref name="path"/> in one move, so a crash mid-write can never leave a half
    /// written backup (the old file survives). Throws on IO failure — the caller must not
    /// touch the registry when the backup could not be persisted.
    /// </summary>
    public void Save(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        string json = JsonSerializer.Serialize(this, JsonOptions);
        string tempPath = path + ".tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>Deletes the backup file (best effort; missing file is not an error).</summary>
    public static void Delete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A backup that cannot be deleted is reported by the caller's restore verification;
            // never throw here (the registry is already restored at this point).
        }
    }
}