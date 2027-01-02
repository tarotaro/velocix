using System.Text.RegularExpressions;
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
        Assert.Contains("System.InvalidOperationException", dump); // the exception TYPE is recorded
        Assert.DoesNotContain("synthetic pipe-connect stall", dump); // the free-form message is withheld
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
        Assert.DoesNotContain("synthetic assertion failure", dump); // the free-form message is withheld
        Assert.Contains("Xunit.Sdk.FailException", dump); // the exception TYPE is recorded
    }

    /// <summary>
    /// VELO-330 review guard: free-form exception messages must never reach the timeline on any
    /// recording path (void TrackAsync, generic TrackAsync, or the Dump failure line) — only the
    /// exception TYPE is recorded. The original exception is still rethrown unchanged, so the
    /// message remains visible on the exception object (i.e. in the test result), just not in the
    /// diagnostics dump.
    /// </summary>
    [Fact]
    public async Task FreeFormExceptionMessages_NeverReachTheTimeline_OnlyExceptionTypeNamesAre()
    {
        CapturingOutput output = new();
        const string secret = "SENTINEL-SECRET-MUST-NOT-LEAK";
        InvalidOperationException invalidOp = new($"{secret}: invalid operation");
        ArgumentException argument = new($"{secret}: bad argument");
        TimeoutException timeout = new($"{secret}: timed out");

        Exception? thrown = await Record.ExceptionAsync(() => FailureTimeline.RunTrackedAsync(
            output, "sentinel", async timeline =>
            {
                // Path 1: void TrackAsync records the exception and rethrows it.
                Exception? voidPath = await Record.ExceptionAsync(async () =>
                {
                    await timeline.TrackAsync("ipc", "void-request", () => Task.FromException(invalidOp));
                });
                Assert.Same(invalidOp, voidPath);

                // Path 2: generic TrackAsync records the exception and rethrows it.
                Exception? typedPath = await Record.ExceptionAsync(async () =>
                {
                    await timeline.TrackAsync<string>("ipc", "typed-request", () => Task.FromException<string>(argument));
                });
                Assert.Same(argument, typedPath);

                // Path 3: the body throws directly — RunTrackedAsync's catch records the failure line.
                throw timeout;
            }));

        Assert.Same(timeout, thrown); // the original failure is preserved unchanged
        Assert.Contains(secret, thrown!.Message); // the message stays on the exception object (test result), not in the dump
        string dump = string.Join(Environment.NewLine, output.Lines);
        Assert.DoesNotContain(secret, dump); // no free-form message leaks from any of the three paths
        Assert.Contains("System.InvalidOperationException", dump); // TYPE recorded (void TrackAsync path)
        Assert.Contains("System.ArgumentException", dump); // TYPE recorded (generic TrackAsync path)
        Assert.Contains("System.TimeoutException", dump); // TYPE recorded (Dump failure line)
        Assert.Contains("message not recorded", dump); // TrackAsync exception lines state the withholding
        Assert.Contains("message intentionally not recorded", dump); // Dump failure line states the withholding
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

    /// <summary>
    /// VELO-330 review guard: the failure timeline must carry only fixed operation names, defined
    /// states / error codes, numeric counters, elapsed times and exception TYPE names — never
    /// free-form values (exception messages, response error bodies, snapshot detail text, revision
    /// values). This test scans the instrumented sources so a regression that re-interpolates a
    /// free-form value into a timeline recording fails here instead of leaking into CI diagnostics.
    ///
    /// Scope (a regression guard, not a proof):
    ///  - R1: every line containing a recording token (Mark / TrackAsync / ThreadPoolSnapshot /
    ///    stateAtTimeout / SafeHealthOf / Dump) must not interpolate a forbidden source in a
    ///    {..} hole.
    ///  - R2: every catch (Exception ..) block body must not interpolate a forbidden source in a
    ///    {..} hole — diagnostic catches record exception TYPE names only.
    /// Fixed literal text (e.g. "base revision captured (value withheld...)") is not a hole and is
    /// allowed; assertion messages that surface the original failure are outside these rules.
    /// </summary>
    [Fact]
    public void InstrumentedSources_NeverInterpolateFreeFormValuesIntoRecordedDiagnostics()
    {
        string sourceDir = FindTestSourceDirectory();
        string[] scanFiles = { "FailureTimeline.cs", "AppRulesTests.cs", "MultiLANServiceHostTests.cs", "NicChangeSignalHostTests.cs" };
        string[] recordingTokens = { "Mark(", "TrackAsync(", "ThreadPoolSnapshot(", "stateAtTimeout", "SafeHealthOf(", "Dump(" };
        string[] forbidden = { @"\.Message\b", @"Current\.Detail\b", @"\.Error\b", @"[Rr]evision" };
        Regex hole = new(@"\{[^{}]*\}");
        List<string> violations = new();

        foreach (string file in scanFiles)
        {
            string[] lines = File.ReadAllLines(Path.Combine(sourceDir, file));
            bool inCatch = false;
            bool catchOpenSeen = false;
            int depth = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                bool startsCatch = Regex.IsMatch(line, @"catch\s*\(\s*Exception");
                bool isRecording = recordingTokens.Any(token => line.Contains(token, StringComparison.Ordinal));

                // Scan recording lines (R1) and catch-block bodies (R2) for forbidden holes.
                if (startsCatch || inCatch || isRecording)
                {
                    foreach (Match m in hole.Matches(line))
                    {
                        foreach (string pattern in forbidden)
                        {
                            if (Regex.IsMatch(m.Value, pattern))
                            {
                                violations.Add($"{file}:{i + 1}: hole {m.Value} matches /{pattern}/");
                            }
                        }
                    }
                }

                // Track catch-block extent with brace balance (interpolated braces are net-zero).
                if (startsCatch)
                {
                    inCatch = true;
                    catchOpenSeen = false;
                    depth = 0;
                }

                if (inCatch)
                {
                    depth += CountBraces(line);
                    if (line.Contains('{'))
                    {
                        catchOpenSeen = true;
                    }

                    if (catchOpenSeen && depth <= 0)
                    {
                        inCatch = false;
                        catchOpenSeen = false;
                    }
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Free-form value(s) interpolated into timeline diagnostics (review blocker): "
            + string.Join("; ", violations));
    }

    /// <summary>
    /// Walks up from the test assembly directory until the directory containing the test csproj
    /// marker is found, so the source scan works regardless of the runner's working directory.
    /// </summary>
    private static string FindTestSourceDirectory()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MultiLAN.Service.Tests.csproj")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate MultiLAN.Service.Tests.csproj from " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// Net brace count of a line ({ minus }). Interpolated holes are balanced (net zero), so this
    /// tracks only structural code braces.
    /// </summary>
    private static int CountBraces(string line)
    {
        int net = 0;
        foreach (char c in line)
        {
            if (c == '{')
            {
                net++;
            }
            else if (c == '}')
            {
                net--;
            }
        }

        return net;
    }
}