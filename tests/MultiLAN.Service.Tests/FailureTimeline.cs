using System.Diagnostics;
using System.Text;
using Xunit.Abstractions;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-330: failure-time timeline diagnostics for the Service tests. Test-only — no product
/// code, timeout, retry or parallelism setting is touched by this class or its callers.
///
/// A timeline collects elapsed-time-aligned events (pipe connect begin/end/exception, IPC
/// request result metadata, NIC signal issuance, wait progress) plus ThreadPool metrics
/// (queue length, worker count) at the tracked instants and at failure, and dumps them to the
/// test output when the test fails. The dump separates observed events from interpretation
/// hints, caps the event count, never records credentials or request/response payloads (only
/// event names, elapsed times, error codes and exception type/message), and can never mask
/// the original failure: the dump is best-effort and the original exception is rethrown
/// unchanged.
///
/// Thread-safe: pipe factories run on the host's accept-loop thread while the test thread
/// records its own events.
/// </summary>
public sealed class FailureTimeline
{
    /// <summary>Maximum events kept; later events are counted and discarded (output stays bounded).</summary>
    public const int MaxEvents = 128;

    private readonly ITestOutputHelper _output;
    private readonly string _testName;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly List<string> _events = new();
    private int _discarded;

    public FailureTimeline(ITestOutputHelper output, string testName)
    {
        _output = output;
        _testName = testName;
        Mark("timeline", "start");
    }

    /// <summary>
    /// Runs a test body with a timeline. On success nothing is emitted; on failure the
    /// timeline (including ThreadPool metrics at the failure instant) is dumped and the
    /// original exception is rethrown unchanged.
    /// </summary>
    public static async Task RunTrackedAsync(ITestOutputHelper output, string testName, Func<FailureTimeline, Task> body)
    {
        var timeline = new FailureTimeline(output, testName);
        try
        {
            await body(timeline);
        }
        catch (Exception ex)
        {
            timeline.ThreadPoolSnapshot("at failure");
            timeline.Dump(ex);
            throw; // preserve the original failure — diagnostics must never mask it
        }
    }

    /// <summary>Records one observed event. Never throws.</summary>
    public void Mark(string category, string detail)
    {
        try
        {
            string line = $"[{_stopwatch.ElapsedMilliseconds,6} ms] {category,-12} {detail}";
            lock (_gate)
            {
                if (_events.Count < MaxEvents)
                    _events.Add(line);
                else
                    _discarded++;
            }
        }
        catch
        {
            // Diagnostics must never break the test.
        }
    }

    /// <summary>Records a ThreadPool metric snapshot (queue length, worker count, progress counters).</summary>
    public void ThreadPoolSnapshot(string when)
        => Mark("threadpool", $"{when}: {Snapshot()}");

    /// <summary>Reads the ThreadPool counters used by the diagnostics (test-only, read-only).</summary>
    private static string Snapshot()
    {
        try
        {
            ThreadPool.GetMaxThreads(out int maxWorker, out _);
            ThreadPool.GetMinThreads(out int minWorker, out _);
            return $"pendingWorkItems={ThreadPool.PendingWorkItemCount} " +
                $"workerThreads={ThreadPool.ThreadCount} completedWorkItems={ThreadPool.CompletedWorkItemCount} " +
                $"minThreads={minWorker} maxThreads={maxWorker}";
        }
        catch
        {
            return "pendingWorkItems=n/a workerThreads=n/a (ThreadPool counters unavailable)";
        }
    }

    /// <summary>Runs an async operation, recording begin/end/exception with a ThreadPool snapshot at begin.</summary>
    public async Task TrackAsync(string category, string detail, Func<Task> action)
    {
        Mark(category, $"begin {detail}");
        ThreadPoolSnapshot($"at {category} begin");
        try
        {
            await action();
            Mark(category, $"end {detail} (elapsed {_stopwatch.ElapsedMilliseconds} ms since timeline start)");
        }
        catch (Exception ex)
        {
            Mark(category, $"EXCEPTION {detail}: {ex.GetType().FullName}: {Truncate(ex.Message)}");
            throw;
        }
    }

    /// <summary>Runs an async operation returning a value, recording begin/end/exception with a ThreadPool snapshot at begin.</summary>
    public async Task<T> TrackAsync<T>(string category, string detail, Func<Task<T>> action)
    {
        Mark(category, $"begin {detail}");
        ThreadPoolSnapshot($"at {category} begin");
        try
        {
            T result = await action();
            Mark(category, $"end {detail} (elapsed {_stopwatch.ElapsedMilliseconds} ms since timeline start)");
            return result;
        }
        catch (Exception ex)
        {
            Mark(category, $"EXCEPTION {detail}: {ex.GetType().FullName}: {Truncate(ex.Message)}");
            throw;
        }
    }

    /// <summary>
    /// Writes the collected timeline to the test output. Best-effort: never throws, so it
    /// cannot mask the failure that triggered it.
    /// </summary>
    public void Dump(Exception? failure)
    {
        try
        {
            StringBuilder dump = new();
            dump.AppendLine($"=== VELO-330 failure timeline: {_testName} ===");
            dump.AppendLine($"trigger: test failure (observed events and ThreadPool metrics below; interpretation hints at the end)");
            if (failure is not null)
                dump.AppendLine($"failure: {failure.GetType().FullName}: {Truncate(failure.Message)}");
            dump.AppendLine($"elapsed since timeline start: {_stopwatch.ElapsedMilliseconds} ms");
            dump.AppendLine("--- observed events (elapsed ms from timeline start) ---");
            lock (_gate)
            {
                foreach (string line in _events)
                    dump.AppendLine(line);
                if (_discarded > 0)
                    dump.AppendLine($"[event cap reached: {_events.Count} kept, {_discarded} further events discarded]");
            }
            dump.AppendLine("--- ThreadPool at dump time ---");
            dump.AppendLine(Snapshot());
            dump.AppendLine("--- interpretation hints (inference, NOT conclusions) ---");
            dump.AppendLine("- A 'begin' with no matching 'end'/'EXCEPTION' inside the call's own timeout window points at a stall");
            dump.AppendLine("  inside that call (e.g. pipe connect stall), not at the assertion that failed.");
            dump.AppendLine("- A NIC-signal 'handler returned' with no later detection/health change points at the host-side");
            dump.AppendLine("  update task (started but never completing), not at signal issuance.");
            dump.AppendLine("- Growing pendingWorkItems with stalled completedWorkItems progress is consistent with");
            dump.AppendLine("  thread-pool starvation (cf. VELO-251); it does not by itself prove causation.");
            dump.AppendLine("- These hints are hypotheses to check against the events above; the failure cause is NOT established here.");
            foreach (string line in dump.ToString().Split('\n'))
                _output.WriteLine(line.TrimEnd('\r'));
        }
        catch
        {
            // The dump itself must never mask the original failure; losing it is acceptable.
        }
    }

    private static string Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "(none)";
        return value.Length <= 300 ? value : value[..300] + "...(truncated)";
    }
}