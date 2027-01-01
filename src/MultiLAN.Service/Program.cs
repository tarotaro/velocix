using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiLAN.Core.Detection;
using MultiLAN.Service;
using MultiLAN.Service.Logging;

// Phase 4 service host entry point (VELO-7).
//
// ONE host logic (MultiLANServiceHost) for both execution modes:
//   - Windows service (SCM): automatic when the process is started by the Service Control
//     Manager (unless --console is passed). Registration/startup requires an elevated
//     prompt and is NOT a CI success condition — see docs/BUILD_GUIDE.md.
//   - Console (development/testing): any other start, or --console on Windows. Runs the
//     identical lifecycle with Ctrl+C shutdown.
//
// The service never changes Windows network configuration and needs no admin rights for
// console mode (NIC detection is read-only). No credentials or TLS material is stored.

bool windowsServiceMode =
    OperatingSystem.IsWindows()
    && !args.Contains("--console", StringComparer.Ordinal)
    && WindowsServiceHelpers.IsWindowsService();

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<MultiLANServiceOptions>(
    builder.Configuration.GetSection("MultiLANService"));
if (windowsServiceMode)
    builder.Services.PostConfigure<MultiLANServiceOptions>(o =>
    {
        o.AppRulesFile ??= MultiLANServiceOptions.DefaultAppRulesFile;
        o.EngineStrategyFile ??= MultiLANServiceOptions.DefaultEngineStrategyFile;
    });

// Deterministic logging: one console provider everywhere; the Windows event log is added
// only on Windows (AddEventLog throws PlatformNotSupportedException when registered on
// other platforms).
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss.fff ";
});
if (OperatingSystem.IsWindows())
    builder.Logging.AddEventLog();

// VELO-98: bounded JSON log under %ProgramData%\VELOCIX\logs. On by default as a Windows service;
// console mode writes one only when MultiLANService:FileLog:Directory is set.
var fileLogProblems = new List<string>();
FileLogOptions? fileLogOptions = FileLogOptions.Load(builder.Configuration, windowsServiceMode, fileLogProblems);
FileLoggerProvider? fileLog = fileLogOptions is null ? null : new FileLoggerProvider(fileLogOptions);
if (fileLog is not null)
    builder.Services.AddSingleton<ILoggerProvider>(_ => fileLog); // via a factory, so the container disposes (flushes) it

// VELO-60: the production NIC change-signal source (user-mode NetworkChange notification;
// no admin rights, no drivers, no Windows setting changes). Registered as a singleton so
// the container disposes it (OS unsubscribe) at shutdown; the host only subscribes/unsubscribes.
builder.Services.AddSingleton<SystemNicChangeSignal>();

// VELO-69: the production power-resume signal source (Windows suspend/resume +
// power-setting notifications via a hidden message window; no admin rights, no drivers,
// no Windows setting changes — a no-op on non-Windows). Same singleton/ownership rule
// as above: the container disposes it at shutdown, the host only subscribes/unsubscribes.
builder.Services.AddSingleton<SystemPowerResumeSignal>();

// Explicit registration: the host's optional seam parameters (adapter source, engine
// factory, pipe factory) are test/embedding seams, not services — the container must not
// try to resolve them.
builder.Services.AddSingleton(sp => new MultiLANServiceHost(
    sp.GetRequiredService<IOptions<MultiLANServiceOptions>>().Value,
    sp.GetRequiredService<ILoggerFactory>(),
    nicChangeSignal: sp.GetRequiredService<SystemNicChangeSignal>(),
    powerResumeSignal: sp.GetRequiredService<SystemPowerResumeSignal>()));
builder.Services.AddHostedService(sp => new MultiLANServiceLifetime(
    sp.GetRequiredService<MultiLANServiceHost>(),
    sp.GetRequiredService<ILogger<MultiLANServiceLifetime>>(),
    exitCode =>
    {
        // Environment.Exit skips container disposal, and the console and file loggers write from
        // a queue: dispose them first or the reason for the exit is lost. The factory does not
        // dispose providers that come from the container.
        foreach (ILoggerProvider provider in sp.GetServices<ILoggerProvider>())
            provider.Dispose();
        Environment.Exit(exitCode);
    }));

if (windowsServiceMode)
    builder.Services.AddWindowsService(o => o.ServiceName = MultiLANServiceOptions.DefaultServiceName);

using IHost host = builder.Build();

ILogger fileLogStatus = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<FileLoggerProvider>();
foreach (string problem in fileLogProblems)
    fileLogStatus.LogWarning("File log setting ignored: {Problem}", problem);
if (fileLog is not null)
{
    fileLog.StateChanged = error =>
    {
        if (error is null)
            fileLogStatus.LogInformation("File log is being written again");
        else
            fileLogStatus.LogWarning(error, "File log cannot be written; the service keeps running and retries");
    };
    fileLogStatus.LogInformation("File log directory: {Directory} (at most {MaxFiles} files of {MaxFileBytes} bytes)",
        fileLogOptions!.Directory, fileLogOptions.MaxFiles, fileLogOptions.MaxFileBytes);
}

// RunAsync completes when the host shuts down (Ctrl+C in console mode, SCM stop/shutdown
// in service mode). On a fatal failure (start failure, IPC retry limit) it never completes:
// MultiLANServiceLifetime terminates the process with exit code 1, without reporting a clean
// stop, so SCM recovery actions (sc failure) can react.
await host.RunAsync();
