namespace MultiLAN.Core.Balancing;

/// <summary>
/// Tuning for <see cref="AdaptiveNicBalancer"/>. Defaults are chosen to prefer stability
/// over reactivity (a NIC accelerator should not reshuffle new connections on every jitter
/// sample). All values are validated by the balancer constructor.
/// </summary>
public sealed class AdaptiveBalancerOptions
{
    /// <summary>
    /// EWMA weight in (0, 1] applied to each new observation (higher = more reactive, less
    /// smoothed). The smoothed value is <c>alpha*sample + (1-alpha)*previous</c>; this is
    /// sample-count based (no wall clock), so smoothing is deterministic and testable.
    /// </summary>
    public double SmoothingFactor { get; init; } = 0.3;

    /// <summary>
    /// Minimum score advantage a challenger NIC must have over the incumbent (the last
    /// selected NIC) before selection moves away from it. Damps oscillation when two NICs
    /// score almost equally. Scores are normalized to [0, 1], so this is an absolute margin
    /// on that scale.
    /// </summary>
    public double HysteresisMargin { get; init; } = 0.05;

    /// <summary>
    /// Every Nth selection ignores the score and picks the least-sampled healthy NIC, so a
    /// recovering or under-observed NIC keeps receiving probe traffic and is never starved.
    /// 0 disables exploration.
    /// </summary>
    public int ExplorationInterval { get; init; } = 8;

    /// <summary>
    /// A NIC is only eligible to be judged unhealthy once it has at least this many connect
    /// results, so a single early failure cannot sideline a NIC.
    /// </summary>
    public int MinSamplesForHealth { get; init; } = 3;

    /// <summary>
    /// Smoothed connect-success ratio below which a NIC (with enough samples) is treated as
    /// unhealthy and excluded — unless every candidate is unhealthy, in which case selection
    /// falls back to a deterministic least-active choice so connections are never starved.
    /// </summary>
    public double UnhealthySuccessThreshold { get; init; } = 0.2;

    // Composite-score weights (need not sum to 1; the score is normalized by their sum).
    // Each underlying signal is normalized to [0, 1] where 1 is best.

    /// <summary>Weight of available capacity (least relative load, scaled by link speed).</summary>
    public double WeightHeadroom { get; init; } = 0.35;

    /// <summary>Weight of recent per-NIC throughput (higher is better).</summary>
    public double WeightThroughput { get; init; } = 0.25;

    /// <summary>Weight of connect latency (lower is better).</summary>
    public double WeightLatency { get; init; } = 0.15;

    /// <summary>Weight of the smoothed connect-success ratio.</summary>
    public double WeightSuccess { get; init; } = 0.25;
}
