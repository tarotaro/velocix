using System.Text.Json;
using System.Text.Json.Serialization;
using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Health;

namespace MultiLAN.Core.Ipc;

/// <summary>
/// Error codes the service can return in an <see cref="IpcError"/>. Transport-level access
/// denial (pipe ACL) never produces one of these — the client cannot open the pipe at all in
/// that case and maps the OS error itself (see the GUI error contract in
/// docs/adr/0004-service-host-and-ipc.md).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IpcErrorCode
{
    /// <summary>The frame was not valid JSON, or the request was missing required fields.</summary>
    InvalidRequest,

    /// <summary>The method name is not part of the protocol (write operations do not exist in Phase 4).</summary>
    UnknownMethod,

    /// <summary>The request frame exceeded the configured maximum size.</summary>
    PayloadTooLarge,

    /// <summary>The request's protocol version does not match the server's.</summary>
    ProtocolMismatch,

    /// <summary>An unexpected server-side failure; the detail is logged, the message stays generic.</summary>
    InternalError,

    /// <summary>
    /// A write method was called without the explicit user-consent flag (VELO-31). The GUI must
    /// show its confirmation dialog and send <c>userConsent: true</c> only after the user agreed.
    /// </summary>
    ConsentRequired,

    /// <summary>The request parameters were well-formed JSON but out of range (e.g. a privileged proxy port).</summary>
    InvalidParams,

    /// <summary>
    /// The requested operation was valid but could not be carried out (e.g. the proxy port is
    /// already in use). The message states the reason; nothing was changed.
    /// </summary>
    OperationFailed,

    /// <summary>
    /// The write was based on an outdated state (another client changed it first, or for the strategy the service restarted); nothing was
    /// changed. Only <c>apps.rules.set</c> (VELO-103) and <c>engine.strategy.set</c> (VELO-294) answer with it.
    /// </summary>
    Conflict,
}

/// <summary>Lifecycle state of the Windows service host, reported by the <c>status</c> method.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IpcServiceState
{
    Starting,
    Running,
    Stopping,
    Stopped,

    /// <summary>The host gave up recovering a failed component (e.g. the IPC accept loop); see the log.</summary>
    Error,
}

/// <summary>One IPC request. <see cref="Protocol"/> must equal <see cref="IpcProtocol.Version"/>.</summary>
public sealed class IpcRequest
{
    /// <summary>Client-chosen correlation id; echoed unchanged in the response.</summary>
    public int Id { get; init; }

    /// <summary>Method name (see <see cref="IpcMethods"/>). Missing or unknown values are rejected.</summary>
    public string? Method { get; init; }

    /// <summary>Protocol version of the client. 0 (omitted) is rejected as a mismatch.</summary>
    public int Protocol { get; init; }

    /// <summary>
    /// Optional method parameters (VELO-31; only the write methods use them, e.g.
    /// <see cref="IpcProxyStartParams"/> for <c>proxy.start</c>). Read methods ignore it, so
    /// adding the field is backward compatible with protocol version 1 clients.
    /// </summary>
    public JsonElement? Params { get; init; }
}

/// <summary>
/// One IPC response. Exactly one of <see cref="Result"/> / <see cref="Error"/> is set;
/// <see cref="Protocol"/> always carries the server's version so even error replies expose it.
/// </summary>
public sealed class IpcResponse
{
    /// <summary>Echo of <see cref="IpcRequest.Id"/>.</summary>
    public int Id { get; init; }

    public bool Ok { get; init; }

    /// <summary>The server's protocol version (always <see cref="IpcProtocol.Version"/> today).</summary>
    public int Protocol { get; init; } = IpcProtocol.Version;

    /// <summary>Method-specific payload; null on error responses.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Failure descriptor; null on success responses.</summary>
    public IpcError? Error { get; init; }

    public static IpcResponse Success(int id, object result) => new()
    {
        Id = id,
        Ok = true,
        Result = JsonSerializer.SerializeToElement(result, IpcJson.Options),
    };

    public static IpcResponse Failure(int id, IpcErrorCode code, string message) => new()
    {
        Id = id,
        Ok = false,
        Error = new IpcError { Code = code, Message = message },
    };
}

/// <summary>The error payload of a failed <see cref="IpcResponse"/>.</summary>
public sealed class IpcError
{
    public required IpcErrorCode Code { get; init; }

    /// <summary>Human-readable reason. Never contains credentials or secrets (the protocol carries none).</summary>
    public required string Message { get; init; }
}

/// <summary>Result payload of the <c>status</c> method.</summary>
public sealed class IpcStatusResult
{
    public required IpcServiceState State { get; init; }

    /// <summary>Service assembly version (e.g. "1.0.0.0").</summary>
    public required string Version { get; init; }

    /// <summary>Seconds since the host started (0 while stopped).</summary>
    public required long UptimeSeconds { get; init; }

    /// <summary>
    /// True only when traffic distribution is actively running. Phase 4 is the host/IPC
    /// foundation: the engine session exists but steers no traffic yet (Phase 5), so this is
    /// false and <see cref="Detail"/> explains why.
    /// </summary>
    public required bool AccelerationActive { get; init; }

    /// <summary>Number of physical candidate NICs in the latest inventory.</summary>
    public required int CandidateNicCount { get; init; }

    /// <summary>Optional human-readable detail (why acceleration is inactive, etc.).</summary>
    public string? Detail { get; init; }

    /// <summary>
    /// Resource counters of the service process (VELO-103). Null when they could not be read or
    /// the service is older than this field; clients must show "not measured", never zero.
    /// </summary>
    public IpcProcessUsage? Process { get; init; }

    /// <summary>
    /// Revision of the per-application rules (VELO-103), so that clients fetch them only after a
    /// change. Null = this service has no per-application rules (older than this field).
    /// </summary>
    public string? AppRulesRevision { get; init; }
}

/// <summary>
/// Result payload of <c>apps.rules</c> and <c>apps.rules.set</c> (VELO-103). The rules are stored
/// only: they do not affect any traffic until the WFP phase (docs/adr/0012).
/// </summary>
public sealed class IpcAppRulesResult
{
    public required IReadOnlyList<AppRouteRule> Rules { get; init; }

    /// <summary>Must be sent back as <see cref="IpcAppRulesSetParams.BaseRevision"/>.</summary>
    public required string Revision { get; init; }

    /// <summary>False when the service keeps the rules in memory only (console mode without a file).</summary>
    public bool IsPersistent { get; init; }

    /// <summary>Why stored rules could not be loaded or are not used as stored; empty when there is no problem.</summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>Parameters of the <c>apps.rules.set</c> write method: replaces the whole rule set.</summary>
public sealed class IpcAppRulesSetParams
{
    /// <summary>The revision the edit started from; a different current one fails with <see cref="IpcErrorCode.Conflict"/>.</summary>
    public string? BaseRevision { get; init; }

    /// <summary>
    /// All rules. One invalid entry rejects the request (<see cref="IpcErrorCode.InvalidParams"/>).
    /// A rule reported as excluded only because its NIC is virtual now keeps its stored NIC when it
    /// is sent back as excluded (VELO-135).
    /// </summary>
    public IReadOnlyList<AppRouteRule?>? Rules { get; init; }

    /// <summary>Must be true: the interactive user made this change. See <see cref="IpcNicSelectParams.UserConsent"/>.</summary>
    public bool UserConsent { get; init; }
}

/// <summary>
/// Result payload of <c>engine.strategy</c> and <c>engine.strategy.set</c> (VELO-294). Strategies are
/// named as in <see cref="EngineStatistics.Strategy"/>, which reports the same value as <see cref="Active"/>.
/// </summary>
public sealed class IpcEngineStrategyResult
{
    /// <summary>The strategy this service run uses for new connections. Changes only with a service restart.</summary>
    public required string Active { get; init; }

    /// <summary>The user's saved choice; null = none, so the configured strategy applies.</summary>
    public string? Saved { get; init; }

    /// <summary>True when <see cref="Saved"/> differs from <see cref="Active"/> and waits for a service restart.</summary>
    public bool RestartRequired { get; init; }

    /// <summary>The names <c>engine.strategy.set</c> accepts.</summary>
    public required IReadOnlyList<string> Supported { get; init; }

    /// <summary>
    /// Must be sent back unchanged as <see cref="IpcEngineStrategySetParams.BaseRevision"/>. Opaque; changes with every
    /// save and, since VELO-296, with every service start. Older services repeat it after a restart.
    /// </summary>
    public required string Revision { get; init; }

    /// <summary>False when the service has no settings file (console mode); a choice is refused then.</summary>
    public bool IsPersistent { get; init; }

    /// <summary>Why a saved choice could not be loaded; empty when there is no problem.</summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>Parameters of the <c>engine.strategy.set</c> write method.</summary>
public sealed class IpcEngineStrategySetParams
{
    /// <summary>
    /// The revision the choice was based on; a different current one fails with <see cref="IpcErrorCode.Conflict"/>,
    /// because of another save or a service restart.
    /// </summary>
    public string? BaseRevision { get; init; }

    /// <summary>One of <see cref="IpcEngineStrategyResult.Supported"/>; anything else fails with <see cref="IpcErrorCode.InvalidParams"/>.</summary>
    public string? Strategy { get; init; }

    /// <summary>Must be true: the interactive user made this change. See <see cref="IpcNicSelectParams.UserConsent"/>.</summary>
    public bool UserConsent { get; init; }
}

/// <summary>
/// Raw resource counters of the service process. CPU is cumulative, so any number of clients
/// can derive a percentage from their own two readings without disturbing each other.
/// </summary>
public sealed class IpcProcessUsage
{
    /// <summary>Identifies the process whose counters these are; a new value means a new process.</summary>
    public required int ProcessId { get; init; }

    /// <summary>User + kernel CPU time consumed since the process started, over all processors.</summary>
    public required double CpuTimeMilliseconds { get; init; }

    /// <summary>The service's monotonic clock when the counters were read (arbitrary origin).</summary>
    public required double ClockMilliseconds { get; init; }

    /// <summary>Logical processors available to the process (100% = all of them busy).</summary>
    public required int ProcessorCount { get; init; }

    /// <summary>Physical memory in use by the process (working set), in bytes.</summary>
    public required long WorkingSetBytes { get; init; }
}

/// <summary>Result payload of the <c>nics</c> method: the classified adapter inventory.</summary>
public sealed class IpcNicListResult
{
    public required IReadOnlyList<IpcNicInfo> Nics { get; init; }

    /// <summary>
    /// The service's current NIC selection for new connections (VELO-56). Null when the
    /// connected service does not report a selection (older than this field) — clients must
    /// treat null as "selection unknown / not supported", never as automatic mode.
    /// </summary>
    public IpcNicSelection? Selection { get; init; }
}

/// <summary>
/// One adapter in an <see cref="IpcNicListResult"/>. This is a display projection of Core's
/// <c>AdapterInfo</c> (detection/filtering stay in Core); <see cref="LinkSpeedBitsPerSecond"/>
/// is the OS-reported link speed and explicitly NOT a measured throughput.
/// </summary>
public sealed class IpcNicInfo
{
    public required string Name { get; init; }
    public required string Description { get; init; }

    /// <summary>True when the adapter is a usable physical candidate for NIC-bound traffic.</summary>
    public required bool IsCandidate { get; init; }

    /// <summary>Why the adapter was excluded; empty for candidates.</summary>
    public string ExclusionReason { get; init; } = string.Empty;

    public bool IsVirtual { get; init; }

    /// <summary>OS-reported link speed in bits/second; -1 when unknown. NOT measured.</summary>
    public long LinkSpeedBitsPerSecond { get; init; } = -1;

    /// <summary>First routable IPv4/IPv6 address, or empty when none.</summary>
    public string Address { get; init; } = string.Empty;

    /// <summary>IPv4 interface index (ifIndex); 0 when unknown.</summary>
    public int InterfaceIndex { get; init; }

    /// <summary>
    /// NIC health state from the service's health tracker (VELO-15): the adapter is
    /// tracked and its state for new-connection selection. Null when the adapter is not
    /// tracked (e.g. excluded/virtual adapters, or a service older than this field) —
    /// clients must treat null as "no health information", never as unhealthy.
    /// </summary>
    public NicHealthState? HealthState { get; init; }

    /// <summary>
    /// Short human-readable reason for <see cref="HealthState"/> (link down, removed,
    /// cooldown, probe failed, ...); empty when unknown. Diagnostics only — never
    /// credentials, TLS plaintext or payload content.
    /// </summary>
    public string HealthReason { get; init; } = string.Empty;

    /// <summary>
    /// True when the adapter is a wireless (802.11) physical adapter (VELO-56 display).
    /// Wireless adapters stay excluded from candidates by default (the Core filter policy);
    /// this flag only lets the GUI label them honestly as Wi-Fi.
    /// </summary>
    public bool IsWireless { get; init; }

    /// <summary>True when this physical adapter may be included by explicit new-connection selection.</summary>
    public bool IsExplicitlySelectable { get; init; }
}

/// <summary>
/// NIC selection mode of the service (VELO-56): which candidate NICs new connections may use.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IpcNicSelectionMode
{
    /// <summary>Automatic: every current candidate NIC is usable for new connections.</summary>
    Auto,

    /// <summary>Explicit: only the named NICs (see <see cref="IpcNicSelection.Names"/>) are usable.</summary>
    Explicit,
}

/// <summary>
/// The service's NIC selection state (VELO-56), reported by the <c>nics</c> method and by
/// <c>nics.select</c>. The selection only shapes <b>new</b> connection NIC choice — established
/// connections are never migrated — and is not persisted across service restarts (a restart
/// returns to <see cref="IpcNicSelectionMode.Auto"/>, like the proxy enablement).
/// </summary>
public sealed class IpcNicSelection
{
    /// <summary>Auto (all candidates) or Explicit (the named NICs).</summary>
    public required IpcNicSelectionMode Mode { get; init; }

    /// <summary>
    /// The explicitly selected NIC names in selection order; empty in
    /// <see cref="IpcNicSelectionMode.Auto"/> mode. Names are the inventory's canonical NIC
    /// names (as reported by <see cref="IpcNicInfo.Name"/>).
    /// </summary>
    public IReadOnlyList<string> Names { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Of <see cref="Names"/>: the ones that are current candidate NICs with a usable binding
    /// and are therefore actually usable for new connections right now. A selected NIC that is
    /// disconnected/removed appears here only while it is usable; empty in Auto mode.
    /// </summary>
    public IReadOnlyList<string> ActiveNames { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Of <see cref="Names"/>: the ones that are <b>not</b> currently usable (disconnected,
    /// removed, excluded, or without a usable IPv4). They stay selected and rejoin automatically
    /// when they return — reported so the GUI can warn instead of implying they are in use.
    /// Empty in Auto mode.
    /// </summary>
    public IReadOnlyList<string> UnavailableNames { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Human-readable state detail (e.g. why an explicit selection has no usable NIC right
    /// now); empty when there is nothing to explain. Diagnostics only — no secrets.
    /// </summary>
    public string Detail { get; init; } = string.Empty;
}

/// <summary>Parameters of the <c>nics.select</c> write method (VELO-56).</summary>
public sealed class IpcNicSelectParams
{
    /// <summary>
    /// The NIC names to select; null or empty = automatic mode (every candidate NIC). A
    /// non-empty list must contain only current candidate NIC names (matched
    /// case-insensitively); unknown names are rejected with
    /// <see cref="IpcErrorCode.InvalidParams"/> and change nothing.
    /// </summary>
    public IReadOnlyList<string>? NicNames { get; init; }

    /// <summary>
    /// Must be true: the caller attests that the interactive user explicitly confirmed the
    /// selection in the GUI. Requests without it fail with <see cref="IpcErrorCode.ConsentRequired"/>
    /// and change nothing.
    /// </summary>
    public bool UserConsent { get; init; }
}

/// <summary>Lifecycle state of the service-hosted local browser proxy (VELO-31, docs/adr/0011).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IpcProxyState
{
    /// <summary>Not enabled (the default after every service start — enablement is never persisted).</summary>
    Disabled,

    /// <summary>Enabled and listening on loopback; explicitly configured clients are distributed across NICs.</summary>
    Running,

    /// <summary>
    /// Enabled, but no engine exists (no candidate NIC with a usable IPv4 address), so the port
    /// is NOT listening. The service resumes listening automatically when candidates return.
    /// </summary>
    WaitingForNics,

    /// <summary>
    /// Enabled, but (re)starting the listener failed (e.g. port taken after a NIC-change
    /// restart). Retried on every NIC refresh; <see cref="IpcProxyStatusResult.Detail"/> has the reason.
    /// </summary>
    Faulted,
}

/// <summary>Parameters of the <c>proxy.start</c> write method.</summary>
public sealed class IpcProxyStartParams
{
    /// <summary>Loopback listen port; null = <c>LocalProxyOptions.DefaultPort</c> (18080). Must be 1024..65535.</summary>
    public int? Port { get; init; }

    /// <summary>
    /// Must be true: the caller attests that the interactive user explicitly confirmed enabling
    /// the proxy in the GUI. Requests without it fail with <see cref="IpcErrorCode.ConsentRequired"/>
    /// and change nothing.
    /// </summary>
    public bool UserConsent { get; init; }
}

/// <summary>
/// Result payload of <c>proxy.status</c>, <c>proxy.start</c> and <c>proxy.stop</c>. Counters
/// come straight from the running <c>LocalProxyServer</c> (zero while not running) — they are
/// connection/byte counts, never a throughput claim.
/// </summary>
public sealed class IpcProxyStatusResult
{
    public required IpcProxyState State { get; init; }

    /// <summary>True when the user enabled the proxy (Running, WaitingForNics or Faulted).</summary>
    public bool Enabled { get; init; }

    /// <summary>Configured loopback port (0 when never enabled).</summary>
    public int Port { get; init; }

    /// <summary>Actual listen endpoint (e.g. "127.0.0.1:18080") while Running; null otherwise.</summary>
    public string? ListenEndPoint { get; init; }

    /// <summary>Human-readable reason for the current state (why waiting/faulted, last start error).</summary>
    public string? Detail { get; init; }

    /// <summary>
    /// Always false: the service never changes the Windows system proxy (WinINET/WinHTTP),
    /// routes, DNS or adapter settings. Present so clients can show the invariant explicitly.
    /// </summary>
    public bool SystemProxyModified { get; init; }

    public long Accepted { get; init; }
    public int Active { get; init; }
    public long Accelerated { get; init; }
    public long Direct { get; init; }
    public long FallbackToDirect { get; init; }
    public long Rejected { get; init; }
    public long Failed { get; init; }

    /// <summary>Bytes sent on proxy connections that used the normal unbound route.</summary>
    public long DirectBytesUp { get; init; }

    /// <summary>Bytes received on proxy connections that used the normal unbound route.</summary>
    public long DirectBytesDown { get; init; }

    /// <summary>Per-NIC counters of the accelerated (NIC-pinned) path.</summary>
    public IReadOnlyList<IpcProxyNicInfo> PerNic { get; init; } = Array.Empty<IpcProxyNicInfo>();
}

/// <summary>Per-NIC counters of the proxy's accelerated path.</summary>
public sealed class IpcProxyNicInfo
{
    public required string NicName { get; init; }
    public long Connections { get; init; }
    public int Active { get; init; }
    public long BytesUp { get; init; }
    public long BytesDown { get; init; }
}
