using System.Text.Json;

namespace MultiLAN.Core.Net.Proxy.SystemProxy;

/// <summary>
/// A durable <see cref="ISystemProxyBackupStore"/> that keeps the single pre-VELOCIX proxy
/// backup as a JSON file (VELO-54). Writing to disk is what makes restore survive a crash: on
/// the next start the manager finds the file and can restore the user's original settings.
///
/// The file holds no credentials or traffic — only the proxy configuration (enabled flag,
/// server/bypass strings, PAC URL, auto-detect) and the capture time. Writes are atomic
/// (temp file + replace) so a crash mid-write cannot leave a half-written, unparseable backup.
/// </summary>
public sealed class JsonFileSystemProxyBackupStore : ISystemProxyBackupStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly object _sync = new();

    /// <param name="path">Full path of the backup file (e.g. under <c>%LOCALAPPDATA%\VELOCIX</c>).</param>
    public JsonFileSystemProxyBackupStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A backup file path is required.", nameof(path));
        _path = path;
    }

    /// <summary>The conventional per-user backup path (<c>%LOCALAPPDATA%\VELOCIX\system-proxy-backup.json</c>).</summary>
    public static string DefaultPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(root, "VELOCIX", "system-proxy-backup.json");
    }

    public SystemProxyBackup? Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_path)) return null;
            try
            {
                string json = File.ReadAllText(_path);
                SystemProxyBackup? backup = JsonSerializer.Deserialize<SystemProxyBackup>(json, Json);
                // A present-but-unparseable or empty backup is treated as "no backup" rather
                // than throwing: the caller should not be blocked from managing the proxy by a
                // corrupt file, and nothing is overwritten on a null load. An unexpected schema
                // version is also treated as corrupt — we must never restore a record we cannot
                // interpret under the current format.
                if (backup is not { Original: not null }) return null;
                return backup.Schema == 1 ? backup : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public void Save(SystemProxyBackup backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        lock (_sync)
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = Path.Combine(dir ?? string.Empty, Guid.NewGuid().ToString("N") + ".tmp");
            var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream)
                    JsonSerializer.Serialize(stream, backup, Json);

                if (File.Exists(_path)) File.Replace(tmp, _path, null);
                else File.Move(tmp, _path);
            }
            catch
            {
                File.Delete(tmp);
                throw;
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            if (File.Exists(_path)) File.Delete(_path);
        }
    }
}
