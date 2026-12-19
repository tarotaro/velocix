using MultiLAN.SystemProxy;
using Xunit;

namespace MultiLAN.SystemProxy.Tests;

/// <summary>
/// VELO-54 backup persistence: the backup is the only record of the user's original WinINET
/// settings, so its file handling must be presence-exact, atomic and crash-tolerant.
/// </summary>
public sealed class SystemProxyBackupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "velocix-backup-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string BackupPath => Path.Combine(_dir, SystemProxyPaths.BackupFileName);

    private static SystemProxyBackup Sample() => new()
    {
        CreatedAtUtc = DateTimeOffset.UtcNow,
        AppliedPort = 18080,
        AppliedServer = "127.0.0.1:18080",
        Original = new WinINETProxySnapshot
        {
            ProxyEnable = 0,
            ProxyEnablePresent = true,
            ProxyServer = null,          // absent — must stay absent after a round trip
            ProxyOverride = "*.local",
            AutoConfigURL = null,
            AutoDetect = 0,
            AutoDetectPresent = false,   // absent — must stay absent after a round trip
        },
    };

    [Fact]
    public void SaveThenLoad_RoundTrips_WithPresenceExact()
    {
        SystemProxyBackup backup = Sample();
        backup.Save(BackupPath);

        SystemProxyBackup? loaded = SystemProxyBackup.TryLoad(BackupPath);

        Assert.NotNull(loaded);
        Assert.Equal(SystemProxyBackup.CurrentVersion, loaded!.Version);
        Assert.Equal(18080, loaded.AppliedPort);
        Assert.Equal("127.0.0.1:18080", loaded.AppliedServer);
        Assert.True(loaded.Original.DeepEquals(backup.Original));
        // Presence semantics survive: absent values stay null / not-present.
        Assert.Null(loaded.Original.ProxyServer);
        Assert.Null(loaded.Original.AutoConfigURL);
        Assert.False(loaded.Original.AutoDetectPresent);
        Assert.True(loaded.Original.ProxyEnablePresent);
    }

    [Fact]
    public void Save_CreatesParentDirectory()
    {
        string nested = Path.Combine(_dir, "a", "b", SystemProxyPaths.BackupFileName);
        Sample().Save(nested);
        Assert.NotNull(SystemProxyBackup.TryLoad(nested));
    }

    [Fact]
    public void TryLoad_MissingFile_ReturnsNull()
        => Assert.Null(SystemProxyBackup.TryLoad(Path.Combine(_dir, "no-such-file.json")));

    [Fact]
    public void TryLoad_CorruptFile_ReturnsNull()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(BackupPath, "{ this is not json");
        Assert.Null(SystemProxyBackup.TryLoad(BackupPath));
    }

    [Fact]
    public void TryLoad_UnknownVersion_ReturnsNull()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(BackupPath, """{"version":99,"appliedPort":18080,"appliedServer":"127.0.0.1:18080","original":{"proxyEnable":0,"proxyEnablePresent":true,"autoDetect":0,"autoDetectPresent":false}}""");
        Assert.Null(SystemProxyBackup.TryLoad(BackupPath));
    }

    [Fact]
    public void Save_IsAtomic_NoTempFileLeftBehind()
    {
        Sample().Save(BackupPath);
        Assert.False(File.Exists(BackupPath + ".tmp"));
        Assert.True(File.Exists(BackupPath));
    }

    [Fact]
    public void Delete_RemovesFile_IsIdempotent()
    {
        Sample().Save(BackupPath);
        SystemProxyBackup.Delete(BackupPath);
        Assert.False(File.Exists(BackupPath));
        SystemProxyBackup.Delete(BackupPath); // no throw
    }

    [Fact]
    public void Backup_StoredServerString_IsRaw_NotMasked()
    {
        // The backup file must keep the raw value (restore reproduces it exactly); masking is
        // a display/log concern only.
        SystemProxyBackup backup = new()
        {
            CreatedAtUtc = DateTimeOffset.UtcNow,
            AppliedPort = 18080,
            AppliedServer = "127.0.0.1:18080",
            Original = new WinINETProxySnapshot
            {
                ProxyEnable = 1,
                ProxyEnablePresent = true,
                ProxyServer = "user:secret@proxy.corp:8080",
                ProxyOverride = "<local>",
                AutoDetectPresent = false,
            },
        };
        backup.Save(BackupPath);

        string json = File.ReadAllText(BackupPath);
        Assert.Contains("user:secret@proxy.corp:8080", json);

        SystemProxyBackup? loaded = SystemProxyBackup.TryLoad(BackupPath);
        Assert.Equal("user:secret@proxy.corp:8080", loaded!.Original.ProxyServer);
    }
}