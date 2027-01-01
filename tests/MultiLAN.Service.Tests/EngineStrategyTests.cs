using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.ViewModels;
using MultiLAN.Service.Engine;
using MultiLAN.Service.Ipc;
using MultiLAN.Service.Settings;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>The saved balancing strategy: storage, validation, conflicts, IPC and restarts (VELO-294).</summary>
public sealed class EngineStrategyTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("velocix-strategy-");
    private string FilePath => Path.Combine(_directory.FullName, "config", "engine-strategy.json");

    public void Dispose() => _directory.Delete(recursive: true);

    private static EngineStrategyStore Store(string? path, EngineOptions? configured = null, SettingsFileOperations? files = null)
        => new(path, configured, NullLogger.Instance, files ?? new SettingsFileOperations());

    private static IpcEngineStrategySetParams Choose(string? strategy, string? revision)
        => new() { Strategy = strategy, BaseRevision = revision, UserConsent = true };

    private static IpcErrorCode Rejected(EngineStrategyStore store, IpcEngineStrategySetParams choice)
        => Assert.Throws<SettingsRejectedException>(() => store.Set(choice)).Code;

    private void WriteFile(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
    }

    // ---- storage ------------------------------------------------------------------------------

    [Fact]
    public void WithoutAFile_TheConfiguredStrategyApplies_AndNothingIsWritten()
    {
        IpcEngineStrategyResult state = Store(FilePath).Get();
        Assert.Equal("LeastConnections", state.Active);
        Assert.Null(state.Saved);
        Assert.False(state.RestartRequired);
        Assert.True(state.IsPersistent);
        Assert.Empty(state.Detail);
        Assert.Equal("RoundRobin", Store(FilePath, new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin }).Get().Active);
        Assert.Empty(_directory.GetFileSystemInfos());
    }

    [Theory]
    [InlineData(LoadBalancingStrategy.RoundRobin)]
    [InlineData(LoadBalancingStrategy.WeightedByLinkSpeed)]
    [InlineData(LoadBalancingStrategy.LeastConnections)]
    [InlineData(LoadBalancingStrategy.Adaptive)]
    public void AChoice_IsSavedAtOnce_AndUsedFromTheNextStart(LoadBalancingStrategy strategy)
    {
        LoadBalancingStrategy other = strategy == LoadBalancingStrategy.RoundRobin ? LoadBalancingStrategy.Adaptive : LoadBalancingStrategy.RoundRobin;
        var configured = new EngineOptions { Strategy = other, MaxConnectAttempts = 7 };
        EngineStrategyStore store = Store(FilePath, configured);

        IpcEngineStrategyResult saved = store.Set(Choose(strategy.ToString(), store.Get().Revision));
        Assert.Equal(strategy.ToString(), saved.Saved);
        Assert.Equal(other.ToString(), saved.Active);
        Assert.True(saved.RestartRequired);
        Assert.Equal(other, store.EffectiveOptions.Strategy);
        Assert.Equal(new[] { FilePath }, Directory.GetFiles(Path.GetDirectoryName(FilePath)!));

        EngineStrategyStore restarted = Store(FilePath, configured);
        Assert.Equal(strategy, restarted.EffectiveOptions.Strategy);
        Assert.Equal(7, restarted.EffectiveOptions.MaxConnectAttempts); // the other engine settings stay
        Assert.False(restarted.Get().RestartRequired);
        Assert.NotEqual(saved.Revision, restarted.Get().Revision); // VELO-296
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("""{"revision":"r","strategy":"Adaptive"}""")]
    [InlineData("""{"schema":2,"revision":"r","strategy":"Adaptive"}""")]
    [InlineData("""{"schema":1,"strategy":"Adaptive"}""")]
    [InlineData("""{"schema":1,"revision":"r"}""")]
    [InlineData("""{"schema":1,"revision":"r","strategy":3}""")]
    [InlineData("""{"schema":1,"revision":"r","strategy":"3"}""")]
    [InlineData("""{"schema":1,"revision":"r","strategy":"Fastest"}""")]
    public void AnUnusableFile_FallsBackToTheConfiguredStrategy_AndIsBackedUpBeforeTheNextSave(string content)
    {
        WriteFile(content);
        EngineStrategyStore store = Store(FilePath);
        Assert.Equal(LoadBalancingStrategy.LeastConnections, store.EffectiveOptions.Strategy);
        Assert.Null(store.Get().Saved);
        Assert.NotEmpty(store.Get().Detail);
        Assert.Equal(content, File.ReadAllText(FilePath));

        Assert.Empty(store.Set(Choose("Adaptive", store.Get().Revision)).Detail);
        Assert.Equal(content, File.ReadAllText(FilePath + ".bak"));
        Assert.Equal(LoadBalancingStrategy.Adaptive, Store(FilePath).EffectiveOptions.Strategy);
    }

    [Fact]
    public void AnUnreadableFile_IsReported_AndNotReplacedWithoutABackup()
    {
        Directory.CreateDirectory(FilePath); // reading it fails with an access error, and File.Exists says false
        string content = Path.Combine(FilePath, "content");
        File.WriteAllText(content, "keep");

        EngineStrategyStore store = Store(FilePath, files: new SettingsFileOperations
        {
            Replace = (_, _) => Assert.Fail("The settings were replaced without a backup."),
        });
        Assert.Equal(LoadBalancingStrategy.LeastConnections, store.EffectiveOptions.Strategy);
        Assert.NotEmpty(store.Get().Detail);
        Assert.Equal(IpcErrorCode.OperationFailed, Rejected(store, Choose("Adaptive", store.Get().Revision)));
        Assert.NotEmpty(store.Get().Detail);
        Assert.Equal("keep", File.ReadAllText(content));
    }

    [Fact]
    public void ADamagedFileRemovedMeanwhile_DoesNotPreventASave()
    {
        WriteFile("{ not json");
        EngineStrategyStore store = Store(FilePath);
        File.Delete(FilePath);
        store.Set(Choose("Adaptive", store.Get().Revision));
        Assert.Equal("Adaptive", Store(FilePath).Get().Saved);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("write")]
    [InlineData("replace")]
    [InlineData("denied")]
    public void AFailedSave_KeepsTheLastChoice_InMemoryAndOnDisk(string step)
    {
        EngineStrategyStore first = Store(FilePath);
        first.Set(Choose("WeightedByLinkSpeed", first.Get().Revision));
        string before = File.ReadAllText(FilePath);

        var real = new SettingsFileOperations();
        EngineStrategyStore store = Store(FilePath, files: new SettingsFileOperations
        {
            CreateTemporary = path => step switch
            {
                "create" => throw new IOException("disk full"),
                "write" => new FullDisk(path),
                _ => real.CreateTemporary(path),
            },
            Replace = (_, _) => throw (step == "denied" ? new UnauthorizedAccessException() : new IOException("in use")),
        });
        string revision = store.Get().Revision;

        Assert.Equal(IpcErrorCode.OperationFailed, Rejected(store, Choose("Adaptive", revision)));
        Assert.Equal("WeightedByLinkSpeed", store.Get().Saved);
        Assert.Equal(revision, store.Get().Revision);
        Assert.Equal(before, File.ReadAllText(FilePath));
        Assert.Equal(new[] { FilePath }, Directory.GetFiles(Path.GetDirectoryName(FilePath)!)); // no temporary file left
        Assert.Equal(LoadBalancingStrategy.WeightedByLinkSpeed, Store(FilePath).EffectiveOptions.Strategy);
    }

    /// <summary>Writes half of the data, then fails like a full disk.</summary>
    private sealed class FullDisk(string path) : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
    {
        // FileStream sends span writes of a derived class through this overload as well.
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count / 2);
            throw new IOException("disk full");
        }
    }

    // ---- validation ---------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("3")]
    [InlineData("Fastest")]
    [InlineData("RoundRobin, Adaptive")]
    public void AnUnsupportedStrategy_IsRejected(string? strategy)
    {
        EngineStrategyStore store = Store(FilePath);
        Assert.Equal(IpcErrorCode.InvalidParams, Rejected(store, Choose(strategy, store.Get().Revision)));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void AChoiceBasedOnAnOutdatedState_IsAConflict()
    {
        EngineStrategyStore store = Store(FilePath);
        string original = store.Get().Revision;
        store.Set(Choose("adaptive", original)); // names are not case-sensitive

        Assert.Equal(IpcErrorCode.Conflict, Rejected(store, Choose("RoundRobin", original)));
        Assert.Equal(IpcErrorCode.Conflict, Rejected(store, Choose("RoundRobin", null)));
        Assert.Equal("Adaptive", store.Get().Saved);
        Assert.Equal(LoadBalancingStrategy.Adaptive, Store(FilePath).EffectiveOptions.Strategy);
    }

    [Fact]
    public void AnOutdatedRevision_StaysOutdated_WhenTheSameStrategyIsChosenAgain()
    {
        EngineStrategyStore store = Store(FilePath);
        string outdated = store.Set(Choose("RoundRobin", store.Get().Revision)).Revision;
        string between = store.Set(Choose("Adaptive", outdated)).Revision;
        string current = store.Set(Choose("RoundRobin", between)).Revision;

        Assert.Equal(IpcErrorCode.Conflict, Rejected(store, Choose("WeightedByLinkSpeed", outdated)));
        EngineStrategyStore restarted = Store(FilePath);
        Assert.Equal(IpcErrorCode.Conflict, Rejected(restarted, Choose("WeightedByLinkSpeed", outdated)));
        Assert.Equal("RoundRobin", restarted.Get().Saved);
        Assert.Equal(IpcErrorCode.Conflict, Rejected(restarted, Choose("WeightedByLinkSpeed", current)));
    }

    /// <summary>The saved revision outlives a restart, but what a client read before it must not (VELO-296).</summary>
    [Fact]
    public void AChoiceMadeBeforeARestart_IsAConflict_AlthoughTheSavedRevisionIsTheSame()
    {
        EngineStrategyStore first = Store(FilePath);
        string read = first.Set(Choose("RoundRobin", first.Get().Revision)).Revision;
        string file = File.ReadAllText(FilePath);
        string savedRevision = JsonDocument.Parse(file).RootElement.GetProperty("revision").GetString()!;

        EngineStrategyStore restarted = Store(FilePath);
        Assert.Equal(IpcErrorCode.Conflict, Rejected(restarted, Choose("Adaptive", read)));
        Assert.Equal(IpcErrorCode.Conflict, Rejected(restarted, Choose("Adaptive", savedRevision))); // as services before VELO-296 reported it
        Assert.Equal(file, File.ReadAllText(FilePath));
        Assert.EndsWith(savedRevision, restarted.Get().Revision);

        restarted.Set(Choose("Adaptive", restarted.Get().Revision));
        Assert.Equal("Adaptive", Store(FilePath).Get().Saved);
    }

    [Fact]
    public async Task OfSimultaneousChoices_ExactlyOneIsSaved()
    {
        EngineStrategyStore store = Store(FilePath);
        string revision = store.Get().Revision;
        string[] names = { "RoundRobin", "WeightedByLinkSpeed", "Adaptive" };
        string?[] saved = await Task.WhenAll(names.Select(name => Task.Run(() =>
        {
            try { return store.Set(Choose(name, revision)).Saved; }
            catch (SettingsRejectedException ex) when (ex.Code == IpcErrorCode.Conflict) { return null; }
        })));
        string winner = Assert.Single(saved, s => s is not null)!;
        Assert.Equal(winner, Store(FilePath).Get().Saved);
    }

    [Fact]
    public void WithoutASettingsFile_AChoiceIsRefused()
    {
        EngineStrategyStore store = Store(null);
        Assert.False(store.Get().IsPersistent);
        Assert.Equal(IpcErrorCode.OperationFailed, Rejected(store, Choose("Adaptive", store.Get().Revision)));
        Assert.Null(store.Get().Saved);
    }

    [Fact]
    public void TheFileOption_MustBeAnAbsolutePath()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new MultiLANServiceOptions { EngineStrategyFile = "strategy.json" }.Validate());

    // ---- IPC and restarts ---------------------------------------------------------------------

    private static IpcResponse Send(IEngineStrategyControl? control, string method, object? parameters = null)
        => new IpcRequestProcessor(
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            NullLogger.Instance, engineStrategy: control).Process(Request(method, parameters));

    private static IpcRequest Request(string method, object? parameters = null) => new()
    {
        Id = 1, Method = method, Protocol = IpcProtocol.Version,
        Params = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, IpcJson.Options),
    };

    [Fact]
    public void Request_NeedsConsentAndWellFormedParameters()
    {
        EngineStrategyStore store = Store(FilePath);
        string revision = store.Get().Revision;
        Assert.Equal(IpcErrorCode.ConsentRequired, Send(store, IpcMethods.EngineStrategySet, new { strategy = "Adaptive", baseRevision = revision }).Error!.Code);
        Assert.Equal(IpcErrorCode.ConsentRequired, Send(store, IpcMethods.EngineStrategySet).Error!.Code);
        Assert.Equal(IpcErrorCode.InvalidParams, Send(store, IpcMethods.EngineStrategySet, new { strategy = 3, baseRevision = revision, userConsent = true }).Error!.Code);
        Assert.Equal(IpcErrorCode.Conflict, Send(store, IpcMethods.EngineStrategySet, Choose("Adaptive", "old")).Error!.Code);
        Assert.False(File.Exists(FilePath));

        Assert.True(Send(store, IpcMethods.EngineStrategySet, Choose("Adaptive", revision)).Ok);
        Assert.Equal("Adaptive", Send(store, IpcMethods.EngineStrategy).Result!.Value.Deserialize<IpcEngineStrategyResult>(IpcJson.Options)!.Saved);
        Assert.Equal(IpcErrorCode.UnknownMethod, Send(null, IpcMethods.EngineStrategy).Error!.Code);
        Assert.Equal(IpcErrorCode.UnknownMethod, Send(null, IpcMethods.EngineStrategySet).Error!.Code);
    }

    private MultiLANServiceHost Host(string pipe) => new(
        new MultiLANServiceOptions { PipeName = pipe, NicRefreshInterval = TimeSpan.FromHours(1), EngineStrategyFile = FilePath },
        adapterSource: new MutableAdapterSource(),
        pipeFactory: () => TestPipes.CreateServer(pipe));

    [Fact]
    public async Task OverThePipe_AChoiceLeavesTheRunningEngineAlone_AndSurvivesARestart_WithSafeDefaults()
    {
        string pipe = $"vs-{Guid.NewGuid():N}"[..15];
        var transport = new NamedPipeIpcTransport(new IpcServiceConnectionOptions { PipeName = pipe, ConnectTimeout = TimeSpan.FromSeconds(5) });
        async Task<T> Call<T>(string method, object? parameters = null)
        {
            IpcResponse response = await transport.RequestAsync(Request(method, parameters));
            Assert.True(response.Ok, response.Error?.Message);
            return response.Result!.Value.Deserialize<T>(IpcJson.Options)!;
        }

        await using (MultiLANServiceHost host = Host(pipe))
        {
            await host.StartAsync();
            await host.SelectAsync(new IpcNicSelectParams { NicNames = new[] { "ether-a" }, UserConsent = true });
            await host.Proxy.StartAsync(0);

            var before = await Call<IpcEngineStrategyResult>(IpcMethods.EngineStrategy);
            var saved = await Call<IpcEngineStrategyResult>(IpcMethods.EngineStrategySet, Choose("WeightedByLinkSpeed", before.Revision));
            Assert.True(saved.RestartRequired);

            // A rebuild within the same run (NIC change) must not bring the choice in early either.
            await host.SelectAsync(new IpcNicSelectParams { UserConsent = true });
            Assert.Equal("LeastConnections", (await Call<EngineStatistics>(IpcMethods.Statistics)).Strategy);
            Assert.Equal(IpcProxyState.Running, host.Proxy.GetStatus().State);
        }

        await using MultiLANServiceHost restarted = Host(pipe);
        await restarted.StartAsync();
        var active = await Call<IpcEngineStrategyResult>(IpcMethods.EngineStrategy);
        Assert.Equal("WeightedByLinkSpeed", active.Active);
        Assert.False(active.RestartRequired);
        Assert.Equal("WeightedByLinkSpeed", (await Call<EngineStatistics>(IpcMethods.Statistics)).Strategy);

        // Only the strategy is restored: the proxy is off and the NIC selection automatic, as before.
        Assert.Equal(IpcProxyState.Disabled, restarted.Proxy.GetStatus().State);
        Assert.Equal(IpcNicSelectionMode.Auto, restarted.GetSelection().Mode);
    }

    /// <summary>The GUI has not noticed the restart when the user confirms, so only the service can refuse (VELO-296).</summary>
    [Fact]
    public async Task ARestartUnseenByTheGui_DuringItsConfirmation_SavesNothing_UntilTheUserConfirmsAgain()
    {
        EngineStrategyStore earlier = Store(FilePath);
        earlier.Set(Choose("RoundRobin", earlier.Get().Revision));
        string file = File.ReadAllText(FilePath);

        string pipe = $"vs-{Guid.NewGuid():N}"[..15];
        MultiLANServiceHost host = Host(pipe);
        try
        {
            await host.StartAsync();
            await using var connection = new IpcServiceConnection(new IpcServiceConnectionOptions { PipeName = pipe, ConnectTimeout = TimeSpan.FromSeconds(5) });
            int snapshots = 0, snapshotsWhenConfirmed = 0, questions = 0;
            connection.SnapshotChanged += (_, _) => snapshots++;
            using var dashboard = new DashboardViewModel(new MockNicInventory(), connection, new LocalizationManager(AppLanguage.English), confirm: (_, _) =>
            {
                if (++questions > 1) return true;
                int before = snapshots;
                Task.Run(async () =>
                {
                    await host.DisposeAsync();
                    host = Host(pipe);
                    await host.StartAsync();
                }).GetAwaiter().GetResult();
                Assert.Equal(before, snapshots);
                snapshotsWhenConfirmed = snapshots;
                return true;
            });
            await connection.ConnectAsync();
            await connection.RefreshAsync(); // waits for the strategy; connecting does not
            EngineStrategyViewModel vm = dashboard.EngineStrategy;

            vm.SelectedStrategy = "WeightedByLinkSpeed";
            await vm.SaveAsync();
            Assert.Equal(file, File.ReadAllText(FilePath));
            Assert.Contains("the service had restarted", vm.ProblemMessage);
            Assert.Empty(vm.SavedMessage);
            Assert.True(snapshots > snapshotsWhenConfirmed); // the current state was read again
            Assert.Equal("RoundRobin", vm.SelectedStrategy);
            Assert.Equal(1, questions);

            vm.SelectedStrategy = "WeightedByLinkSpeed";
            await vm.SaveAsync();
            Assert.Equal(2, questions);
            Assert.Equal("Saved.", vm.SavedMessage);
            Assert.Equal("WeightedByLinkSpeed", Store(FilePath).Get().Saved);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task ADamagedFile_DoesNotStopTheService()
    {
        WriteFile("{ not json");
        await using MultiLANServiceHost host = Host($"vs-{Guid.NewGuid():N}"[..15]);
        await host.StartAsync();
        Assert.Equal(IpcServiceState.Running, host.State);
    }

    /// <summary>The documented way to choose a strategy until the GUI offers it, run in Windows PowerShell 5.1.</summary>
    [Fact]
    public async Task TheScript_ShowsAndSavesTheStrategy()
    {
        if (!OperatingSystem.IsWindows()) return;

        string pipe = $"vs-{Guid.NewGuid():N}"[..15];
        await using MultiLANServiceHost host = Host(pipe);
        await host.StartAsync();

        (int exitCode, string text) = await RunScript("-PipeName", pipe);
        Assert.True(exitCode == 0, text);
        Assert.Contains("LeastConnections", text);

        (exitCode, text) = await RunScript("-PipeName", pipe, "-Strategy", "Adaptive", "-WhatIf");
        Assert.True(exitCode == 0, text);
        Assert.False(File.Exists(FilePath));

        // Without a user to confirm, nothing is saved.
        (exitCode, text) = await RunScript("-PipeName", pipe, "-Strategy", "Adaptive");
        Assert.True(exitCode == 1, text);
        Assert.False(File.Exists(FilePath));

        (exitCode, text) = await RunScript("-PipeName", pipe, "-Strategy", "Adaptive", "-Confirm:$false");
        Assert.True(exitCode == 0, text);
        Assert.Contains("Adaptive", text);
        Assert.Equal(LoadBalancingStrategy.Adaptive, Store(FilePath).EffectiveOptions.Strategy);
    }

    /// <summary>The service answers after saving, so a lost answer must not be reported as "nothing changed" (exit code 1).</summary>
    [Fact]
    public async Task TheScript_ReportsALostAnswerAsUnknown()
    {
        if (!OperatingSystem.IsWindows()) return;

        string pipe = $"vs-{Guid.NewGuid():N}"[..15];
        EngineStrategyStore store = Store(FilePath);
        async Task ServeAsync()
        {
            foreach (bool answer in new[] { true, false })
            {
                await using NamedPipeServerStream server = TestPipes.CreateServer(pipe);
                await server.WaitForConnectionAsync();
                IpcRequest request = (await IpcFraming.ReadJsonFrameAsync<IpcRequest>(server, IpcProtocol.DefaultMaxRequestBytes))!;
                IpcResponse response = Send(store, request.Method!, request.Params);
                Assert.True(response.Ok, response.Error?.Message);
                if (!answer) continue;
                await IpcFraming.WriteJsonFrameAsync(server, response);
                await IpcFraming.ReadFrameAsync(server, IpcProtocol.DefaultMaxRequestBytes); // until the client has read the answer and closes
            }
        }

        Task serving = ServeAsync();
        (int exitCode, string text) = await RunScript("-PipeName", pipe, "-Strategy", "Adaptive", "-Confirm:$false");
        Assert.True(exitCode == 2, text);
        Assert.Contains($"select-service-strategy.ps1 -PipeName {pipe}", text);
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Adaptive", Store(FilePath).Get().Saved);
    }

    /// <summary>The script only echoes the revision, so its versions before VELO-296 are refused in the same way.</summary>
    [Fact]
    public async Task TheScript_SavesNothing_WhenTheServiceRestartsBeforeTheSave()
    {
        if (!OperatingSystem.IsWindows()) return;

        EngineStrategyStore earlier = Store(FilePath);
        earlier.Set(Choose("RoundRobin", earlier.Get().Revision));
        string file = File.ReadAllText(FilePath);

        string pipe = $"vs-{Guid.NewGuid():N}"[..15];
        async Task ServeAsync()
        {
            for (int request = 0; request < 2; request++)
            {
                EngineStrategyStore store = Store(FilePath); // a new service run for each request
                await using NamedPipeServerStream server = TestPipes.CreateServer(pipe);
                await server.WaitForConnectionAsync();
                IpcRequest received = (await IpcFraming.ReadJsonFrameAsync<IpcRequest>(server, IpcProtocol.DefaultMaxRequestBytes))!;
                await IpcFraming.WriteJsonFrameAsync(server, Send(store, received.Method!, received.Params));
                await IpcFraming.ReadFrameAsync(server, IpcProtocol.DefaultMaxRequestBytes); // until the client closes
            }
        }

        Task serving = ServeAsync();
        (int exitCode, string text) = await RunScript("-PipeName", pipe, "-Strategy", "Adaptive", "-Confirm:$false");
        Assert.True(exitCode == 1, text);
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(file, File.ReadAllText(FilePath));
    }

    private static async Task<(int ExitCode, string Output)> RunScript(params string[] arguments)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MultiLAN.sln"))) root = root.Parent;
        string script = Path.Combine(root!.FullName, "scripts", "select-service-strategy.ps1");

        // -Command, because -File passes "-Confirm:$false" as text.
        var start = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", $"& '{script.Replace("'", "''")}' {string.Join(' ', arguments)}; exit $LASTEXITCODE" })
            start.ArgumentList.Add(argument);
        start.Environment.Remove("PSModulePath"); // set by PowerShell 7 and wrong for 5.1

        using Process process = Process.Start(start)!;
        // On threads of their own: these pipes are synchronous on Windows, so ReadToEndAsync would hold two
        // thread-pool threads for as long as the script runs and starve the tests running in parallel.
        static Task<string> ReadAll(StreamReader reader)
            => Task.Factory.StartNew(reader.ReadToEnd, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<string> output = ReadAll(process.StandardOutput), error = ReadAll(process.StandardError);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await output + await error);
    }
}
