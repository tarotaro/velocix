namespace MultiLAN.Service.Tests;

/// <summary>
/// Deterministic <see cref="TimeProvider"/> for health-state tests: time only moves when
/// the test says so, so cooldowns and rejoin gating are verified without sleeps or
/// wall-clock races. (Same helper as in MultiLAN.Core.Tests — test projects are not
/// referenced by each other.)
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public ManualTimeProvider(DateTimeOffset? start = null)
    {
        _now = start ?? new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;

    public void Set(DateTimeOffset value) => _now = value;
}
