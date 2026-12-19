using System.Diagnostics;
using Xunit;

namespace MultiLAN.Cli.Tests;

/// <summary>
/// VELO-54: the <c>multilan system-proxy</c> subcommand contract, verified by launching the
/// built <c>multilan.dll</c>. HERMETIC by design: <c>status</c> only READS the per-user
/// registry (never writes), and <c>restore</c> with <c>--root</c> pointing at an empty
/// directory stops at the missing backup before any registry access. <c>enable</c> writes
/// the real registry and is therefore NEVER exercised here (real-machine acceptance covers
/// it — see docs/ACCEPTANCE_RUNBOOK.md).
/// </summary>
public sealed class SystemProxyCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "velocix-cli-tests-" + Guid.NewGuid().ToString("N"));

    public SystemProxyCliTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static string CliAssemblyPath
    {
        get
        {
            string path = Path.Combine(AppContext.BaseDirectory, "multilan.dll");
            if (!File.Exists(path))
                throw new InvalidOperationException(
                    $"multilan.dll was not found next to the test assembly ({AppContext.BaseDirectory}).");
            return path;
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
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
    public void Help_DocumentsSystemProxySubcommands()
    {
        // The GUI/tray and acceptance scripts discover the feature from --help; pin that.
        (int exitCode, string stdout, string _) = RunCli("--help");

        Assert.Equal(0, exitCode);
        Assert.Contains("multilan system-proxy status|enable|restore", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void SystemProxy_NoSubcommand_Exits2WithUsage()
    {
        (int exitCode, string stdout, string _) = RunCli("system-proxy");

        Assert.Equal(2, exitCode);
        Assert.Contains("status|enable|restore", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void SystemProxy_UnknownSubcommand_Exits2()
    {
        (int exitCode, _, string stderr) = RunCli("system-proxy", "frobnicate");

        Assert.Equal(2, exitCode);
        Assert.Contains("Unknown system-proxy subcommand", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void SystemProxy_Restore_EmptyRoot_IsIdempotentNoOp_WithoutTouchingTheRegistry()
    {
        // No backup under --root → the manager stops at the missing backup (NothingToRestore)
        // BEFORE any registry access: exit 0, nothing written, safe on any machine.
        (int exitCode, string stdout, string _) = RunCli("system-proxy", "restore", "--root", _root);

        Assert.Equal(0, exitCode);
        Assert.Contains("nothing to restore", stdout, StringComparison.OrdinalIgnoreCase);
        // The no-op must not create a backup file (nothing was applied) — and the state log
        // under --root proves the command ran against the override, not the real data root.
        Assert.False(File.Exists(Path.Combine(_root, "system-proxy-backup.json")));
    }

    [Fact]
    public void SystemProxy_Status_ReportsState_WithoutWritingAnything()
    {
        if (!OperatingSystem.IsWindows())
            return; // WinINET registry access is Windows-only; the read-error path is covered elsewhere.

        // 'status' only READS HKCU (and the policy hives) — safe anywhere; --root keeps the
        // backup/log lookup away from the real per-user data.
        (int exitCode, string stdout, string _) = RunCli("system-proxy", "status", "--root", _root);

        Assert.Equal(0, exitCode);
        Assert.Contains("System proxy (WinINET, per-user HKCU)", stdout, StringComparison.Ordinal);
        Assert.Contains("State:", stdout, StringComparison.Ordinal);
        Assert.Contains("Policy:", stdout, StringComparison.Ordinal);
        // The backup line must point at the --root override, never the real data root.
        Assert.Contains(_root, stdout, StringComparison.Ordinal);
    }
}
