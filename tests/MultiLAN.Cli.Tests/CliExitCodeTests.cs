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

    // VELO-287: the '=' form of --nic/--nic-exact stored the whole 'option=value' token as one
    // unknown key, leaving Value("nic"/"nic-exact") unset — NIC selection silently skipped the
    // requested adapter and traffic could start on unselected NICs. The equals form is now
    // rejected while ArgMap is built, before required-argument validation, NIC enumeration,
    // DNS, connections, or listening; the option name is echoed with its original casing.
    public static TheoryData<string, string> NicEqualsFormSpecs()
    {
        var cases = new TheoryData<string, string>();
        foreach ((string command, _) in Velo285NicOrderCommands)
        {
            cases.Add(command, "--nic=Ethernet");
            cases.Add(command, "--nic=");
            cases.Add(command, "--NIC=Ethernet");
            cases.Add(command, "--nic-exact=Ethernet");
            cases.Add(command, "--nic-exact=");
            cases.Add(command, "--NIC-EXACT=Ethernet");
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(NicEqualsFormSpecs))]
    public void NicEqualsForm_Exits2BeforeAnyWork(string command, string option)
    {
        // VELO-287: rejected while ArgMap is built — before required-argument validation (no
        // --host needed here), NIC enumeration, DNS, connections, or listening.
        var result = RunCli(command, option);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal($"error: {option.Split('=')[0]} requires a separate value argument.",
            result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    public static TheoryData<string[], string> NicEqualsFormMixedSpecs()
    {
        var cases = new TheoryData<string[], string>();
        foreach ((string command, _) in Velo285NicOrderCommands)
        {
            // The equals-form error wins regardless of position: a valid separate-form
            // duplicate cannot mask it, and an equals token never fills a preceding option's
            // value slot (value slots only consume tokens that do not start with '--').
            cases.Add([command, "--nic", "Ethernet", "--nic=Foo"], "--nic");
            cases.Add([command, "--nic=Foo", "--nic", "Ethernet"], "--nic");
            cases.Add([command, "--nic", "--nic=Bar"], "--nic");
            cases.Add([command, "--nic-exact", "--nic-exact=Foo"], "--nic-exact");
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(NicEqualsFormMixedSpecs))]
    public void NicEqualsFormMixedWithSeparateForm_Exits2(string[] args, string expectedOption)
    {
        var result = RunCli(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal($"error: {expectedOption} requires a separate value argument.",
            result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    public static TheoryData<string, string[]> NicExactBlankValueSpecs()
    {
        string[] marker = ["--nic-exact", "__velo287_no_such_adapter__"];
        var cases = new TheoryData<string, string[]>();
        foreach ((string command, _) in Velo285NicOrderCommands)
        {
            // No value, empty, whitespace-only, or the value slot taken by the next option.
            cases.Add(command, ["--nic-exact"]);
            cases.Add(command, ["--nic-exact", ""]);
            cases.Add(command, ["--nic-exact", "  ", .. marker]);
            // The core masking case: a blank occurrence must not hide behind a later valid
            // duplicate — in either order-independent casing (option keys match
            // OrdinalIgnoreCase), so '--NIC-EXACT <blank> --nic-exact <valid>' also errors.
            cases.Add(command, ["--nic-exact", "--nic-exact", "__velo287_no_such_adapter__"]);
            cases.Add(command, ["--NIC-EXACT", "--nic-exact", "__velo287_no_such_adapter__"]);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(NicExactBlankValueSpecs))]
    public void NicExactBlankValue_Exits2AtEntry(string command, string[] nicOptions)
    {
        // VELO-287: a missing/blank --nic-exact must be an entry error (exit 2) — never masked
        // by a later valid duplicate, never silently proceeding to selection. The marker
        // duplicate keeps the regression path deterministic: if the entry check were ever
        // removed, the command would proceed and fail at NIC resolution with "did not match
        // any adapter" instead of the blank-value error.
        var result = RunCli([command, .. nicOptions]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: --nic-exact requires a non-empty <name|id|ifIndex> value.",
            result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    [Theory]
    [InlineData("benchmark", "--nic=Ethernet")]
    [InlineData("benchmark", "--nic-exact=Ethernet")]
    [InlineData("transfer", "--nic=Ethernet")]
    [InlineData("transfer", "--nic-exact=Ethernet")]
    [InlineData("relay", "--nic=Ethernet")]
    [InlineData("relay", "--nic-exact=Ethernet")]
    [InlineData("relay-udp", "--nic=Ethernet")]
    [InlineData("relay-udp", "--nic-exact=Ethernet")]
    [InlineData("proxy", "--nic=Ethernet")]
    [InlineData("proxy", "--nic-exact=Ethernet")]
    public void NicEqualsFormWithHelpFlag_StillExits0(string command, string option)
    {
        // VELO-287 preservation: the help check runs ahead of ArgMap, so an equals-form NIC
        // spec followed by --help still shows usage and exits 0 — help priority is unchanged.
        var result = RunCli(command, option, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"multilan {command} ", result.StdOut, StringComparison.Ordinal);
        Assert.Equal("", result.StdErr);
    }

    [Fact]
    public void Transfer_NicExactWithSpaces_StillReachesAdapterResolution()
    {
        // VELO-287 preservation: a valid NIC name containing spaces must pass entry validation
        // unchanged and reach exact resolution, failing there with the "did not match" error —
        // spaces are not treated as blank.
        var result = RunCli(
            "transfer", "--host", "127.0.0.1", "--port", "1",
            "--nic-exact", "__velo287 no such adapter");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("did not match any adapter", result.StdErr, StringComparison.Ordinal);
    }

    public static TheoryData<string, string[]> Velo287NicOrderCommands()
    {
        var cases = new TheoryData<string, string[]>();
        foreach ((string command, string[] required) in Velo285NicOrderCommands)
            cases.Add(command, required);
        return cases;
    }

    [Theory]
    [MemberData(nameof(Velo287NicOrderCommands))]
    public void NicSubstringNoMatch_KeepsPreExistingError(string command, string[] required)
    {
        // VELO-287 preservation: the legacy --nic substring path keeps its existing behaviour —
        // a specifier that matches nothing ends in the pre-existing "no candidate NICs" error
        // (exit 2), message and code unchanged.
        var result = RunCli([command, .. required, "--nic", "__velo287 no such nic__"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("No candidate NICs with a usable", result.StdErr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--nic", "My NIC")]
    [InlineData("--nic-exact", "My NIC")]
    public void NicWithSpaces_PassesEntryValidationToCommandSide(string option, string value)
    {
        // VELO-287 preservation: a valid name containing spaces is not blank — entry validation
        // passes it through and the command-side required-argument check fires as before,
        // proving the spec reached the command unchanged.
        var result = RunCli("transfer", option, value);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("transfer requires --host", result.StdErr, StringComparison.Ordinal);
    }

    // VELO-288: the '=' form of sink/source '--bind' stored the whole 'option=value' token as
    // one unknown key, leaving Value("bind") unset — the listener silently bound IPAddress.Any
    // instead of the requested address. Missing/empty/whitespace values slipped through to
    // IPAddress.Any (or surfaced a generic parse error) as well. The '=' form is now rejected
    // while ArgMap is built (option name echoed with its original casing), and blank
    // occurrences are rejected at entry via HasBlankValue("bind") — which checks EVERY
    // occurrence, so a blank cannot hide behind a later valid duplicate — both before
    // CmdSink/CmdSource start listening.

    public static TheoryData<string, string> BindEqualsFormSpecs()
    {
        var cases = new TheoryData<string, string>();
        foreach (string command in new[] { "sink", "source" })
        {
            cases.Add(command, "--bind=127.0.0.1");
            cases.Add(command, "--bind=");
            cases.Add(command, "--BIND=127.0.0.1");
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(BindEqualsFormSpecs))]
    public void BindEqualsForm_Exits2BeforeListening(string command, string option)
    {
        // VELO-288: rejected while ArgMap is built — before port/bind work or listening (no
        // --port needed here). The option name is echoed with its original casing.
        var result = RunCli(command, option);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal($"error: {option.Split('=')[0]} requires a separate value argument.",
            result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    public static TheoryData<string[]> BindEqualsFormMixedSpecs()
    {
        var cases = new TheoryData<string[]>();
        foreach (string command in new[] { "sink", "source" })
        {
            // The '=' form error wins regardless of position: a valid separate-form duplicate
            // cannot mask it, and an '=' token never fills a preceding option's value slot
            // (value slots only consume tokens that do not start with '--').
            cases.Add([command, "--bind", "127.0.0.1", "--bind=10.0.0.1"]);
            cases.Add([command, "--bind=127.0.0.1", "--bind", "10.0.0.1"]);
            cases.Add([command, "--bind", "--bind=10.0.0.1"]);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(BindEqualsFormMixedSpecs))]
    public void BindEqualsFormMixedWithSeparateForm_Exits2(string[] args)
    {
        var result = RunCli(args);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: --bind requires a separate value argument.", result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    public static TheoryData<string, string[]> BindBlankValueSpecs()
    {
        var cases = new TheoryData<string, string[]>();
        foreach (string command in new[] { "sink", "source" })
        {
            // No value, empty, whitespace-only, or the value slot taken by the next option.
            cases.Add(command, ["--bind"]);
            cases.Add(command, ["--bind", ""]);
            cases.Add(command, ["--bind", "   "]);
            cases.Add(command, ["--bind", "--port", "1"]);
            // The core masking case: a blank occurrence must not hide behind a later valid
            // duplicate — in either order and casing (option keys match OrdinalIgnoreCase),
            // so '--BIND <blank> --bind <valid>' also errors.
            cases.Add(command, ["--bind", "--bind", "127.0.0.1"]);
            cases.Add(command, ["--bind", "", "--bind", "127.0.0.1"]);
            cases.Add(command, ["--BIND", "  ", "--bind", "127.0.0.1"]);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(BindBlankValueSpecs))]
    public void BindBlankValue_Exits2AtEntry(string command, string[] bindOptions)
    {
        // VELO-288: a missing/blank --bind must be an entry error (exit 2) — never masked by
        // a later valid duplicate, never silently proceeding to IPAddress.Any. The valid
        // duplicate keeps the regression path observable: if the entry check were ever
        // removed, the command would proceed on the duplicate's value and start listening —
        // the test would then fail on RunCli's 60s timeout (or on a different error for
        // values that fail to parse) instead of this assertion.
        var result = RunCli([command, .. bindOptions]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: --bind requires a non-empty <ip> value.", result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    [Theory]
    [InlineData("sink", "--bind=127.0.0.1")]
    [InlineData("sink", "--bind")]
    [InlineData("source", "--bind=127.0.0.1")]
    [InlineData("source", "--bind")]
    public void BindWithHelpFlag_StillExits0(string command, string option)
    {
        // VELO-288 preservation: the help check runs ahead of ArgMap, so an equals-form or
        // valueless --bind followed by --help still shows usage and exits 0 — help priority
        // is unchanged.
        var result = RunCli(command, option, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"multilan {command} ", result.StdOut, StringComparison.Ordinal);
        Assert.Equal("", result.StdErr);
    }

    [Fact]
    public void Source_ValidBind_StillReachesBufferCheck()
    {
        // VELO-288 preservation: a valid separate-form --bind passes the new entry check
        // unchanged and reaches CmdSource's existing work — failing on the pre-existing
        // --buffer validation (after bind parsing, before TcpSource is constructed), which
        // proves the spec was neither swallowed nor altered. (CliHelpTests carries a
        // Contains-based variant of this path; this asserts the exact diagnostic.)
        var result = RunCli("source", "--bind", "127.0.0.1", "--port", "0", "--buffer", "0");

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("error: --buffer must be > 0.", result.StdErr.Trim());
        Assert.Empty(result.StdOut);
    }

    [Fact]
    public void Sink_UnparseableBind_StillReachesAddressParse()
    {
        // VELO-288 preservation: an unparseable but non-blank --bind is not an entry error —
        // it passes the blank check and reaches CmdSink's existing IPAddress.Parse, which
        // rejects it (exit 2 with the generic parse diagnostic), proving the value flows to
        // the command instead of being swallowed. Dedicated parse diagnostics for malformed
        // IPs remain out of scope: the pre-existing FormatException behaviour is unchanged.
        var result = RunCli("sink", "--bind", "not-an-ip");

        Assert.Equal(2, result.ExitCode);
        Assert.StartsWith("error: ", result.StdErr.Trim(), StringComparison.Ordinal);
        Assert.Contains("invalid", result.StdErr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("listening", result.StdErr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("requires a non-empty", result.StdErr, StringComparison.Ordinal);
        Assert.Empty(result.StdOut);
    }

    [Fact]
    public void BindArgMap_ValidSeparateForm_IsResolvedAndNotBlank()
    {
        var options = new ArgMap(["--bind", "127.0.0.1"], "sink");

        Assert.Equal("127.0.0.1", options.Value("bind"));
        Assert.False(options.HasBlankValue("bind"));
    }

    [Fact]
    public void BindArgMap_DuplicateLastValueWins_BlankOccurrenceStillTracked()
    {
        var valid = new ArgMap(["--bind", "10.0.0.1", "--bind", "127.0.0.1"], "source");
        Assert.Equal("127.0.0.1", valid.Value("bind"));
        Assert.False(valid.HasBlankValue("bind"));

        // A blank occurrence is tracked even when a later valid duplicate supplies the
        // resolved value — the entry check rejects on HasBlankValue, not on Value.
        var masked = new ArgMap(["--bind", "", "--bind", "127.0.0.1"], "source");
        Assert.Equal("127.0.0.1", masked.Value("bind"));
        Assert.True(masked.HasBlankValue("bind"));
    }

    [Theory]
    [InlineData("--bind=127.0.0.1", "--bind")]
    [InlineData("--bind=", "--bind")]
    [InlineData("--BIND=127.0.0.1", "--BIND")]
    public void BindArgMap_EqualsForm_ThrowsWithOriginalCasing(string token, string expectedOption)
    {
        var ex = Assert.Throws<ArgumentException>(() => new ArgMap([token], "sink"));

        Assert.Equal($"{expectedOption} requires a separate value argument.", ex.Message);
    }

    public static TheoryData<string[]> BindArgMapBlankTokens()
    {
        var cases = new TheoryData<string[]>();
        cases.Add(["--bind"]);
        cases.Add(["--bind", ""]);
        cases.Add(["--bind", "   "]);
        cases.Add(["--bind", "--port", "1"]);
        cases.Add(["--bind", "127.0.0.1", "--bind"]);
        cases.Add(["--BIND", "  "]);
        return cases;
    }

    [Theory]
    [MemberData(nameof(BindArgMapBlankTokens))]
    public void BindArgMap_BlankOccurrences_AreTracked(string[] args)
    {
        var options = new ArgMap(args, "sink");

        Assert.True(options.HasBlankValue("bind"));
    }

    [Fact]
    public void BindArgMap_EqualsFormRejection_IsScopedToSinkAndSource()
    {
        // VELO-288 scope: only sink/source list 'bind' among their separate-value options —
        // other commands keep their existing handling (the '=' token is stored as one unknown
        // key and never resolves 'bind').
        foreach (string command in new[] { "benchmark", "transfer", "relay", "relay-udp", "proxy" })
        {
            var options = new ArgMap(["--bind=127.0.0.1"], command);

            Assert.False(options.Has("bind"));
        }
    }
}
