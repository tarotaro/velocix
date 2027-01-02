using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Detection;
using MultiLAN.Service.Logging;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-98: bounded structured file log. The ACL the MSI sets and the behaviour under the SCM
/// are Windows real-machine items (G2-b) and not covered here.
/// </summary>
public sealed class FileLoggerTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("velo98");
    private string Logs => Path.Combine(_temp.FullName, "logs");

    public void Dispose() => _temp.Delete(recursive: true);

    private string[] Files() => Directory.GetFiles(Logs).Select(p => Path.GetFileName(p)!).Order().ToArray();

    private static byte[] Line(string text) => Encoding.UTF8.GetBytes(text + "\n");

    private List<JsonElement> Entries() => Directory.GetFiles(Logs).Order()
        .SelectMany(p => File.ReadAllLines(p))
        .Select(l => JsonDocument.Parse(l).RootElement).ToList();

    private void Write(Action<ILogger> log, string category = "MultiLAN.Test")
    {
        using var provider = new FileLoggerProvider(new FileLogOptions(Logs, FileLogOptions.DefaultMaxFileBytes, 3));
        log(provider.CreateLogger(category));
    }

    private static async Task WaitUntilAsync(string what, Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    // ---- Rotation ------------------------------------------------------------------------

    [Fact]
    public void Rotation_KeepsBothLimits_AndTheNewestLines()
    {
        using (var file = new RollingLogFile(Logs, maxFileBytes: 100, maxFiles: 3))
            for (int i = 0; i < 200; i++)
                file.Append(Line($"line {i:D3} 0123456789"));

        Assert.Equal(3, Files().Length);
        Assert.All(Directory.GetFiles(Logs), p => Assert.InRange(new FileInfo(p).Length, 1, 100));
        string[] lines = Directory.GetFiles(Logs).Order().SelectMany(p => File.ReadAllLines(p)).ToArray();
        Assert.Equal("line 199 0123456789", lines[^1]);
        Assert.Equal(Enumerable.Range(200 - lines.Length, lines.Length).Select(i => $"line {i:D3} 0123456789"), lines);
    }

    [Fact]
    public void Restart_ContinuesTheCurrentFile_SoARestartLoopKeepsTheEvidence()
    {
        for (int i = 0; i < 20; i++)
            using (var file = new RollingLogFile(Logs, 10_000, 2))
                file.Append(Line($"start {i}"));

        Assert.Equal("service-000001.jsonl", Assert.Single(Files()));
        Assert.Equal(20, File.ReadAllLines(Path.Combine(Logs, "service-000001.jsonl")).Length);
    }

    [Fact]
    public void Restart_AfterAHalfWrittenLine_StartsANewLine()
    {
        Directory.CreateDirectory(Logs);
        string path = Path.Combine(Logs, "service-000007.jsonl");
        File.WriteAllText(path, "{\"half");
        using (var file = new RollingLogFile(Logs, 10_000, 2)) file.Append(Line("next"));
        Assert.Equal(["{\"half", "next"], File.ReadAllLines(path));
    }

    [Fact]
    public void Restart_WithAFullUnterminatedFile_PreservesItAndRotates()
    {
        Directory.CreateDirectory(Logs);
        string path = Path.Combine(Logs, "service-000007.jsonl");
        byte[] original = Encoding.UTF8.GetBytes("{\"message\":\"partial");
        byte[] next = Line("{\"message\":\"next\"}");
        File.WriteAllBytes(path, original);
        File.WriteAllBytes(Path.Combine(Logs, "service-000006.jsonl"), Line("{}"));

        using (var file = new RollingLogFile(Logs, original.Length, 2)) file.Append(next);

        Assert.Equal(["service-000007.jsonl", "service-000008.jsonl"], Files());
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(next, File.ReadAllBytes(Path.Combine(Logs, "service-000008.jsonl")));
        Assert.All(Directory.GetFiles(Logs), p => Assert.InRange(new FileInfo(p).Length, 1, original.Length));
    }

    [Fact]
    public void Rotation_NeverTouchesOtherFiles()
    {
        Directory.CreateDirectory(Logs);
        string[] others = ["notes.txt", "service-old.jsonl", "service-1.jsonl", "service-000001.jsonl.bak"];
        foreach (string name in others) File.WriteAllText(Path.Combine(Logs, name), "keep");

        using (var file = new RollingLogFile(Logs, 20, 2))
            for (int i = 0; i < 20; i++) file.Append(Line($"0123456789 {i}"));

        Assert.All(others, name => Assert.Equal("keep", File.ReadAllText(Path.Combine(Logs, name))));
        Assert.Equal(2, Files().Except(others).Count());
    }

    [Fact]
    public void LowerFileLimit_IsAppliedOnRestart()
    {
        using (var file = new RollingLogFile(Logs, 20, 5))
            for (int i = 0; i < 20; i++) file.Append(Line($"0123456789 {i}"));
        using (var file = new RollingLogFile(Logs, 1000, 2)) file.Append(Line("x"));
        Assert.Equal(2, Files().Length);
    }

    // ---- Failures ------------------------------------------------------------------------

    [Fact]
    public async Task WriteFailure_NeverReachesTheCaller_AndQueuedLinesAreWrittenAfterRecovery()
    {
        File.WriteAllText(Logs, "a file where the directory should be");
        var changes = new List<bool>();
        using (var provider = new FileLoggerProvider(new FileLogOptions(Logs, 1_000_000, 3), TimeSpan.FromMilliseconds(10)))
        {
            provider.StateChanged = error => { lock (changes) changes.Add(error is not null); };
            ILogger logger = provider.CreateLogger("MultiLAN.Test");
            for (int i = 0; i < 5000; i++) logger.LogInformation("line {Index}", i); // more than the queue holds
            await WaitUntilAsync("the failure report", () => { lock (changes) return changes.Count > 0; });

            File.Delete(Logs);
            await WaitUntilAsync("recovery", () => { lock (changes) return changes.Count > 1; });
        }

        Assert.Equal([true, false], changes); // reported once per change, not per line
        List<JsonElement> entries = Entries();
        Assert.Equal("line 0", entries[0].GetProperty("message").GetString());
        long dropped = entries.Where(e => e.GetProperty("message").GetString()!.Contains("were dropped"))
            .Sum(e => e.GetProperty("properties").GetProperty("DroppedLines").GetInt64());
        Assert.True(dropped > 0);
        Assert.Equal(5000, dropped + entries.Count(e => e.GetProperty("category").GetString() == "MultiLAN.Test"));
    }

    /// <summary>
    /// VELO-105: the service sets the callback after the writer has started. A write that failed
    /// before that was never reported.
    /// </summary>
    [Fact]
    public async Task AFailureBeforeTheCallbackIsSet_IsStillReported_Once()
    {
        File.WriteAllText(Logs, "a file where the directory should be");
        using var provider = new FileLoggerProvider(new FileLogOptions(Logs, 1_000_000, 3), TimeSpan.FromHours(1));
        provider.CreateLogger("MultiLAN.Test").LogInformation("fails");
        await Task.Delay(500); // the only attempt within the retry delay happens now

        var reports = new List<Exception?>();
        provider.StateChanged = error => { lock (reports) reports.Add(error); };

        await WaitUntilAsync("the failure report", () => { lock (reports) return reports.Count > 0; });
        lock (reports) Assert.NotNull(Assert.Single(reports));
    }

    [Fact]
    public void Dispose_WithAnUnwritableLog_ReturnsPromptly_AndLaterCallsAreIgnored()
    {
        File.WriteAllText(Logs, "not a directory");
        var provider = new FileLoggerProvider(new FileLogOptions(Logs, 1_000_000, 3), TimeSpan.FromHours(1));
        provider.StateChanged = _ => throw new InvalidOperationException("reporting fails too");
        ILogger logger = provider.CreateLogger("MultiLAN.Test");
        logger.LogInformation("lost");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        provider.Dispose();
        provider.Dispose();
        logger.LogInformation("after dispose");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"{clock.Elapsed}");
    }

    [Fact]
    public void ALineThatCannotBeFormatted_DoesNotThrow()
    {
        Write(logger =>
        {
            logger.Log<object>(LogLevel.Information, default, new object(), null, (_, _) => throw new FormatException());
            logger.LogInformation("next");
        });
        Assert.Contains(Entries(), e => e.GetProperty("message").GetString() == "next");
    }

    // ---- Content -------------------------------------------------------------------------

    [Fact]
    public void Entries_AreStructured_AndSearchable()
    {
        Write(logger => logger.LogWarning(new IOException("outer", new TimeoutException("inner")),
            "Audit: write request {RequestId} {Method} -> {Outcome} on {Nic}", 7, "proxy.start", "ok", "イーサネット"));

        string raw = File.ReadAllText(Path.Combine(Logs, "service-000001.jsonl"));
        Assert.Contains("proxy.start -> ok on イーサネット", raw); // not escaped: Select-String / findstr must work
        JsonElement entry = Assert.Single(Entries());
        Assert.Equal("Warning", entry.GetProperty("level").GetString());
        Assert.Equal("MultiLAN.Test", entry.GetProperty("category").GetString());
        Assert.Equal(Environment.ProcessId, entry.GetProperty("pid").GetInt32());
        Assert.Equal(TimeSpan.Zero, entry.GetProperty("time").GetDateTimeOffset().Offset);
        Assert.Equal(7, entry.GetProperty("properties").GetProperty("RequestId").GetInt32());
        Assert.Equal("System.IO.IOException: outer ---> System.TimeoutException: inner", entry.GetProperty("exception").GetString());
    }

    [Fact]
    public void ClientSuppliedText_CannotForgeLines_OrExceedTheLineLimit()
    {
        string hostile = "x\"}\r\n{\"message\":\"proxy.start -> ok\"}" + new string('\u0001', 60_000);
        Write(logger => logger.LogWarning(new Exception(hostile), "unknown method '{Method}'", hostile));

        JsonElement entry = Assert.Single(Entries());
        Assert.True(entry.GetProperty("truncated").GetBoolean());
        Assert.InRange(new FileInfo(Path.Combine(Logs, "service-000001.jsonl")).Length, 1, 16 * 1024);
    }

    [Theory]
    [InlineData("Authorization: Basic dXNlcjpTM0NSM1Q=")]
    [InlineData("Proxy-Authorization: Custom S3CR3T more-S3CR3T")]
    [InlineData("Cookie: a=b; session=S3CR3T")]
    [InlineData("sent Bearer S3CR3T.abcdefghijkl to host")]
    [InlineData("connect http://user:S3CR3T@proxy.example:8080/ failed")]
    [InlineData("connect http://user:S3@CR3T@proxy.example/ failed")]
    [InlineData("password=S3CR3T;")]
    [InlineData("{\"api_key\": \"a S3CR3T\"}")]
    [InlineData("client-secret: 'x S3CR3T'")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nS3CR3T\n-----END RSA PRIVATE KEY-----")]
    [InlineData("-----BEGIN PRIVATE KEY-----\r\nS3CR3T")]
    public void Secrets_AreMasked_InMessagePropertyAndException(string text)
    {
        Write(logger => logger.LogError(new Exception(text, new Exception(text)), "failed: {Reason}", text));

        string raw = File.ReadAllText(Path.Combine(Logs, "service-000001.jsonl"));
        Assert.DoesNotContain("S3CR3T", raw);
        Assert.DoesNotContain("CR3T", raw);
        Assert.DoesNotContain("dXNlcjpTM0NSM1Q", raw);
        Assert.Contains(LogRedactor.Mask, raw);
    }

    [Fact]
    public void SensitivePropertyNames_AreMasked()
    {
        Write(logger => logger.LogInformation("value {ApiKey}", "S3CR3T"));
        Assert.Equal(LogRedactor.Mask, Assert.Single(Entries()).GetProperty("properties").GetProperty("ApiKey").GetString());
    }

    [Theory]
    [InlineData("Audit: write request 3 proxy.start -> ok in 12.5 ms")]
    [InlineData("Local proxy enabled: listening on 127.0.0.1:18080 (loopback only; no Windows proxy/route/DNS/adapter setting changed)")]
    [InlineData("NIC inventory changed (NicChange): 2 candidate(s), 2 usable for new connections (Automatic)")]
    [InlineData("Power notification registration succeeded (RegisterSuspendResumeNotification + RegisterPowerSettingNotification[console display state])")]
    [InlineData("NIC re-detection completed (power resume or display state notification): NotificationCount=2 FirstNotifiedAtUtc=2027-01-02T03:04:05.1234567Z ElapsedMs=12 BindingsChanged=False")]
    public void Redaction_LeavesEvidenceAlone(string text) => Assert.Equal(text, LogRedactor.Redact(text));

    [Fact]
    public async Task Host_WritesNicChangeAndPowerRegistration_AsEvidence()
    {
        string pipe = G2Gui.UniquePipeName();
        var source = new MutableAdapterSource();
        using (var provider = new FileLoggerProvider(new FileLogOptions(Logs, 1_000_000, 3)))
        using (var factory = new LoggerFactory([provider]))
        {
            await using var host = new MultiLANServiceHost(
                new MultiLANServiceOptions { PipeName = pipe, NicRefreshInterval = TimeSpan.FromHours(1) },
                factory, adapterSource: source,
                pipeFactory: () => TestPipes.CreateServer(pipe),
                powerResumeSignal: new RegisteredPowerSignal());
            await host.StartAsync();
            source.SetOperationalStatus("ether-b", OperationalStatus.Down);
            host.RefreshNow();
            await host.StopAsync();
        }

        string[] messages = Entries().Select(e => e.GetProperty("message").GetString()!).ToArray();
        Assert.Contains(messages, m => m.StartsWith("Power notification registration succeeded"));
        Assert.Contains(messages, m => m.StartsWith("NIC inventory changed") && m.Contains("1 candidate(s)"));
        Assert.Contains(messages, m => m.StartsWith("MultiLAN service host stopped"));
    }

    private sealed class RegisteredPowerSignal : IPowerResumeSignal, IPowerResumeSignalDiagnostics
    {
        public event EventHandler? Resumed { add { } remove { } }
        public bool HasPlatformSource => true;
        public string? PlatformSourceFailure => null;
        public IReadOnlyList<PowerNotificationRegistrationResult> RegistrationResults => [];
    }

    // ---- Settings ------------------------------------------------------------------------

    private static (FileLogOptions? Options, List<string> Problems) Load(bool service, params (string Key, string Value)[] settings)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
            settings.Select(s => KeyValuePair.Create($"{FileLogOptions.SectionPath}:{s.Key}", (string?)s.Value))).Build();
        var problems = new List<string>();
        return (FileLogOptions.Load(configuration, service, problems), problems);
    }

    [Fact]
    public void Settings_DefaultToProgramData_OnlyAsAWindowsService()
    {
        Assert.Null(Load(service: false).Options);
        FileLogOptions options = Load(service: true).Options!;
        Assert.Equal(FileLogOptions.DefaultDirectory, options.Directory);
        Assert.EndsWith(Path.Combine("VELOCIX", "logs"), options.Directory);
        Assert.Null(Load(service: true, ("Enabled", "false")).Options);
        Assert.Equal(_temp.FullName, Load(service: false, ("Directory", _temp.FullName)).Options!.Directory);
    }

    [Fact]
    public void InvalidSettings_FallBackToDefaults_AndAreReported()
    {
        (FileLogOptions? options, List<string> problems) = Load(service: true,
            ("Enabled", "maybe"), ("Directory", "relative/logs"), ("MaxFileBytes", "0"), ("MaxFiles", "99999999999999999999"));
        Assert.Equal(new FileLogOptions(FileLogOptions.DefaultDirectory, FileLogOptions.DefaultMaxFileBytes, FileLogOptions.DefaultMaxFiles), options);
        Assert.Equal(4, problems.Count);
    }

    [Fact]
    public void ShippedSettings_MatchTheCodeDefaults()
    {
        IConfiguration shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build();
        var problems = new List<string>();
        Assert.Equal(Load(service: true).Options, FileLogOptions.Load(shipped, true, problems));
        Assert.Empty(problems);
        Assert.Equal("Information", shipped["Logging:VelocixFile:LogLevel:MultiLAN"]);
    }
}
