using System.Net;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Pure, deterministic tests for <see cref="AdaptiveNicBalancer"/> driven by synthetic
/// observations — no sockets. Covers normalization, EWMA smoothing, hysteresis, bounded
/// exploration, health gating, missing-value priors, the all-unhealthy fallback and
/// determinism.
/// </summary>
public class AdaptiveNicBalancerTests
{
    private static NicBinding Nic(string name) => new(name, IPAddress.Loopback, 0);
    private static readonly NicBinding A = Nic("NIC-A");
    private static readonly NicBinding B = Nic("NIC-B");
    private static readonly NicBinding C = Nic("NIC-C");

    private static int Index(IReadOnlyList<NicBinding> nics, NicBinding pick)
    {
        for (int i = 0; i < nics.Count; i++)
            if (nics[i].NicName == pick.NicName) return i;
        throw new InvalidOperationException("unknown NIC");
    }

    private static AdaptiveNicScore Score(AdaptiveNicBalancer bal, string name, int[]? active = null) =>
        bal.Snapshot(active).Single(s => s.NicName == name);

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Constructor_RejectsNonFiniteOptions(double value)
    {
        void Reject(AdaptiveBalancerOptions options) =>
            Assert.Throws<ArgumentOutOfRangeException>("options", () => new AdaptiveNicBalancer(new[] { A }, options));

        Reject(new() { SmoothingFactor = value });
        Reject(new() { HysteresisMargin = value });
        Reject(new() { UnhealthySuccessThreshold = value });
        Reject(new() { WeightHeadroom = value });
        Reject(new() { WeightThroughput = value });
        Reject(new() { WeightLatency = value });
        Reject(new() { WeightSuccess = value });
    }

    [Fact]
    public void Constructor_RejectsOverflowingWeightSum()
    {
        var options = new AdaptiveBalancerOptions { WeightHeadroom = double.MaxValue, WeightSuccess = double.MaxValue };
        Assert.Throws<ArgumentOutOfRangeException>("options", () => new AdaptiveNicBalancer(new[] { A }, options));
    }

    [Theory]
    [InlineData(double.Epsilon, 0)]
    [InlineData(1, 1)]
    public void Constructor_AcceptsBoundaryValues(double smoothing, double threshold)
    {
        var options = new AdaptiveBalancerOptions
        {
            SmoothingFactor = smoothing,
            UnhealthySuccessThreshold = threshold,
            HysteresisMargin = 0,
            WeightHeadroom = double.MaxValue,
            WeightThroughput = 0,
            WeightLatency = 0,
            WeightSuccess = 0
        };
        var bal = new AdaptiveNicBalancer(new[] { A, B }, options);

        Assert.Equal(B, bal.Select(new[] { 1, 0 }));
    }

    [Fact]
    public void LinkSpeedRefresh_UpdatesRelativeLoadAndKeepsFeedback()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { ExplorationInterval = 0, HysteresisMargin = 0 });
        bal.RecordThroughput(B, 1000);
        bal.UpdateLinkSpeeds(new Dictionary<string, long> { [B.NicName] = 2_500_000_000 });
        Assert.Equal(1, Score(bal, A.NicName).LinkSpeedWeight);
        Assert.Equal(2_500_000_000, Score(bal, B.NicName).LinkSpeedWeight);
        Assert.Equal(B, bal.Select(new[] { 1, 1 }));
        Assert.Equal(1000, Score(bal, B.NicName).SmoothedThroughputBytesPerSecond);
    }

    [Fact]
    public void ColdStart_WithNoObservations_IsDeterministicAndReturnsAnic()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B });
        // No observations, no active load: every signal falls back to its prior, scores
        // tie, argmax breaks ties on the lowest index.
        Assert.Equal("NIC-A", bal.Select(new[] { 0, 0 }).NicName);
    }

    [Fact]
    public void Select_WeightedByHeadroom_FavoursFasterLinkWhenSpreadingLoad()
    {
        var speeds = new Dictionary<string, long> { ["NIC-A"] = 10_000_000_000, ["NIC-B"] = 2_500_000_000 };
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { ExplorationInterval = 0, HysteresisMargin = 0 }, speeds);

        var nics = new[] { A, B };
        var active = new int[2];
        for (int i = 0; i < 50; i++)
        {
            NicBinding pick = bal.Select(active);
            active[Index(nics, pick)]++;
        }

        Assert.Equal(50, active[0] + active[1]);
        // Greedy least-relative-load selection converges to the 10G:2.5G = 4:1 split.
        Assert.InRange(active[0], 37, 43);
        Assert.True(active[0] > active[1] * 2);
    }

    [Fact]
    public void RecordThroughput_SmoothsWithEwma()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { SmoothingFactor = 0.3 });

        bal.RecordThroughput(A, 1000);           // first sample seeds the EWMA
        bal.RecordThroughput(A, 2000);           // 0.3*2000 + 0.7*1000 = 1300

        Assert.Equal(1300, Score(bal, "NIC-A").SmoothedThroughputBytesPerSecond!.Value, 6);
        Assert.Null(Score(bal, "NIC-B").SmoothedThroughputBytesPerSecond);
    }

    [Fact]
    public void RecordConnectResult_SmoothsLatencyAndSuccessRatio()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { SmoothingFactor = 0.3 });

        bal.RecordConnectResult(A, success: true, TimeSpan.FromMilliseconds(100));
        bal.RecordConnectResult(A, success: true, TimeSpan.FromMilliseconds(200)); // lat EWMA 130

        AdaptiveNicScore a = Score(bal, "NIC-A");
        Assert.Equal(130, a.SmoothedConnectLatencyMs!.Value, 6);
        Assert.Equal(1.0, a.SmoothedSuccessRatio!.Value, 6);
        Assert.Equal(2, a.ConnectResults);

        bal.RecordConnectResult(A, success: false, null); // success EWMA 0.3*0 + 0.7*1.0 = 0.7
        Assert.Equal(0.7, Score(bal, "NIC-A").SmoothedSuccessRatio!.Value, 6);
    }

    [Fact]
    public void Score_NormalizesSignalsAcrossNics()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B });
        bal.RecordThroughput(A, 1000);
        bal.RecordThroughput(B, 500);
        bal.RecordConnectResult(A, true, null);
        bal.RecordConnectResult(B, true, null);

        AdaptiveNicScore a = Score(bal, "NIC-A");
        AdaptiveNicScore b = Score(bal, "NIC-B");

        // headroom 1 (no load), latency prior 0.5 both, success 1 both; throughput A=1.0 B=0.5.
        // A: .35*1 + .25*1 + .15*.5 + .25*1 = 0.925 ; B: .35 + .25*.5 + .075 + .25 = 0.8
        Assert.Equal(0.925, a.Score, 6);
        Assert.Equal(0.8, b.Score, 6);
        Assert.InRange(a.Score, 0, 1);
        Assert.InRange(b.Score, 0, 1);
    }

    [Fact]
    public void UnhealthyNic_IsExcludedUntilAllUnhealthy_ThenDeterministicFallback()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { ExplorationInterval = 0, MinSamplesForHealth = 3, UnhealthySuccessThreshold = 0.2 });

        for (int i = 0; i < 3; i++) bal.RecordConnectResult(A, success: false, null); // A success EWMA -> 0

        Assert.False(Score(bal, "NIC-A").Healthy);
        Assert.True(Score(bal, "NIC-B").Healthy);
        Assert.Equal("NIC-B", bal.Select(new[] { 0, 0 }).NicName); // unhealthy A excluded

        for (int i = 0; i < 3; i++) bal.RecordConnectResult(B, success: false, null); // now both unhealthy
        Assert.False(Score(bal, "NIC-B").Healthy);

        // All unhealthy -> never starve: deterministic least-active (ties -> lowest index).
        Assert.Equal("NIC-A", bal.Select(new[] { 0, 0 }).NicName);
        Assert.Equal("NIC-B", bal.Select(new[] { 5, 0 }).NicName);
    }

    [Fact]
    public void SingleEarlyFailure_DoesNotSidelineNic()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { MinSamplesForHealth = 3 });
        bal.RecordConnectResult(A, success: false, null); // only one result, below MinSamplesForHealth
        Assert.True(Score(bal, "NIC-A").Healthy);
    }

    [Fact]
    public void Hysteresis_KeepsIncumbentUntilChallengerBeatsMargin()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { ExplorationInterval = 0, HysteresisMargin = 0.05 });
        var active = new int[2];

        Assert.Equal("NIC-A", bal.Select(active).NicName); // tie -> A becomes incumbent

        // B just ahead: score diff = 0.25*(1 - 800/1000) = 0.05 == margin -> stay on A.
        bal.RecordThroughput(A, 800);
        bal.RecordThroughput(B, 1000);
        Assert.Equal("NIC-A", bal.Select(active).NicName);

        // B clearly ahead: diff = 0.25*(1 - 800/1300) ≈ 0.096 > margin -> switch to B.
        bal.RecordThroughput(B, 2000); // EWMA 0.3*2000 + 0.7*1000 = 1300
        Assert.Equal("NIC-B", bal.Select(active).NicName);
    }

    [Fact]
    public void Exploration_RetriesLeastSampledNicOnInterval()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { ExplorationInterval = 2, HysteresisMargin = 0 });

        // Make A the clear score winner, but keep B healthy (no failures).
        bal.RecordThroughput(A, 1000);
        bal.RecordConnectResult(A, true, null);

        var active = new int[2];
        var picks = new List<string>();
        for (int i = 0; i < 4; i++) picks.Add(bal.Select(active).NicName);

        // Every 2nd selection explores the least-sampled NIC, so B is not starved.
        Assert.Equal(new[] { "NIC-A", "NIC-B", "NIC-A", "NIC-B" }, picks);
    }

    [Fact]
    public void Select_IsDeterministicForIdenticalInputs()
    {
        static List<string> Run()
        {
            var speeds = new Dictionary<string, long> { ["NIC-A"] = 10_000_000_000, ["NIC-B"] = 2_500_000_000, ["NIC-C"] = 1_000_000_000 };
            var bal = new AdaptiveNicBalancer(new[] { A, B, C }, new AdaptiveBalancerOptions { ExplorationInterval = 3 }, speeds);
            var nics = new[] { A, B, C };
            var active = new int[3];
            var picks = new List<string>();
            for (int i = 0; i < 30; i++)
            {
                if (i % 5 == 0) bal.RecordConnectResult(nics[i % 3], i % 2 == 0, TimeSpan.FromMilliseconds(10 + i));
                if (i % 4 == 0) bal.RecordThroughput(nics[i % 3], 1000 + i);
                NicBinding pick = bal.Select(active);
                active[Index(nics, pick)]++;
                picks.Add(pick.NicName);
            }
            return picks;
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Select_ExcludesTriedNics_AndCyclesWhenAllTried()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B },
            new AdaptiveBalancerOptions { ExplorationInterval = 0 });

        Assert.Equal("NIC-B", bal.Select(new[] { 0, 0 }, new[] { A }).NicName);
        // Every NIC tried -> cycle rather than return nothing (a retry still gets a NIC).
        NicBinding cycled = bal.Select(new[] { 0, 0 }, new[] { A, B });
        Assert.Contains(cycled.NicName, new[] { "NIC-A", "NIC-B" });
    }

    [Fact]
    public void InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentException>(() => new AdaptiveNicBalancer(Array.Empty<NicBinding>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveNicBalancer(new[] { A },
            new AdaptiveBalancerOptions { SmoothingFactor = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveNicBalancer(new[] { A },
            new AdaptiveBalancerOptions { SmoothingFactor = 1.5 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveNicBalancer(new[] { A },
            new AdaptiveBalancerOptions { ExplorationInterval = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveNicBalancer(new[] { A },
            new AdaptiveBalancerOptions { UnhealthySuccessThreshold = 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveNicBalancer(new[] { A },
            new AdaptiveBalancerOptions { WeightHeadroom = 0, WeightThroughput = 0, WeightLatency = 0, WeightSuccess = 0 }));

        var bal = new AdaptiveNicBalancer(new[] { A, B });
        Assert.Throws<ArgumentException>(() => bal.Select(new[] { 0 })); // wrong length
    }

    [Fact]
    public void RecordThroughput_IgnoresNonFiniteAndNegativeSamples()
    {
        var bal = new AdaptiveNicBalancer(new[] { A, B });
        bal.RecordThroughput(A, double.NaN);
        bal.RecordThroughput(A, double.PositiveInfinity);
        bal.RecordThroughput(A, -5);
        Assert.Null(Score(bal, "NIC-A").SmoothedThroughputBytesPerSecond); // all rejected
    }
}
