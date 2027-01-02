using Xunit;
using Xunit.Abstractions;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-330: verifies the failure-timeline diagnostics themselves with synthetic data —
/// the timeline is emitted on failure (assertion failures included), the original failure is
/// preserved unchanged, the event cap bounds the output, the dump never throws (even when the
/// output channel itself is broken), and successful tests stay silent. No product code, pipes
/// or network are involved; these tests must pass on every platform and every run.
/// </summary>
public sealed class FailureTimelineTests
{
    /// <summary>Captures what a test would see on the xUnit output.</summary>
    private sealed class CapturingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = new();
        public void WriteLine(string message) => Lines.Add(message);
        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }

    /// <summary>Rejects every write — the dump must survive a broken diagnostics channel.</summary>
    private sealed class ThrowingOutput : ITestOutputHelper
    {
        public void WriteLine(string message) => throw new InvalidOperationException("output is broken");
        public void WriteLine(string format, params object[] args) => throw new InvalidOperationException("output is broken");
    }

    [Fact]
    public async Task Failure_DumpsObservedEvents_ThreadPoolMetrics_AndPreservesTheOriginalException()
    {
        CapturingOutput output = new();
        InvalidOperationException original = new("synthetic pipe-connect stall");
        Exception? thrown = await Record.ExceptionAsync(() => FailureTimeline.RunTrackedAsync(
            output, "synthetic", async timeline =>
            {
                timeline.Mark("phase", "before the stall");
                await timeline.TrackAsync("pipe-connect", "vanishing#0 ConnectAsync (client timeout 10000ms)", async () =>
                {
                    await Task.Delay(1);
                    throw original;
                });
            }));

        Assert.Same(original, thrown); // the original failure is preserved unchanged
        string dump = string.Join(Environment.NewLine, output.Lines);
        Assert.Contains("VELO-330 failure timeline: synthetic", dump);
        Assert.Contains("pipe-connect", dump);
        Assert.Contains("System.InvalidOperationException", dump);
        Assert.Contains("synthetic pipe-connect stall", dump);
        Assert.Contains("threadpool", dump); // ThreadPool metrics recorded
        Assert.Contains("pendingWorkItems=", dump); // queue length
        Assert.Contains("workerThreads=", dump); // worker count
        Assert.Contains("interpretation hints (inference, NOT conclusions)", dump); // observed vs inferred
        Assert.Matches(@"\[\s*\d+ ms\]", dump); // elapsed-time alignment
    }

    [Fact]
    public async Task AssertionFailure_InsideTheBody_IsAlsoDumped_AndRethrownUnchanged()
    {
        CapturingOutput output = new();
        Exception? thrown = await Record.ExceptionAsync(() => FailureTimeline.RunTrackedAsync(
            output, "synthetic-assert", async timeline =>
            {
                timeline.Mark("phase", "about to fail an assertion");
                Assert.Fail("synthetic assertion failure");
            }));

        Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(thrown); // Assert.Fail throws FailException : XunitException
        Assert.Contains("synthetic assertion failure", thrown!.Message);
        string dump = string.Join(Environment.NewLine, output.Lines);
        Assert.Contains("VELO-330 failure timeline: synthetic-assert", dump);
        Assert.Contains("synthetic assertion failure", dump);
        Assert.Contains("Xunit.Sdk.FailException", dump);
    }

    [Fact]
    public void Events_AreCapped_AndTheDiscardCountIsReported()
    {
        CapturingOutput output = new();
        FailureTimeline timeline = new(output, "cap-test"); // the constructor records one "start" event
        for (int i = 0; i < FailureTimeline.MaxEvents + 50; i++)
            timeline.Mark("flood", $"event {i}");
        timeline.Dump(null);

        string dump = string.Join(Environment.NewLine, output.Lines);
        // 1 "start" event + (MaxEvents + 50) marks: MaxEvents kept, 51 discarded.
        Assert.Contains($"event cap reached: {FailureTimeline.MaxEvents} kept, 51 further events discarded", dump);
        Assert.Contains("event 126", dump); // last kept event (start occupies slot 0)
        Assert.DoesNotContain("event 127", dump); // first discarded event
    }

    [Fact]
    public async Task Dump_NeverThrows_EvenWhenTheOutputHelperFails()
    {
        InvalidOperationException original = new("the real failure");
        Exception? thrown = await Record.ExceptionAsync(() => FailureTimeline.RunTrackedAsync(
            new ThrowingOutput(), "broken-output", async timeline =>
            {
                timeline.Mark("phase", "before");
                throw original;
            }));

        Assert.Same(original, thrown); // a broken diagnostics channel must not mask the failure
    }

    [Fact]
    public async Task Success_StaysSilent()
    {
        CapturingOutput output = new();
        await FailureTimeline.RunTrackedAsync(output, "success-test", async timeline =>
        {
            await timeline.TrackAsync("phase", "ok", () => Task.CompletedTask);
        });
        Assert.Empty(output.Lines); // diagnostics are failure-only; green runs stay clean
    }
}