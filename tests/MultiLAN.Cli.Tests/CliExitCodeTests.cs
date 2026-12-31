using System.Diagnostics;
using Xunit;

namespace MultiLAN.Cli.Tests;

/// <summary>
/// VELO-12: end-to-end exit-code contract of the built <c>multilan</c> CLI, verified by
/// launching the referenced project's <c>multilan.dll</c> (copied next to the test
/// assembly). Only deterministic failure paths and <c>--help</c> are exercised — no
/// network traffic is opened and no host connectivity is required.
/// </summary>
public class CliExitCodeTests
{
    internal static string CliAssemblyPath
    {
        get
        {
            string path = Path.Combine(AppContext.BaseDirectory, "multilan.dll");
            if (!File.Exists(path))
                throw new InvalidOperationException(
                    $"multilan.dll was not found next to the test assembly ({AppContext.BaseDirectory}). " +
                    "The MultiLAN.Cli ProjectReference must copy its output into the test directory.");
            return path;
        }
    }

    internal static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        psi.ArgumentList.Add(CliAssemblyPath);
        foreach (string a in args) psi.ArgumentList.Add(a);

        using Process p = Process.Start(psi)
            ?? throw new InvalidOperationException("failed to start 'dotnet' (is the SDK on PATH?)");

        // Read both streams concurrently to avoid pipe-buffer deadlock.
        Task<string> stdout = p.StandardOutput.ReadToEndAsync();
        Task<string> stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException("'dotnet multilan.dll' did not exit within 60 s.");
        }
        return (p.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    [Fact]
    public void Help_DocumentsNicExact_CapabilityContract()
    {
        // The acceptance script detects --nic-exact support by scanning 'multilan --help'
        // output (older CLIs silently ignore unknown options, so support must never be
        // assumed). This test pins that contract.
        (int exitCode, string stdout, string _) = RunCli("--help");

        Assert.Equal(0, exitCode);
        Assert.Contains("--nic-exact", stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sink", "--port", "typo")]
    [InlineData("source", "--buffer", "--json")]
    [InlineData("benchmark", "--duration", "2147483648")]
    [InlineData("relay", "--attempts", "1.5")]
    [InlineData("proxy", "--stats-interval", "")]
    [InlineData("relay-udp", "--STATS-INTERVAL", "-2147483649")]
    [InlineData("transfer", "--bytes", "9223372036854775808")]
    [InlineData("transfer", "--bytes", null)]
    public void InvalidNumberFailsBeforeCommandStarts(string command, string option, string? value)
    {
        var result = value is null ? RunCli(command, option) : RunCli(command, option, value);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal($"error: {option} requires an integer in the " +
            (option == "--bytes" ? "Int64" : "Int32") + " range.", result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    [Theory]
    [InlineData("sink", "--port=typo", "--port")]
    [InlineData("sink", "--port=", "--port")]
    [InlineData("transfer", "--BYTES=1024", "--BYTES")]
    public void NumericOptionWithEqualsFailsBeforeCommandStarts(string command, string argument, string option)
    {
        var result = RunCli(command, argument);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal($"error: {option} requires a separate integer argument.", result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    [Fact]
    public void NumericReadersPreserveDefaultsAndRepresentableLimits()
    {
        var omitted = new ArgMap([], "transfer");
        Assert.Equal(5201, omitted.Int("port", 5201));
        Assert.Equal(8L << 20, omitted.Long("bytes", 8L << 20));

        foreach (var (i, l) in new[] { (int.MinValue, long.MinValue), (int.MaxValue, long.MaxValue), (5201, 1L << 32) })
        {
            var args = new ArgMap(["--port", i.ToString(), "--bytes", l.ToString()], "transfer");
            Assert.Equal(i, args.Int("port", 0));
            Assert.Equal(l, args.Long("bytes", 0));
        }
    }

    [Fact]
    public void Transfer_NicExactNoMatch_Exits2WithDistinctError()
    {
        // A specifier that matches nothing on any machine: must fail with exit 2 and the
        // "did not match" error — before host resolution and before any connection.
        (int exitCode, _, string stderr) = RunCli(
            "transfer", "--host", "127.0.0.1", "--port", "1",
            "--nic-exact", "__velo12_no_such_adapter__");

        Assert.Equal(2, exitCode);
        Assert.Contains("__velo12_no_such_adapter__", stderr, StringComparison.Ordinal);
        Assert.Contains("did not match any adapter", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Transfer_BothNicFlags_Exits2()
    {
        (int exitCode, _, string stderr) = RunCli(
            "transfer", "--host", "127.0.0.1", "--port", "1",
            "--nic", "Ethernet", "--nic-exact", "Ethernet");

        Assert.Equal(2, exitCode);
        Assert.Contains("mutually exclusive", stderr, StringComparison.Ordinal);
    }

    public static TheoryData<string, string[]> InvalidNicOptions()
    {
        var cases = new TheoryData<string, string[]>();
        foreach (string command in new[] { "benchmark", "transfer", "relay", "relay-udp", "proxy" })
        {
            cases.Add(command, ["--nic"]);
            cases.Add(command, ["--nic", ""]);
            cases.Add(command, ["--nic", "  "]);
            cases.Add(command, ["--nic", "--include-wireless"]);
            cases.Add(command, ["--nic", "--nic", "net"]);
            cases.Add(command, ["--nic", "", "--nic", "net"]);
            cases.Add(command, ["--NIC", "  ", "--nic", "net"]);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(InvalidNicOptions))]
    public void InvalidPartialNic_ExitsBeforeCommandRuns(string command, string[] options)
    {
        // Missing destinations and an invalid proxy port keep regression paths offline.
        (int exitCode, _, string stderr) = RunCli([command, "--port", "-1", .. options]);

        Assert.Equal(2, exitCode);
        Assert.Contains("--nic requires a non-empty", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("net")]
    public void Transfer_AcceptsOmittedOrNonemptyPartialNic(string? filter)
    {
        string[] args = filter is null ? ["transfer"] : ["transfer", "--nic", filter];
        (int exitCode, _, string stderr) = RunCli(args);

        Assert.Equal(2, exitCode);
        Assert.Contains("transfer requires --host", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Transfer_NicExactWithoutValue_Exits2()
    {
        // '--nic-exact' as the last argument has no value (ArgMap yields null).
        (int exitCode, _, string stderr) = RunCli(
            "transfer", "--host", "127.0.0.1", "--port", "1", "--nic-exact");

        Assert.Equal(2, exitCode);
        Assert.Contains("--nic-exact requires a non-empty", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Benchmark_StrategyAdaptive_Exits2WithDistinctError()
    {
        // VELO-14: benchmark is a static planner with no runtime feedback, so it must
        // reject --strategy adaptive rather than silently run (and mislabel) the weighted
        // prior. This fails before any connection, so no sink/host is required.
        (int exitCode, _, string stderr) = RunCli(
            "benchmark", "--host", "127.0.0.1", "--port", "1", "--strategy", "adaptive");

        Assert.Equal(2, exitCode);
        Assert.Contains("does not support --strategy adaptive", stderr, StringComparison.Ordinal);
    }

    // VELO-286: benchmark rejects Adaptive in EVERY --strategy occurrence — regardless of
    // order, casing, or valid duplicates hiding it — at the entry, before NIC enumeration,
    // DNS, or connections. The '--nic-exact' marker that matches nothing keeps the ordering
    // assertion environment-independent: if the entry check regressed, NIC resolution would
    // surface a different error instead of the Adaptive diagnostic.
    public static TheoryData<string[]> BenchmarkAdaptiveStrategyOptions()
    {
        string[] pre = ["benchmark", "--host", "127.0.0.1", "--port", "1"];
        string[] marker = ["--nic-exact", "__velo286_no_such_adapter__"];
        var cases = new TheoryData<string[]>();
        // Single occurrence: both spellings in any casing, plus option-key casing variants.
        foreach (string spec in new[] { "adaptive", "ADAPTIVE", "Adaptive", "aDaPtIvE", "ad", "AD", "Ad" })
            cases.Add([.. pre, "--strategy", spec, .. marker]);
        cases.Add([.. pre, "--STRATEGY", "adaptive", .. marker]);
        cases.Add([.. pre, "--Strategy", "ad", .. marker]);
        // Hidden behind or before valid duplicates — either order, in the middle, doubled.
        cases.Add([.. pre, "--strategy", "rr", "--strategy", "adaptive", .. marker]);
        cases.Add([.. pre, "--strategy", "adaptive", "--strategy", "rr", .. marker]);
        cases.Add([.. pre, "--strategy", "rr", "--strategy", "ad", "--strategy", "rr", .. marker]);
        cases.Add([.. pre, "--strategy", "weighted", "--strategy", "ADAPTIVE", "--strategy", "leastconn", .. marker]);
        cases.Add([.. pre, "--strategy", "adaptive", "--strategy", "adaptive", .. marker]);
        return cases;
    }

    [Theory]
    [MemberData(nameof(BenchmarkAdaptiveStrategyOptions))]
    public void Benchmark_StrategyAdaptive_EveryOccurrence_Exits2BeforeAnyWork(string[] args)
    {
        var result = RunCli(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: benchmark does not support --strategy adaptive (it is a static planner " +
                     "with no runtime feedback). Use 'transfer' or 'relay' for adaptive, or " +
                     "choose rr|weighted|leastconn here.", result.StdErr.Trim());
        Assert.DoesNotContain("did not match any adapter", result.StdErr, StringComparison.Ordinal);
        Assert.Empty(result.StdOut);
    }

    [Theory]
    [InlineData("rr")]
    [InlineData("roundrobin")]
    [InlineData("weighted")]
    [InlineData("wrr")]
    [InlineData("lc")]
    [InlineData("leastconn")]
    [InlineData("RR")]
    public void Benchmark_StrategyValidValues_StillProceedPastValidation(string strategy)
    {
        // VELO-286 preservation: only Adaptive is rejected — every valid value and alias
        // still reaches NIC resolution (the marker proves it by failing later there).
        var result = RunCli(
            "benchmark", "--host", "127.0.0.1", "--port", "1",
            "--strategy", strategy, "--nic-exact", "__velo286_no_such_adapter__");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("did not match any adapter", result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public void Benchmark_StrategyValidDuplicates_KeepLastWinsPriority()
    {
        // VELO-286 preservation: multiple valid specs keep the existing last-wins priority —
        // the command proceeds (to NIC resolution) exactly as before.
        var result = RunCli(
            "benchmark", "--host", "127.0.0.1", "--port", "1",
            "--strategy", "rr", "--strategy", "weighted",
            "--nic-exact", "__velo286_no_such_adapter__");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("did not match any adapter", result.StdErr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ad")]
    [InlineData("Adaptive")]
    [InlineData("AD")]
    public void Transfer_StrategyAdaptiveAliases_StillProceedPastValidation(string strategy)
    {
        // VELO-286 preservation: the Adaptive rejection is benchmark-only — transfer keeps
        // accepting adaptive/ad (any casing), including behind a valid duplicate.
        var result = RunCli(
            "transfer", "--host", "127.0.0.1", "--port", "1",
            "--strategy", "rr", "--strategy", strategy,
            "--nic-exact", "__velo285_no_such_adapter__");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("did not match any adapter", result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public void Benchmark_UnknownDirection_Exits2WithDistinctError()
    {
        // VELO-35: an invalid --direction is rejected up front (before any traffic), so
        // no sink/source/host is required.
        (int exitCode, _, string stderr) = RunCli(
            "benchmark", "--host", "127.0.0.1", "--port", "1", "--direction", "sideways");

        Assert.Equal(2, exitCode);
        Assert.Contains("Unknown --direction", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Benchmark_UnknownDirection_IsValidatedBeforeNicResolution()
    {
        // VELO-35 review: --direction must be validated BEFORE NIC discovery / candidate
        // resolution, so an invalid value is a clear error even on a host with no candidate
        // NICs (headless Windows CI). Pairing it with a --nic-exact specifier that resolves
        // to nothing makes this environment-independent: if direction were checked after NIC
        // resolution, the NIC error would surface instead. The direction error must win.
        (int exitCode, _, string stderr) = RunCli(
            "benchmark", "--host", "127.0.0.1", "--port", "1",
            "--direction", "sideways", "--nic-exact", "__velo35_no_such_adapter__");

        Assert.Equal(2, exitCode);
        Assert.Contains("Unknown --direction", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("did not match any adapter", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Help_DocumentsDownloadDirectionAndSource()
    {
        // VELO-35: the download-direction acceptance path and its 'source' peer must be
        // discoverable from --help (acceptance scripts scan help output for capabilities).
        (int exitCode, string stdout, string _) = RunCli("--help");

        Assert.Equal(0, exitCode);
        Assert.Contains("--direction up|down", stdout, StringComparison.Ordinal);
        Assert.Contains("multilan source", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Transfer_LegacyNicNoMatch_StillExits2()
    {
        // Regression: the legacy --nic path keeps its existing behaviour — a substring
        // filter that matches no candidate ends in the pre-existing "no candidate NICs"
        // error with exit 2 (unchanged message and code).
        (int exitCode, _, string stderr) = RunCli(
            "transfer", "--host", "127.0.0.1", "--port", "1",
            "--nic", "__velo12_no_such_nic__");

        Assert.Equal(2, exitCode);
        Assert.Contains("No candidate NICs with a usable IPv4 address were found.", stderr, StringComparison.Ordinal);
    }

    // VELO-285: per-command required arguments plus a --nic-exact marker that matches nothing
    // on any machine. Together they make the ordering assertions environment-independent: if
    // the entry validation were ever removed, the command would proceed and fail at NIC
    // resolution with "did not match any adapter" instead of the option error, so the tests
    // below would fail — proving the checks run before NIC enumeration.
    private static readonly (string Command, string[] Required)[] Velo285NicOrderCommands =
    [
        ("benchmark", ["--host", "127.0.0.1", "--port", "1"]),
        ("transfer", ["--host", "127.0.0.1", "--port", "1"]),
        ("relay", ["--listen-port", "1", "--upstream-host", "127.0.0.1", "--upstream-port", "1"]),
        ("relay-udp", ["--listen-port", "1", "--upstream-host", "127.0.0.1", "--upstream-port", "1"]),
        ("proxy", []),
    ];

    public static TheoryData<string[]> StrategyBlankValueOptions()
    {
        string[] marker = ["--nic-exact", "__velo285_no_such_adapter__"];
        var cases = new TheoryData<string[]>();
        foreach ((string command, string[] required) in Velo285NicOrderCommands)
        {
            // No value, empty, whitespace-only, or the value slot taken by the next option.
            cases.Add([command, .. required, "--strategy", .. marker]);
            cases.Add([command, .. required, "--strategy", "", .. marker]);
            cases.Add([command, .. required, "--strategy", "  ", .. marker]);
            cases.Add([command, .. required, "--strategy", "--include-wireless", .. marker]);
            // A blank occurrence must not hide behind a valid duplicate — in either order,
            // and case-insensitively (option keys are matched OrdinalIgnoreCase).
            cases.Add([command, .. required, "--strategy", "", "--strategy", "rr", .. marker]);
            cases.Add([command, .. required, "--strategy", "rr", "--strategy", "  ", .. marker]);
            cases.Add([command, .. required, "--STRATEGY", "  ", "--strategy", "rr", .. marker]);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(StrategyBlankValueOptions))]
    public void StrategyBlankValue_Exits2BeforeAnyWork(string[] args)
    {
        // VELO-285: a valueless/blank --strategy must be an entry error (exit 2), never a
        // silent run with the default RoundRobin strategy.
        var result = RunCli(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: --strategy requires a non-empty <rr|weighted|leastconn|adaptive> value.",
            result.StdErr.Trim());
        Assert.DoesNotContain("did not match any adapter", result.StdErr, StringComparison.Ordinal);
        Assert.Empty(result.StdOut);
    }

    public static TheoryData<string[]> StrategyInvalidValueOptions()
    {
        string[] marker = ["--nic-exact", "__velo285_no_such_adapter__"];
        var cases = new TheoryData<string[]>();
        foreach ((string command, string[] required) in Velo285NicOrderCommands)
        {
            // Every occurrence is validated: an invalid spec cannot hide behind a valid
            // duplicate in either order (the command-side parse uses last-wins Value() and
            // would otherwise accept '--strategy bogus --strategy rr').
            cases.Add([command, .. required, "--strategy", "bogus", .. marker]);
            cases.Add([command, .. required, "--strategy", "bogus", "--strategy", "rr", .. marker]);
            cases.Add([command, .. required, "--strategy", "rr", "--strategy", "bogus", .. marker]);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(StrategyInvalidValueOptions))]
    public void StrategyInvalidValue_Exits2BeforeAnyWork(string[] args)
    {
        var result = RunCli(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: Unknown strategy 'bogus'.", result.StdErr.Trim());
        Assert.DoesNotContain("did not match any adapter", result.StdErr, StringComparison.Ordinal);
        Assert.Empty(result.StdOut);
    }

    public static TheoryData<string[]> BenchmarkDirectionBlankValueOptions()
    {
        string[] pre = ["--host", "127.0.0.1", "--port", "1"];
        string[] marker = ["--nic-exact", "__velo285_no_such_adapter__"];
        var cases = new TheoryData<string[]>();
        cases.Add(["benchmark", .. pre, "--direction", .. marker]);
        cases.Add(["benchmark", .. pre, "--direction", "", .. marker]);
        cases.Add(["benchmark", .. pre, "--direction", "  ", .. marker]);
        cases.Add(["benchmark", .. pre, "--direction", "--connections", "1", .. marker]);
        cases.Add(["benchmark", .. pre, "--direction", "", "--direction", "up", .. marker]);
        cases.Add(["benchmark", .. pre, "--direction", "up", "--direction", "  ", .. marker]);
        cases.Add(["benchmark", .. pre, "--DIRECTION", "  ", "--direction", "up", .. marker]);
        return cases;
    }

    [Theory]
    [MemberData(nameof(BenchmarkDirectionBlankValueOptions))]
    public void Benchmark_DirectionBlankValue_Exits2BeforeAnyWork(string[] args)
    {
        // VELO-285: a valueless/blank --direction must be an entry error (exit 2), never a
        // silent run as the default upload direction.
        var result = RunCli(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: --direction requires a non-empty <up|down|both> value.",
            result.StdErr.Trim());
        Assert.DoesNotContain("did not match any adapter", result.StdErr, StringComparison.Ordinal);
        Assert.Empty(result.StdOut);
    }

    [Theory]
    [InlineData("--direction", "bogus")]
    [InlineData("--direction", "bogus", "--direction", "up")]
    [InlineData("--direction", "up", "--direction", "bogus")]
    public void Benchmark_DirectionInvalidValue_Exits2BeforeAnyWork(params string[] options)
    {
        var result = RunCli(
            ["benchmark", "--host", "127.0.0.1", "--port", "1", .. options,
             "--nic-exact", "__velo285_no_such_adapter__"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: Unknown --direction 'bogus' (use up|down).", result.StdErr.Trim());
        Assert.DoesNotContain("did not match any adapter", result.StdErr, StringComparison.Ordinal);
        Assert.Empty(result.StdOut);
    }

    [Theory]
    [InlineData("benchmark", "--direction=up")]
    [InlineData("benchmark", "--DIRECTION=")]
    [InlineData("benchmark", "--strategy=rr")]
    [InlineData("benchmark", "--STRATEGY=adaptive")]
    [InlineData("benchmark", "--strategy=")]
    [InlineData("transfer", "--strategy=rr")]
    [InlineData("transfer", "--STRATEGY=")]
    [InlineData("relay", "--STRATEGY=weighted")]
    [InlineData("relay-udp", "--strategy=")]
    [InlineData("proxy", "--strategy=lc")]
    public void StrategyDirection_EqualsForm_Exits2(string command, string option)
    {
        // VELO-285: the '=' form would store the whole 'option=value' token as one unknown key,
        // leaving Value("strategy"/"direction") unset and silently falling through to the
        // default — so it is rejected like the integer options. The option name is echoed with
        // its original casing. The throw happens while ArgMap is built, before any required
        // argument or NIC work, so no other options are needed here.
        var result = RunCli(command, option);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal($"error: {option.Split('=')[0]} requires a separate value argument.",
            result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    [Theory]
    [InlineData("rr")]
    [InlineData("roundrobin")]
    [InlineData("weighted")]
    [InlineData("wrr")]
    [InlineData("lc")]
    [InlineData("leastconn")]
    [InlineData("adaptive")]
    public void StrategyValidValuesAndAliases_StillProceedPastValidation(string strategy)
    {
        // VELO-285 preservation: every valid value and alias must reach the command exactly as
        // before — the '--nic-exact' marker proves this by failing later, at NIC resolution.
        var result = RunCli(
            "transfer", "--host", "127.0.0.1", "--port", "1",
            "--strategy", strategy, "--nic-exact", "__velo285_no_such_adapter__");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("did not match any adapter", result.StdErr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("up")]
    [InlineData("upload")]
    [InlineData("send")]
    [InlineData("tx")]
    [InlineData("down")]
    [InlineData("download")]
    [InlineData("recv")]
    [InlineData("rx")]
    [InlineData("UP")]
    public void Benchmark_DirectionValidValuesAndAliases_StillProceedPastValidation(string direction)
    {
        var result = RunCli(
            "benchmark", "--host", "127.0.0.1", "--port", "1",
            "--direction", direction, "--nic-exact", "__velo285_no_such_adapter__");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("did not match any adapter", result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public void Benchmark_DirectionBoth_StillProceedsToNicResolution()
    {
        // VELO-285 preservation: 'both' stays owned by CmdBenchmark (two-port validation);
        // the entry only passes it through. Distinct in-range ports clear that check, so the
        // command reaches NIC resolution.
        var result = RunCli(
            "benchmark", "--host", "127.0.0.1", "--port", "1",
            "--direction", "both", "--source-port", "2",
            "--nic-exact", "__velo285_no_such_adapter__");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("did not match any adapter", result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public void OmittedStrategyAndDirection_KeepDefaults()
    {
        // VELO-285 preservation: omitting the options entirely keeps the previous behaviour —
        // no entry error; the command proceeds and fails only at NIC resolution.
        var result = RunCli(
            "benchmark", "--host", "127.0.0.1", "--port", "1",
            "--nic-exact", "__velo285_no_such_adapter__");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("did not match any adapter", result.StdErr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("benchmark", "--strategy")]
    [InlineData("benchmark", "--direction")]
    [InlineData("transfer", "--strategy")]
    public void HelpFlagAfterValuelessOption_StillExits0(string command, string option)
    {
        // VELO-285 preservation: the help check runs ahead of ArgMap, so a valueless option
        // followed by --help still shows usage and exits 0 — help priority is unchanged.
        var result = RunCli(command, option, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"multilan {command} ", result.StdOut, StringComparison.Ordinal);
        Assert.Equal("", result.StdErr);
    }
}
