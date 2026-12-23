using System.IO.Pipes;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Ipc;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// Startup-log registration reporting (VELO-74 — closes the VELO-72 finding F1,
/// runbook 付録E.2): <c>WindowsPowerNotificationSource.Failure</c> was recorded but never
/// consumed, so the runbook §10.3 step 2 check "no failure recorded in the startup log"
/// was vacuous. The host now emits exactly one registration-result line per start; these
/// tests drive it with synthetic diagnostics so the failure branch is verifiable on any
/// OS (the native failure path itself only runs on Windows — that stays a §10
/// real-machine item; docs/adr/0016 honest boundary).
/// </summary>
public class PowerResumeRegistrationLogTests
{
    private static string UniquePipeName() => $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}";

    private static Func<NamedPipeServerStream> TestPipeFactory(string pipeName)
        => () => new NamedPipeServerStream(pipeName, PipeDirection.InOut, 8);

    private static MultiLANServiceOptions TestOptions(string pipeName) => new()
    {
        PipeName = pipeName,
        NicRefreshInterval = TimeSpan.FromHours(1), // deterministic: no periodic refresh during the test
        AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
    };

    /// <summary>
    /// Synthetic <see cref="IPowerResumeSignal"/> with a configurable registration
    /// diagnostic — stands in for the production signal's platform source outcome.
    /// </summary>
    private sealed class DiagnosticPowerResumeSignal : IPowerResumeSignal, IPowerResumeSignalDiagnostics
    {
        public DiagnosticPowerResumeSignal(bool hasPlatformSource, string? platformSourceFailure,
            params PowerNotificationRegistrationResult[] results)
        {
            RegistrationResults = results;
            HasPlatformSource = hasPlatformSource;
            PlatformSourceFailure = platformSourceFailure;
        }

        public event EventHandler? Resumed;
        public bool HasPlatformSource { get; }
        public string? PlatformSourceFailure { get; }
        public IReadOnlyList<PowerNotificationRegistrationResult> RegistrationResults { get; }

        /// <summary>Raises one resume notification (unused by these tests; keeps the seam complete).</summary>
        public void Raise() => Resumed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A signal without the diagnostics surface (custom embedding scenario).</summary>
    private sealed class BarePowerResumeSignal : IPowerResumeSignal
    {
        public event EventHandler? Resumed;

        /// <summary>Raises one resume notification (unused by these tests; keeps the seam complete).</summary>
        public void Raise() => Resumed?.Invoke(this, EventArgs.Empty);
    }

    private static async Task<MultiLANServiceHost> StartedHostAsync(
        IPowerResumeSignal? signal, CapturingLoggerFactory loggerFactory)
    {
        string pipeName = UniquePipeName();
        var host = new MultiLANServiceHost(
            TestOptions(pipeName),
            loggerFactory: loggerFactory,
            adapterSource: new MutableAdapterSource(),
            pipeFactory: TestPipeFactory(pipeName),
            powerResumeSignal: signal);
        await host.StartAsync();
        return host;
    }

    [Fact]
    public async Task Start_RegistrationFailure_IsLoggedAsOneWarningCarryingTheReason()
    {
        // The VELO-72 F1 scenario: the platform source recorded a native registration
        // failure and degraded to "no source" (fail-safe). The startup log must now show
        // it — this is what makes the runbook §10.3 step 2 check real.
        const string reason = "RegisterSuspendResumeNotification failed (Win32 error 5).";
        var logs = new CapturingLoggerFactory();
        await using var host = await StartedHostAsync(
            new DiagnosticPowerResumeSignal(hasPlatformSource: true, platformSourceFailure: reason), logs);

        Assert.Equal(IpcServiceState.Running, host.State); // fail-safe: the service still runs

        CapturedLogEntry[] warnings = logs.WithMessageContaining("Power notification registration FAILED")
            .Where(e => e.Level == LogLevel.Warning).ToArray();
        CapturedLogEntry entry = Assert.Single(warnings);
        Assert.Contains(reason, entry.Message, StringComparison.Ordinal); // the recorded reason travels with the line
        Assert.Equal(typeof(MultiLANServiceHost).FullName, entry.Category);
        Assert.Equal(IpcServiceState.Running, host.State);

        await host.StopAsync();
    }

    [Fact]
    public async Task Start_CleanRegistration_IsLoggedAsInformation_NamingBothRegistrations()
    {
        var logs = new CapturingLoggerFactory();
        await using var host = await StartedHostAsync(
            new DiagnosticPowerResumeSignal(hasPlatformSource: true, platformSourceFailure: null), logs);

        CapturedLogEntry entry = Assert.Single(logs.WithMessageContaining("Power notification registration succeeded")
            .Where(e => e.Level == LogLevel.Information).ToArray());
        Assert.Contains("RegisterSuspendResumeNotification", entry.Message, StringComparison.Ordinal);
        Assert.Contains("RegisterPowerSettingNotification", entry.Message, StringComparison.Ordinal);
        Assert.Empty(logs.WithMessageContaining("Power notification registration FAILED"));

        await host.StopAsync();
    }

    [Fact]
    public async Task Start_WithoutPlatformSource_IsLoggedAsNotWired_NeverAsASuccess()
    {
        // Non-Windows / synthetic: no OS source exists. The honest line says "not wired"
        // — the periodic fallback remains — and must not claim success or failure.
        var logs = new CapturingLoggerFactory();
        await using var host = await StartedHostAsync(
            new DiagnosticPowerResumeSignal(hasPlatformSource: false, platformSourceFailure: null), logs);

        CapturedLogEntry entry = Assert.Single(logs.WithMessageContaining("Power notification source not wired")
            .Where(e => e.Level == LogLevel.Information).ToArray());
        Assert.Empty(logs.WithMessageContaining("Power notification registration succeeded"));
        Assert.Empty(logs.WithMessageContaining("Power notification registration FAILED"));

        await host.StopAsync();
    }

    [Fact]
    public async Task Start_ExactlyOneRegistrationLine_PerStart()
    {
        // The runbook gate counts on ONE line: not zero (vacuous, the F1 defect) and
        // not several (ambiguous). Every start of the host emits exactly one.
        var logs = new CapturingLoggerFactory();
        string pipeName = UniquePipeName();
        await using var host = new MultiLANServiceHost(
            TestOptions(pipeName),
            loggerFactory: logs,
            adapterSource: new MutableAdapterSource(),
            pipeFactory: TestPipeFactory(pipeName),
            powerResumeSignal: new DiagnosticPowerResumeSignal(hasPlatformSource: true, platformSourceFailure: null));

        await host.StartAsync();
        await host.StopAsync();
        await host.StartAsync(); // second lifetime: the line is reported again, once per start
        await host.StopAsync();

        int registrationLines = logs.Entries.Count(e =>
            e.Message.Contains("Power notification registration", StringComparison.Ordinal)
            || e.Message.Contains("Power notification source not wired", StringComparison.Ordinal));
        Assert.Equal(2, registrationLines); // one per start — never zero, never doubled within a start

        Assert.Equal(2, logs.WithMessageContaining("Power notification registration succeeded")
            .Count(e => e.Level == LogLevel.Information));
    }

    [Fact]
    public async Task Start_SignalWithoutDiagnostics_LogsNoRegistrationClaim()
    {
        // Custom embedding with a signal that does not implement the diagnostics
        // surface: no registration outcome can be known — the host must not invent
        // one (no Information/Warning line at all; Debug-only is acceptable).
        var logs = new CapturingLoggerFactory();
        await using var host = await StartedHostAsync(new BarePowerResumeSignal(), logs);

        Assert.Equal(IpcServiceState.Running, host.State);
        Assert.DoesNotContain(logs.Entries, e =>
            (e.Message.Contains("Power notification", StringComparison.Ordinal))
            && e.Level != LogLevel.Debug);

        await host.StopAsync();
    }

    [Fact]
    public async Task Start_WithoutAnySignal_LogsNoRegistrationClaim()
    {
        // The pre-VELO-69 embedding (no signal at all): periodic-only re-detection.
        var logs = new CapturingLoggerFactory();
        await using var host = await StartedHostAsync(null, logs);

        Assert.Equal(IpcServiceState.Running, host.State);
        Assert.DoesNotContain(logs.Entries, e =>
            (e.Message.Contains("Power notification", StringComparison.Ordinal))
            && e.Level != LogLevel.Debug);

        await host.StopAsync();
    }

    // ---- VELO-90: one structured line per native API -----------------------------------

    private const string ApiResultMarker = "Power notification API result";

    private static PowerNotificationRegistrationResult Ok(string api)
        => new(api, PowerNotificationRegistrationStatus.Succeeded);

    private static PowerNotificationRegistrationResult Failed(string api, int error)
        => new(api, PowerNotificationRegistrationStatus.Failed, error);

    [Fact]
    public async Task Start_PartialFailure_LogsEachApiWithCodeAndFallbackState()
    {
        var logs = new CapturingLoggerFactory();
        await using var host = await StartedHostAsync(new DiagnosticPowerResumeSignal(
            true, "RegisterSuspendResumeNotification failed (Win32 error 5).",
            Ok(PowerNotificationApis.RegisterWindowClass),
            Ok(PowerNotificationApis.CreateWindow),
            Failed(PowerNotificationApis.SuspendResume, 5),
            Ok(PowerNotificationApis.PowerSetting)), logs);

        IReadOnlyList<CapturedLogEntry> lines = logs.WithMessageContaining(ApiResultMarker);
        Assert.Equal(4, lines.Count);
        Assert.All(lines, l => Assert.Equal(true, l.Properties["PeriodicFallbackActive"]));

        CapturedLogEntry failure = Assert.Single(lines, l => l.Level == LogLevel.Warning);
        Assert.Equal(PowerNotificationApis.SuspendResume, failure.Properties["Api"]);
        Assert.Equal(PowerNotificationRegistrationStatus.Failed, failure.Properties["Status"]);
        Assert.Equal("5", failure.Properties["Win32Error"]);
        Assert.Null(failure.Exception);
        Assert.Equal(
            "Power notification API result: Api=RegisterSuspendResumeNotification Status=Failed " +
            "Win32Error=5 ExceptionType=none PeriodicFallbackActive=True", failure.Message);

        // The other registration still delivers: the summary must not claim a total loss.
        CapturedLogEntry summary = Assert.Single(logs.WithMessageContaining("Power notification registration"));
        Assert.Contains("only partially available", summary.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("both-failed")]
    [InlineData("second-threw")] // the pump thread is gone, and with it the first registration
    [InlineData("message-loop-stopped")]
    public async Task Start_FailureThatStopsBothPaths_IsReportedAsUnavailable(string scenario)
    {
        PowerNotificationRegistrationResult[] results = scenario switch
        {
            "both-failed" => [Failed(PowerNotificationApis.SuspendResume, 5), Failed(PowerNotificationApis.PowerSetting, 87)],
            "second-threw" => [Ok(PowerNotificationApis.SuspendResume),
                new(PowerNotificationApis.PowerSetting, PowerNotificationRegistrationStatus.Failed, ExceptionType: "EntryPointNotFoundException")],
            _ => [Ok(PowerNotificationApis.SuspendResume), Ok(PowerNotificationApis.PowerSetting), Failed(PowerNotificationApis.MessageLoop, 6)],
        };
        var logs = new CapturingLoggerFactory();
        await using var host = await StartedHostAsync(
            new DiagnosticPowerResumeSignal(true, "synthetic failure.", results), logs);

        CapturedLogEntry summary = Assert.Single(logs.WithMessageContaining("Power notification registration"));
        Assert.Contains("re-detection is unavailable", summary.Message, StringComparison.Ordinal);
        Assert.Equal(results.Count(r => r.Status == PowerNotificationRegistrationStatus.Failed),
            logs.WithMessageContaining(ApiResultMarker).Count(l => l.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task Start_CleanRegistration_LogsApiResultsWithoutAnyWarning()
    {
        var logs = new CapturingLoggerFactory();
        await using var host = await StartedHostAsync(new DiagnosticPowerResumeSignal(true, null,
            Ok(PowerNotificationApis.SuspendResume), Ok(PowerNotificationApis.PowerSetting)), logs);

        Assert.Equal(2, logs.WithMessageContaining(ApiResultMarker).Count(l => l.Level == LogLevel.Information));
        Assert.DoesNotContain(logs.WithMessageContaining("Power notification"), l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task RegistrationFailure_PeriodicFallbackStillDetectsAnAdapterChange()
    {
        string pipeName = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = new MultiLANServiceHost(
            new MultiLANServiceOptions { PipeName = pipeName, NicRefreshInterval = TimeSpan.FromMilliseconds(50) },
            adapterSource: source,
            pipeFactory: TestPipeFactory(pipeName),
            powerResumeSignal: new DiagnosticPowerResumeSignal(true, "synthetic failure.",
                Failed(PowerNotificationApis.SuspendResume, 5), Failed(PowerNotificationApis.PowerSetting, 5)));
        await host.StartAsync();
        int callsAtStart = source.GetAdaptersCalls;

        // No signal is ever raised: only the periodic refresh can enumerate again.
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (source.GetAdaptersCalls < callsAtStart + 2 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(source.GetAdaptersCalls >= callsAtStart + 2, "The periodic refresh did not run.");
        Assert.Equal(IpcServiceState.Running, host.State);
    }
}
