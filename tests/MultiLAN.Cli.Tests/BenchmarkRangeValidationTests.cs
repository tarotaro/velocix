using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Cli.Tests;

/// <summary>
/// VELO-289: range-validation contract of the benchmark command's numeric options —
/// --connections / --duration / --buffer must be positive and --port must be 1..65535
/// (--source-port keeps its existing --direction both rules). An out-of-range value is
/// a clear option-named diagnostic with exit 2 BEFORE NIC discovery, DNS, or any
/// connection attempt, for EVERY occurrence — including an invalid value hidden behind
/// a later valid duplicate. Only 'benchmark' is affected; other commands keep their
/// own rules.
///
/// The direct-call tests pass a fake adapter source that counts GetAdapters() calls and
/// a recording connector, proving the ordering (no detection and no traffic on invalid
/// values) without depending on the host's NICs. The entry-level tests launch the built
/// multilan.dll with a '--nic-exact' marker that can never match, so a run that passes
/// validation fails deterministically at NIC resolution on any host — without traffic.
/// </summary>
public class BenchmarkRangeValidationTests
{
    // Message constants — verbatim copies of the Program.cs diagnostics.
    private const string HostMessage = "benchmark requires --host <ip|name>.";
    private const string AdaptiveMessage = "benchmark does not support --strategy adaptive (it is a static planner " +
        "with no runtime feedback). Use 'transfer' or 'relay' for adaptive, or " +
        "choose rr|weighted|leastconn here.";
    private const string BothPortsMessage = "--direction both requires distinct --port and --source-port values from 1 to 65535.";
    private const string ConnectionsMessage = "--connections must be >= 1.";
    private const string DurationMessage = "--duration must be >= 1.";
    // VELO-290: upper bound — BenchmarkOptions.MaxDurationSeconds (4294967) seconds is the
    // largest value the .NET deadline timer can represent (uint.MaxValue milliseconds).
    private const string DurationUpperMessage = "--duration must be <= 4294967.";
    private const string BufferMessage = "--buffer must be > 0.";
    private const string PortMessage = "--port must be from 1 to 65535.";
    private const string DirectionMessage = "Unknown --direction 'sideways' (use up|down).";
    private const string StrategyMessage = "Unknown strategy 'turbo'.";
    private const string NicMismatchFragment = "did not match any adapter";

    // An adapter specifier that can never match: forces the deterministic exit-2
    // "no matching NIC" failure after validation passes, on any host, without traffic.
    private const string MarkerFlag = "--nic-exact";
    private const string MarkerValue = "__velo289_no_such_adapter__";

    // VELO-289: every invalid range occurrence must be rejected before discovery.
    // Non-integer and blank values are already rejected by ArgMap at construction
    // (pinned by CliExitCodeTests), and values beyond Int32 cannot be represented
    // (intOptions parse at construction), so 0 / negative / 65536+ are the full
    // surface reachable here. Option-key casing variants and duplicates — including
    // an invalid value hidden behind or before a valid one — must behave the same.
    public static TheoryData<string[], string> InvalidRangeOptions()
    {
        var cases = new TheoryData<string[], string>();
        // --connections must be >= 1.
        cases.Add(["--connections", "0"], ConnectionsMessage);
        cases.Add(["--connections", "-1"], ConnectionsMessage);
        cases.Add(["--connections", "-2147483648"], ConnectionsMessage);
        // --duration must be >= 1.
        cases.Add(["--duration", "0"], DurationMessage);
        cases.Add(["--duration", "-5"], DurationMessage);
        // --buffer must be > 0.
        cases.Add(["--buffer", "0"], BufferMessage);
        cases.Add(["--buffer", "-65536"], BufferMessage);
        // --port must be from 1 to 65535.
        cases.Add(["--port", "0"], PortMessage);
        cases.Add(["--port", "-1"], PortMessage);
        cases.Add(["--port", "65536"], PortMessage);
        cases.Add(["--port", "99999"], PortMessage);
        cases.Add(["--port", "-2147483648"], PortMessage);
        // Option-key casing variants (ArgMap keys are OrdinalIgnoreCase).
        cases.Add(["--Connections", "-2"], ConnectionsMessage);
        cases.Add(["--PORT", "0"], PortMessage);
        // Every occurrence is scanned, not just the last-wins value.
        cases.Add(["--connections", "4", "--connections", "0"], ConnectionsMessage);
        cases.Add(["--port", "0", "--port", "5201"], PortMessage);
        cases.Add(["--port", "65535", "--port", "65536"], PortMessage);
        // Under '--direction both' the both-check (last-wins) passes on 4444/5555,
        // but the hidden duplicate --port 0 is still caught by the scan.
        cases.Add(["--direction", "both", "--port", "0", "--source-port", "5555", "--port", "4444"], PortMessage);
        return cases;
    }

    [Theory]
    [MemberData(nameof(InvalidRangeOptions))]
    public async Task InvalidRange_FailsBeforeDiscoveryAndTraffic(string[] flags, string message)
    {
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();
        using var error = new StringWriter();

        int exit = await Program.CmdBenchmark(new ArgMap(["--host", "127.0.0.1", .. flags], "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, error);

        Assert.Equal(2, exit);
        Assert.Equal("error: " + message, error.ToString().TrimEnd());
        Assert.Equal(0, source.Calls); // validation runs before NIC discovery
        Assert.Empty(connector.Attempts); // and before any connection attempt
    }

    // VELO-289: the new range scans sit behind the existing checks — host, adaptive
    // (VELO-286), the --direction both two-port rule, and direction parsing — so those
    // diagnostics keep precedence. Each case carries the flags it needs as-is (no host
    // prepend): the precedence being pinned is exactly which check fires first.
    public static TheoryData<string[], string> PrecedenceOptions()
    {
        var cases = new TheoryData<string[], string>();
        // The --host check precedes the range scans.
        cases.Add(["--connections", "0"], HostMessage);
        // The adaptive rejection (VELO-286) precedes the range scans.
        cases.Add(["--host", "127.0.0.1", "--strategy", "adaptive", "--connections", "0"], AdaptiveMessage);
        // The --direction both check precedes the range scans and owns --port under 'both'
        // (source port out of range; ports equal — last-wins 5201/5201).
        cases.Add(["--host", "127.0.0.1", "--direction", "both", "--port", "0", "--source-port", "0", "--connections", "0"], BothPortsMessage);
        cases.Add(["--host", "127.0.0.1", "--direction", "both", "--port", "5201", "--source-port", "5201", "--connections", "0"], BothPortsMessage);
        // Direction parsing precedes the range scans.
        cases.Add(["--host", "127.0.0.1", "--direction", "sideways", "--connections", "0"], DirectionMessage);
        return cases;
    }

    [Theory]
    [MemberData(nameof(PrecedenceOptions))]
    public async Task Precedence_ExistingChecksKeepOrder(string[] flags, string message)
    {
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();
        using var error = new StringWriter();

        int exit = await Program.CmdBenchmark(new ArgMap(flags, "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, error);

        Assert.Equal(2, exit);
        Assert.Equal("error: " + message, error.ToString().TrimEnd());
        Assert.Equal(0, source.Calls);
        Assert.Empty(connector.Attempts);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("65535", 65535)]
    [InlineData(null, 5201)] // omitted --port keeps its existing default
    public async Task ValidPort_StillProceedsToBenchmark(string? port, int expectedPort)
    {
        // VELO-289 preservation: boundary values (and the omitted default) still reach
        // the benchmark; the recorder fails each connection fast, so exit 1 proves the
        // run was attempted against the expected remote port.
        string[] flags = port is null
            ? ["--connections", "1", "--duration", "1"]
            : ["--port", port, "--connections", "1", "--duration", "1"];
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();

        int exit = await Program.CmdBenchmark(new ArgMap(["--host", "127.0.0.1", .. flags], "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, TextWriter.Null);

        Assert.Equal(1, exit); // the recorder intentionally fails each connection
        Assert.Equal(1, source.Calls); // validation passed, so discovery ran
        Assert.NotEmpty(connector.Attempts);
        Assert.All(connector.Attempts, attempt => Assert.Equal(expectedPort, attempt.Remote.Port));
    }

    [Fact]
    public async Task ValidBothPorts_StillProceedsToBenchmark()
    {
        // VELO-289 preservation: distinct in-range ports under '--direction both' still
        // run both legs — upload targets --port, download targets --source-port.
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();

        int exit = await Program.CmdBenchmark(new ArgMap(
            ["--host", "127.0.0.1", "--direction", "both", "--port", "1", "--source-port", "65535",
             "--connections", "1", "--duration", "1"], "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, TextWriter.Null);

        Assert.Equal(1, exit);
        Assert.Equal(1, source.Calls);
        Assert.NotEmpty(connector.Attempts);
        Assert.Contains(connector.Attempts, attempt => attempt.Remote.Port == 1);
        Assert.Contains(connector.Attempts, attempt => attempt.Remote.Port == 65535);
        Assert.All(connector.Attempts, attempt => Assert.True(attempt.Remote.Port is 1 or 65535));
    }

    [Fact]
    public async Task ValidValues_WithUnmatchedNicExact_FailsAtSelection()
    {
        // The ordering proof for the valid path: with in-range values, discovery runs
        // (Calls == 1) and the unmatched marker fails at NIC resolution — exit 2 with
        // the mismatch diagnostic — before any connection attempt.
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();
        using var error = new StringWriter();

        int exit = await Program.CmdBenchmark(new ArgMap(
            ["--host", "127.0.0.1", "--connections", "1", "--duration", "1", MarkerFlag, MarkerValue],
            "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, error);

        Assert.Equal(2, exit);
        Assert.Contains(NicMismatchFragment, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, source.Calls);
        Assert.Empty(connector.Attempts);
    }

    [Fact]
    public async Task SourcePortOutsideRange_KeepsExistingRulesOutsideBoth()
    {
        // VELO-289 scope: '--source-port' keeps its existing rules — only the
        // '--direction both' check owns it. Without 'both' an out-of-range --source-port
        // is not range-checked and the benchmark proceeds with the default --port,
        // exactly as before this change.
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();

        int exit = await Program.CmdBenchmark(new ArgMap(
            ["--host", "127.0.0.1", "--source-port", "0", "--connections", "1", "--duration", "1"],
            "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, TextWriter.Null);

        Assert.Equal(1, exit);
        Assert.Equal(1, source.Calls);
        Assert.NotEmpty(connector.Attempts);
        Assert.All(connector.Attempts, attempt => Assert.Equal(5201, attempt.Remote.Port));
    }

    [Theory]
    [MemberData(nameof(InvalidRangeOptions))]
    public void Entry_InvalidRange_Exits2WithOptionNamedDiagnostic(string[] flags, string message)
    {
        // The same contract through the real CLI entry: the option-named diagnostic is
        // the ONLY stderr line, and the marker proves NIC resolution was never reached
        // (its mismatch fragment is absent). '--connections 1 --duration 1' keep any
        // hypothetical late run fast; the marker makes it deterministic instead.
        var result = CliExitCodeTests.RunCli(
            ["benchmark", "--host", "127.0.0.1", .. flags, MarkerFlag, MarkerValue]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: " + message, result.StdErr.Trim());
        Assert.DoesNotContain(NicMismatchFragment, result.StdErr, StringComparison.Ordinal);
        Assert.Empty(result.StdOut);
    }

    // VELO-289 preservation at the entry: valid values (including both boundaries and
    // the distinct both-port pair) still reach NIC resolution — the marker proves it by
    // failing later there, and none of the new range diagnostics may appear.
    public static TheoryData<string[]> ValidRangeOptions()
    {
        var cases = new TheoryData<string[]>();
        cases.Add(["--port", "1"]);
        cases.Add(["--port", "65535"]);
        cases.Add(["--buffer", "1"]);
        cases.Add(["--direction", "both", "--port", "1", "--source-port", "65535"]);
        return cases;
    }

    [Theory]
    [MemberData(nameof(ValidRangeOptions))]
    public void Entry_ValidRange_ProceedsToNicResolution(string[] flags)
    {
        var result = CliExitCodeTests.RunCli(
            ["benchmark", "--host", "127.0.0.1", "--connections", "1", "--duration", "1", .. flags,
             MarkerFlag, MarkerValue]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(NicMismatchFragment, result.StdErr, StringComparison.Ordinal);
        Assert.DoesNotContain(ConnectionsMessage, result.StdErr, StringComparison.Ordinal);
        Assert.DoesNotContain(DurationMessage, result.StdErr, StringComparison.Ordinal);
        Assert.DoesNotContain(BufferMessage, result.StdErr, StringComparison.Ordinal);
        Assert.DoesNotContain(PortMessage, result.StdErr, StringComparison.Ordinal);
    }

    // VELO-289: the new scans must not reorder the existing entry/command checks —
    // --host, --strategy (unknown / adaptive), --direction (typo), and the '--direction
    // both' two-port rule all still fire first with their own diagnostics.
    public static TheoryData<string[], string> EntryPrecedenceOptions()
    {
        var cases = new TheoryData<string[], string>();
        cases.Add(["--connections", "0"], HostMessage);
        cases.Add(["--strategy", "turbo"], StrategyMessage);
        cases.Add(["--strategy", "adaptive"], AdaptiveMessage);
        cases.Add(["--direction", "sideways"], DirectionMessage);
        cases.Add(["--host", "127.0.0.1", "--direction", "both", "--port", "0", "--source-port", "0"], BothPortsMessage);
        return cases;
    }

    [Theory]
    [MemberData(nameof(EntryPrecedenceOptions))]
    public void Entry_Precedence_KeepsExistingOrder(string[] flags, string message)
    {
        var result = CliExitCodeTests.RunCli(["benchmark", .. flags, MarkerFlag, MarkerValue]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: " + message, result.StdErr.Trim());
        Assert.DoesNotContain(NicMismatchFragment, result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public void Entry_Help_StillWorks()
    {
        // VELO-289 preservation: '--help' is handled ahead of everything and is
        // unaffected by the new range checks.
        (int exitCode, _, _) = CliExitCodeTests.RunCli("benchmark", "--help");
        Assert.Equal(0, exitCode);
    }

    // ---------------------------------------------------------------------------------
    // VELO-290: --duration is also bounded ABOVE by the .NET timer maximum. '--duration'
    // parses as int, so any value past BenchmarkOptions.MaxDurationSeconds (4294967 —
    // floor(uint.MaxValue / 1000), the CancellationTokenSource(TimeSpan, ...) millisecond
    // cap) is reachable from the CLI and would otherwise throw ArgumentOutOfRangeException
    // only once the run deadline is armed — after discovery, DNS, and buffer allocation.
    // The upper-bound scan sits directly behind the existing lower-bound scan, keeps its
    // every-occurrence semantics, and rejects before any preparation work.
    // ---------------------------------------------------------------------------------

    public static TheoryData<string[], string> DurationUpperBoundOptions()
    {
        var cases = new TheoryData<string[], string>();
        cases.Add(["--duration", "4294968"], DurationUpperMessage);      // ceiling + 1 second
        cases.Add(["--duration", "2147483647"], DurationUpperMessage);   // int.MaxValue
        // Every occurrence is scanned, not just the last-wins value — an out-of-range
        // duration hidden behind a valid duplicate is caught in either direction.
        cases.Add(["--duration", "4294968", "--duration", "10"], DurationUpperMessage);
        cases.Add(["--duration", "10", "--duration", "4294968"], DurationUpperMessage);
        cases.Add(["--duration", "2147483647", "--duration", "1"], DurationUpperMessage);
        return cases;
    }

    [Theory]
    [MemberData(nameof(DurationUpperBoundOptions))]
    public async Task DurationUpperBound_FailsBeforeDiscoveryAndTraffic(string[] flags, string message)
    {
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();
        using var error = new StringWriter();

        int exit = await Program.CmdBenchmark(new ArgMap(["--host", "127.0.0.1", .. flags], "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, error);

        Assert.Equal(2, exit);
        Assert.Equal("error: " + message, error.ToString().TrimEnd());
        Assert.Equal(0, source.Calls); // validation runs before NIC discovery
        Assert.Empty(connector.Attempts); // and before any connection attempt
    }

    [Theory]
    [MemberData(nameof(DurationUpperBoundOptions))]
    public void Entry_DurationUpperBound_Exits2WithOptionNamedDiagnostic(string[] flags, string message)
    {
        // The same contract through the real CLI entry: the option-named diagnostic is
        // the ONLY stderr line, and the marker proves NIC resolution was never reached.
        var result = CliExitCodeTests.RunCli(
            ["benchmark", "--host", "127.0.0.1", .. flags, MarkerFlag, MarkerValue]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: " + message, result.StdErr.Trim());
        Assert.DoesNotContain(NicMismatchFragment, result.StdErr, StringComparison.Ordinal);
        Assert.Empty(result.StdOut);
    }

    [Fact]
    public async Task DurationLowerBound_KeepsPrecedence_OverUpperBound()
    {
        // VELO-290 ordering: the existing lower-bound scan runs first, so an out-of-range
        // LOW value still produces the '<= 1' diagnostic even when a too-large duplicate
        // follows it — the new check only ever sees values the lower bound let through.
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();
        using var error = new StringWriter();

        int exit = await Program.CmdBenchmark(new ArgMap(
            ["--host", "127.0.0.1", "--duration", "0", "--duration", "4294968"], "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, error);

        Assert.Equal(2, exit);
        Assert.Equal("error: " + DurationMessage, error.ToString().TrimEnd());
        Assert.Equal(0, source.Calls);
        Assert.Empty(connector.Attempts);
    }

    [Fact]
    public async Task ValidDuration_UpperBoundary_StillProceedsToBenchmark()
    {
        // VELO-290 preservation: the exact timer ceiling (4294967 seconds) passes
        // validation and reaches the benchmark; the recorder fails each connection
        // fast, so exit 1 proves the run was attempted against the fake adapters.
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();

        int exit = await Program.CmdBenchmark(new ArgMap(
            ["--host", "127.0.0.1", "--connections", "1", "--duration", "4294967"], "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, TextWriter.Null);

        Assert.Equal(1, exit); // the recorder intentionally fails each connection
        Assert.Equal(1, source.Calls); // validation passed, so discovery ran
        Assert.NotEmpty(connector.Attempts);
    }

    [Fact]
    public void Entry_DurationUpperBoundary_ProceedsToNicResolution()
    {
        // VELO-290 preservation at the entry: the ceiling value still reaches NIC
        // resolution — the marker proves it by failing later there, and neither
        // duration diagnostic may appear.
        var result = CliExitCodeTests.RunCli(
            ["benchmark", "--host", "127.0.0.1", "--connections", "1", "--duration", "4294967",
             MarkerFlag, MarkerValue]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(NicMismatchFragment, result.StdErr, StringComparison.Ordinal);
        Assert.DoesNotContain(DurationMessage, result.StdErr, StringComparison.Ordinal);
        Assert.DoesNotContain(DurationUpperMessage, result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OmittedDuration_DefaultsToTenSeconds_AndReachesConnecting()
    {
        // VELO-290 review fix: with --duration omitted, the CLI default of 10 seconds
        // (o.Int("duration", 10)) flows through the new upper-bound scan untouched —
        // the start diagnostic names the effective default, discovery runs, and the
        // recorder proves connections were attempted. No real time or network: the
        // deadline is a cap, never a wait, and the scripted connector fails every
        // connection at once.
        var source = new CountingAdapterSource();
        var connector = new RecordingConnector();
        using var error = new StringWriter();

        int exit = await Program.CmdBenchmark(new ArgMap(["--host", "127.0.0.1"], "benchmark"),
            source, new MultiNicBenchmark(connector), TextWriter.Null, error);

        Assert.Equal(1, exit); // the recorder intentionally fails each connection
        Assert.Equal(1, source.Calls); // the omitted option passed validation, so discovery ran
        Assert.NotEmpty(connector.Attempts);
        // The start diagnostic's duration slot reads exactly '10s' for the default.
        Assert.Contains(", 10s,", error.ToString(), StringComparison.Ordinal);
    }

    private static AdapterDescriptor Adapter(string name, int index, params string[] addresses) => new()
    {
        Id = $"adapter-{index}",
        Name = name,
        Description = name,
        InterfaceType = NetworkInterfaceType.Ethernet,
        OperationalStatus = OperationalStatus.Up,
        IPv4InterfaceIndex = index,
        IPv6InterfaceIndex = index + 100,
        UnicastAddresses = addresses.Select(IPAddress.Parse)
            .Select(ip => new IpAddressInfo(ip, ip.AddressFamily == AddressFamily.InterNetworkV6 ? 64 : 24))
            .ToArray(),
    };

    /// <summary>A single fake Ethernet adapter that counts GetAdapters() calls: the
    /// ordering proof — 0 calls means validation ran before NIC discovery.</summary>
    private sealed class CountingAdapterSource : INetworkAdapterSource
    {
        public int Calls { get; private set; }

        public IReadOnlyList<AdapterDescriptor> GetAdapters()
        {
            Calls++;
            return [Adapter("LAN test", 30, "192.0.2.30")];
        }
    }

    private sealed class RecordingConnector : INicBoundConnector
    {
        public ConcurrentBag<(NicBinding Binding, IPEndPoint Remote)> Attempts { get; } = new();

        public Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Attempts.Add((binding, remote));
            throw new IOException("Synthetic connection failure.");
        }
    }
}