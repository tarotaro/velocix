namespace MultiLAN.Core.Net.Proxy;

/// <summary>
/// Builds the <see cref="INicBoundConnector"/> the engine should use for a given
/// <see cref="ProxySettings"/>. <see cref="ProxyKind.Direct"/> returns the plain
/// NIC-pinned connector (unchanged default); the proxy kinds wrap it in a
/// <see cref="ProxyConnector"/> with the matching negotiator.
/// </summary>
public static class ProxyConnectorFactory
{
    /// <summary>
    /// Creates a connector for <paramref name="settings"/>, layering the appropriate proxy
    /// negotiator over <paramref name="inner"/> (defaults to a fresh
    /// <see cref="NicBoundConnector"/>).
    /// </summary>
    public static INicBoundConnector Create(ProxySettings settings, INicBoundConnector? inner = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        inner ??= new NicBoundConnector();

        return settings.Kind switch
        {
            ProxyKind.Direct => inner,
            ProxyKind.HttpConnect => new ProxyConnector(
                inner, new HttpConnectProxyNegotiator(settings.MaxHandshakeResponseBytes), settings.ProxyEndPoint!),
            ProxyKind.Socks5 => new ProxyConnector(
                inner, new Socks5ProxyNegotiator(), settings.ProxyEndPoint!),
            _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Kind, "Unknown proxy kind."),
        };
    }
}
