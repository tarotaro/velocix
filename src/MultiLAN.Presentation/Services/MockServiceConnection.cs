using MultiLAN.Core.Engine;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// A fake <see cref="IServiceConnection"/> that serves sample/design-time data and can push
/// new snapshots on demand. Used by the WPF designer (so the dashboard renders populated),
/// for manual demos, and by unit tests. The sample data is clearly synthetic and is never
/// presented as a measured bandwidth result.
/// </summary>
public sealed class MockServiceConnection : IServiceConnection
{
    private ServiceSnapshot _current;

    public MockServiceConnection(ServiceSnapshot? initial = null)
        => _current = initial ?? SampleConnected();

    public ServiceSnapshot Current => _current;

    public event EventHandler<ServiceSnapshot>? SnapshotChanged;

    /// <summary>Replaces the current snapshot and notifies subscribers.</summary>
    public void Push(ServiceSnapshot snapshot)
    {
        _current = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        SnapshotChanged?.Invoke(this, _current);
    }

    /// <summary>A connected snapshot with synthetic per-NIC and total transfer statistics.</summary>
    public static ServiceSnapshot SampleConnected() => new()
    {
        Availability = ServiceAvailability.Connected,
        IsAccelerationActive = true,
        Detail = "Sample data (mock service)",
        Statistics = SampleStatistics(),
    };

    /// <summary>Synthetic <see cref="EngineStatistics"/> for two NICs; sample only, not measured.</summary>
    public static EngineStatistics SampleStatistics()
    {
        var perNic = new List<NicStatistics>
        {
            new()
            {
                NicName = "Ethernet (Killer E3100G 2.5G)",
                LocalAddress = "192.168.1.20",
                InterfaceIndex = 12,
                ConnectionsEstablished = 4,
                ConnectionsClosed = 1,
                ConnectionsFailed = 0,
                ConnectionsCancelled = 0,
                ConnectAttempts = 5,
                BytesSent = 734_003_200,
                BytesReceived = 12_582_912,
                AverageConnectLatency = TimeSpan.FromMilliseconds(3.2),
                MaxConnectLatency = TimeSpan.FromMilliseconds(8.0),
            },
            new()
            {
                NicName = "Ethernet 2 (USB 2.5GbE)",
                LocalAddress = "192.168.1.21",
                InterfaceIndex = 18,
                ConnectionsEstablished = 4,
                ConnectionsClosed = 0,
                ConnectionsFailed = 1,
                ConnectionsCancelled = 0,
                ConnectAttempts = 6,
                BytesSent = 702_545_920,
                BytesReceived = 10_485_760,
                AverageConnectLatency = TimeSpan.FromMilliseconds(3.6),
                MaxConnectLatency = TimeSpan.FromMilliseconds(9.1),
            },
        };

        return new EngineStatistics
        {
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            Strategy = "LeastConnections",
            PerNic = perNic,
            TotalConnections = 10,
            Pending = 0,
            Established = 8,
            Closed = 1,
            Failed = 1,
            Cancelled = 0,
            TotalBytesSent = perNic.Sum(n => n.BytesSent),
            TotalBytesReceived = perNic.Sum(n => n.BytesReceived),
            AverageConnectLatency = TimeSpan.FromMilliseconds(3.4),
            MaxConnectLatency = TimeSpan.FromMilliseconds(9.1),
            Failures = Array.Empty<ConnectionFailureInfo>(),
        };
    }
}
