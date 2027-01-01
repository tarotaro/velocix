using MultiLAN.Core.Balancing;

namespace MultiLAN.Core.Engine;

/// <summary>
/// Tuning for <see cref="ConnectionEngine"/>. All values are validated when the
/// engine is constructed.
/// </summary>
public sealed record EngineOptions
{
    /// <summary>Per-attempt TCP connect timeout passed to the connector.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Total connect attempts per connection (minimum 1). Every retry prefers a NIC
    /// that has not been tried for this connection yet; once every NIC has been tried,
    /// further attempts cycle over all NICs (covers single-NIC hosts and transient
    /// failures). An established connection is never migrated to another NIC
    /// mid-stream (docs/adr/0003).
    /// </summary>
    public int MaxConnectAttempts { get; init; } = 3;

    /// <summary>
    /// Optional per-operation timeout for send/receive; null (default) = no timeout.
    /// A timeout fails the operation with <see cref="TimeoutException"/> and terminates
    /// the connection, because socket state after a cancelled overlapped operation is
    /// not reliable.
    /// </summary>
    public TimeSpan? OperationTimeout { get; init; }

    /// <summary>
    /// NIC selection strategy for new connections. Defaults to the dynamic
    /// LeastConnections policy (ROADMAP M2: deterministic policies are the default,
    /// Adaptive stays opt-in). The default is unchanged by the Adaptive feature.
    /// </summary>
    public LoadBalancingStrategy Strategy { get; init; } = LoadBalancingStrategy.LeastConnections;

    /// <summary>
    /// Tuning for the <see cref="LoadBalancingStrategy.Adaptive"/> balancer. Ignored by
    /// every other strategy; null (default) uses <see cref="AdaptiveBalancerOptions"/>
    /// defaults.
    /// </summary>
    public AdaptiveBalancerOptions? Adaptive { get; init; }
}
