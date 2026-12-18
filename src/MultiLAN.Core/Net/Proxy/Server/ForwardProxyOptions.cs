using System.Net;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// Explicit, validated configuration for the local forward-proxy server
/// (<see cref="ForwardProxyServer"/>). Immutable; validated eagerly in <see cref="Create"/>
/// so a malformed selection fails before any socket is opened.
///
/// The server accepts inbound HTTP CONNECT / SOCKS5 connections on <see cref="ListenEndPoint"/>
/// and, for each one, opens the client-requested destination through the injected connection
/// engine (connection-level NIC distribution). By default the listen address MUST be a
/// loopback address: the proxy is a local-only, no-authentication listener and external
/// exposure is never enabled implicitly (<see cref="AllowNonLoopbackListen"/>).
///
/// Scope (VELO-29, phase 1/2): user-mode HTTP CONNECT / SOCKS5 only. No TLS decryption, no
/// authentication, no WFP driver, no transparent redirection, no admin privileges, no
/// Windows routing/adapter/DNS changes.
/// </summary>
public sealed class ForwardProxyOptions
{
    public const int MinBufferSize = 1024;
    public const int DefaultBufferSize = 64 * 1024;
    public const int MaxBufferSize = 1024 * 1024;
    public const int DefaultMaxConcurrentConnections = 256;
    public const int MaxConcurrentConnectionsCeiling = 10_000;
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);

    private ForwardProxyOptions(
        IPEndPoint listenEndPoint,
        int maxConcurrentConnections,
        int bufferSize,
        TimeSpan connectTimeout,
        TimeSpan? idleTimeout,
        TimeSpan handshakeTimeout,
        int maxHandshakeBytes,
        int backlog,
        bool allowNonLoopbackListen,
        ProxyDestinationPolicy policy)
    {
        ListenEndPoint = listenEndPoint;
        MaxConcurrentConnections = maxConcurrentConnections;
        BufferSize = bufferSize;
        ConnectTimeout = connectTimeout;
        IdleTimeout = idleTimeout;
        HandshakeTimeout = handshakeTimeout;
        MaxHandshakeBytes = maxHandshakeBytes;
        Backlog = backlog;
        AllowNonLoopbackListen = allowNonLoopbackListen;
        Policy = policy;
    }

    /// <summary>Local endpoint the proxy listens on (loopback-only unless explicitly allowed).</summary>
    public IPEndPoint ListenEndPoint { get; }

    /// <summary>Maximum connections relayed at once; further accepts wait for a free slot.</summary>
    public int MaxConcurrentConnections { get; }

    /// <summary>Per-direction copy buffer size, in bytes.</summary>
    public int BufferSize { get; }

    /// <summary>
    /// Recommended per-attempt upstream connect timeout. The server opens the upstream through
    /// the injected engine, so this is enforced by the engine (<c>EngineOptions.ConnectTimeout</c>),
    /// not the server; it is carried here so one configuration describes the intended behaviour.
    /// </summary>
    public TimeSpan ConnectTimeout { get; }

    /// <summary>Optional per-op inactivity timeout applied by the relay pump to all four directions.</summary>
    public TimeSpan? IdleTimeout { get; }

    /// <summary>Maximum time a client may take to complete its handshake before the slot is reclaimed.</summary>
    public TimeSpan HandshakeTimeout { get; }

    /// <summary>Upper bound on bytes buffered while reading an inbound handshake.</summary>
    public int MaxHandshakeBytes { get; }

    /// <summary>TCP listen backlog.</summary>
    public int Backlog { get; }

    /// <summary>True only when a non-loopback listen address was explicitly opted into.</summary>
    public bool AllowNonLoopbackListen { get; }

    /// <summary>Which destinations the server is permitted to dial (loop/LAN/VPN exclusions).</summary>
    public ProxyDestinationPolicy Policy { get; }

    /// <summary>
    /// Builds a validated server configuration. Throws <see cref="ArgumentNullException"/>,
    /// <see cref="ArgumentException"/> or <see cref="ArgumentOutOfRangeException"/> on any
    /// inconsistent or out-of-range input. A non-loopback <paramref name="listenEndPoint"/>
    /// is rejected unless <paramref name="allowNonLoopbackListen"/> is true.
    /// </summary>
    public static ForwardProxyOptions Create(
        IPEndPoint listenEndPoint,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        int bufferSize = DefaultBufferSize,
        TimeSpan? connectTimeout = null,
        TimeSpan? idleTimeout = null,
        TimeSpan? handshakeTimeout = null,
        int maxHandshakeBytes = ProxySettings.DefaultMaxHandshakeResponseBytes,
        int backlog = 128,
        bool allowNonLoopbackListen = false,
        ProxyDestinationPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(listenEndPoint);

        if (listenEndPoint.Port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenEndPoint), listenEndPoint.Port, "Listen port must be in 0..65535.");

        if (!allowNonLoopbackListen && !IPAddress.IsLoopback(listenEndPoint.Address))
            throw new ArgumentException(
                $"Listen address {listenEndPoint.Address} is not a loopback address. The forward proxy is a " +
                "local-only no-auth listener; external exposure is not enabled implicitly. Pass " +
                "allowNonLoopbackListen to bind a non-loopback address.",
                nameof(listenEndPoint));

        if (maxConcurrentConnections is < 1 or > MaxConcurrentConnectionsCeiling)
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrentConnections), maxConcurrentConnections,
                $"Max concurrent connections must be in 1..{MaxConcurrentConnectionsCeiling}.");

        if (bufferSize is < MinBufferSize or > MaxBufferSize)
            throw new ArgumentOutOfRangeException(
                nameof(bufferSize), bufferSize, $"Buffer size must be in {MinBufferSize}..{MaxBufferSize} bytes.");

        TimeSpan connect = connectTimeout ?? DefaultConnectTimeout;
        if (connect <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(connectTimeout), connect, "Connect timeout must be positive.");

        if (idleTimeout is { } idle && idle <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), idle, "Idle timeout must be positive when set.");

        TimeSpan handshake = handshakeTimeout ?? DefaultHandshakeTimeout;
        if (handshake <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(handshakeTimeout), handshake, "Handshake timeout must be positive.");

        if (maxHandshakeBytes is < ProxySettings.MinHandshakeResponseBytes or > ProxySettings.MaxHandshakeResponseBytesCeiling)
            throw new ArgumentOutOfRangeException(
                nameof(maxHandshakeBytes), maxHandshakeBytes,
                $"Max handshake bytes must be in {ProxySettings.MinHandshakeResponseBytes}..{ProxySettings.MaxHandshakeResponseBytesCeiling}.");

        if (backlog < 1)
            throw new ArgumentOutOfRangeException(nameof(backlog), backlog, "Backlog must be >= 1.");

        return new ForwardProxyOptions(
            listenEndPoint, maxConcurrentConnections, bufferSize, connect, idleTimeout, handshake,
            maxHandshakeBytes, backlog, allowNonLoopbackListen, policy ?? ProxyDestinationPolicy.Default);
    }
}
