using MultiLAN.Core.Net.Proxy.SystemProxy;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// The durable backup file (VELO-54) must round-trip every field, survive a corrupt/absent
/// file without throwing (so a bad file never blocks managing the proxy), and replace
/// atomically.
/// </summary>
public class JsonFileSystemProxyBackupStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "velocix-sysproxy-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public JsonFileSystemProxyBackupStoreTests()
    {
        _path = Path.Combine(_dir, "nested", "system-proxy-backup.json");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch { /* best effort */ }
    }

    private static SystemProxyBackup Sample() => new()
    {
        Original = new WinInetProxySettings
        {
            ProxyEnabled = true,
            ProxyServer = "proxy.corp:8080",
            ProxyBypass = "<local>;10.*",
            AutoConfigUrl = "http://corp/proxy.pac",
            AutoDetect = true,
            DirectConnection = false,
        },
        AppliedProxyServer = "127.0.0.1:18080",
        CapturedAt = new DateTimeOffset(2026, 12, 20, 1, 2, 3, TimeSpan.Zero),
    };

    [Fact]
    public void Load_WhenNoFile_ReturnsNull()
    {
        var store = new JsonFileSystemProxyBackupStore(_path);
        Assert.Null(store.Load());
    }

    [Fact]
    public void SaveThenLoad_RoundTripsEveryField()
    {
        var store = new JsonFileSystemProxyBackupStore(_path);
        SystemProxyBackup backup = Sample();

        store.Save(backup);
        SystemProxyBackup? loaded = store.Load();

        Assert.NotNull(loaded);
        Assert.Equal(backup.Original, loaded!.Original);         // record equality covers all fields
        Assert.Equal(backup.AppliedProxyServer, loaded.AppliedProxyServer);
        Assert.Equal(backup.CapturedAt, loaded.CapturedAt);
    }

    [Fact]
    public void Save_CreatesMissingDirectories()
    {
        var store = new JsonFileSystemProxyBackupStore(_path);
        store.Save(Sample());
        Assert.True(File.Exists(_path));
    }

    [Fact]
    public void Save_OverExisting_ReplacesAtomically()
    {
        var store = new JsonFileSystemProxyBackupStore(_path);
        store.Save(Sample());
        store.Save(Sample() with { AppliedProxyServer = "127.0.0.1:19090" });

        Assert.Equal("127.0.0.1:19090", store.Load()!.AppliedProxyServer);
        Assert.False(File.Exists(_path + ".tmp"));
    }

    [Fact]
    public void Save_PreservesExistingTempFileAcrossFirstWriteAndUpdate()
    {
        string dir = Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName;
        string sentinel = _path + ".tmp";
        File.WriteAllText(sentinel, "unrelated data");
        var store = new JsonFileSystemProxyBackupStore(_path);

        foreach (var backup in new[] { Sample(), Sample() with { AppliedProxyServer = "localhost:9000" } })
        {
            store.Save(backup);
            Assert.Equal(backup, new JsonFileSystemProxyBackupStore(_path).Load());
            Assert.Equal("unrelated data", File.ReadAllText(sentinel));
            Assert.Equal(2, Directory.GetFileSystemEntries(dir).Length);
        }
    }

    [Fact]
    public void Save_WhenDestinationIsDirectory_CleansUpOnlyItsOwnFile()
    {
        Directory.CreateDirectory(_path);
        string sentinel = _path + ".tmp";
        File.WriteAllText(sentinel, "unrelated data");
        var store = new JsonFileSystemProxyBackupStore(_path);

        var error = Record.Exception(() => store.Save(Sample()));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.True(Directory.Exists(_path));
        Assert.Equal("unrelated data", File.ReadAllText(sentinel));
        Assert.Equal(2, Directory.GetFileSystemEntries(Path.GetDirectoryName(_path)!).Length);
    }

    [Fact]
    public void Clear_RemovesFile_AndIsIdempotent()
    {
        var store = new JsonFileSystemProxyBackupStore(_path);
        store.Save(Sample());
        store.Clear();
        Assert.Null(store.Load());
        store.Clear(); // no throw when already gone
    }

    [Fact]
    public void Load_CorruptFile_ReturnsNullInsteadOfThrowing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, "{ this is not valid json ");
        var store = new JsonFileSystemProxyBackupStore(_path);
        Assert.Null(store.Load());
    }

    [Fact]
    public void Load_UnknownSchemaVersion_IsTreatedAsNoBackup()
    {
        // A backup written by a future, incompatible format must never be restored blind
        // (VELO-56, review L1): an unrecognised schema reads as "not managed".
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path,
            "{\"schema\":2,\"original\":{\"proxyEnabled\":false,\"directConnection\":true}," +
            "\"appliedProxyServer\":\"127.0.0.1:18080\",\"capturedAt\":\"2026-12-20T00:00:00+00:00\"}");
        var store = new JsonFileSystemProxyBackupStore(_path);
        Assert.Null(store.Load());
    }
}
