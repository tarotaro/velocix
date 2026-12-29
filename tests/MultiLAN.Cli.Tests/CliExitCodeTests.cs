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
}
