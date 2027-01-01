using System.Text.Json;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// The balancing strategy on the dashboard (VELO-295), through the real IPC connection and a fake service.
/// </summary>
public sealed class EngineStrategyViewModelTests : IAsyncDisposable
{
    private const string Least = "LeastConnections";
    private const string Weighted = "WeightedByLinkSpeed";
    private const string RoundRobin = "RoundRobin";

    private readonly LocalizationManager _loc = new(AppLanguage.English);
    private readonly FakeService _service = new();
    private readonly IpcServiceConnection _connection;
    private readonly List<string> _questions = new();
    private Func<bool> _answer = () => true;
    private DashboardViewModel? _dashboard;

    public EngineStrategyViewModelTests() => _connection = new IpcServiceConnection(transport: _service);

    public async ValueTask DisposeAsync()
    {
        _dashboard?.Dispose();
        await _connection.DisposeAsync();
    }

    private async Task<EngineStrategyViewModel> ConnectAsync()
    {
        _dashboard = new DashboardViewModel(new MockNicInventory(), _connection, _loc, confirm: (_, message) =>
        {
            _questions.Add(message);
            return _answer();
        });
        await _connection.ConnectAsync();
        return _dashboard.EngineStrategy;
    }

    [Fact]
    public async Task Initially_ShowsCurrentAndSaved_AndOffersOnlyWhatTheServiceSupports()
    {
        _service.Supported = new[] { RoundRobin, Least, "Future" };
        _service.Saved = RoundRobin;
        EngineStrategyViewModel vm = await ConnectAsync();

        Assert.Equal("Fewest connections (LeastConnections)", vm.ActiveText);
        Assert.Equal("In turn (RoundRobin)", vm.NextStartText);
        Assert.Contains("must be restarted", vm.RestartText);
        Assert.Equal(new[] { "In turn (RoundRobin)", "Fewest connections (LeastConnections)", "Future" }, vm.Options.Select(o => o.Label));
        Assert.Equal(RoundRobin, vm.SelectedStrategy);
        Assert.True(vm.CanChoose);
        Assert.False(vm.CanSave); // already saved
        Assert.Empty(vm.UnavailableText + vm.NoticeText + vm.SavedMessage + vm.ProblemMessage);

        vm.SelectedStrategy = Weighted; // not offered by this service
        Assert.False(vm.CanSave);
    }

    [Fact]
    public async Task WithoutASavedChoice_TheCurrentStrategyCanBeSavedToo()
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        Assert.StartsWith("Nothing saved", vm.NextStartText);
        Assert.Equal(Least, vm.SelectedStrategy);
        Assert.True(vm.CanSave);

        await vm.SaveAsync();
        Assert.Equal(Least, _service.Saved);
        Assert.Empty(vm.RestartText); // in use already
        Assert.False(vm.CanSave);
    }

    [Fact]
    public async Task Choosing_SendsNothing_AndSavingAsksFirst_AndKeepsTheCurrentStrategy()
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        string revision = _service.Revision;

        vm.SelectedStrategy = Weighted;
        await _connection.RefreshAsync();
        Assert.Equal(Weighted, vm.SelectedStrategy); // polling keeps the draft
        Assert.Empty(_service.Saves);

        _answer = () => false;
        vm.SaveCommand.Execute(null);
        Assert.Contains("By link speed", Assert.Single(_questions));
        Assert.Empty(_service.Saves);
        Assert.Equal("Saving was cancelled.", vm.ProblemMessage);

        _answer = () => true;
        vm.SaveCommand.Execute(null);
        IpcEngineStrategySetParams sent = Assert.Single(_service.Saves);
        Assert.Equal((revision, Weighted, true), (sent.BaseRevision, sent.Strategy, sent.UserConsent));
        Assert.Equal("Saved.", vm.SavedMessage);
        Assert.Empty(vm.ProblemMessage);
        Assert.StartsWith("Fewest connections", vm.ActiveText);
        Assert.Equal(Least, _dashboard!.StrategyText);
        Assert.StartsWith("By link speed", vm.NextStartText);
        Assert.Contains("must be restarted", vm.RestartText);

        _service.Restart();
        await _connection.RefreshAsync();
        Assert.StartsWith("By link speed", vm.ActiveText);
        Assert.Empty(vm.RestartText + vm.SavedMessage);
    }

    [Fact]
    public async Task WithoutAWayToAsk_NothingIsSent()
    {
        using var dashboard = new DashboardViewModel(new MockNicInventory(), _connection, _loc);
        await _connection.ConnectAsync();
        dashboard.EngineStrategy.SelectedStrategy = Weighted;
        await dashboard.EngineStrategy.SaveAsync();
        Assert.Empty(_service.Saves);
        Assert.StartsWith("Nothing was saved", dashboard.EngineStrategy.ProblemMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the change is even seen while the dialog is open: consent still covers the old state only
    public async Task Conflict_ShowsTheCurrentValue_AndIsNotRetried(bool seenInDialog)
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        _answer = () =>
        {
            _service.SaveElsewhere(RoundRobin);
            if (seenInDialog) _connection.RefreshAsync().GetAwaiter().GetResult();
            return true;
        };
        await vm.SaveAsync();

        Assert.Single(_service.Saves);
        Assert.Equal(RoundRobin, _service.Saved);
        Assert.StartsWith("In turn", vm.NextStartText);
        Assert.Equal(RoundRobin, vm.SelectedStrategy);
        Assert.Contains("changed elsewhere", vm.ProblemMessage);
        Assert.Empty(vm.SavedMessage);

        _answer = () => true;
        vm.SelectedStrategy = Weighted; // the user decides again
        await vm.SaveAsync();
        Assert.Equal(Weighted, _service.Saved);
    }

    [Fact]
    public async Task ChangeElsewhere_ReplacesTheDraft_AndSaysSo()
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        _service.SaveElsewhere(RoundRobin);
        await _connection.RefreshAsync();
        Assert.Equal(RoundRobin, vm.SelectedStrategy);
        Assert.Contains("has changed", vm.ProblemMessage);
        Assert.False(vm.CanSave);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task UnknownResult_IsNotCalledSaved_AndCanBeCheckedByReloading(bool reallySaved, bool internalError)
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        _service.OnSave = (request, save) =>
        {
            if (reallySaved) save();
            _service.IsDown = true;
            return internalError ? IpcResponse.Failure(request.Id, IpcErrorCode.InternalError, "broken") : throw new TimeoutException("no answer");
        };
        await vm.SaveAsync();
        Assert.Contains("not known whether", vm.ProblemMessage);
        Assert.Empty(vm.SavedMessage);
        Assert.Equal("—", vm.NextStartText);
        Assert.False(vm.CanSave);

        await vm.ReloadAsync();
        Assert.Contains("not known whether", vm.ProblemMessage); // still not known

        _service.IsDown = false;
        vm.ReloadCommand.Execute(null);
        Assert.Empty(vm.ProblemMessage + vm.SavedMessage);
        Assert.StartsWith(reallySaved ? "By link speed" : "Nothing saved", vm.NextStartText);
        Assert.Single(_service.Saves); // never sent again
    }

    [Fact]
    public async Task UnknownResult_StaysVisible_WhenTheServiceAnswersAgainAtOnce()
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        _service.OnSave = (_, save) => { save(); throw new IOException("pipe closed"); };
        await vm.SaveAsync();
        Assert.StartsWith("By link speed", vm.NextStartText);
        Assert.Contains("not known whether", vm.ProblemMessage);
        Assert.Empty(vm.SavedMessage);
    }

    [Fact]
    public async Task RefusedSave_ShowsTheReason_AndKeepsTheDraft()
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        _service.OnSave = (request, _) => IpcResponse.Failure(request.Id, IpcErrorCode.OperationFailed, "disk full");
        await vm.SaveAsync();
        Assert.Equal("Could not save the strategy: OperationFailed: disk full", vm.ProblemMessage);
        Assert.Equal(Weighted, vm.SelectedStrategy);
        Assert.StartsWith("Nothing saved", vm.NextStartText);
        Assert.True(vm.CanSave);
    }

    [Fact]
    public async Task OlderService_IsExplained_AskedOncePerRun_AndPickedUpAfterAnUpdate()
    {
        _service.KnowsStrategy = false;
        EngineStrategyViewModel vm = await ConnectAsync();
        await _connection.RefreshAsync();
        await _connection.RefreshAsync();
        Assert.Equal(1, _service.StrategyReads);
        Assert.Equal(ServiceAvailability.Connected, _connection.Current.Availability);
        Assert.StartsWith("The connected service cannot save", vm.UnavailableText);
        Assert.Empty(vm.Options);
        vm.SelectedStrategy = Weighted;
        Assert.False(vm.CanChoose || vm.CanSave || vm.SaveCommand.CanExecute(null));

        _service.KnowsStrategy = true;
        _service.Restart();
        await _connection.RefreshAsync();
        Assert.Empty(vm.UnavailableText);
        Assert.Equal(4, vm.Options.Count);
        Assert.Equal(Least, vm.SelectedStrategy); // nothing left of the earlier choice
    }

    [Fact]
    public async Task ServiceWithoutASettingsFile_CannotSave()
    {
        _service.IsPersistent = false;
        EngineStrategyViewModel vm = await ConnectAsync();
        Assert.Contains("no settings file", vm.NoticeText);
        Assert.StartsWith("Fewest connections", vm.ActiveText);
        vm.SelectedStrategy = Weighted;
        Assert.False(vm.CanChoose || vm.CanSave);
    }

    [Fact]
    public async Task UnreadableFile_IsShown_AndCanBeReplaced()
    {
        _service.Detail = "why";
        EngineStrategyViewModel vm = await ConnectAsync();
        Assert.EndsWith(".bak: why", vm.NoticeText);
        Assert.True(vm.CanSave);
    }

    [Fact]
    public async Task Disconnected_NothingCanBeSaved_UntilTheServiceReportsItsStrategyAgain()
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;

        _service.IsDown = true;
        await _connection.RefreshAsync();
        Assert.StartsWith("Connect to the service", vm.UnavailableText);
        Assert.Equal(("—", "—"), (vm.ActiveText, vm.NextStartText)); // nothing stale
        Assert.Empty(vm.Options);
        Assert.False(vm.CanChoose || vm.CanSave);
        await vm.SaveAsync();
        Assert.Empty(_questions);

        _service.IsDown = false;
        await _connection.RefreshAsync();
        Assert.Empty(vm.UnavailableText);
        Assert.Equal(Least, vm.SelectedStrategy);
        Assert.Equal(4, vm.Options.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a restarted service reports the same saved revision, so it would accept the dropped choice
    public async Task Disconnected_WhileAsking_NothingIsSent(bool reconnected)
    {
        _service.Saved = RoundRobin;
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        string revision = _service.Revision;
        _answer = () =>
        {
            _service.IsDown = true;
            _connection.RefreshAsync().GetAwaiter().GetResult();
            if (!reconnected) return true;
            _service.IsDown = false;
            _service.Restart();
            _connection.RefreshAsync().GetAwaiter().GetResult();
            return true;
        };
        await vm.SaveAsync();
        Assert.Empty(_service.Saves);
        Assert.Contains("became unavailable", vm.ProblemMessage);
        if (!reconnected) return;

        Assert.Equal(revision, _service.Revision);
        Assert.Equal(RoundRobin, vm.SelectedStrategy);
        _answer = () => true;
        vm.SelectedStrategy = Weighted; // a new choice and a new confirmation are needed, and enough
        await vm.SaveAsync();
        Assert.Equal(Weighted, _service.Saved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // then the uptime reveals the restart
    public async Task RestartBetweenTwoPolls_DropsTheChoice_AndTheOpenConfirmation(bool reportsProcess)
    {
        _service.ReportsProcess = reportsProcess;
        _service.Saved = RoundRobin;
        EngineStrategyViewModel vm = await ConnectAsync();
        string revision = _service.Revision;
        vm.SelectedStrategy = Weighted;
        _answer = () =>
        {
            _service.Restart();
            _connection.RefreshAsync().GetAwaiter().GetResult(); // never seen as disconnected
            return true;
        };
        await vm.SaveAsync();
        Assert.Empty(_service.Saves);
        Assert.Equal(revision, _service.Revision);
        Assert.Contains("the service restarted", vm.ProblemMessage);
        Assert.Equal(RoundRobin, vm.SelectedStrategy);

        vm.SelectedStrategy = Weighted;
        await _connection.RefreshAsync(); // the service has now been up for a while
        Assert.Equal(Weighted, vm.SelectedStrategy);
        _service.Restart();
        await _connection.RefreshAsync(); // the same without a dialog
        Assert.Equal(RoundRobin, vm.SelectedStrategy);
        Assert.Contains("has restarted", vm.ProblemMessage);

        _answer = () => true;
        vm.SelectedStrategy = Weighted;
        await vm.SaveAsync();
        Assert.Equal(Weighted, _service.Saved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStrategyRead_KeepsTheRestOfTheDashboard_AndOnlyDisablesSaving(bool fromTheStart)
    {
        if (fromTheStart) _service.StrategyFailure = new TimeoutException("too slow");
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        _service.StrategyFailure = new TimeoutException("too slow");
        await _connection.RefreshAsync();

        Assert.Equal(ServiceAvailability.Connected, _connection.Current.Availability);
        Assert.NotNull(_connection.Current.ServiceNics);
        Assert.True(_dashboard!.IsServiceConnected);
        Assert.Equal(Least, _dashboard.StrategyText);
        Assert.StartsWith("The balancing strategy could not be read", vm.UnavailableText);
        Assert.EndsWith("too slow", vm.UnavailableText);
        Assert.False(vm.CanChoose || vm.CanSave);

        _service.StrategyFailure = null;
        await _connection.RefreshAsync();
        Assert.Empty(vm.UnavailableText);
        Assert.True(vm.CanChoose);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // services before VELO-103 do not report their process
    public async Task OlderService_IsAskedOnce_EvenByOverlappingReads(bool reportsProcess)
    {
        _service.KnowsStrategy = false;
        _service.ReportsProcess = reportsProcess;
        _service.StrategyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<EngineStrategyViewModel> connect = ConnectAsync();
        Task reload = _connection.RefreshAsync();
        Assert.Equal(2, _service.StatisticsReads); // both have come as far as the strategy
        Assert.True(connect.IsCompletedSuccessfully); // connecting does not wait for the strategy
        Assert.False(reload.IsCompleted);

        _service.StrategyGate.SetResult();
        EngineStrategyViewModel vm = await connect;
        await reload.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, _service.StrategyReads);
        Assert.StartsWith("The connected service cannot save", vm.UnavailableText);
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the strategy is known already, and stays usable
    public async Task SlowStrategyRead_HoldsUpNeitherTheDashboard_NorTheNextPolls(bool knownBefore)
    {
        TaskCompletionSource gate = NewGate();
        if (!knownBefore) _service.StrategyGate = gate;
        EngineStrategyViewModel vm = await ConnectAsync();
        _service.StrategyGate = gate;
        int readsBefore = knownBefore ? 1 : 0;

        var seen = new System.Collections.Concurrent.ConcurrentQueue<ServiceSnapshot>();
        _connection.SnapshotChanged += (_, snapshot) => seen.Enqueue(snapshot);
        _connection.StartPolling(TimeSpan.FromMilliseconds(10));
        await Until(() => seen.Count >= 5);

        ServiceSnapshot[] polled = seen.ToArray(); // polling goes on, so look at one fixed set
        Assert.All(polled, s => Assert.Equal(ServiceAvailability.Connected, s.Availability));
        Assert.All(polled, s => Assert.NotNull(s.ServiceNics));
        Assert.Equal(polled.Length, polled.Select(s => s.ServiceUptimeSeconds).Distinct().Count());
        Assert.Equal(polled.Length, polled.Select(s => s.Statistics).Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.Equal(readsBefore + 1, _service.StrategyReads); // one request, however many polls
        Assert.Equal(knownBefore, vm.CanChoose);
        Assert.Equal(knownBefore, vm.CanSave);
        if (!knownBefore) Assert.StartsWith("Reading the balancing strategy", vm.UnavailableText);

        _service.StrategyGate = null;
        gate.SetResult();
        await Until(() => vm.CanSave && _service.StrategyReads > readsBefore + 1); // and it is polled again
        Assert.Empty(vm.UnavailableText);
    }

    [Fact]
    public async Task LateStrategy_IsAddedToTheSameReading()
    {
        TaskCompletionSource gate = _service.StrategyGate = NewGate();
        EngineStrategyViewModel vm = await ConnectAsync();
        ServiceSnapshot before = _connection.Current;
        Assert.True(before.IsEngineStrategyPending);

        gate.SetResult();
        await Until(() => vm.CanSave);
        ServiceSnapshot after = _connection.Current;
        Assert.Same(before.Statistics, after.Statistics);
        Assert.Equal(before.MonotonicTime, after.MonotonicTime); // not a new measuring point for the graph
        Assert.False(after.IsEngineStrategyPending);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)] // only the connection is lost and made again
    public async Task AnswerFromBeforeARestartOrReconnect_IsIgnored(bool restart, bool reportsProcess)
    {
        _service.ReportsProcess = reportsProcess;
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        TaskCompletionSource oldGate = _service.StrategyGate = NewGate();
        Task oldRefresh = _connection.RefreshAsync(); // its answer still says that nothing is saved
        Assert.True(vm.CanSave);

        TaskCompletionSource newGate = _service.StrategyGate = NewGate();
        _service.SaveElsewhere(RoundRobin);
        if (restart)
        {
            _service.Restart();
        }
        else
        {
            _service.IsDown = true;
            await _connection.RefreshAsync();
            _service.IsDown = false;
        }
        Task newRefresh = _connection.RefreshAsync();
        Assert.Equal("—", vm.ActiveText); // nothing of the earlier state, and it cannot be saved
        Assert.False(vm.CanChoose || vm.CanSave);
        if (restart) Assert.Contains("has restarted", vm.ProblemMessage);

        oldGate.SetResult();
        await Task.Delay(50);
        Assert.Equal("—", vm.ActiveText);
        Assert.False(vm.CanChoose || vm.CanSave);

        newGate.SetResult();
        await Task.WhenAll(oldRefresh, newRefresh).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("In turn", vm.NextStartText);
        Assert.Equal(RoundRobin, vm.SelectedStrategy);
        Assert.True(vm.CanChoose);
        Assert.False(vm.CanSave); // already saved
        vm.SelectedStrategy = Weighted;
        Assert.True(vm.CanSave);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stopping_GivesUpTheStrategyRead(bool dispose)
    {
        TaskCompletionSource gate = _service.StrategyGate = NewGate();
        EngineStrategyViewModel vm = await ConnectAsync();
        _connection.StartPolling(TimeSpan.FromMilliseconds(10));
        await Until(() => _service.StatisticsReads > 2);
        Assert.False(_service.StrategyToken.IsCancellationRequested);

        if (dispose) await _connection.DisposeAsync();
        else await _connection.StopPollingAsync();
        Assert.True(_service.StrategyToken.IsCancellationRequested);

        ServiceSnapshot last = _connection.Current;
        gate.SetResult();
        await Task.Delay(50);
        Assert.Same(last, _connection.Current);
        Assert.False(vm.CanSave);
        Assert.Equal(1, _service.StrategyReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // it has not come as far as the strategy
    public async Task Stopping_AlsoEndsARefreshUnderWay_WithoutAskingAgain(bool beforeTheStrategy)
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        TaskCompletionSource gate = NewGate();
        if (beforeTheStrategy) _service.Delay = method => method == IpcMethods.Nics ? gate.Task : Task.CompletedTask;
        else _service.StrategyGate = gate;
        int reads = _service.StrategyReads + (beforeTheStrategy ? 0 : 1);
        Task refresh = _connection.RefreshAsync();
        Assert.Equal(reads, _service.StrategyReads);
        _service.SaveElsewhere(RoundRobin); // would be shown by another read

        await _connection.StopPollingAsync();
        if (beforeTheStrategy) gate.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        ServiceSnapshot last = _connection.Current;
        gate.TrySetResult();
        await Task.Delay(50);
        Assert.Equal(reads, _service.StrategyReads);
        Assert.Same(last, _connection.Current);
        Assert.StartsWith("Nothing saved", vm.NextStartText);

        _service.StrategyGate = null;
        await _connection.RefreshAsync(); // a new request works as before
        Assert.StartsWith("In turn", vm.NextStartText);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task UptimesReadInAnotherOrder_AreNotARestart(bool knowsStrategy, bool reportsProcess)
    {
        _service.KnowsStrategy = knowsStrategy;
        _service.ReportsProcess = reportsProcess;
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        int reads = _service.StrategyReads;

        // The status request of the first refresh is delayed; the second one gets its status, then waits for the NICs.
        TaskCompletionSource firstStatus = NewGate(), secondNics = NewGate();
        _service.Delay = method => method == IpcMethods.Status ? firstStatus.Task : Task.CompletedTask;
        Task first = _connection.RefreshAsync();
        _service.Delay = method => method == IpcMethods.Nics ? secondNics.Task : Task.CompletedTask;
        Task second = _connection.RefreshAsync();
        _service.Delay = null;
        firstStatus.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        long? uptime = _connection.Current.ServiceUptimeSeconds;

        TaskCompletionSource strategy = _service.StrategyGate = NewGate();
        secondNics.SetResult();
        await Until(() => _connection.Current.ServiceUptimeSeconds < uptime); // published in the other order
        Assert.Equal(knowsStrategy, vm.CanSave); // still known while the next answer is awaited
        Assert.Equal(knowsStrategy ? Weighted : null, vm.SelectedStrategy);
        Assert.Empty(vm.ProblemMessage);

        strategy.SetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(knowsStrategy ? Weighted : null, vm.SelectedStrategy);
        if (!knowsStrategy) Assert.Equal(reads, _service.StrategyReads); // an older service is not asked again
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReloadAndSave_DoNotSettleForAnAnswerRequestedEarlier(bool save)
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        TaskCompletionSource gate = _service.StrategyGate = NewGate();
        _connection.StartPolling(TimeSpan.FromMilliseconds(10));
        await Until(() => _service.StrategyReads == 2); // a poll has read the old state; its answer is on the way
        await _connection.SelectNicsAsync(Array.Empty<string>()).WaitAsync(TimeSpan.FromSeconds(10)); // does not wait for it
        _service.StrategyGate = null;

        if (save)
        {
            vm.SelectedStrategy = Weighted;
            await vm.SaveAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("Saved.", vm.SavedMessage);
        }
        else
        {
            _service.SaveElsewhere(Weighted);
            await vm.ReloadAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.StartsWith("By link speed", vm.NextStartText);

        gate.SetResult();
        await Task.Delay(50);
        Assert.StartsWith("By link speed", vm.NextStartText);
    }

    [Fact]
    public async Task Options_AreReplacedOnlyWhenTheyChange_AndTheChoiceSurvivesALanguageChange()
    {
        EngineStrategyViewModel vm = await ConnectAsync();
        vm.SelectedStrategy = Weighted;
        IReadOnlyList<EngineStrategyOption> options = vm.Options;
        await _connection.RefreshAsync();
        Assert.Same(options, vm.Options); // an open drop-down stays open

        var seen = new List<string?>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.Options)) vm.SelectedStrategy = null; // as a WPF selector does
            if (e.PropertyName == nameof(vm.SelectedStrategy)) seen.Add(vm.SelectedStrategy);
        };
        _loc.Language = AppLanguage.Japanese;
        Assert.Equal("リンク速度比 (WeightedByLinkSpeed)", vm.Options.Single(o => o.Name == Weighted).Label);
        Assert.Equal(Weighted, vm.SelectedStrategy);
        Assert.Equal(new[] { null, Weighted }, seen.Take(2)); // makes the selector show the choice again
    }

    /// <summary>
    /// Answers like a service with a strategy store; its state changes only through the members below. Like a service
    /// older than VELO-296, it keeps its revision over a restart, so the GUI's own checks are what is tested here.
    /// </summary>
    private sealed class FakeService : IIpcTransport
    {
        private int _processId = 1;
        private long _uptime = 100;

        public string Active { get; private set; } = Least;
        public string? Saved { get; set; }
        public string Revision { get; private set; } = "r0";
        public string[] Supported { get; set; } = { RoundRobin, Weighted, Least, "Adaptive" };
        public string Detail { get; set; } = string.Empty;
        public bool IsPersistent { get; set; } = true;
        public bool KnowsStrategy { get; set; } = true;
        public bool IsDown { get; set; }
        public bool ReportsProcess { get; set; } = true;

        /// <summary>Makes only the reading of the strategy fail.</summary>
        public Exception? StrategyFailure { get; set; }

        /// <summary>When set, the strategy is answered only after this has completed.</summary>
        public TaskCompletionSource? StrategyGate { get; set; }

        /// <summary>When set, a request for the given method reaches the service only after the returned task.</summary>
        public Func<string, Task>? Delay { get; set; }

        /// <summary>Of the latest request for the strategy. The gate ignores it, like an answer already on its way.</summary>
        public CancellationToken StrategyToken { get; private set; }

        public int StatisticsReads { get; private set; }

        public int StrategyReads { get; private set; }
        public List<IpcEngineStrategySetParams> Saves { get; } = new();

        /// <summary>Replaces the normal answer to a save; the action carries the save out.</summary>
        public Func<IpcRequest, Action, IpcResponse>? OnSave { get; set; }

        public void SaveElsewhere(string strategy) => (Saved, Revision) = (strategy, Revision + "+");

        public void Restart()
        {
            _processId++;
            _uptime = 0;
            Active = Saved ?? Active;
        }

        public async Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default)
        {
            if (Delay is { } delay) await delay(request.Method);
            if (IsDown) throw new TimeoutException("not running");
            if (request.Method == IpcMethods.EngineStrategy) StrategyToken = cancellationToken;
            IpcResponse response = Answer(request);
            if (request.Method == IpcMethods.EngineStrategy && StrategyGate is { } gate) await gate.Task;
            return response;
        }

        private IpcResponse Answer(IpcRequest request)
        {
            switch (request.Method)
            {
                case IpcMethods.Status:
                    return IpcResponse.Success(request.Id, new IpcStatusResult
                    {
                        State = IpcServiceState.Running, Version = "1", UptimeSeconds = _uptime++, AccelerationActive = false, CandidateNicCount = 2,
                        Process = !ReportsProcess ? null : new IpcProcessUsage { ProcessId = _processId, CpuTimeMilliseconds = 0, ClockMilliseconds = 0, ProcessorCount = 1, WorkingSetBytes = 1 },
                    });
                case IpcMethods.Nics:
                    return IpcResponse.Success(request.Id, new IpcNicListResult { Nics = Array.Empty<IpcNicInfo>() });
                case IpcMethods.Statistics:
                    StatisticsReads++;
                    return IpcResponse.Success(request.Id, MockServiceConnection.SampleStatistics());
                case IpcMethods.EngineStrategy:
                    StrategyReads++;
                    if (StrategyFailure is { } failure) throw failure;
                    if (KnowsStrategy) return State(request);
                    break;
                case IpcMethods.EngineStrategySet when KnowsStrategy:
                    IpcEngineStrategySetParams parameters = request.Params!.Value.Deserialize<IpcEngineStrategySetParams>(IpcJson.Options)!;
                    Saves.Add(parameters);
                    if (OnSave is { } answer) return answer(request, () => SaveElsewhere(parameters.Strategy!));
                    if (parameters.BaseRevision != Revision) return IpcResponse.Failure(request.Id, IpcErrorCode.Conflict, "outdated");
                    SaveElsewhere(parameters.Strategy!);
                    return State(request);
            }
            return IpcResponse.Failure(request.Id, IpcErrorCode.UnknownMethod, "unknown");
        }

        private IpcResponse State(IpcRequest request) => IpcResponse.Success(request.Id, new IpcEngineStrategyResult
        {
            Active = Active, Saved = Saved, RestartRequired = Saved is not null && Saved != Active, Supported = Supported,
            Revision = Revision, IsPersistent = IsPersistent, Detail = Detail,
        });
    }
}
