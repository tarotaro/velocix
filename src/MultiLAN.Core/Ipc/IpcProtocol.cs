using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiLAN.Core.Ipc;

/// <summary>
/// Wire constants and framing for the GUI ↔ Service local IPC channel (Phase 4, VELO-7).
///
/// The channel is a named pipe on Windows (ACL-restricted) and — because .NET implements
/// <c>NamedPipeServerStream</c>/<c>NamedPipeClientStream</c> over Unix domain sockets on
/// Unix — the very same API also works for cross-process development and loopback testing
/// on macOS/Linux. Every message is one length-prefixed (4-byte, little-endian) UTF-8 JSON
/// frame in each direction. Phase 4 defined the read-only methods (status, NIC inventory,
/// connection statistics); VELO-31 added consent-gated proxy enable/disable (docs/adr/0011);
/// VELO-56 added the consent-gated NIC selection write method (<c>nics.select</c>).
/// No credentials and no TLS material are ever carried or stored.
/// </summary>
public static class IpcProtocol
{
    /// <summary>
    /// Protocol version. Bumped on every breaking wire change; a server rejects requests
    /// whose <see cref="IpcRequest.Protocol"/> does not match exactly (strict gate so an
    /// incompatible client fails loudly instead of misreading fields).
    /// </summary>
    public const int Version = 1;

    /// <summary>
    /// Default pipe name shared by server and client (single source of truth — both option
    /// classes default to it). Windows: <c>\\.\pipe\MultiLAN.Ipc.v1</c>; on Unix the runtime
    /// maps it to a Unix domain socket. Keep the ".v1" suffix in sync with <see cref="Version"/>:
    /// a breaking protocol change ships as a new pipe name so old and new sides never silently
    /// talk to each other.
    /// </summary>
    public const string DefaultPipeName = "MultiLAN.Ipc.v1";

    /// <summary>Size of the little-endian length prefix in front of every frame.</summary>
    public const int LengthPrefixBytes = 4;

    /// <summary>Default maximum size of one inbound request frame body (bytes).</summary>
    public const int DefaultMaxRequestBytes = 64 * 1024;

    /// <summary>Default maximum size of one outbound response frame body (bytes).</summary>
    public const int DefaultMaxResponseBytes = 1024 * 1024;
}

/// <summary>
/// The RPC methods of the IPC contract (exact, case-sensitive names): the Phase 4 read-only
/// methods, the VELO-31 proxy-control methods (docs/adr/0011), the VELO-56 NIC-selection
/// method, the VELO-103 per-application rules and the VELO-294 balancing strategy. The write methods are additive extensions of protocol version 1 — an older service
/// answers them with <see cref="IpcErrorCode.UnknownMethod"/>, which the GUI maps to "this
/// service version does not support &lt;feature&gt;".
/// </summary>
public static class IpcMethods
{
    /// <summary>Service lifecycle state, version, uptime, acceleration flag.</summary>
    public const string Status = "status";

    /// <summary>Classified NIC inventory (candidates and excluded adapters, with reasons).</summary>
    public const string Nics = "nics";

    /// <summary>Aggregated <see cref="MultiLAN.Core.Engine.EngineStatistics"/> snapshot.</summary>
    public const string Statistics = "statistics";

    /// <summary>Read: state and counters of the service-hosted local proxy (VELO-31).</summary>
    public const string ProxyStatus = "proxy.status";

    /// <summary>
    /// Write: enable the loopback-only local proxy. Requires <see cref="IpcProxyStartParams.UserConsent"/>.
    /// Changes no Windows setting (system proxy / routes / DNS / adapters).
    /// </summary>
    public const string ProxyStart = "proxy.start";

    /// <summary>Write: disable the local proxy and release its port (idempotent).</summary>
    public const string ProxyStop = "proxy.stop";

    /// <summary>
    /// Write: set the NIC selection for new connections (VELO-56). An empty/omitted
    /// <see cref="IpcNicSelectParams.NicNames"/> selects automatic mode (every candidate
    /// NIC); a non-empty list selects exactly those candidate NICs. Requires
    /// <see cref="IpcNicSelectParams.UserConsent"/>. Changes no Windows setting and never
    /// migrates established connections — the selection only shapes <b>new</b> connections.
    /// </summary>
    public const string NicsSelect = "nics.select";

    /// <summary>Read: the stored per-application routing rules (VELO-103).</summary>
    public const string AppRules = "apps.rules";

    /// <summary>
    /// Write: replace the per-application routing rules (VELO-103). Requires
    /// <see cref="IpcAppRulesSetParams.UserConsent"/>. Stores them only; no traffic is affected.
    /// </summary>
    public const string AppRulesSet = "apps.rules.set";

    /// <summary>Read: the balancing strategy in use and the saved one (VELO-294).</summary>
    public const string EngineStrategy = "engine.strategy";

    /// <summary>
    /// Write: save the balancing strategy the service uses from its next start (VELO-294). Requires
    /// <see cref="IpcEngineStrategySetParams.UserConsent"/>. The running engine and its connections
    /// are not touched.
    /// </summary>
    public const string EngineStrategySet = "engine.strategy.set";

    private static readonly HashSet<string> KnownNames = new(StringComparer.Ordinal)
    {
        Status, Nics, Statistics, ProxyStatus, ProxyStart, ProxyStop, NicsSelect, AppRules, AppRulesSet,
        EngineStrategy, EngineStrategySet,
    };

    private static readonly HashSet<string> WriteNames = new(StringComparer.Ordinal)
    {
        ProxyStart, ProxyStop, NicsSelect, AppRulesSet, EngineStrategySet,
    };

    /// <summary>True when <paramref name="method"/> is a known method name (ordinal match).</summary>
    public static bool IsKnown(string? method) => method is not null && KnownNames.Contains(method);

    /// <summary>True when <paramref name="method"/> changes service state (audit-logged by the server).</summary>
    public static bool IsWrite(string? method) => method is not null && WriteNames.Contains(method);
}

/// <summary>Shared JSON settings for every IPC payload (camelCase, case-insensitive reads, string enums).</summary>
public static class IpcJson
{
    /// <summary>
    /// The serializer options used for all IPC frames. Web defaults (camelCase property
    /// names, case-insensitive deserialization) plus string-encoded enums so error codes and
    /// states travel as readable names rather than integers.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

/// <summary>
/// A protocol-level failure detected while reading/validating a frame or request. The IPC
/// server maps <see cref="Code"/> onto the matching <see cref="IpcErrorCode"/> error response;
/// clients never see this exception (it is server-internal).
/// </summary>
public sealed class IpcProtocolException : Exception
{
    public IpcProtocolException(IpcErrorCode code, string message) : base(message)
        => Code = code;

    public IpcErrorCode Code { get; }
}

/// <summary>
/// Length-prefixed frame codec shared by the service-side server and the GUI-side client.
/// The maximum size is checked against the length prefix <em>before</em> the body is read,
/// so an oversized (or malicious) frame is rejected without allocating or buffering it.
/// </summary>
public static class IpcFraming
{
    /// <summary>Writes one frame: 4-byte little-endian body length followed by the body.</summary>
    public static async ValueTask WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (body.Length > int.MaxValue - IpcProtocol.LengthPrefixBytes)
            throw new ArgumentException("Frame body is too large to length-prefix.", nameof(body));

        var header = new byte[IpcProtocol.LengthPrefixBytes];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes one frame whose body is the UTF-8 JSON of <paramref name="value"/>.</summary>
    public static ValueTask WriteJsonFrameAsync<T>(Stream stream, T value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(value, IpcJson.Options);
        return WriteFrameAsync(stream, body, cancellationToken);
    }

    /// <summary>
    /// Reads one frame, at most <paramref name="maxBodyBytes"/>. Returns <c>null</c> on a clean
    /// end-of-stream at a frame boundary (the peer closed between requests). Throws
    /// <see cref="IpcProtocolException"/> with <see cref="IpcErrorCode.PayloadTooLarge"/> when the
    /// declared length exceeds the limit, and with <see cref="IpcErrorCode.InvalidRequest"/> when
    /// the frame is truncated (fewer body bytes than declared) or empty.
    /// </summary>
    public static async ValueTask<byte[]?> ReadFrameAsync(Stream stream, int maxBodyBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBodyBytes), "Maximum frame size must be positive.");

        var header = new byte[IpcProtocol.LengthPrefixBytes];
        int prefixRead = await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (prefixRead == 0) return null; // clean EOF between frames
        if (prefixRead < header.Length)
            throw new IpcProtocolException(IpcErrorCode.InvalidRequest, "Truncated frame length prefix.");

        int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (bodyLength < 0)
            throw new IpcProtocolException(IpcErrorCode.InvalidRequest, "Negative frame length.");
        if (bodyLength > maxBodyBytes)
            throw new IpcProtocolException(IpcErrorCode.PayloadTooLarge,
                $"Frame of {bodyLength} bytes exceeds the {maxBodyBytes}-byte limit.");
        if (bodyLength == 0)
            throw new IpcProtocolException(IpcErrorCode.InvalidRequest, "Empty frame.");

        var body = new byte[bodyLength];
        int bodyRead = await ReadExactlyAsync(stream, body, cancellationToken).ConfigureAwait(false);
        if (bodyRead < bodyLength)
            throw new IpcProtocolException(IpcErrorCode.InvalidRequest, "Truncated frame body.");
        return body;
    }

    /// <summary>Reads a full frame and deserializes the JSON body; null on clean EOF between frames.</summary>
    public static async ValueTask<T?> ReadJsonFrameAsync<T>(Stream stream, int maxBodyBytes, CancellationToken cancellationToken = default)
    {
        byte[]? body = await ReadFrameAsync(stream, maxBodyBytes, cancellationToken).ConfigureAwait(false);
        if (body is null) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(body, IpcJson.Options);
        }
        catch (JsonException ex)
        {
            throw new IpcProtocolException(IpcErrorCode.InvalidRequest, $"Malformed JSON frame: {ex.Message}");
        }
    }

    private static async ValueTask<int> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read <= 0) return total; // peer closed mid-frame
            total += read;
        }
        return total;
    }
}
