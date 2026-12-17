using System.Text.Json;
using System.Text.Json.Serialization;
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
}

/// <summary>Result payload of the <c>nics</c> method: the classified adapter inventory.</summary>
public sealed class IpcNicListResult
{
    public required IReadOnlyList<IpcNicInfo> Nics { get; init; }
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
}
