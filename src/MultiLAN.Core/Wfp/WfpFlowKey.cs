using System.Net;

namespace MultiLAN.Core.Wfp;

/// <summary>
/// Stable identity of a single redirected flow, used to correlate the loopback connection the
/// local proxy accepts back to the destination the application originally asked for.
/// </summary>
/// <remarks>
/// The future WFP callout redirects at ALE connect/bind time and keeps the original destination in
/// per-flow redirect state (ADR 0012). The proxy never receives a substituted endpoint on the wire;
/// it recovers the original destination by looking this key up in <see cref="WfpFlowRedirectTable"/>.
/// The key is built from the ORIGINAL flow 5-tuple (as classified before substitution), which the
/// kernel also reports to the proxy for that connection. This type performs no I/O and is pure.
/// </remarks>
public readonly record struct WfpFlowKey
{
    public required WfpAddressFamily AddressFamily { get; init; }
    public required WfpTransportProtocol Protocol { get; init; }
    public required string LocalAddress { get; init; }
    public required int LocalPort { get; init; }
    public required string RemoteAddress { get; init; }
    public required int RemotePort { get; init; }

    /// <summary>Builds the key from the flow metadata captured at classification time.</summary>
    public static WfpFlowKey From(WfpFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        return new WfpFlowKey
        {
            AddressFamily = flow.AddressFamily,
            Protocol = flow.Protocol,
            LocalAddress = Normalize(flow.LocalAddress),
            LocalPort = flow.LocalPort,
            RemoteAddress = Normalize(flow.RemoteAddress),
            RemotePort = flow.RemotePort,
        };
    }

    // Canonicalize so "127.0.0.1" and "127.000.000.001", or differently cased IPv6, compare equal.
    // Non-parseable strings are compared verbatim (lower-cased) rather than throwing: the table must
    // never fault the data path, and an unparseable address simply fails to resolve (fail open).
    private static string Normalize(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return string.Empty;
        return IPAddress.TryParse(address, out IPAddress? parsed)
            ? parsed.ToString()
            : address.Trim().ToLowerInvariant();
    }
}
