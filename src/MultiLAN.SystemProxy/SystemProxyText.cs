using System.Text;

namespace MultiLAN.SystemProxy;

/// <summary>
/// Text helpers for displaying and logging WinINET proxy values (VELO-54). The ProxyServer
/// value can carry embedded credentials (<c>user:pass@host:port</c>, and the per-protocol
/// form repeats this per entry); the issue forbids recording credentials, so every display
/// and log path masks the userinfo part. The backup FILE keeps the raw value (it must restore
/// it exactly) — only messages, logs and GUI text are masked.
/// </summary>
public static class SystemProxyText
{
    private const string MaskedUserInfo = "***";

    /// <summary>
    /// Masks <c>user:pass@</c> userinfo in a proxy server value, preserving the per-protocol
    /// form (<c>http=...;https=...</c>). Null in → null out; values without userinfo are
    /// returned unchanged.
    /// </summary>
    public static string? MaskProxyServer(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        var text = new StringBuilder(value.Length);
        foreach (string entry in value.Split(';', StringSplitOptions.None))
        {
            if (text.Length > 0) text.Append(';');

            string part = entry;
            int schemeSeparator = part.IndexOf('=');
            string prefix = string.Empty;
            if (schemeSeparator > 0 && schemeSeparator < part.Length - 1 && IsSchemeLike(part.AsSpan(0, schemeSeparator)))
            {
                prefix = part[..(schemeSeparator + 1)];
                part = part[(schemeSeparator + 1)..];
            }

            int at = part.LastIndexOf('@');
            text.Append(prefix);
            text.Append(at >= 0 ? MaskedUserInfo + part[at..] : part);
        }

        return text.ToString();
    }

    private static bool IsSchemeLike(ReadOnlySpan<char> candidate)
    {
        // A scheme prefix is short and alphanumeric (http, https, ftp, socks); anything longer
        // is more likely part of a userinfo string containing '=' — do not split there.
        return candidate.Length is > 0 and <= 8
            && candidate.ToArray().All(c => char.IsLetterOrDigit(c));
    }

    /// <summary>
    /// Masks <c>user:pass@</c> userinfo in a URL (e.g. a PAC script address), keeping the
    /// scheme and host. Null/empty in → unchanged out.
    /// </summary>
    public static string? MaskUrlUserInfo(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        int schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return MaskProxyServer(value);
        int authorityStart = schemeEnd + 3;
        int pathStart = value.IndexOf('/', authorityStart);
        int searchEnd = pathStart < 0 ? value.Length : pathStart;
        int at = value.LastIndexOf('@', searchEnd - 1);
        return at < authorityStart ? value : value[..authorityStart] + MaskedUserInfo + value[at..];
    }

    /// <summary>Builds the ProxyServer value VELOCIX applies: loopback only, all protocols.</summary>
    public static string BuildServerString(int port) => $"127.0.0.1:{port}";
}