using MultiLAN.Core.Engine;
using MultiLAN.Core.Health;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Service;

/// <summary>
/// Configuration for <see cref="MultiLANServiceHost"/> and its IPC server. Bound from the
/// "MultiLANService" configuration section (appsettings.json / environment / CLI) in
/// <see cref="Program"/>, or constructed directly by tests and embedders. All values are
/// validated by the host at construction time.
/// </summary>
public sealed class MultiLANServiceOptions
{
    /// <summary>SCM service name used when running as a Windows service.</summary>
    public const string DefaultServiceName = "MultiLAN";

    /// <summary>
    /// Named pipe name (Windows: <c>\\.\pipe\&lt;PipeName&gt;</c>; Unix: the runtime maps it to a
    /// Unix domain socket). Defaults to the shared <see cref="IpcProtocol.DefaultPipeName"/>
    /// constant so server and client can never drift apart.
    /// </summary>
    public string PipeName { get; init; } = IpcProtocol.DefaultPipeName;

    /// <summary>Maximum inbound request frame body size in bytes (larger frames are rejected).</summary>
    public int MaxRequestBytes { get; init; } = IpcProtocol.DefaultMaxRequestBytes;

    /// <summary>Maximum outbound response frame body size in bytes (enforced before writing).</summary>
    public int MaxResponseBytes { get; init; } = IpcProtocol.DefaultMaxResponseBytes;

    /// <summary>
    /// Maximum concurrently handled IPC connections. The accept loop applies backpressure
    /// (it stops accepting new pipe instances) while the limit is reached.
    /// </summary>
    public int MaxConcurrentConnections { get; init; } = 8;

    /// <summary>
    /// How long an idle connection may stay open without sending another request before the
    /// server closes it. Short-lived (one-request-per-connection) GUI clients are unaffected.
    /// </summary>
    public TimeSpan ConnectionIdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Interval of the background NIC re-detection loop. USB NIC plug/unplug, link
    /// changes and sleep/resume are additionally picked up immediately by the event
    /// paths (VELO-60 NIC change notifications, VELO-69 power-resume notifications —
    /// ADR 0015/0016); this loop remains the fallback for changes an OS event source
    /// coalesces or misses (ADR 0004).
    /// </summary>
    public TimeSpan NicRefreshInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Delay between accept-loop restart attempts after a transient fault.</summary>
    public TimeSpan AcceptLoopRetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Consecutive accept-loop faults tolerated before the host gives up and moves to
    /// <see cref="MultiLAN.Core.Ipc.IpcServiceState.Error"/>, after which the service process
    /// exits with code 1 (VELO-87). The counter resets on every
    /// successful accept, so only consecutive failures (a real fault) trip it.
    /// </summary>
    public int MaxAcceptLoopRetries { get; init; } = 5;

    /// <summary>
    /// Engine tuning passed to every <see cref="ConnectionEngine"/> the engine session
    /// creates. Null = engine defaults (LeastConnections). A strategy saved by the user
    /// (<see cref="EngineStrategyFile"/>) takes precedence over the one given here.
    /// </summary>
    public EngineOptions? Engine { get; init; }

    /// <summary>
    /// NIC health management tuning (VELO-15): failure thresholds, rejoin cooldown and
    /// flap damping for the <see cref="NicHealthTracker"/> the host runs. Null = tracker
    /// defaults. Health state only shapes new-connection selection; established
    /// connections are never migrated (docs/adr/0008).
    /// </summary>
    public NicHealthOptions? NicHealth { get; init; }

    /// <summary>
    /// File of the per-application rules (VELO-103). Null = <see cref="DefaultAppRulesFile"/> as a
    /// Windows service; in console mode and when embedded, the rules are kept in memory only, so
    /// that development runs do not touch an installed service's settings.
    /// </summary>
    public string? AppRulesFile { get; set; }

    /// <summary><c>%ProgramData%\VELOCIX\config\app-rules.json</c>.</summary>
    public static string DefaultAppRulesFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VELOCIX", "config", "app-rules.json");

    /// <summary>
    /// File of the saved balancing strategy (VELO-294). Null = <see cref="DefaultEngineStrategyFile"/> as
    /// a Windows service; in console mode and when embedded, no strategy is loaded or saved.
    /// </summary>
    public string? EngineStrategyFile { get; set; }

    /// <summary><c>%ProgramData%\VELOCIX\config\engine-strategy.json</c>.</summary>
    public static string DefaultEngineStrategyFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VELOCIX", "config", "engine-strategy.json");

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> on invalid values.</summary>
    public MultiLANServiceOptions Validate()
    {
        if (string.IsNullOrWhiteSpace(PipeName))
            throw new ArgumentOutOfRangeException(nameof(PipeName), "PipeName must not be empty.");
        if (MaxRequestBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxRequestBytes), "MaxRequestBytes must be positive.");
        if (MaxResponseBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxResponseBytes), "MaxResponseBytes must be positive.");
        if (MaxConcurrentConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrentConnections), "MaxConcurrentConnections must be positive.");
        if (ConnectionIdleTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ConnectionIdleTimeout), "ConnectionIdleTimeout must be positive.");
        if (NicRefreshInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(NicRefreshInterval), "NicRefreshInterval must be positive.");
        if (AcceptLoopRetryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(AcceptLoopRetryDelay), "AcceptLoopRetryDelay must not be negative.");
        if (MaxAcceptLoopRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxAcceptLoopRetries), "MaxAcceptLoopRetries must not be negative.");
        if (AppRulesFile is not null && !Path.IsPathFullyQualified(AppRulesFile))
            throw new ArgumentOutOfRangeException(nameof(AppRulesFile), "AppRulesFile must be an absolute path.");
        if (EngineStrategyFile is not null && !Path.IsPathFullyQualified(EngineStrategyFile))
            throw new ArgumentOutOfRangeException(nameof(EngineStrategyFile), "EngineStrategyFile must be an absolute path.");
        return this;
    }
}
