using System.Text.RegularExpressions;

namespace MultiLAN.Service.Logging;

/// <summary>
/// Second line of defence for the file log. The service does not log credentials or traffic,
/// but exception texts and client-supplied strings (IPC method and NIC names) are not under its
/// control, so anything that looks like a credential is masked before it reaches the disk.
/// The patterns run in linear time because that input is untrusted.
/// </summary>
internal static class LogRedactor
{
    public const string Mask = "[redacted]";

    private const RegexOptions Options =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    private const string SensitiveName =
        "password|passwd|passphrase|pwd|secret|token|credential|api[-_]?key|access[-_]?key|private[-_]?key|authorization|cookie";

    private static readonly Regex PrivateKey = new(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----(.|\n)*", Options);
    private static readonly Regex Header = new(
        @"((proxy-)?authorization|(set-)?cookie)""?\s*[:=][^\r\n]*", Options);
    private static readonly Regex AuthScheme = new(
        @"\b(bearer|basic|negotiate|ntlm)\s+[a-z0-9+/._~=-]{12,}", Options);
    private static readonly Regex UrlUserInfo = new(
        @"://[^/\s]*@", Options);
    private static readonly Regex NamedValue = new(
        $@"([\w-]*({SensitiveName})[\w-]*""?\s*[:=]\s*)(""[^""]*""?|'[^']*'?|[^\s,;&]+)", Options);
    private static readonly Regex SensitiveKey = new(SensitiveName, Options);

    public static bool IsSensitiveName(string name) => SensitiveKey.IsMatch(name);

    public static string Redact(string text)
    {
        if (text.Length == 0) return text;
        text = PrivateKey.Replace(text, Mask);
        text = Header.Replace(text, m => m.Groups[1].Value + ": " + Mask);
        text = AuthScheme.Replace(text, m => m.Groups[1].Value + " " + Mask);
        text = UrlUserInfo.Replace(text, "://" + Mask + "@");
        return NamedValue.Replace(text, m => m.Groups[1].Value + Mask);
    }
}
