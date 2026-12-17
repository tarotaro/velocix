using System.Net;

namespace MultiLAN.Core.Net.Relay;

/// <summary>
/// Explicit, validated configuration for the user-mode listen-side TCP relay
/// (<see cref="TcpRelayListener"/>). Immutable; validated eagerly in <see cref="Create"/>
/// so a malformed selection fails before any socket is opened.
///
/// The relay accepts local connections on <see cref="ListenEndPoint"/> and forwards each
/// one to <see cref="UpstreamEndPoint"/> through the injected connection engine (NIC
/// pinning / selection contract unchanged). By default the listen address MUST be a
/// loopback address: external exposure is never enabled implicitly and requires an
/// explicit <c>allowNonLoopbackListen</c> opt-in.
///
/// Scope (VELO-13, docs/adr/0006): user-mode TCP relay only. No authentication, no TLS
/// termination, no WFP driver, no transparent redirection, no admin privileges, no
/// Windows routing/adapter configuration changes.
/// </summary>
public sealed class TcpRelayOptions
{
    /// <summary>Smallest sane relay copy buffer.</summary>
    public const int MinBufferSize = 1024;

    /// <summary>Default relay copy buffer (per direction, per connection).</summary>
    public const int DefaultBufferSize = 64 * 1024;

    /// <summary>Hard ceiling on the relay copy buffer so a large --buffer cannot exhaust memory.</summary>
    public const int MaxBufferSize = 1024 * 1024;

    /// <summary>Default cap on simultaneously relayed connections.</summary>
    public const int DefaultMaxConcurrentConnections = 128;

    /// <summary>Hard ceiling on simultaneously relayed connections.</summary>
    public const int MaxConcurrentConnectionsCeiling = 10_000;

    /// <summary>Default per-attempt upstream connect timeout.</summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);

    private TcpRelayOptions(
        IPEndPoint listenEndPoint,
        IPEndPoint upstreamEndPoint,
        int maxConcurrentConnections,
        int bufferSize,
        TimeSpan connectTimeout,
        TimeSpan? idleTimeout,
        int backlog,
        bool allowNonLoopbackListen)
    {
        ListenEndPoint = listenEndPoint;
        UpstreamEndPoint = upstreamEndPoint;
        MaxConcurrentConnections = maxConcurrentConnections;
        BufferSize = bufferSize;
        ConnectTimeout = connectTimeout;
        IdleTimeout = idleTimeout;
        Backlog = backlog;
        AllowNonLoopbackListen = allowNonLoopbackListen;
    }

    /// <summary>Local endpoint the relay listens on (loopback-only unless explicitly allowed).</summary>
    public IPEndPoint ListenEndPoint { get; }

    /// <summary>Upstream destination every accepted connection is forwarded to.</summary>
    public IPEndPoint UpstreamEndPoint { get; }

    /// <summary>Maximum number of connections relayed at once; further accepts wait for a free slot.</summary>
    public int MaxConcurrentConnections { get; }

    /// <summary>Per-direction copy buffer size, in bytes.</summary>
    public int BufferSize { get; }

    /// <summary>
    /// Recommended per-attempt upstream connect timeout. The relay opens the upstream
    /// through the injected engine, so this value is NOT enforced by <see cref="TcpRelayListener"/>
    /// itself; the caller must configure it on that engine (<c>EngineOptions.ConnectTimeout</c>),
    /// which the CLI does automatically. It is carried here so a single relay configuration
    /// describes the intended connect behaviour; a direct API consumer that sets only this
    /// value gets the engine's own default connect timeout.
    /// </summary>
    public TimeSpan ConnectTimeout { get; }

    /// <summary>
    /// Optional inactivity timeout applied by <see cref="TcpRelayListener"/> to every pump
    /// direction (client receive/send and upstream receive/send): if a single read or write
    /// does not make progress within this window the connection is torn down. Null = no idle
    /// timeout. This is relay-enforced and independent of the engine's own operation timeout.
    /// </summary>
    public TimeSpan? IdleTimeout { get; }

    /// <summary>TCP listen backlog.</summary>
    public int Backlog { get; }

    /// <summary>True only when a non-loopback listen address was explicitly opted into.</summary>
    public bool AllowNonLoopbackListen { get; }

    /// <summary>
    /// Builds a validated relay configuration. Throws <see cref="ArgumentNullException"/>,
    /// <see cref="ArgumentException"/> or <see cref="ArgumentOutOfRangeException"/> on any
    /// inconsistent or out-of-range input. A non-loopback <paramref name="listenEndPoint"/>
    /// is rejected unless <paramref name="allowNonLoopbackListen"/> is true.
    /// </summary>
    public static TcpRelayOptions Create(
        IPEndPoint listenEndPoint,
        IPEndPoint upstreamEndPoint,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        int bufferSize = DefaultBufferSize,
        TimeSpan? connectTimeout = null,
        TimeSpan? idleTimeout = null,
        int backlog = 128,
        bool allowNonLoopbackListen = false)
    {
        ArgumentNullException.ThrowIfNull(listenEndPoint);
        ArgumentNullException.ThrowIfNull(upstreamEndPoint);

        // Listen port 0 is allowed: it binds an ephemeral port (useful for tests and for a
        // caller that reads back the actual port). The upstream port must be concrete.
        if (listenEndPoint.Port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenEndPoint), listenEndPoint.Port, "Listen port must be in 0..65535.");
        if (upstreamEndPoint.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(upstreamEndPoint), upstreamEndPoint.Port, "Upstream port must be in 1..65535.");

        if (!allowNonLoopbackListen && !IPAddress.IsLoopback(listenEndPoint.Address))
            throw new ArgumentException(
                $"Listen address {listenEndPoint.Address} is not a loopback address. External exposure is " +
                "not enabled implicitly; pass allowNonLoopbackListen to bind a non-loopback address.",
                nameof(listenEndPoint));

        if (maxConcurrentConnections is < 1 or > MaxConcurrentConnectionsCeiling)
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrentConnections), maxConcurrentConnections,
                $"Max concurrent connections must be in 1..{MaxConcurrentConnectionsCeiling}.");

        if (bufferSize is < MinBufferSize or > MaxBufferSize)
            throw new ArgumentOutOfRangeException(
                nameof(bufferSize), bufferSize,
                $"Buffer size must be in {MinBufferSize}..{MaxBufferSize} bytes.");

        TimeSpan connect = connectTimeout ?? DefaultConnectTimeout;
        if (connect <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(connectTimeout), connect, "Connect timeout must be positive.");

        if (idleTimeout is { } idle && idle <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), idle, "Idle timeout must be positive when set.");

        if (backlog < 1)
            throw new ArgumentOutOfRangeException(nameof(backlog), backlog, "Backlog must be >= 1.");

        return new TcpRelayOptions(
            listenEndPoint, upstreamEndPoint, maxConcurrentConnections, bufferSize, connect, idleTimeout, backlog, allowNonLoopbackListen);
    }
}
