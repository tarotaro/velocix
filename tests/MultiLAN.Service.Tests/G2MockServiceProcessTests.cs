using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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
        AssertNoCleanHostStop(service);
    }

    /// <summary>
    /// VELO-87. The fault is real, not injected into the service. On Windows another server
    /// instance takes the last free slot of the pipe, so creating the next one fails (pipe busy).
    /// On Unix the idle timeout closes the only instance, and binding the next socket fails
    /// because its directory is gone.
    /// </summary>
    [Fact]
    [Trait("Case", "G2M-14")]
    public async Task IpcRetryLimit_ExitsWithCode1_ReleasesTheProxy_AndRestartReconnects()
    {
        DirectoryInfo? socketDirectory = OperatingSystem.IsWindows() ? null : Directory.CreateTempSubdirectory("g2m");
        string pipe = socketDirectory is null ? G2Gui.UniquePipeName() : Path.Combine(socketDirectory.FullName, "p");
        try
        {
            await using var gui = new G2Gui(pipe);
            using (var service = new ServiceProcess(pipe,
                ("MaxConcurrentConnections", OperatingSystem.IsWindows() ? "3" : "1"),
                ("ConnectionIdleTimeout", "00:00:02"),
                ("AcceptLoopRetryDelay", "00:00:00.050"),
                ("MaxAcceptLoopRetries", "2")))
            {
                // One connection enables the proxy, then goes idle without closing.
                using var idleClient = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                await idleClient.ConnectAsync(60_000);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await IpcFraming.WriteJsonFrameAsync(idleClient, new IpcRequest
                {
                    Id = 1,
                    Method = IpcMethods.ProxyStart,
                    Protocol = IpcProtocol.Version,
                    Params = JsonSerializer.SerializeToElement(
                        new IpcProxyStartParams { Port = gui.Port, UserConsent = true }, IpcJson.Options),
                }, timeout.Token);
                IpcResponse? started = await IpcFraming.ReadJsonFrameAsync<IpcResponse>(
                    idleClient, IpcProtocol.DefaultMaxResponseBytes, timeout.Token);
                Assert.True(started?.Ok, service.Output);

                // Windows: instances = idleClient's + the service's next one + the blocker = 3 (full).
                // The two clients occupy the latter two, so the service needs a fourth.
                using NamedPipeServerStream? blocker = OperatingSystem.IsWindows()
                    ? new NamedPipeServerStream(pipe, PipeDirection.InOut, 3)
                    : null;
                using var second = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
                using var third = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
                if (blocker is not null)
                {
                    await second.ConnectAsync(10_000);
                    await third.ConnectAsync(10_000);
                }
                socketDirectory?.Delete(recursive: true);

                int exitCode = await service.WaitForExitAsync();
                Assert.True(exitCode == 1, $"exit code {exitCode}{service.Output}");
                Assert.Contains("IPC accept loop gave up after 3 consecutive faults", service.Output);
                Assert.Contains("exiting with code 1", service.Output);
                Assert.Contains("no Windows network configuration was changed", service.Output); // cleaned up first
                AssertNoCleanHostStop(service);
            }

            await gui.WaitForAsync(vm => vm.ServiceAvailability == ServiceAvailability.Unavailable, "exit", refresh: true);
            Assert.False(await G2Gui.IsListeningAsync(gui.Port));

            socketDirectory?.Create();
            using var restarted = new ServiceProcess(pipe);
            await restarted.WaitForGuiAsync(gui);
            Assert.Equal(IpcProxyState.Disabled, gui.Connection.Current.Proxy!.State);
        }
        finally
        {
            if (socketDirectory is not null && Directory.Exists(socketDirectory.FullName))
                socketDirectory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A generic-host stop is what makes the Windows service lifetime report a normal stop to the
    /// SCM (no recovery), whatever the exit code. Fatal exits must not go through it.
    /// </summary>
    private static void AssertNoCleanHostStop(ServiceProcess service)
        => Assert.DoesNotContain("Application is shutting down", service.Output);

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
        Assert.DoesNotContain("exiting with code", service.Output);
        Assert.False(await G2Gui.IsListeningAsync(gui.Port));
        await gui.WaitForAsync(vm => vm.ServiceAvailability == ServiceAvailability.Unavailable, "stop", refresh: true);
    }

    /// <summary>
    /// VELO-98: the acceptance evidence reaches the file of the real executable, also when the
    /// process is killed, and polling does not fill the bounded log.
    /// </summary>
    [Fact]
    [Trait("Case", "G2M-15")]
    public async Task FileLog_KeepsAuditEvidence_AcrossAKill_WithoutPollingNoise()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("velo98");
        try
        {
            string logs = Path.Combine(temp.FullName, "logs");
            string pipe = G2Gui.UniquePipeName();
            await using var gui = new G2Gui(pipe);
            using var service = new ServiceProcess(pipe, ("FileLog__Directory", logs));
            await service.WaitForGuiAsync(gui);
            await gui.Dashboard.ToggleProxyAsync();
            Assert.True(gui.Dashboard.IsProxyEnabled, gui.Dashboard.ProxyMessage + service.Output);

            await FileLogReader.WaitForAsync(logs, "proxy.start -> ok", service);
            service.Kill();
            await service.WaitForExitAsync();

            string log = FileLogReader.ReadAll(logs);
            Assert.Contains("MultiLAN service host started", log);
            Assert.Contains("Power notification", log); // succeeded, FAILED or not wired: the outcome is on record
            Assert.Contains(" status ok in ", service.Output);
            Assert.DoesNotContain(" status ok in ", log);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    [Trait("Case", "G2M-16")]
    public async Task FileLog_Unwritable_DoesNotStopTheService()
    {
        string notADirectory = Path.GetTempFileName();
        try
        {
            string pipe = G2Gui.UniquePipeName();
            await using var gui = new G2Gui(pipe);
            using var service = new ServiceProcess(pipe,
                ("FileLog__Directory", Path.Combine(notADirectory, "logs")), ("FileLog__MaxFiles", "many"));
            await service.WaitForGuiAsync(gui);
            await gui.Dashboard.ToggleProxyAsync();

            Assert.True(gui.Dashboard.IsProxyEnabled, gui.Dashboard.ProxyMessage + service.Output);
            // Reported by the log writer thread, so it can arrive after the IPC responses.
            await service.WaitForOutputAsync("File log cannot be written; the service keeps running");
            Assert.Contains("FileLog:MaxFiles must be a number", service.Output);
        }
        finally { File.Delete(notADirectory); }
    }

    [Fact]
    [Trait("Case", "G2M-17")]
    public async Task FileLog_KeepsTheReasonOfAFatalExit()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("velo98");
        try
        {
            using var service = new ServiceProcess("anonymous", ("FileLog__Directory", temp.FullName));
            Assert.Equal(1, await service.WaitForExitAsync());
            Assert.Contains("Service host failed to start; exiting non-zero", FileLogReader.ReadAll(temp.FullName));
        }
        finally { temp.Delete(recursive: true); }
    }

    private static class FileLogReader
    {
        /// <summary>FileShare.ReadWrite: the service still has the file open for writing.</summary>
        public static string ReadAll(string directory)
        {
            var text = new StringBuilder();
            if (!Directory.Exists(directory)) return "";
            foreach (string path in Directory.GetFiles(directory).Order())
            {
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                text.Append(reader.ReadToEnd());
            }
            return text.ToString();
        }

        public static async Task WaitForAsync(string directory, string text, ServiceProcess service)
        {
            var clock = Stopwatch.StartNew();
            while (!ReadAll(directory).Contains(text, StringComparison.Ordinal))
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(20))
                    Assert.Fail($"'{text}' never reached the log file.{service.Output}");
                await Task.Delay(50);
            }
        }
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
        private readonly Thread[] _outputReaders;

        public ServiceProcess(string pipeName, params (string Name, string Value)[] options)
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
            foreach ((string name, string value) in options)
                start.Environment[$"MultiLANService__{name}"] = value;
            start.Environment["Logging__EventLog__LogLevel__Default"] = "None"; // keep test noise out of the event log

            _process = new Process { StartInfo = start };
            _process.Start();
            // Not BeginOutputReadLine: on Windows it blocks a thread-pool thread per stream for the
            // life of the process. On a 2-CPU CI runner that is the whole initial pool, and client
            // connects then time out without having been tried (VELO-105).
            _outputReaders = [ReadOutput(_process.StandardOutput), ReadOutput(_process.StandardError)];
        }

        private Thread ReadOutput(StreamReader reader)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    while (reader.ReadLine() is { } line)
                        lock (_output) _output.AppendLine(line);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // The process was disposed while its output was still being read.
                }
            }) { IsBackground = true, Name = "service process output" };
            thread.Start();
            return thread;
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

        public async Task WaitForOutputAsync(string text)
        {
            var clock = Stopwatch.StartNew();
            while (!Output.Contains(text, StringComparison.Ordinal))
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(20))
                    Assert.Fail($"'{text}' never appeared in the service output.{Output}");
                await Task.Delay(50);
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
            foreach (Thread reader in _outputReaders)
                Assert.True(reader.Join(TimeSpan.FromSeconds(20)), $"Service output did not end.{Output}");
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

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static extern int SendSignal(int pid, int signal);
    }
}
