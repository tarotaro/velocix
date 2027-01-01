using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace MultiLAN.Throughput.WpfSoak;

internal static class Program
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan GapLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MemoryInterval = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static int Main(string[] args)
    {
        try
        {
            Options options = Options.Parse(args);
            using var identity = WindowsIdentity.GetCurrent();
            if (!Environment.UserInteractive ||
                new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Use a non-elevated, interactive Windows desktop session.");

            return Run(options);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int Run(Options options)
    {
        string directory = Path.GetFullPath(Path.Combine("artifacts", "wpf-throughput-soak",
            $"{DateTime.UtcNow:yyyyMMddTHHmmss}-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(directory);
        Console.WriteLine($"Evidence directory: {directory}");

        using var memory = new StreamWriter(Path.Combine(directory, "memory.jsonl")) { AutoFlush = true };
        using var interrupted = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();

        var progress = new Observation();
        var errors = new ConcurrentQueue<string>();
        var uiOutcome = new TaskCompletionSource<Outcome>();
        var host = new DashboardHost(progress, options.PauseIpcAfter, options.StrategyDelay, stop.Token, uiOutcome, errors);
        var ui = new Thread(host.Run) { IsBackground = true, Name = "WPF throughput dashboard" };
        ui.SetApartmentState(ApartmentState.STA);

        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            interrupted.Set();
        }

        Outcome outcome;
        bool cleanupSucceeded = true;
        bool finalSampleFailed = false;
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        Console.CancelKeyPress += Cancel;
        try
        {
            SampleMemory(memory, progress.Read());
            ui.Start();

            TimeSpan? nextMemory = null;
            while (true)
            {
                Reading state = progress.Read();
                if (state.Updates > 0 && (nextMemory is null || state.Elapsed >= nextMemory))
                {
                    SampleMemory(memory, state);
                    nextMemory = state.Elapsed + MemoryInterval;
                }

                if (uiOutcome.Task.IsCompletedSuccessfully)
                {
                    outcome = uiOutcome.Task.Result;
                    break;
                }

                if (interrupted.IsSet)
                {
                    outcome = new("interrupted", 2, "Ctrl+C received.");
                    break;
                }

                if (progress.FreezeWhen(reading => Judge(reading, options)) is { } judged)
                {
                    outcome = judged;
                    break;
                }

                interrupted.Wait(100);
            }
        }
        catch (Exception error)
        {
            errors.Enqueue(error.ToString());
            outcome = new("error", 1, "Observation failed.");
        }
        finally
        {
            Reading final = progress.Freeze();
            try
            {
                SampleMemory(memory, final);
            }
            catch (Exception error) when (error is IOException or Win32Exception)
            {
                finalSampleFailed = true;
                errors.Enqueue(error.ToString());
            }
            finally
            {
                stop.Cancel();
            }
            // A wedged UI cannot run its shutdown callback. The background STA and in-process
            // mock then exit with this process, after the console thread writes the result.
            if (ui.IsAlive && !ui.Join(TimeSpan.FromSeconds(5)))
            {
                cleanupSucceeded = false;
                errors.Enqueue("The WPF thread did not shut down within five seconds.");
            }

            Console.CancelKeyPress -= Cancel;
        }

        Reading result = progress.Read();
        // An incomplete memory log outranks the observed result, which stays in the reason.
        if (finalSampleFailed && outcome.Status != "error")
            outcome = new("error", 1, "The final memory sample failed. " +
                $"Observed result: {outcome.Status} ({outcome.ExitCode}): {outcome.Reason}");
        if (outcome.ExitCode == 0 && !errors.IsEmpty)
            outcome = new("error", 1, "The dashboard reported an error during observation or shutdown.");

        using var output = File.Create(Path.Combine(directory, "summary.json"));
        JsonSerializer.Serialize(output, new
        {
            outcome.Status,
            outcome.ExitCode,
            outcome.Reason,
            cleanupSucceeded,
            startedUtc,
            finishedUtc = DateTimeOffset.UtcNow,
            os = Environment.OSVersion.Version.ToString(),
            runtime = Environment.Version.ToString(),
            rangeHours = 24,
            requestedSeconds = options.Duration.TotalSeconds,
            pauseIpcAfterSeconds = options.PauseIpcAfter?.TotalSeconds,
            strategyDelaySeconds = options.StrategyDelay?.TotalSeconds,
            gapLimitSeconds = GapLimit.TotalSeconds,
            memoryIntervalSeconds = MemoryInterval.TotalSeconds,
            elapsedSeconds = result.Elapsed.TotalSeconds,
            displaySeconds = result.DisplayElapsed?.TotalSeconds,
            chartUpdates = result.Updates,
            firstUpdateSeconds = result.FirstUpdate?.TotalSeconds,
            lastUpdateSeconds = result.LastUpdate?.TotalSeconds,
            maxUpdateGapSeconds = result.MaxGap.TotalSeconds,
            strategyShownSeconds = result.StrategyShown?.TotalSeconds,
            chartUpdatesBeforeStrategy = result.UpdatesBeforeStrategy,
            ipcPauseObserved = host.IpcPauseObserved,
            errors = errors.ToArray(),
        }, Json);
        Console.WriteLine($"{outcome.Status}: {outcome.Reason} ({result.Updates} updates, " +
            $"max gap {result.MaxGap.TotalSeconds:F2}s, clean shutdown {cleanupSucceeded})");
        return outcome.ExitCode;
    }

    /// <summary>
    /// The result of a reading; null while the observation goes on. This runs about every 100 ms, so a reading can be
    /// later than the requested duration: a delayed strategy counts only if it was observed within that duration.
    /// </summary>
    private static Outcome? Judge(Reading reading, Options options)
    {
        if (reading.DisplayElapsed is not { } displayed)
            return reading.Elapsed >= StartupTimeout
                ? new("error", 1, "The dashboard did not become ready before the startup timeout.")
                : null;
        if (reading.MaxGap >= GapLimit)
            return new("stalled", 3, "The gap between measured RX/TX chart updates reached the limit.");
        if (displayed < options.Duration)
            return null;
        if (reading.Updates < 2)
            return new("stalled", 3, "Fewer than two measured RX/TX chart updates arrived.");
        if (options.StrategyDelay is not null && !(reading.StrategyShown <= options.Duration))
            return new("stalled", 3, "The delayed balancing strategy was not shown within the requested duration.");
        return new("completed", 0, "Requested display duration reached.");
    }

    private static void SampleMemory(StreamWriter output, Reading reading)
    {
        // Process.WorkingSet64 and PrivateMemorySize64 read a snapshot of every process into a
        // buffer inside this process, which inflates the values being recorded.
        var counters = new ProcessMemoryCounters { Size = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
        if (!GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.Size))
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        output.WriteLine(JsonSerializer.Serialize(new
        {
            utc = DateTimeOffset.UtcNow,
            elapsedSeconds = reading.Elapsed.TotalSeconds,
            displaySeconds = reading.DisplayElapsed?.TotalSeconds,
            chartUpdates = reading.Updates,
            maxUpdateGapSeconds = reading.MaxGap.TotalSeconds,
            workingSetBytes = (long)counters.WorkingSetSize,
            privateBytes = (long)counters.PrivateUsage,
            managedHeapBytes = GC.GetTotalMemory(forceFullCollection: false),
        }, Json));
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);

    // PROCESS_MEMORY_COUNTERS_EX. All sizes are in bytes; PrivateUsage is the commit charge.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
    }

    private sealed record Options(TimeSpan Duration, TimeSpan? PauseIpcAfter, TimeSpan? StrategyDelay)
    {
        public static Options Parse(string[] args)
        {
            const string usage = "Usage: [--duration-seconds 5..86400] " +
                "[--pause-ipc-after-seconds 3..(duration minus 6)] " +
                "[--delay-strategy-seconds 6..(duration minus 6)]";
            int duration = 12;
            int? pause = null;
            int? delay = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length || !seen.Add(args[i]) ||
                    !int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int seconds))
                    throw new ArgumentException(usage);

                switch (args[i])
                {
                    case "--duration-seconds":
                        duration = seconds;
                        break;
                    case "--pause-ipc-after-seconds":
                        pause = seconds;
                        break;
                    case "--delay-strategy-seconds":
                        delay = seconds;
                        break;
                    default:
                        throw new ArgumentException(usage);
                }
            }

            if (duration is < 5 or > 86_400 || pause is < 3 || pause > duration - 6 ||
                // Longer than GapLimit, so that a chart that waits for the strategy counts as stalled.
                delay is < 6 || delay > duration - 6)
                throw new ArgumentException(usage);

            return new(TimeSpan.FromSeconds(duration), pause is { } value ? TimeSpan.FromSeconds(value) : null,
                delay is { } late ? TimeSpan.FromSeconds(late) : null);
        }
    }
}

internal sealed record Outcome(string Status, int ExitCode, string Reason);

internal sealed record Reading(TimeSpan Elapsed, TimeSpan? DisplayElapsed, long Updates,
    TimeSpan? FirstUpdate, TimeSpan? LastUpdate, TimeSpan MaxGap,
    TimeSpan? StrategyShown, long UpdatesBeforeStrategy);

internal sealed class Observation
{
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan? _ready;
    private TimeSpan? _firstUpdate;
    private TimeSpan? _lastUpdate;
    private TimeSpan _maxGap;
    private long _updates;
    private TimeSpan? _strategyShown;
    private long _updatesBeforeStrategy;
    private Reading? _final;

    public void DisplayReady()
    {
        lock (_gate)
            _ready = _clock.Elapsed;
    }

    public void ChartUpdated()
    {
        lock (_gate)
        {
            if (_ready is not { } ready || _final is not null) return;
            TimeSpan elapsed = _clock.Elapsed - ready;
            _maxGap = Max(_maxGap, elapsed - (_lastUpdate ?? TimeSpan.Zero));
            _firstUpdate ??= elapsed;
            _lastUpdate = elapsed;
            _updates++;
        }
    }

    public void StrategyShown()
    {
        lock (_gate)
        {
            if (_ready is not { } ready || _final is not null || _strategyShown is not null) return;
            _strategyShown = _clock.Elapsed - ready;
            _updatesBeforeStrategy = _updates;
        }
    }

    public Reading Read()
    {
        lock (_gate)
            return _final ?? ReadAt(_clock.Elapsed);
    }

    /// <summary>Keeps the first final reading.</summary>
    public Reading Freeze()
    {
        lock (_gate)
            return _final ??= ReadAt(_clock.Elapsed);
    }

    /// <summary>Freezes the very reading that was judged, so that the outcome and the summary cannot differ.</summary>
    public Outcome? FreezeWhen(Func<Reading, Outcome?> judge)
    {
        lock (_gate)
        {
            Reading reading = ReadAt(_clock.Elapsed);
            Outcome? outcome = judge(reading);
            if (outcome is not null) _final = reading;
            return outcome;
        }
    }

    private Reading ReadAt(TimeSpan now)
    {
        TimeSpan? displayed = now - _ready;
        return new(now, displayed, _updates, _firstUpdate, _lastUpdate,
            displayed is { } elapsed ? Max(_maxGap, elapsed - (_lastUpdate ?? TimeSpan.Zero)) : TimeSpan.Zero,
            _strategyShown, _strategyShown is null ? _updates : _updatesBeforeStrategy);
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;
}
