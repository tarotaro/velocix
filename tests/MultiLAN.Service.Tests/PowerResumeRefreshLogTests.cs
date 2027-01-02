using System.Globalization;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-323: a completed re-detection that answered a power notification is logged even when
/// the NICs are unchanged, and nothing else ever produces that line. Synthetic signals only;
/// whether Windows delivers the notification stays a real-machine item (runbook §10).
/// </summary>
public class PowerResumeRefreshLogTests
{
    private const string Completed = "NIC re-detection completed";
    private const string Failed = "NIC detection failed";
    private const string Changed = "NIC inventory changed (event)";

    private sealed class ManualSignal : IPowerResumeSignal, INicChangeSignal
    {
        public event EventHandler? Resumed;
        public event EventHandler? Changed;
        public void RaiseResumed() => Resumed?.Invoke(this, EventArgs.Empty);
        public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Lets a test hold one enumeration open, so later notifications must coalesce.</summary>
    private sealed class GatedSource(MutableAdapterSource inner) : INetworkAdapterSource
    {
        private int _calls;
        public volatile ManualResetEventSlim? Gate;
        public int Calls => Volatile.Read(ref _calls);

        public IReadOnlyList<AdapterDescriptor> GetAdapters()
        {
            Interlocked.Increment(ref _calls);
            if (Gate is { } gate) Assert.True(gate.Wait(TimeSpan.FromSeconds(30)));
            return inner.GetAdapters();
        }
    }

    private readonly CapturingLoggerFactory _logs = new();
    private readonly MutableAdapterSource _adapters = new();
    private readonly GatedSource _source;
    private readonly ManualSignal _signal = new();
    private readonly ManualTimeProvider _time = new();

    public PowerResumeRefreshLogTests() => _source = new GatedSource(_adapters);

    private async Task<MultiLANServiceHost> StartAsync(TimeSpan? interval = null)
    {
        string pipe = $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}";
        var host = new MultiLANServiceHost(
            new MultiLANServiceOptions { PipeName = pipe, NicRefreshInterval = interval ?? TimeSpan.FromHours(1) },
            _logs, _source, pipeFactory: () => TestPipes.CreateServer(pipe), timeProvider: _time,
            nicChangeSignal: _signal, powerResumeSignal: _signal);
        await host.StartAsync();
        return host;
    }

    private static async Task WaitUntilAsync(string what, Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private Task WaitForLogAsync(string fragment, int count = 1)
        => WaitUntilAsync($"{count} x '{fragment}'", () => _logs.WithMessageContaining(fragment).Count >= count);

    [Fact]
    public async Task UnchangedNics_AreStillLogged_WithTriggerAndTime()
    {
        await using MultiLANServiceHost host = await StartAsync();

        _signal.RaiseResumed();
        await WaitForLogAsync(Completed);
        await host.StopAsync(); // waits for the drain: nothing can be logged afterwards

        CapturedLogEntry entry = Assert.Single(_logs.WithMessageContaining(Completed));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("power resume or display state notification", entry.Message, StringComparison.Ordinal);
        Assert.Equal(1, entry.Properties["NotificationCount"]);
        Assert.Equal(_time.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture), entry.Properties["FirstNotifiedAtUtc"]);
        Assert.InRange(Assert.IsType<long>(entry.Properties["ElapsedMs"]), 0, 15_000);
        Assert.Equal(false, entry.Properties["BindingsChanged"]);
        Assert.Empty(_logs.WithMessageContaining(Changed));
    }

    [Fact]
    public async Task ChangedNics_LogTheExistingLineAndTheCompletion()
    {
        await using MultiLANServiceHost host = await StartAsync();

        _adapters.SetOperationalStatus("ether-b", OperationalStatus.Down);
        _signal.RaiseResumed();
        await WaitForLogAsync(Completed);
        await host.StopAsync();

        Assert.Equal(true, Assert.Single(_logs.WithMessageContaining(Completed)).Properties["BindingsChanged"]);
        Assert.Single(_logs.WithMessageContaining(Changed));
    }

    [Fact]
    public async Task FailedDetection_IsNotLoggedAsCompleted_NorCreditedToALaterRefresh()
    {
        await using MultiLANServiceHost host = await StartAsync();

        _adapters.FailNextGetAdapters = true;
        _signal.RaiseResumed();
        await WaitForLogAsync(Failed);
        _adapters.FailNextGetAdapters = false;

        host.RefreshNow();
        int calls = _source.Calls;
        _signal.RaiseChanged();
        await WaitUntilAsync("the NIC-change refresh", () => _source.Calls > calls);
        await host.StopAsync();

        Assert.Contains("(event)", Assert.Single(_logs.WithMessageContaining(Failed)).Message, StringComparison.Ordinal);
        Assert.Empty(_logs.WithMessageContaining(Completed));
    }

    [Fact]
    public async Task StartPeriodicManualAndNicChangeRefreshes_AreNotLogged()
    {
        await using MultiLANServiceHost host = await StartAsync(TimeSpan.FromSeconds(1));
        int calls = _source.Calls;
        await WaitUntilAsync("a periodic refresh", () => _source.Calls > calls);

        host.RefreshNow();
        _adapters.SetOperationalStatus("ether-b", OperationalStatus.Down);
        _signal.RaiseChanged();
        await WaitForLogAsync("NIC inventory changed");
        await host.StopAsync();

        Assert.Empty(_logs.WithMessageContaining(Completed));
    }

    [Fact]
    public async Task NotificationsDuringARefresh_CoalesceIntoOneMoreLine()
    {
        await using MultiLANServiceHost host = await StartAsync();
        int calls = _source.Calls;
        using var gate = new ManualResetEventSlim();
        _source.Gate = gate;

        _signal.RaiseChanged(); // this refresh began before the resume: it must not be credited
        await WaitUntilAsync("the NIC-change refresh to be in flight", () => _source.Calls == calls + 1);
        string firstNotified = _time.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        _signal.RaiseResumed();
        _time.Advance(TimeSpan.FromSeconds(5));
        _signal.RaiseResumed();
        _signal.RaiseChanged();
        _signal.RaiseResumed();
        gate.Set();

        await WaitForLogAsync(Completed);
        await host.StopAsync();

        CapturedLogEntry entry = Assert.Single(_logs.WithMessageContaining(Completed));
        Assert.Equal(3, entry.Properties["NotificationCount"]);
        Assert.Equal(firstNotified, entry.Properties["FirstNotifiedAtUtc"]);
        Assert.Equal(calls + 2, _source.Calls);
    }
}
