using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.ViewModels;
using MultiLAN.Service.Apps;
using MultiLAN.Service.Ipc;
using MultiLAN.Service.Settings;
using Xunit;
using Xunit.Abstractions;

namespace MultiLAN.Service.Tests;

/// <summary>Per-application rules in the service: validation, conflicts, storage and IPC (VELO-103).</summary>
public sealed class AppRulesTests(ITestOutputHelper output) : IDisposable
{
    private static readonly AppRouteRule Pinned = new(@"C:\a.exe", AppRouteMode.SpecificNic, "イーサネット 2");
    private static readonly AppRouteRule Excluded = new(@"C:\b.exe", AppRouteMode.Excluded);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("velocix-rules-");
    private string FilePath => Path.Combine(_directory.FullName, "config", "app-rules.json");

    public void Dispose() => _directory.Delete(recursive: true);

    private AppRulesStore Store(string? path) => Store(path, ObservedMove(output.WriteLine));

    private static AppRulesStore Store(string? path, SettingsFileOperations files)
        => new(path, NullLogger.Instance, () => new[] { "Tailscale" }, files);

    private static IpcAppRulesSetParams Edit(string? revision, params AppRouteRule?[] rules)
        => new() { BaseRevision = revision, Rules = rules, UserConsent = true };

    private static IpcErrorCode Rejected(AppRulesStore store, IpcAppRulesSetParams edit)
        => Assert.Throws<SettingsRejectedException>(() => store.Set(edit)).Code;

    // ---- storage ------------------------------------------------------------------------------

    [Fact]
    public void Save_PreservesExistingTemporaryFile_AndRulesSurviveARestart()
    {
        string directory = Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!).FullName;
        string unrelated = FilePath + ".tmp";
        File.WriteAllText(unrelated, "another writer");

        AppRulesStore store = Store(FilePath);
        IpcAppRulesResult saved = store.Set(Edit(store.Get().Revision, Pinned, Excluded));
        Assert.True(saved.IsPersistent);

        IpcAppRulesResult loaded = Store(FilePath).Get();
        Assert.Equal(new[] { Pinned, Excluded }, loaded.Rules);
        Assert.Equal(saved.Revision, loaded.Revision);
        Assert.Empty(loaded.Detail);
        Assert.Equal("another writer", File.ReadAllText(unrelated));
        Assert.Equal(new[] { FilePath, unrelated }, Directory.GetFiles(directory).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FailedReplacement_RemovesOwnTemporaryFile_AndKeepsPreviousRules()
    {
        AppRulesStore store = Store(FilePath);
        IpcAppRulesResult previous = store.Set(Edit(store.Get().Revision, Pinned));
        File.Delete(FilePath);
        Directory.CreateDirectory(FilePath); // A file cannot replace a directory.
        string unrelated = FilePath + ".tmp";
        File.WriteAllText(unrelated, "another writer");

        Assert.Equal(IpcErrorCode.OperationFailed, Rejected(store, Edit(previous.Revision, Excluded)));
        Assert.Equal(new[] { Pinned }, store.Get().Rules);
        Assert.Equal(previous.Revision, store.Get().Revision);
        Assert.Equal("another writer", File.ReadAllText(unrelated));
        Assert.Equal(new[] { unrelated }, Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [Fact]
    public void WithoutAFile_RulesAreKeptInMemory_AndSaidToBe()
    {
        AppRulesStore store = Store(null);
        IpcAppRulesResult result = store.Set(Edit(store.Get().Revision, Excluded));
        Assert.False(result.IsPersistent);
        Assert.Equal(new[] { Excluded }, store.Get().Rules);
    }

    [Theory]
    [InlineData("{ not json", 0)]
    [InlineData("null", 0)]
    [InlineData("""{"schema":2,"rules":[]}""", 0)]
    [InlineData("""{"schema":1,"rules":[{"executablePath":"C:\\a.exe","mode":"Teleport"}]}""", 0)]
    [InlineData("""{"schema":1,"rules":[null,{"executablePath":"C:\\b.exe","mode":"Excluded"},{"executablePath":"c:\\B.EXE","mode":"Auto"}]}""", 1)]
    public void DamagedFile_KeepsWhatIsUsable_IsReported_AndBackedUpBeforeTheNextSave(string content, int usable)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);

        AppRulesStore store = Store(FilePath);
        Assert.Equal(usable, store.Get().Rules.Count);
        Assert.NotEmpty(store.Get().Detail);
        Assert.Equal(content, File.ReadAllText(FilePath));

        try
        {
            store.Set(Edit(store.Get().Revision, Pinned));
        }
        catch (SettingsRejectedException ex) when (ex.InnerException is IOException or UnauthorizedAccessException)
        {
            output.WriteLine(SaveFailureDiagnostic(ex.InnerException));
            throw;
        }

        Assert.Equal(content, File.ReadAllText(FilePath + ".bak"));
        Assert.Empty(store.Get().Detail);
        Assert.Equal(new[] { Pinned }, Store(FilePath).Get().Rules);
    }

    [Fact]
    public void FailedDamagedFileReplacement_ReportsDiagnosticsAndPreservesFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        const string content = "{ not json";
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
        var snapshots = new List<string>();
        Exception? moveError = null;
        string? temporary = null;
        var real = new SettingsFileOperations();
        AppRulesStore store = Store(FilePath, ObservedMove(snapshots.Add, (source, destination) =>
        {
            temporary = source;
            try
            {
                real.Replace(source, destination);
            }
            catch (Exception ex)
            {
                moveError = ex;
                throw;
            }
        }));
        IpcAppRulesResult previous = store.Get();
        Assert.NotEmpty(previous.Detail);

        using (File.OpenRead(FilePath))
        {
            SettingsRejectedException error = Assert.Throws<SettingsRejectedException>(
                () => store.Set(Edit(previous.Revision, Pinned)));
            Assert.Equal(IpcErrorCode.OperationFailed, error.Code);
            Exception cause = Assert.IsAssignableFrom<Exception>(error.InnerException);
            Assert.Same(moveError, cause);

            // Taken while the temporary file still existed; it is gone once the save has returned.
            string atFailure = Assert.Single(snapshots);
            output.WriteLine(atFailure);
            Assert.Contains($"HResult=0x{cause.HResult:X8}", atFailure);
            // Only the destination is held here. Something else can briefly open the two files just
            // written (seen for the backup), so their probe results are recorded but not prescribed.
            Assert.Matches(@"temporary: exclusiveRead=[^,]+, exists=True, attributes=\w+", atFailure);
            Assert.Matches(@"destination: exclusiveRead=IOException\(0x80070020\), exists=True, attributes=\w+", atFailure);
            Assert.Matches(@"backup: exclusiveRead=[^,]+, exists=True, attributes=\w+", atFailure);
            Assert.DoesNotContain(content, atFailure);
            Assert.False(File.Exists(temporary));

            string diagnostic = SaveFailureDiagnostic(cause);
            output.WriteLine(diagnostic);
            Assert.Contains(nameof(File.Move), cause.StackTrace);
            Assert.Contains($"HResult=0x{cause.HResult:X8}", diagnostic);
            Assert.Contains($"destination: attributes={File.GetAttributes(FilePath)}", diagnostic);
            Assert.Contains("exclusiveRead=IOException(0x80070020)", diagnostic);
        }

        Assert.Equal(previous.Rules, store.Get().Rules);
        Assert.Equal(previous.Revision, store.Get().Revision);
        Assert.Equal(previous.Detail, store.Get().Detail);
        Assert.Equal(content, File.ReadAllText(FilePath));
        Assert.Equal(content, File.ReadAllText(FilePath + ".bak"));
        Assert.Equal(new[] { FilePath, FilePath + ".bak" },
            Directory.GetFileSystemEntries(Path.GetDirectoryName(FilePath)!).Order(StringComparer.Ordinal));

        store.Set(Edit(previous.Revision, Pinned));
        Assert.Equal(new[] { Pinned }, Store(FilePath).Get().Rules);
        Assert.Equal(content, File.ReadAllText(FilePath + ".bak"));
    }

    /// <summary>VELO-275: a diagnosis that fails must not hide why the move failed, nor prevent the cleanup.</summary>
    [Fact]
    public void FailedMove_KeepsTheOriginalException_AlsoWhenItCannotBeRecorded()
    {
        var moveError = new UnauthorizedAccessException("move denied");
        int attempts = 0;
        AppRulesStore store = Store(FilePath, ObservedMove(
            _ =>
            {
                attempts++;
                throw new InvalidOperationException("no active test");
            },
            (_, _) => throw moveError));

        SettingsRejectedException error = Assert.Throws<SettingsRejectedException>(
            () => store.Set(Edit(store.Get().Revision, Pinned)));

        Assert.Equal(IpcErrorCode.OperationFailed, error.Code);
        Assert.Same(moveError, error.InnerException);
        Assert.Equal(1, attempts);
        Assert.Empty(store.Get().Rules);
        Assert.Empty(Directory.GetFileSystemEntries(Path.GetDirectoryName(FilePath)!));
    }

    /// <summary>
    /// The product's file operations, except that a failed move is described to <paramref name="record"/>
    /// before the store cleans up (VELO-275). The move's own exception always propagates unchanged.
    /// </summary>
    private static SettingsFileOperations ObservedMove(Action<string> record, Action<string, string>? move = null)
    {
        move ??= new SettingsFileOperations().Replace;
        return new SettingsFileOperations
        {
            Replace = (temporary, destination) =>
            {
                try
                {
                    move(temporary, destination);
                }
                catch (Exception error)
                {
                    try
                    {
                        record(MoveFailureSnapshot(error, temporary, destination));
                    }
                    catch (Exception)
                    {
                        // Best effort: only the move's exception matters to the caller.
                    }
                    throw;
                }
            },
        };
    }

    /// <summary>
    /// The files right after a failed move. They are probed one after another, so a handle that was
    /// closed in the meantime is missed; no contents are read and no handle owner is identified.
    /// </summary>
    private static string MoveFailureSnapshot(Exception error, string temporary, string destination)
    {
        // Sharing is the most short-lived state, so it is probed before anything else.
        DateTimeOffset started = DateTimeOffset.UtcNow;
        string[] paths = { destination, temporary, destination + ".bak" };
        string[] sharing = paths.Select(ExclusiveReadProbe).ToArray();
        DateTimeOffset probed = DateTimeOffset.UtcNow;
        string State(int i) => $"{sharing[i]}, exists={ExistenceOf(paths[i])}, {FileAttributesAt(paths[i])}";
        return $"AppRules move failure, before cleanup: {error.GetType().Name}, HResult=0x{error.HResult:X8}, "
            + $"UTC={started:O}, probes took {(probed - started).TotalMilliseconds:F1} ms, test PID={Environment.ProcessId}; "
            + $"destination: {State(0)}; temporary: {State(1)}; backup: {State(2)}";
    }

    // File.Exists would also answer false when access is denied.
    private static string ExistenceOf(string path)
    {
        try
        {
            File.GetAttributes(path);
            return "True";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return "False";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unknown";
        }
    }

    private string SaveFailureDiagnostic(Exception error)
    {
        string directory = Path.GetDirectoryName(FilePath)!;
        return $"AppRules save failure: {error.GetType().Name}, HResult=0x{error.HResult:X8}, "
            + $"UTC={DateTimeOffset.UtcNow:O}, test PID={Environment.ProcessId}; "
            + $"post-cleanup directory: {FileAttributesAt(directory)}; "
            + $"destination: {FileAttributesAt(FilePath)}, {ExclusiveReadProbe(FilePath)}; "
            + $"backup: {FileAttributesAt(FilePath + ".bak")}, {ExclusiveReadProbe(FilePath + ".bak")}";
    }

    private static string FileAttributesAt(string path)
    {
        try
        {
            return $"attributes={File.GetAttributes(path)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"attributes={ex.GetType().Name}(0x{ex.HResult:X8})";
        }
    }

    // This probes sharing at the time of diagnosis without reading contents or identifying an owner.
    private static string ExclusiveReadProbe(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return "exclusiveRead=opened";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"exclusiveRead={ex.GetType().Name}(0x{ex.HResult:X8})";
        }
    }

    [Fact]
    public void FailedSave_ChangesNothing()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "config"), "a file where the directory should be");
        AppRulesStore store = Store(FilePath);
        Assert.Equal(IpcErrorCode.OperationFailed, Rejected(store, Edit(store.Get().Revision, Pinned)));
        Assert.Empty(store.Get().Rules);
    }

    /// <summary>VELO-269: a cleanup that fails as well must not hide why the save failed.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FailedSave_KeepsTheOriginalException_AlsoWhenCleanupFails(bool failWriting, bool failCleanup)
    {
        const string damaged = "{ not json";
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, damaged);

        Exception saveError = failWriting ? new IOException("disk full") : new UnauthorizedAccessException("replace denied");
        var cleanupError = new IOException("cleanup denied");
        bool failing = true;
        string? temporary = null;
        var real = new SettingsFileOperations();
        var files = new SettingsFileOperations
        {
            CreateTemporary = path =>
            {
                temporary = path;
                Stream stream = real.CreateTemporary(path);
                return failing && failWriting ? new FailingWriteStream(stream, saveError) : stream;
            },
            Replace = (source, destination) =>
            {
                if (failing) throw saveError;
                real.Replace(source, destination);
            },
            DeleteTemporary = path =>
            {
                Assert.Equal(temporary, path);
                if (failCleanup) throw cleanupError;
                real.DeleteTemporary(path);
            },
        };
        using var log = new CapturingLoggerFactory();
        var store = new AppRulesStore(FilePath, log.CreateLogger("rules"), () => new[] { "Tailscale" }, files);
        IpcAppRulesResult previous = store.Get();
        int loadEntries = log.Entries.Count;

        SettingsRejectedException error = Assert.Throws<SettingsRejectedException>(
            () => store.Set(Edit(previous.Revision, Pinned)));

        CapturedLogEntry[] logged = log.Entries.Skip(loadEntries).ToArray();
        Assert.Equal(IpcErrorCode.OperationFailed, error.Code);
        Assert.Same(saveError, error.InnerException);
        Assert.Equal(failCleanup ? new[] { cleanupError, saveError } : new[] { saveError }, logged.Select(e => e.Exception));
        Assert.All(logged, e =>
        {
            Assert.Equal(LogLevel.Warning, e.Level);
            Assert.DoesNotContain(Pinned.ExecutablePath, e.Message);
            Assert.DoesNotContain(Pinned.NicName!, e.Message);
        });
        if (failCleanup) Assert.Contains(Path.GetFileName(temporary!), logged[0].Message);

        // Neither the rules in memory nor the published file changed; only a failed cleanup leaves a file behind.
        Assert.Equal(previous.Rules, store.Get().Rules);
        Assert.Equal(previous.Revision, store.Get().Revision);
        Assert.Equal(previous.Detail, store.Get().Detail);
        Assert.Equal(damaged, File.ReadAllText(FilePath));
        Assert.Equal(damaged, File.ReadAllText(FilePath + ".bak"));
        Assert.Equal(failCleanup, File.Exists(temporary));

        // The next save still backs up first and succeeds, whatever was left behind.
        failing = false;
        File.Delete(FilePath + ".bak");
        store.Set(Edit(previous.Revision, Pinned));
        Assert.Equal(new[] { Pinned }, Store(FilePath).Get().Rules);
        Assert.Equal(damaged, File.ReadAllText(FilePath + ".bak"));
    }

    /// <summary>VELO-269: neither may a logger that throws while the failure is being reported.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedSave_KeepsTheOriginalException_AlsoWhenLoggingFails(bool failCleanup)
    {
        var saveError = new UnauthorizedAccessException("replace denied");
        var files = new SettingsFileOperations
        {
            Replace = (_, _) => throw saveError,
            DeleteTemporary = path =>
            {
                if (failCleanup) throw new IOException("cleanup denied");
                File.Delete(path);
            },
        };
        var logger = new ThrowingLogger();
        var store = new AppRulesStore(FilePath, logger, () => new[] { "Tailscale" }, files);
        IpcAppRulesResult previous = store.Get();

        SettingsRejectedException error = Assert.Throws<SettingsRejectedException>(
            () => store.Set(Edit(previous.Revision, Pinned)));
        Assert.Equal(IpcErrorCode.OperationFailed, error.Code);
        Assert.Same(saveError, error.InnerException);
        Assert.Equal(failCleanup ? 2 : 1, logger.Attempts); // both warnings were attempted

        Assert.Equal(IpcErrorCode.OperationFailed, Send(store, IpcMethods.AppRulesSet, Edit(previous.Revision, Pinned)).Error!.Code);
        Assert.Equal(previous.Rules, store.Get().Rules);
        Assert.Equal(previous.Revision, store.Get().Revision);
        Assert.False(File.Exists(FilePath));
    }

    /// <summary>Fails like <c>LoggerFactory</c>'s loggers do when a provider throws.</summary>
    private sealed class ThrowingLogger : ILogger
    {
        public int Attempts { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Attempts++;
            throw new AggregateException("logging failed", new IOException("log unavailable"));
        }
    }

    private sealed class FailingWriteStream(Stream inner, Exception error) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw error;

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void StoredRule_WhoseNicBecameVirtual_IsTreatedAsExcluded_UntilItIsPhysicalAgain()
    {
        AppRulesStore before = Store(FilePath);
        before.Set(Edit(before.Get().Revision, Pinned, Excluded));
        string file = File.ReadAllText(FilePath);

        string[] virtualNics = { };
        var store = new AppRulesStore(FilePath, NullLogger.Instance, () => virtualNics, ObservedMove(output.WriteLine));
        IpcAppRulesResult physical = store.Get();
        Assert.Equal(new[] { Pinned, Excluded }, physical.Rules);

        virtualNics = new[] { Pinned.NicName! }; // detected only after the rules were loaded
        IpcAppRulesResult disabled = store.Get();
        Assert.Equal(new[] { new AppRouteRule(Pinned.ExecutablePath, AppRouteMode.Excluded), Excluded }, disabled.Rules);
        Assert.Contains($"virtual/VPN adapter ({Pinned.NicName})", disabled.Detail);
        Assert.NotEqual(physical.Revision, disabled.Revision); // clients fetch the change
        Assert.Equal(file, File.ReadAllText(FilePath));

        virtualNics = Array.Empty<string>();
        Assert.Equal(physical.Rules, store.Get().Rules);
        Assert.Empty(store.Get().Detail);

        // The other rules stay editable meanwhile: saving the rules as shown does not drop the NIC (VELO-135).
        virtualNics = new[] { Pinned.NicName! };
        IpcAppRulesResult saved = store.Set(Edit(disabled.Revision, disabled.Rules[0]));
        Assert.Equal(new[] { disabled.Rules[0] }, saved.Rules);
        Assert.Equal(disabled.Detail, saved.Detail);

        virtualNics = Array.Empty<string>();
        Assert.Equal(new[] { Pinned }, store.Get().Rules);
    }

    /// <summary>What a client can do to a rule while its NIC counts as virtual, and what is left once it is physical again.</summary>
    [Fact]
    public void EditsWhileTheNicIsVirtual_ChangeOnlyWhatTheClientChanged()
    {
        string[] virtualNics = { };
        var shown = new AppRouteRule(Pinned.ExecutablePath, AppRouteMode.Excluded);
        var other = new AppRouteRule(@"C:\c.exe", AppRouteMode.Auto);

        AppRouteRule[] AfterEdits(params AppRouteRule[][] edits)
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
            virtualNics = Array.Empty<string>();
            var store = new AppRulesStore(FilePath, NullLogger.Instance, () => virtualNics, ObservedMove(output.WriteLine));
            store.Set(Edit(store.Get().Revision, Pinned, Excluded));
            virtualNics = new[] { Pinned.NicName! };
            foreach (AppRouteRule[] rules in edits)
                Assert.Equal(rules, store.Set(Edit(store.Get().Revision, rules)).Rules); // never reported as pinned
            virtualNics = Array.Empty<string>();
            AppRouteRule[] result = store.Get().Rules.ToArray();
            Assert.Equal(result, Store(FilePath).Get().Rules); // what is stored
            return result;
        }

        // Left as shown: the NIC is kept, whatever happens to the other rules.
        Assert.Equal(new[] { Pinned, Excluded, other }, AfterEdits(new[] { shown, Excluded, other }));
        Assert.Equal(new[] { other, Pinned }, AfterEdits(new[] { other, shown }, new[] { other, shown }));

        // Changed or removed: the NIC is gone, also when the application is excluded afterwards.
        AppRouteRule auto = shown with { Mode = AppRouteMode.Auto };
        AppRouteRule moved = Pinned with { NicName = "ether-b" };
        Assert.Equal(new[] { auto, Excluded }, AfterEdits(new[] { auto, Excluded }));
        Assert.Equal(new[] { moved, Excluded }, AfterEdits(new[] { moved, Excluded }));
        Assert.Equal(new[] { shown, Excluded }, AfterEdits(new[] { auto, Excluded }, new[] { shown, Excluded }));
        Assert.Equal(new[] { Excluded }, AfterEdits(new[] { Excluded }));
        Assert.Equal(new[] { Excluded, shown }, AfterEdits(new[] { Excluded }, new[] { Excluded, shown }));
    }

    [Fact]
    public void WhileTheNicIsVirtual_OutdatedEditsAndVirtualNics_AreStillRefused()
    {
        string[] virtualNics = { };
        var store = new AppRulesStore(null, NullLogger.Instance, () => virtualNics);
        string physical = store.Set(Edit(store.Get().Revision, Pinned, Excluded)).Revision;
        virtualNics = new[] { Pinned.NicName! };
        IpcAppRulesResult disabled = store.Get();

        Assert.Equal(IpcErrorCode.Conflict, Rejected(store, Edit(physical, disabled.Rules[0])));
        Assert.Equal(IpcErrorCode.InvalidParams, Rejected(store, Edit(disabled.Revision, Pinned, Excluded)));
        Assert.Equal(IpcErrorCode.InvalidParams, Rejected(store, Edit(disabled.Revision, disabled.Rules[0], Excluded with { Mode = AppRouteMode.SpecificNic, NicName = Pinned.NicName })));

        virtualNics = Array.Empty<string>(); // an edit of the rules as shown before is outdated now
        Assert.Equal(IpcErrorCode.Conflict, Rejected(store, Edit(disabled.Revision, disabled.Rules[0])));
        Assert.Equal(new[] { Pinned, Excluded }, store.Get().Rules);
    }

    [Fact]
    public async Task HostRestart_WithTheNicNowVirtual_DisablesTheRule_AndSaysWhy()
    {
        AppRulesStore before = Store(FilePath);
        before.Set(Edit(before.Get().Revision, Pinned with { NicName = "vpn0" }));
        File.WriteAllText(FilePath, File.ReadAllText(FilePath).Replace("vpn0", "Tailscale")); // virtual in the adapter source

        string pipe = $"vr-{Guid.NewGuid():N}"[..15];
        await using var host = new MultiLANServiceHost(
            new MultiLANServiceOptions { PipeName = pipe, NicRefreshInterval = TimeSpan.FromHours(1), AppRulesFile = FilePath },
            adapterSource: new MutableAdapterSource(),
            pipeFactory: () => TestPipes.CreateServer(pipe));
        await host.StartAsync();
        await using var client = new IpcServiceConnection(new IpcServiceConnectionOptions { PipeName = pipe, ConnectTimeout = TimeSpan.FromSeconds(5) });
        await client.ConnectAsync();
        Assert.Equal(AppRouteMode.Excluded, Assert.Single(client.Current.AppRules!.Rules).Mode);
        Assert.Contains("Tailscale", client.Current.AppRules!.Detail);
    }

    // ---- validation ---------------------------------------------------------------------------

    [Fact]
    public void EditOfAnOutdatedRevision_IsAConflict()
    {
        AppRulesStore store = Store(null);
        string original = store.Get().Revision;
        store.Set(Edit(original, Pinned));
        Assert.Equal(IpcErrorCode.Conflict, Rejected(store, Edit(original, Excluded)));
        Assert.Equal(IpcErrorCode.Conflict, Rejected(store, Edit(null, Excluded)));
        Assert.Equal(new[] { Pinned }, store.Get().Rules);
    }

    [Fact]
    public void OneInvalidRule_RejectsTheWholeEdit()
    {
        AppRulesStore store = Store(null);
        string revision = store.Get().Revision;
        void Invalid(params AppRouteRule?[] rules) => Assert.Equal(IpcErrorCode.InvalidParams, Rejected(store, Edit(revision, rules)));

        Invalid(Excluded, null);
        Invalid(Excluded, new AppRouteRule("b.exe", AppRouteMode.Auto));
        Invalid(Excluded, new AppRouteRule(@"C:\c.exe", AppRouteMode.SpecificNic));
        Invalid(Excluded, new AppRouteRule(@"c:\B.exe", AppRouteMode.Auto)); // same application
        Invalid(Excluded, new AppRouteRule(@"C:\c.exe", AppRouteMode.SpecificNic, "tailscale")); // virtual
        Invalid(Enumerable.Range(0, AppRouteRule.MaxRules + 1).Select(i => new AppRouteRule($@"C:\{i}.exe", AppRouteMode.Auto)).ToArray());
        Assert.Equal(IpcErrorCode.InvalidParams, Rejected(store, new IpcAppRulesSetParams { BaseRevision = revision }));
        Assert.Empty(store.Get().Rules);
    }

    // ---- IPC ----------------------------------------------------------------------------------

    private static IpcResponse Send(IAppRulesControl? control, string method, object? parameters = null)
        => new IpcRequestProcessor(
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            NullLogger.Instance, appRules: control).Process(new IpcRequest
        {
            Id = 1, Method = method, Protocol = IpcProtocol.Version,
            Params = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, IpcJson.Options),
        });

    [Fact]
    public void Request_NeedsConsentAndWellFormedParameters()
    {
        AppRulesStore store = Store(null);
        string revision = store.Get().Revision;
        Assert.Equal(IpcErrorCode.ConsentRequired, Send(store, IpcMethods.AppRulesSet, new { baseRevision = revision, rules = Array.Empty<object>() }).Error!.Code);
        Assert.Equal(IpcErrorCode.InvalidParams, Send(store, IpcMethods.AppRulesSet, new { rules = "x", userConsent = true }).Error!.Code);
        Assert.Equal(IpcErrorCode.Conflict, Send(store, IpcMethods.AppRulesSet, Edit("old", Excluded)).Error!.Code);
        Assert.True(Send(store, IpcMethods.AppRulesSet, Edit(revision, Excluded)).Ok);
        Assert.Equal(new[] { Excluded }, Send(store, IpcMethods.AppRules).Result!.Value.Deserialize<IpcAppRulesResult>(IpcJson.Options)!.Rules);
        Assert.Equal(IpcErrorCode.UnknownMethod, Send(null, IpcMethods.AppRules).Error!.Code);
        Assert.Equal(IpcErrorCode.UnknownMethod, Send(null, IpcMethods.AppRulesSet).Error!.Code);
    }

    [Fact]
    public async Task OverThePipe_TwoClientsStayInStep_AndRulesSurviveAServiceRestart()
        => await FailureTimeline.RunTrackedAsync(output, nameof(OverThePipe_TwoClientsStayInStep_AndRulesSurviveAServiceRestart),
            OverThePipeBodyAsync); // VELO-330: on failure the dump records each pipe request's result metadata + ThreadPool state

    private async Task OverThePipeBodyAsync(FailureTimeline timeline)
    {
        string pipe = $"vr-{Guid.NewGuid():N}"[..15];
        MultiLANServiceHost Host() => new(
            new MultiLANServiceOptions { PipeName = pipe, NicRefreshInterval = TimeSpan.FromHours(1), AppRulesFile = FilePath },
            adapterSource: new MutableAdapterSource(),
            pipeFactory: () => TestPipes.CreateServer(pipe));
        IpcServiceConnection Client() => new(new IpcServiceConnectionOptions { PipeName = pipe, ConnectTimeout = TimeSpan.FromSeconds(5) });

        await using IpcServiceConnection first = Client(), second = Client();
        await using (MultiLANServiceHost host = Host())
        {
            await timeline.TrackAsync("host", "lifetime 1 StartAsync", () => host.StartAsync());
            await timeline.TrackAsync("ipc", "first.ConnectAsync (ConnectTimeout 5s)", () => first.ConnectAsync());
            timeline.Mark("ipc-result", $"first.ConnectAsync: availability={first.Current.Availability}");
            await timeline.TrackAsync("ipc", "second.ConnectAsync (ConnectTimeout 5s)", () => second.ConnectAsync());
            timeline.Mark("ipc-result", $"second.ConnectAsync: availability={second.Current.Availability}");
            string revision = first.Current.AppRules!.Revision;
            timeline.Mark("app-rules", "base revision captured (value withheld: free-form version metadata)");

            AppRulesCommandResult saved = await timeline.TrackAsync("ipc", "first.SetAppRulesAsync(base revision, consent)",
                () => first.SetAppRulesAsync(revision, new[] { Pinned }, userConsent: true));
            timeline.Mark("ipc-result", $"first.SetAppRulesAsync: success={saved.Success} errorCode={saved.ErrorCode?.ToString() ?? "null"}");
            Assert.True(saved.Success, saved.Error);
            Assert.Equal(new[] { Pinned }, first.Current.AppRules!.Rules);

            AppRulesCommandResult unconfirmed = await timeline.TrackAsync("ipc", "first.SetAppRulesAsync(no consent)",
                () => first.SetAppRulesAsync(first.Current.AppRules!.Revision, new[] { Excluded }, userConsent: false));
            timeline.Mark("ipc-result", $"first.SetAppRulesAsync(no consent): success={unconfirmed.Success} errorCode={unconfirmed.ErrorCode?.ToString() ?? "null"}");
            Assert.Equal(IpcErrorCode.ConsentRequired, unconfirmed.ErrorCode);
            Assert.Equal(new[] { Pinned }, first.Current.AppRules!.Rules);

            // VELO-327 flaky point: a null errorCode below means the transport failed before any reply
            // (IpcServiceConnection maps that to "Service unreachable: ..."). Only the fixed errorCode
            // enum is recorded — response error text is a free-form value and stays out of the timeline
            // (review VELO-330); the original failure itself still carries it.
            AppRulesCommandResult stale = await timeline.TrackAsync("ipc", "second.SetAppRulesAsync(stale revision, consent)",
                () => second.SetAppRulesAsync(revision, new[] { Excluded }, userConsent: true));
            timeline.Mark("ipc-result", $"second.SetAppRulesAsync(stale): success={stale.Success} errorCode={stale.ErrorCode?.ToString() ?? "null"}");
            Assert.Equal(IpcErrorCode.Conflict, stale.ErrorCode);
            Assert.Equal(new[] { Pinned }, second.Current.AppRules!.Rules); // refreshed to the current rules

            IpcAppRulesResult unchanged = second.Current.AppRules!;
            await timeline.TrackAsync("ipc", "second.RefreshAsync", () => second.RefreshAsync());
            Assert.Same(unchanged, second.Current.AppRules); // fetched once per revision

            // The selected NICs do not depend on the rules: they are stored, not enforced.
            Assert.Equal(IpcNicSelectionMode.Auto, second.Current.NicSelection!.Mode);
        }

        await using MultiLANServiceHost restarted = Host();
        await timeline.TrackAsync("host", "restarted StartAsync", () => restarted.StartAsync());
        await using IpcServiceConnection third = Client();
        await timeline.TrackAsync("ipc", "third.ConnectAsync (ConnectTimeout 5s)", () => third.ConnectAsync());
        timeline.Mark("ipc-result", $"third.ConnectAsync: availability={third.Current.Availability}");
        Assert.Equal(new[] { Pinned }, third.Current.AppRules!.Rules);
    }

    /// <summary>VELO-135: the editor sends every rule as shown, so editing one application must not cost another its NIC.</summary>
    [Fact]
    public async Task EditingAnotherAppInTheGui_WhileANicIsVirtual_KeepsItsRule_AcrossAServiceRestart()
    {
        const string nicA = "ether-a", nicB = "ether-b";
        var a = new AppRouteRule(@"C:\a.exe", AppRouteMode.SpecificNic, nicA);
        var b = new AppRouteRule(@"C:\b.exe", AppRouteMode.Auto);
        var editedB = new AppRouteRule(b.ExecutablePath, AppRouteMode.SpecificNic, nicB);
        var shownA = new AppRouteRule(a.ExecutablePath, AppRouteMode.Excluded);

        var adapters = new MutableAdapterSource();
        void Describe(string description) // the same name, classified by its description
        {
            adapters.Remove(nicA);
            adapters.AddEthernet(nicA, description, "127.0.0.1", 0);
        }
        string pipe = $"vr-{Guid.NewGuid():N}"[..15];
        MultiLANServiceHost Host() => new(
            new MultiLANServiceOptions { PipeName = pipe, NicRefreshInterval = TimeSpan.FromHours(1), AppRulesFile = FilePath },
            adapterSource: adapters,
            pipeFactory: () => TestPipes.CreateServer(pipe));
        IpcServiceConnection Client() => new(new IpcServiceConnectionOptions { PipeName = pipe, ConnectTimeout = TimeSpan.FromSeconds(5) });

        await using (MultiLANServiceHost host = Host())
        {
            await host.StartAsync();
            await using IpcServiceConnection client = Client();
            await client.ConnectAsync();
            Assert.True((await client.SetAppRulesAsync(client.Current.AppRules!.Revision, new[] { a, b }, userConsent: true)).Success);

            Describe("Hyper-V Virtual Ethernet Adapter");
            host.RefreshNow();
            await client.RefreshAsync();
            Assert.Equal(new[] { shownA, b }, client.Current.AppRules!.Rules);

            using var editor = new AppRulesViewModel(client, new LocalizationManager(AppLanguage.English), confirm: (_, _) => true);
            editor.Update(client.Current, new[] { nicB });
            AppRuleRowViewModel row = editor.Rows[1];
            row.SelectedOption = row.Options.Single(o => o.NicName == nicB);
            for (int i = 0; i < 500 && !editor.CanEdit; i++) await Task.Delay(20); // busy until the service has answered
            Assert.True(editor.CanEdit);
            Assert.Empty(editor.Message);
            Assert.Equal(new[] { shownA, editedB }, client.Current.AppRules!.Rules);
            Assert.Contains(nicA, client.Current.AppRules!.Detail);
        }

        await using MultiLANServiceHost restarted = Host();
        await restarted.StartAsync();
        await using IpcServiceConnection again = Client();
        await again.ConnectAsync();
        Assert.Equal(new[] { shownA, editedB }, again.Current.AppRules!.Rules);

        Describe("Intel 2.5G Ethernet");
        restarted.RefreshNow();
        await again.RefreshAsync();
        Assert.Equal(new[] { a, editedB }, again.Current.AppRules!.Rules);
        Assert.Empty(again.Current.AppRules!.Detail);
    }
}
