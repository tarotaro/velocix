using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// A fake <see cref="IServiceConnection"/> that serves sample/design-time data and can push
/// new snapshots on demand. Used by the WPF designer (so the dashboard renders populated),
/// for manual demos, and by unit tests. The sample data is clearly synthetic and is never
/// presented as a measured bandwidth result.
/// </summary>
public sealed class MockServiceConnection : IServiceConnection, IProxyControlConnection, INicSelectionConnection, IAppRulesConnection,
    IEngineStrategyConnection
{
    private ServiceSnapshot _current;

    /// <summary>Names sent through the last <see cref="SelectNicsAsync"/> (test assertion hook).</summary>
    public IReadOnlyList<string>? LastSelectedNames { get; private set; }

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

    /// <summary>In-memory proxy toggle for the designer/demos: flips the snapshot's proxy state; nothing listens.</summary>
    public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default)
    {
        var status = new IpcProxyStatusResult
        {
            State = IpcProxyState.Running,
            Enabled = true,
            Port = port,
            ListenEndPoint = $"127.0.0.1:{port}",
            Detail = "Sample data (mock service) — nothing is listening.",
        };
        Push(WithProxy(status));
        return Task.FromResult(ProxyCommandResult.Ok(status));
    }

    public Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default)
    {
        var status = new IpcProxyStatusResult { State = IpcProxyState.Disabled, Port = _current.Proxy?.Port ?? 0 };
        Push(WithProxy(status));
        return Task.FromResult(ProxyCommandResult.Ok(status));
    }

    private ServiceSnapshot WithProxy(IpcProxyStatusResult proxy) => new()
    {
        Availability = _current.Availability,
        IsAccelerationActive = proxy.State == IpcProxyState.Running,
        Detail = _current.Detail,
        Statistics = _current.Statistics,
        Proxy = proxy,
        ProxyControlSupported = true,
        NicSelection = _current.NicSelection,
        ServiceNics = _current.ServiceNics,
        ProcessUsage = _current.ProcessUsage,
        AppRules = _current.AppRules,
        EngineStrategy = _current.EngineStrategy,
    };

    /// <summary>
    /// In-memory NIC selection (VELO-56): records the requested names and pushes a snapshot
    /// whose reported selection reflects them. Nothing is sent anywhere — designer/demo only.
    /// </summary>
    public Task<NicSelectionCommandResult> SelectNicsAsync(IReadOnlyList<string> nicNames, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nicNames);
        LastSelectedNames = nicNames.ToArray();

        var selection = nicNames.Count == 0
            ? new IpcNicSelection { Mode = IpcNicSelectionMode.Auto }
            : new IpcNicSelection
            {
                Mode = IpcNicSelectionMode.Explicit,
                Names = nicNames.ToArray(),
                ActiveNames = nicNames.ToArray(),
            };

        Push(new ServiceSnapshot
        {
            Availability = _current.Availability,
            IsAccelerationActive = _current.IsAccelerationActive,
            Detail = _current.Detail,
            Statistics = _current.Statistics,
            Proxy = _current.Proxy,
            ProxyControlSupported = _current.ProxyControlSupported,
            NicSelection = selection,
            ServiceNics = _current.ServiceNics,
            ProcessUsage = _current.ProcessUsage,
            AppRules = _current.AppRules,
            EngineStrategy = _current.EngineStrategy,
        });
        return Task.FromResult(NicSelectionCommandResult.Ok(selection));
    }

    /// <summary>When set, the next <see cref="SetAppRulesAsync"/> fails with this reason (test hook).</summary>
    public string? FailAppRulesWith { get; set; }

    /// <summary>Every <see cref="SetAppRulesAsync"/> call, including refused ones (test hook).</summary>
    public List<(string BaseRevision, bool UserConsent)> AppRulesEdits { get; } = new();

    /// <summary>In-memory rules (VELO-103): pushes a snapshot that reports them back.</summary>
    public Task<AppRulesCommandResult> SetAppRulesAsync(
        string baseRevision, IReadOnlyList<AppRouteRule> rules, bool userConsent, CancellationToken cancellationToken = default)
    {
        AppRulesEdits.Add((baseRevision, userConsent));
        if (!userConsent)
            return Task.FromResult(new AppRulesCommandResult(false, IpcErrorCode.ConsentRequired, "No user consent."));
        if (FailAppRulesWith is { } reason)
        {
            FailAppRulesWith = null;
            return Task.FromResult(new AppRulesCommandResult(false, IpcErrorCode.OperationFailed, reason));
        }
        Push(new ServiceSnapshot
        {
            Availability = _current.Availability,
            IsAccelerationActive = _current.IsAccelerationActive,
            Detail = _current.Detail,
            Statistics = _current.Statistics,
            Proxy = _current.Proxy,
            ProxyControlSupported = _current.ProxyControlSupported,
            NicSelection = _current.NicSelection,
            ServiceNics = _current.ServiceNics,
            ProcessUsage = _current.ProcessUsage,
            AppRules = SampleAppRules(rules.ToArray()),
            EngineStrategy = _current.EngineStrategy,
        });
        return Task.FromResult(new AppRulesCommandResult(true, null, null));
    }

    /// <summary>In-memory choice (VELO-295): pushes a snapshot that reports it as saved.</summary>
    public Task<EngineStrategySaveResult> SetEngineStrategyAsync(
        string baseRevision, string strategy, bool userConsent, CancellationToken cancellationToken = default)
    {
        if (!userConsent)
            return Task.FromResult(new EngineStrategySaveResult(EngineStrategySaveOutcome.Refused, "No user consent."));
        if (_current.EngineStrategy?.Revision != baseRevision)
            return Task.FromResult(new EngineStrategySaveResult(EngineStrategySaveOutcome.Conflict, "Outdated revision."));
        Push(new ServiceSnapshot
        {
            Availability = _current.Availability,
            IsAccelerationActive = _current.IsAccelerationActive,
            Detail = _current.Detail,
            Statistics = _current.Statistics,
            Proxy = _current.Proxy,
            ProxyControlSupported = _current.ProxyControlSupported,
            NicSelection = _current.NicSelection,
            ServiceNics = _current.ServiceNics,
            ProcessUsage = _current.ProcessUsage,
            AppRules = _current.AppRules,
            EngineStrategy = SampleStrategy(strategy),
        });
        return Task.FromResult(new EngineStrategySaveResult(EngineStrategySaveOutcome.Saved));
    }

    /// <summary>Nothing to read again: the current snapshot is pushed once more.</summary>
    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        Push(_current);
        return Task.CompletedTask;
    }

    public static IpcEngineStrategyResult SampleStrategy(string? saved) => new()
    {
        Active = "LeastConnections",
        Saved = saved,
        RestartRequired = saved is not null and not "LeastConnections",
        Supported = new[] { "RoundRobin", "WeightedByLinkSpeed", "LeastConnections", "Adaptive" },
        Revision = Guid.NewGuid().ToString("N"),
        IsPersistent = true,
    };

    public static IpcAppRulesResult SampleAppRules(params AppRouteRule[] rules)
        => new() { Rules = rules, Revision = AppRouteRevision.Of(rules), IsPersistent = true };

    /// <summary>A connected snapshot with synthetic per-NIC and total transfer statistics.</summary>
    public static ServiceSnapshot SampleConnected() => new()
    {
        Availability = ServiceAvailability.Connected,
        IsAccelerationActive = true,
        Detail = "Sample data (mock service)",
        Statistics = SampleStatistics(),
        Proxy = new IpcProxyStatusResult
        {
            State = IpcProxyState.Running,
            Enabled = true,
            Port = 18080,
            ListenEndPoint = "127.0.0.1:18080",
            Accepted = 10,
            Active = 8,
            Accelerated = 9,
            Direct = 1,
        },
        ProxyControlSupported = true,
        NicSelection = new IpcNicSelection { Mode = IpcNicSelectionMode.Auto },
        AppRules = SampleAppRules(),
        EngineStrategy = SampleStrategy(saved: null),
        ServiceNics = new[]
        {
            new IpcNicInfo { Name = "Ethernet (Killer E3100G 2.5G)", Description = "Sample NIC", IsCandidate = true, HealthState = MultiLAN.Core.Health.NicHealthState.Available },
            new IpcNicInfo { Name = "Ethernet 2 (USB 2.5GbE)", Description = "Sample NIC", IsCandidate = true, HealthState = MultiLAN.Core.Health.NicHealthState.Available },
        },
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
                AverageTcpRtt = TimeSpan.FromMilliseconds(1.2),
                TcpRttSamples = 5,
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
                AverageTcpRtt = TimeSpan.FromMilliseconds(2.1),
                TcpRttSamples = 4,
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
            AverageTcpRtt = TimeSpan.FromMilliseconds(1.6),
            TcpRttSamples = 9,
            Failures = Array.Empty<ConnectionFailureInfo>(),
        };
    }
}
