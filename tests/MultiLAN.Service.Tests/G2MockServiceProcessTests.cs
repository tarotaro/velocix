using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-86: exit codes and crash behaviour of the real MultiLAN.Service executable, run as a
/// console-mode child process on a unique pipe. Nothing is registered with the SCM, so the
/// restart after a crash is performed by the test, not by Windows recovery actions (G2-b).
/// </summary>
[Trait("Gate", "G2-mock")]
public sealed class G2MockServiceProcessTests
{
    [Fact]
    [Trait("Case", "G2M-08")]
    public async Task KilledService_GuiReportsUnavailable_AndRestartComesBackDisabled()
    {
        string pipe = G2Gui.UniquePipeName();
        await using var gui = new G2Gui(pipe);

        using (var service = new ServiceProcess(pipe))
        {
            await service.WaitForGuiAsync(gui);
            await gui.Dashboard.ToggleProxyAsync();
            // Running with a physical NIC, WaitingForNics on machines without one: enabled either way.
            Assert.True(gui.Dashboard.IsProxyEnabled, gui.Dashboard.ProxyMessage + service.Output);

            service.Kill();
            Assert.NotEqual(0, await service.WaitForExitAsync());
        }

        await gui.WaitForAsync(vm => vm.ServiceAvailability == ServiceAvailability.Unavailable, "crash", refresh: true);
        Assert.StartsWith("Service unreachable:", gui.Dashboard.ServiceDetail);
        Assert.False(await G2Gui.IsListeningAsync(gui.Port));

        using var restarted = new ServiceProcess(pipe);
        await restarted.WaitForGuiAsync(gui);
        Assert.False(gui.Dashboard.IsProxyEnabled);
        Assert.Equal(IpcProxyState.Disabled, gui.Connection.Current.Proxy!.State);
        Assert.False(await G2Gui.IsListeningAsync(gui.Port));
    }

    [Fact]
    [Trait("Case", "G2M-09")]
    public async Task StartFailure_ExitsWithCode1_AndLogsTheReason()
    {
        // "anonymous" is a reserved pipe name on every OS, so the IPC server cannot start.
        using var service = new ServiceProcess("anonymous");

        Assert.Equal(1, await service.WaitForExitAsync());
        Assert.Contains("Service host failed to start; exiting non-zero", service.Output);
    }

    [UnixFact]
    [Trait("Case", "G2M-10")]
    public async Task GracefulStop_ExitsWithCode0_AndReleasesTheProxy()
    {
        string pipe = G2Gui.UniquePipeName();
        await using var gui = new G2Gui(pipe);
        using var service = new ServiceProcess(pipe);
        await service.WaitForGuiAsync(gui);
        await gui.Dashboard.ToggleProxyAsync();
        Assert.True(gui.Dashboard.IsProxyEnabled, gui.Dashboard.ProxyMessage + service.Output);

        service.Terminate();

        int exitCode = await service.WaitForExitAsync();
        Assert.True(exitCode == 0, $"exit code {exitCode}{service.Output}");
        Assert.Contains("no Windows network configuration was changed", service.Output);
        Assert.False(await G2Gui.IsListeningAsync(gui.Port));
        await gui.WaitForAsync(vm => vm.ServiceAvailability == ServiceAvailability.Unavailable, "stop", refresh: true);
    }

    /// <summary>Reported as skipped (not passed) on Windows, where SIGTERM does not exist.</summary>
    private sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Graceful stop uses SIGTERM; on Windows it is the SCM stop in runbook G2-b.";
        }
    }

    private sealed class ServiceProcess : IDisposable
    {
        private const int SigTerm = 15;
        private readonly Process _process;
        private readonly StringBuilder _output = new();

        public ServiceProcess(string pipeName)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add(typeof(MultiLANServiceHost).Assembly.Location);
            start.ArgumentList.Add("--console");
            start.Environment["MultiLANService__PipeName"] = pipeName;
            start.Environment["Logging__EventLog__LogLevel__Default"] = "None"; // keep test noise out of the event log

            _process = new Process { StartInfo = start };
            _process.OutputDataReceived += (_, e) => Append(e.Data);
            _process.ErrorDataReceived += (_, e) => Append(e.Data);
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public string Output
        {
            get { lock (_output) return Environment.NewLine + _output; }
        }

        public async Task WaitForGuiAsync(G2Gui gui)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                await gui.Connection.RefreshAsync();
                if (gui.Dashboard.ServiceAvailability == ServiceAvailability.Connected) return;
                if (_process.HasExited || clock.Elapsed > TimeSpan.FromSeconds(60))
                    Assert.Fail($"Service process never became reachable ({gui.Dashboard.ServiceDetail}).{Output}");
                await Task.Delay(100);
            }
        }

        public void Kill() => _process.Kill();

        public void Terminate() => Assert.Equal(0, SendSignal(_process.Id, SigTerm));

        /// <summary>Waits for exit and for the redirected output to drain.</summary>
        public async Task<int> WaitForExitAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await _process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"Service process did not exit.{Output}");
            }
            return _process.ExitCode;
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill();
                _process.WaitForExit(10_000);
            }
            _process.Dispose();
        }

        private void Append(string? line)
        {
            if (line is null) return;
            lock (_output) _output.AppendLine(line);
        }

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static extern int SendSignal(int pid, int signal);
    }
}
