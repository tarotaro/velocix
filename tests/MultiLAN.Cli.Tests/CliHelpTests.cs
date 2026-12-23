using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace MultiLAN.Cli.Tests;

/// <summary>
/// VELO-92: <c>--help</c>/<c>-h</c> on a subcommand prints help and exits 0 without running the
/// command. The listeners used here are loopback-only.
/// </summary>
public class CliHelpTests
{
    [Theory]
    [InlineData("list")]
    [InlineData("benchmark")]
    [InlineData("transfer")]
    [InlineData("relay")]
    [InlineData("relay-udp")]
    [InlineData("proxy")]
    [InlineData("sink")]
    [InlineData("source")]
    public void SubcommandHelp_PrintsUsageAndExits0(string command)
    {
        foreach (string flag in new[] { "--help", "-h" })
        {
            (int exitCode, string stdout, string stderr) = CliExitCodeTests.RunCli(command, flag);

            Assert.Equal(0, exitCode);
            Assert.Contains($"multilan {command} ", stdout, StringComparison.Ordinal);
            Assert.Equal("", stderr);
        }
    }

    /// <summary>
    /// The requested port is already held by the test, so any attempt to bind it fails with
    /// exit 2 (see <see cref="WithoutHelp_OccupiedPort_Exits2"/>). Exit 0 therefore proves that
    /// no bind was attempted, without having to poll for a briefly opened port.
    /// </summary>
    [Theory]
    [InlineData("sink", "--help")]
    [InlineData("sink", "-h")]
    [InlineData("source", "--help")]
    [InlineData("source", "-h")]
    public void Help_DoesNotAttemptToBind(string command, string flag)
    {
        using TcpListener occupied = OccupyLoopbackPort(out string port);

        (int trailing, _, string trailingErr) =
            CliExitCodeTests.RunCli(command, "--bind", "127.0.0.1", "--port", port, flag);
        (int leading, _, string leadingErr) =
            CliExitCodeTests.RunCli(command, flag, "--bind", "127.0.0.1", "--port", port);

        Assert.Equal((0, ""), (trailing, trailingErr));
        Assert.Equal((0, ""), (leading, leadingErr));
    }

    [Theory]
    [InlineData("sink")]
    [InlineData("source")]
    public void WithoutHelp_OccupiedPort_Exits2(string command)
    {
        using TcpListener occupied = OccupyLoopbackPort(out string port);

        (int exitCode, _, string stderr) =
            CliExitCodeTests.RunCli(command, "--bind", "127.0.0.1", "--port", port);

        Assert.Equal(2, exitCode);
        Assert.StartsWith("error: ", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sink")]
    [InlineData("source")]
    public void ShortHelpInOptionValuePosition_ShowsHelp(string command)
    {
        (int exitCode, string stdout, _) = CliExitCodeTests.RunCli(command, "--port", "-h");

        Assert.Equal(0, exitCode);
        Assert.Contains("Usage:", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownCommandWithHelp_StillExits2()
    {
        (int exitCode, _, string stderr) = CliExitCodeTests.RunCli("__velo92_unknown__", "--help");

        Assert.Equal(2, exitCode);
        Assert.Contains("Unknown command", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Source_InvalidBuffer_StillExits2()
    {
        (int exitCode, _, string stderr) =
            CliExitCodeTests.RunCli("source", "--bind", "127.0.0.1", "--port", "0", "--buffer", "0");

        Assert.Equal(2, exitCode);
        Assert.Contains("--buffer must be > 0", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sink", "TCP sink listening on 127.0.0.1:")]
    [InlineData("source", "TCP source streaming on 127.0.0.1:")]
    public async Task WithoutHelp_StillListens(string command, string banner)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in new[] { CliExitCodeTests.CliAssemblyPath, command, "--bind", "127.0.0.1", "--port", "0" })
            psi.ArgumentList.Add(a);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using Process p = Process.Start(psi)!;
        try
        {
            // --port 0 lets the OS choose; the banner reports the port actually bound.
            string? line = await p.StandardError.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            Assert.StartsWith(banner, line, StringComparison.Ordinal);
            int port = int.Parse(line[banner.Length..].Split('.', ' ')[0]);

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            if (command == "source")
                Assert.True(await client.GetStream().ReadAsync(new byte[1024], timeout.Token) > 0);
        }
        finally
        {
            p.Kill(entireProcessTree: true);
            p.WaitForExit();
        }
    }

    private static TcpListener OccupyLoopbackPort(out string port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
        return listener;
    }
}
