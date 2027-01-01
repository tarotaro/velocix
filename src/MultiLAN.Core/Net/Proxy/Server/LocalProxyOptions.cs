using System.Net;

namespace MultiLAN.Core.Net.Proxy.Server;

/// <summary>
/// Validated, immutable configuration of <see cref="LocalProxyServer"/> (VELO-29, ADR 0010).
/// The listen address must be loopback: the proxy is unauthenticated, so it is never exposed
/// beyond this host (there is deliberately no opt-out).
/// </summary>
public sealed class LocalProxyOptions
{
    public const int DefaultPort = 18080;
    public const int DefaultMaxConcurrentConnections = 512;
    public const int MaxConcurrentConnectionsCeiling = 10_000;
    public const int DefaultBufferSize = 64 * 1024;

    private LocalProxyOptions() { }

    public IPEndPoint ListenEndPoint { get; private init; } = new(IPAddress.Loopback, DefaultPort);
    public int MaxConcurrentConnections { get; private init; }
    public int BufferSize { get; private init; }

    /// <summary>Time allowed for the client to complete the SOCKS5 / HTTP handshake.</summary>
    public TimeSpan HandshakeTimeout { get; private init; }

    /// <summary>Per-attempt connect timeout for the direct (unbound) path. The pinned path uses the engine's own.</summary>
    public TimeSpan DirectConnectTimeout { get; private init; }

    /// <summary>Timeout for resolving a destination host name.</summary>
    public TimeSpan DnsTimeout { get; private init; }

    /// <summary>
    /// Inactivity limit for a relayed connection: it is closed once neither direction has
    /// transferred data for this long. Null = none.
    /// </summary>
    public TimeSpan? IdleTimeout { get; private init; }

    /// <summary>
    /// When every NIC-pinned attempt fails (e.g. all bound NICs unplugged), open the destination
    /// direct instead, i.e. fall back to normal Windows routing. Default true.
    /// </summary>
    public bool FallbackToDirect { get; private init; }

    public static LocalProxyOptions Create(
        IPEndPoint? listenEndPoint = null,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        int bufferSize = DefaultBufferSize,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? directConnectTimeout = null,
        TimeSpan? dnsTimeout = null,
        TimeSpan? idleTimeout = null,
        bool fallbackToDirect = true)
    {
        IPEndPoint listen = listenEndPoint ?? new IPEndPoint(IPAddress.Loopback, DefaultPort);
        if (!IPAddress.IsLoopback(listen.Address))
            throw new ArgumentException(
                $"Listen address {listen.Address} is not loopback. The local proxy is unauthenticated and only listens on loopback.",
                nameof(listenEndPoint));
        if (listen.Port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(listenEndPoint), listen.Port, "Listen port must be in 0..65535.");
        if (maxConcurrentConnections is < 1 or > MaxConcurrentConnectionsCeiling)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentConnections), maxConcurrentConnections,
                $"Max concurrent connections must be in 1..{MaxConcurrentConnectionsCeiling}.");
        if (bufferSize is < 1024 or > 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, "Buffer size must be in 1024..1048576 bytes.");

        TimeSpan hs = handshakeTimeout ?? TimeSpan.FromSeconds(10);
        TimeSpan dc = directConnectTimeout ?? TimeSpan.FromSeconds(10);
        TimeSpan dns = dnsTimeout ?? TimeSpan.FromSeconds(10);
        if (hs <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(handshakeTimeout));
        if (dc <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(directConnectTimeout));
        if (dns <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(dnsTimeout));
        if (idleTimeout is { } idle && idle <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(idleTimeout));

        return new LocalProxyOptions
        {
            ListenEndPoint = listen,
            MaxConcurrentConnections = maxConcurrentConnections,
            BufferSize = bufferSize,
            HandshakeTimeout = hs,
            DirectConnectTimeout = dc,
            DnsTimeout = dns,
            IdleTimeout = idleTimeout,
            FallbackToDirect = fallbackToDirect,
        };
    }
}

/// <summary>Per-NIC counters of the accelerated path.</summary>
public sealed record LocalProxyNicStatistics(string NicName, long Connections, int Active, long BytesUp, long BytesDown);

/// <summary>Point-in-time snapshot of <see cref="LocalProxyServer"/> counters.</summary>
public sealed record LocalProxyStatistics
{
    public long Accepted { get; init; }
    public int Active { get; init; }
    public long Accelerated { get; init; }
    public long Direct { get; init; }
    public long FallbackToDirect { get; init; }
    public long Rejected { get; init; }
    public long Failed { get; init; }
    public long DirectBytesUp { get; init; }
    public long DirectBytesDown { get; init; }
    public required IReadOnlyList<LocalProxyNicStatistics> PerNic { get; init; }
}

/// <summary>
/// One completed proxied connection, for the opt-in connection log. Contains the destination
/// host/port and routing decision only — never payload, headers, cookies or credentials.
/// </summary>
public sealed record ProxyConnectionRecord
{
    public required long Id { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }
    public required double DurationMs { get; init; }
    public string? Protocol { get; init; }
    public string? Host { get; init; }
    public int Port { get; init; }
    public string? RemoteAddress { get; init; }

    /// <summary>accelerated / direct / fallback-direct / rejected / failed.</summary>
    public required string Route { get; init; }
    public string? Reason { get; init; }
    public string? Nic { get; init; }
    public long BytesUp { get; init; }
    public long BytesDown { get; init; }
    public string? Error { get; init; }
}
