namespace MultiLAN.Core.Health;

/// <summary>
/// Tuning for <see cref="NicHealthTracker"/>. All values are validated when the tracker
/// is constructed. Defaults are deliberately conservative: a NIC must fail several
/// consecutive connects before it is excluded, and a stopped NIC must wait out a cooldown
/// before it may probe its way back in.
/// </summary>
public sealed class NicHealthOptions
{
    /// <summary>
    /// Consecutive connect failures that move a NIC from <see cref="NicHealthState.Available"/>
    /// to <see cref="NicHealthState.Degraded"/> (minimum 1). A success resets the streak.
    /// </summary>
    public int DegradedFailureThreshold { get; init; } = 3;

    /// <summary>
    /// Consecutive connect failures that move a NIC to <see cref="NicHealthState.Stopped"/>
    /// (minimum 1). Must be at least <see cref="DegradedFailureThreshold"/> so the
    /// transitions stay monotonic (Degraded is always passable before Stopped).
    /// </summary>
    public int StoppedFailureThreshold { get; init; } = 5;

    /// <summary>
    /// Minimum time a NIC stays in a non-selectable state — <see cref="NicHealthState.Stopped"/>
    /// or <see cref="NicHealthState.Degraded"/> — before it may re-enter as
    /// <see cref="NicHealthState.Revalidating"/> (must be positive). This is the flap
    /// hysteresis: a NIC that flaps link down/up for a short time does not immediately
    /// rejoin, and a degraded NIC does not probe before the window elapses. Each failed
    /// probe (or repeated stop/failure) escalates the effective cooldown by
    /// <see cref="FlapBackoffFactor"/> up to <see cref="MaxRejoinCooldown"/>.
    /// </summary>
    public TimeSpan RejoinCooldown { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound of the escalated cooldown (must be >= <see cref="RejoinCooldown"/>).</summary>
    public TimeSpan MaxRejoinCooldown { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Multiplicative cooldown escalation per failed probe cycle (must be >= 1; 1 disables
    /// escalation). Reset to 1 when a NIC rejoins through a successful probe.
    /// </summary>
    public double FlapBackoffFactor { get; init; } = 2.0;

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> on invalid values.</summary>
    public NicHealthOptions Validate()
    {
        if (DegradedFailureThreshold < 1)
            throw new ArgumentOutOfRangeException(nameof(DegradedFailureThreshold), "DegradedFailureThreshold must be >= 1.");
        if (StoppedFailureThreshold < 1)
            throw new ArgumentOutOfRangeException(nameof(StoppedFailureThreshold), "StoppedFailureThreshold must be >= 1.");
        if (StoppedFailureThreshold < DegradedFailureThreshold)
            throw new ArgumentOutOfRangeException(nameof(StoppedFailureThreshold),
                "StoppedFailureThreshold must be >= DegradedFailureThreshold.");
        if (RejoinCooldown <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RejoinCooldown), "RejoinCooldown must be positive.");
        if (MaxRejoinCooldown < RejoinCooldown)
            throw new ArgumentOutOfRangeException(nameof(MaxRejoinCooldown), "MaxRejoinCooldown must be >= RejoinCooldown.");
        if (double.IsNaN(FlapBackoffFactor) || double.IsInfinity(FlapBackoffFactor) || FlapBackoffFactor < 1.0)
            throw new ArgumentOutOfRangeException(nameof(FlapBackoffFactor), "FlapBackoffFactor must be finite and >= 1.");
        return this;
    }
}
