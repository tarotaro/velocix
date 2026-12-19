using System.Net;

namespace MultiLAN.Core.Net.Relay;

/// <summary>
/// Explicit, validated configuration for the user-mode UDP relay
/// (<see cref="UdpRelayListener"/>). Immutable; validated eagerly in <see cref="Create"/>
/// so a malformed selection fails before any socket is opened.
///
/// The relay accepts datagrams on <see cref="ListenEndPoint"/> and, per distinct client
/// source endpoint (one 5-tuple flow), opens a NIC-pinned UDP flow to the single explicit
/// <see cref="UpstreamEndPoint"/> and shuttles datagrams in both directions. By default the
/// listen address MUST be loopback: external exposure is never implicit and needs an
/// explicit <c>allowNonLoopbackListen</c> opt-in. The relay only ever touches its own
/// sockets — it does not capture DNS/DHCP/ARP/ND or any traffic not sent to its listen
/// endpoint, and performs no WFP, driver, admin or Windows network configuration changes.
///
/// Scope (ADR 0009, ADR 0014): user-mode UDP datagram relay only. No reliability, ordering,
/// congestion control, encryption, QUIC, transparent redirection or routing changes.
/// </summary>
public sealed class UdpRelayOptions
{
    /// <summary>Smallest accepted datagram buffer (one small datagram).</summary>
    public const int MinDatagramSize = 1;

    /// <summary>
    /// Default per-direction datagram buffer. 65 535 holds the largest possible UDP
    /// payload for either family, so a whole datagram always fits and the buffer is never
    /// the thing that truncates (truncation of an over-sized datagram is a platform-divergent
    /// real-machine concern documented on <c>INicBoundDatagramFlow.ReceiveAsync</c>).
    /// </summary>
    public const int DefaultDatagramSize = 65_535;

    /// <summary>Hard ceiling on the datagram buffer (max theoretical UDP payload).</summary>
    public const int MaxDatagramSize = 65_535;

    /// <summary>Default cap on simultaneously relayed flows (distinct client endpoints).</summary>
    public const int DefaultMaxConcurrentFlows = 1024;

    /// <summary>Hard ceiling on simultaneously relayed flows.</summary>
    public const int MaxConcurrentFlowsCeiling = 100_000;

    /// <summary>Default per-flow idle timeout: a flow with no traffic in either direction for this long is torn down.</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(30);

    private UdpRelayOptions(
        IPEndPoint listenEndPoint,
        IPEndPoint upstreamEndPoint,
        int maxConcurrentFlows,
        int datagramSize,
        TimeSpan idleTimeout,
        bool allowNonLoopbackListen)
    {
        ListenEndPoint = listenEndPoint;
        UpstreamEndPoint = upstreamEndPoint;
        MaxConcurrentFlows = maxConcurrentFlows;
        DatagramSize = datagramSize;
        IdleTimeout = idleTimeout;
        AllowNonLoopbackListen = allowNonLoopbackListen;
    }

    /// <summary>Local endpoint the relay receives datagrams on (loopback-only unless explicitly allowed).</summary>
    public IPEndPoint ListenEndPoint { get; }

    /// <summary>The single explicit upstream destination every flow is relayed to.</summary>
    public IPEndPoint UpstreamEndPoint { get; }

    /// <summary>Maximum distinct client flows relayed at once; a datagram from a new client past this cap is dropped.</summary>
    public int MaxConcurrentFlows { get; }

    /// <summary>Per-direction datagram buffer size, in bytes.</summary>
    public int DatagramSize { get; }

    /// <summary>
    /// Idle timeout applied per flow: the upstream receive pump uses it as its idle window,
    /// and a flow that sees no client-to-upstream datagram for this long is swept out too, so
    /// an abandoned flow's socket and NIC slot are always reclaimed. Always positive.
    /// </summary>
    public TimeSpan IdleTimeout { get; }

    /// <summary>True only when a non-loopback listen address was explicitly opted into.</summary>
    public bool AllowNonLoopbackListen { get; }

    /// <summary>
    /// Builds a validated relay configuration. Throws <see cref="ArgumentNullException"/>,
    /// <see cref="ArgumentException"/> or <see cref="ArgumentOutOfRangeException"/> on any
    /// inconsistent or out-of-range input. A non-loopback <paramref name="listenEndPoint"/>
    /// is rejected unless <paramref name="allowNonLoopbackListen"/> is true. The listen and
    /// upstream endpoints are independent address families (an IPv4 client side can relay to
    /// an IPv6 upstream and vice versa), so no cross-family check is made here.
    /// </summary>
    public static UdpRelayOptions Create(
        IPEndPoint listenEndPoint,
        IPEndPoint upstreamEndPoint,
        int maxConcurrentFlows = DefaultMaxConcurrentFlows,
        int datagramSize = DefaultDatagramSize,
        TimeSpan? idleTimeout = null,
        bool allowNonLoopbackListen = false)
    {
        ArgumentNullException.ThrowIfNull(listenEndPoint);
        ArgumentNullException.ThrowIfNull(upstreamEndPoint);

        // Listen port 0 is allowed: it binds an ephemeral port (useful for tests and for a
        // caller that reads the actual port back). The upstream port must be concrete.
        if (listenEndPoint.Port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenEndPoint), listenEndPoint.Port, "Listen port must be in 0..65535.");
        if (upstreamEndPoint.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(upstreamEndPoint), upstreamEndPoint.Port, "Upstream port must be in 1..65535.");

        if (!allowNonLoopbackListen && !IPAddress.IsLoopback(listenEndPoint.Address))
            throw new ArgumentException(
                $"Listen address {listenEndPoint.Address} is not a loopback address. External exposure is " +
                "not enabled implicitly; pass allowNonLoopbackListen to bind a non-loopback address.",
                nameof(listenEndPoint));

        if (maxConcurrentFlows is < 1 or > MaxConcurrentFlowsCeiling)
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrentFlows), maxConcurrentFlows,
                $"Max concurrent flows must be in 1..{MaxConcurrentFlowsCeiling}.");

        if (datagramSize is < MinDatagramSize or > MaxDatagramSize)
            throw new ArgumentOutOfRangeException(
                nameof(datagramSize), datagramSize,
                $"Datagram size must be in {MinDatagramSize}..{MaxDatagramSize} bytes.");

        TimeSpan idle = idleTimeout ?? DefaultIdleTimeout;
        if (idle <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), idle, "Idle timeout must be positive.");

        return new UdpRelayOptions(
            listenEndPoint, upstreamEndPoint, maxConcurrentFlows, datagramSize, idle, allowNonLoopbackListen);
    }
}
