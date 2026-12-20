using System.Net.NetworkInformation;
using MultiLAN.Core.Detection;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Tests for the production change-signal source (VELO-60, docs/adr/0015) driven through
/// its synthetic registrar seam — the OS event itself is never waited on (that would make
/// the suite depend on real network activity). The default (real <c>NetworkChange</c>)
/// wiring is covered by a construct/dispose smoke test only.
/// </summary>
public class SystemNicChangeSignalTests
{
    /// <summary>Synthetic stand-in for the OS event source: records subscription and raises on demand.</summary>
    private sealed class SyntheticSource
    {
        private NetworkAddressChangedEventHandler? _handler;
        public int AddCalls;
        public int RemoveCalls;
        public bool HasSubscriber => _handler is not null;

        public void Add(NetworkAddressChangedEventHandler handler) { AddCalls++; _handler += handler; }
        public void Remove(NetworkAddressChangedEventHandler handler) { RemoveCalls++; _handler -= handler; }
        public void Raise() => _handler?.Invoke(null, EventArgs.Empty);
    }

    [Fact]
    public void SyntheticSource_ForwardsOsNotificationsToChanged()
    {
        var source = new SyntheticSource();
        using var signal = new SystemNicChangeSignal(source.Add, source.Remove);

        int notifications = 0;
        signal.Changed += (_, _) => notifications++;

        source.Raise();
        source.Raise();

        Assert.Equal(2, notifications);
        Assert.Equal(2, signal.OsNotificationCount);
        Assert.Equal(1, source.AddCalls); // subscribed exactly once, at construction
    }

    [Fact]
    public void Dispose_UnsubscribesFromTheSource_AndIsIdempotent()
    {
        var source = new SyntheticSource();
        var signal = new SystemNicChangeSignal(source.Add, source.Remove);

        int notifications = 0;
        signal.Changed += (_, _) => notifications++;

        signal.Dispose();
        signal.Dispose(); // idempotent: the source is unsubscribed only once

        Assert.Equal(1, source.RemoveCalls);
        Assert.False(source.HasSubscriber);

        // A late OS notification (the source raising after unsubscribe) reaches nothing.
        source.Raise();
        Assert.Equal(0, notifications);
    }

    [Fact]
    public void FaultySubscriber_DoesNotEscapeIntoTheOsEventPath()
    {
        var source = new SyntheticSource();
        using var signal = new SystemNicChangeSignal(source.Add, source.Remove);

        signal.Changed += (_, _) => throw new InvalidOperationException("faulty consumer");

        // The exception is contained: the OS event path (and with it the service) survives.
        source.Raise();

        Assert.Equal(1, signal.OsNotificationCount);
    }

    [Fact]
    public void DefaultRegistrar_WiresRealNetworkChange_WithoutThrowing()
    {
        // Smoke test for the production wiring (NetworkChange.NetworkAddressChanged):
        // construct, subscribe, dispose — on every OS this must not throw. Whether the
        // OS ever raises the event is NOT asserted (that would depend on real network
        // activity; the periodic re-detection remains the fallback by design).
        using var signal = new SystemNicChangeSignal();
        int notifications = 0;
        signal.Changed += (_, _) => notifications++;
        signal.Dispose();
        Assert.Equal(0, notifications); // nothing is required to fire for the contract to hold
    }
}
