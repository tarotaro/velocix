using System.Net;

namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// Explicit, validated configuration for how the connection engine reaches its targets.
/// Immutable; validated eagerly in the constructor so a malformed selection fails before
/// any socket is opened. The default produced by <see cref="Direct"/> keeps every existing
/// caller on the direct NIC-pinned path.
///
/// Scope (VELO-11): no transparent redirection, no WFP, no admin privileges, no Windows
/// routing/adapter changes — this type only selects a user-mode forward proxy for the
/// engine's own outbound TCP connections.
/// </summary>
public sealed class ProxySettings
{
    /// <summary>Smallest sane bound for a proxy handshake reply (fits a SOCKS5 IPv6 reply).</summary>
    public const int MinHandshakeResponseBytes = 64;

    /// <summary>Default cap on proxy handshake reply bytes; HTTP CONNECT headers never need more.</summary>
    public const int DefaultMaxHandshakeResponseBytes = 8 * 1024;

    /// <summary>Hard ceiling so a hostile/looping proxy cannot make us buffer without bound.</summary>
    public const int MaxHandshakeResponseBytesCeiling = 64 * 1024;

    private ProxySettings(ProxyKind kind, IPEndPoint? proxyEndPoint, int maxHandshakeResponseBytes)
    {
        Kind = kind;
        ProxyEndPoint = proxyEndPoint;
        MaxHandshakeResponseBytes = maxHandshakeResponseBytes;
    }

    /// <summary>The selected relay strategy.</summary>
    public ProxyKind Kind { get; }

    /// <summary>The forward proxy to dial; null only when <see cref="Kind"/> is <see cref="ProxyKind.Direct"/>.</summary>
    public IPEndPoint? ProxyEndPoint { get; }

    /// <summary>Upper bound on bytes buffered while reading a proxy handshake reply.</summary>
    public int MaxHandshakeResponseBytes { get; }

    /// <summary>The direct (no-proxy) default. Shared and immutable.</summary>
    public static ProxySettings Direct { get; } = new(ProxyKind.Direct, null, DefaultMaxHandshakeResponseBytes);

    /// <summary>
    /// Builds a proxy configuration. <paramref name="proxyEndPoint"/> is required for every
    /// non-direct kind and forbidden for <see cref="ProxyKind.Direct"/>. Throws
    /// <see cref="ArgumentException"/> / <see cref="ArgumentOutOfRangeException"/> on any
    /// inconsistent or out-of-range input.
    /// </summary>
    public static ProxySettings Create(
        ProxyKind kind,
        IPEndPoint? proxyEndPoint,
        int maxHandshakeResponseBytes = DefaultMaxHandshakeResponseBytes)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown proxy kind.");

        if (kind == ProxyKind.Direct)
        {
            if (proxyEndPoint is not null)
                throw new ArgumentException("A direct connection must not specify a proxy endpoint.", nameof(proxyEndPoint));
            return Direct;
        }

        ArgumentNullException.ThrowIfNull(proxyEndPoint);
        if (proxyEndPoint.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(proxyEndPoint), proxyEndPoint.Port, "Proxy port must be in 1..65535.");

        if (maxHandshakeResponseBytes is < MinHandshakeResponseBytes or > MaxHandshakeResponseBytesCeiling)
            throw new ArgumentOutOfRangeException(
                nameof(maxHandshakeResponseBytes), maxHandshakeResponseBytes,
                $"Handshake response cap must be in {MinHandshakeResponseBytes}..{MaxHandshakeResponseBytesCeiling} bytes.");

        return new ProxySettings(kind, proxyEndPoint, maxHandshakeResponseBytes);
    }
}
