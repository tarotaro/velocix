using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace MultiLAN.Core.AppRouting;

/// <summary>How the connections of one application should be routed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppRouteMode
{
    /// <summary>Distributed over the usable NICs, like an application without a rule.</summary>
    Auto,

    /// <summary>Only the NIC named by <see cref="AppRouteRule.NicName"/>.</summary>
    SpecificNic,

    /// <summary>Not handled by VELOCIX: ordinary Windows routing.</summary>
    Excluded,
}

/// <summary>A per-application routing rule, keyed by the full path of the executable.</summary>
/// <remarks>
/// Rules are stored and edited (VELO-103) but not enforced: nothing routes by application until
/// the WFP phase (docs/adr/0012).
/// </remarks>
/// <param name="NicName">Set only for <see cref="AppRouteMode.SpecificNic"/>.</param>
public sealed record AppRouteRule(string ExecutablePath, AppRouteMode Mode, string? NicName = null)
{
    /// <summary>Most rules that can be stored.</summary>
    public const int MaxRules = 128;

    private const int MaxPathLength = 1024;
    private const int MaxNicNameLength = 256;

    /// <summary>
    /// Validates and normalizes a rule; null when it is unusable. Checks the text only: the
    /// executable need not exist (it may be on a drive that is currently absent).
    /// </summary>
    public static AppRouteRule? Normalize(AppRouteRule? rule)
    {
        if (rule is null || NormalizePath(rule.ExecutablePath) is not { } path) return null;
        return rule.Mode switch
        {
            AppRouteMode.Auto or AppRouteMode.Excluded => new AppRouteRule(path, rule.Mode),
            AppRouteMode.SpecificNic when !string.IsNullOrWhiteSpace(rule.NicName) && rule.NicName.Length <= MaxNicNameLength
                && !rule.NicName.Any(char.IsControl)
                => new AppRouteRule(path, rule.Mode, rule.NicName),
            _ => null,
        };
    }

    /// <summary>
    /// A fully qualified Windows path of an .exe on a drive, or null. Written out rather than
    /// using <see cref="Path"/>, whose rules depend on the operating system it runs on.
    /// </summary>
    public static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string text = path.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = text[1..^1].Trim(); // Explorer's "Copy as path"
        text = text.Replace('/', '\\');

        if (text.Length > MaxPathLength || text.Length < 4 || !char.IsAsciiLetter(text[0]) || text[1] != ':' || text[2] != '\\') return null;
        string[] parts = text[3..].Split('\\');
        if (parts.Any(p => p.Trim().Length == 0 || p is "." or ".." || p.Any(c => c < ' ' || "<>:\"|?*".Contains(c)))) return null;
        return parts[^1].Length > 4 && parts[^1].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? text : null;
    }
}

/// <summary>Identifies the content of a rule set, for detecting concurrent edits.</summary>
public static class AppRouteRevision
{
    /// <summary>Equal rule sets have equal revisions, also across a service restart.</summary>
    public static string Of(IReadOnlyList<AppRouteRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var text = new StringBuilder();
        foreach (AppRouteRule rule in rules) // '\n' and '\t' cannot occur in a normalized path
            text.Append(rule.ExecutablePath).Append('\t').Append(rule.Mode).Append('\t').Append(rule.NicName).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8);
    }
}

/// <summary>What a rule amounts to right now, given the NICs that exist.</summary>
public enum AppRouteOutcome
{
    /// <summary>Distributed over the usable NICs.</summary>
    Distributed,

    /// <summary>Pinned to the rule's NIC.</summary>
    Pinned,

    /// <summary>Ordinary Windows routing, as the rule asks for.</summary>
    WindowsRouting,

    /// <summary>
    /// Ordinary Windows routing because the rule's NIC is not usable (fail-open): the
    /// application is never blocked, nor moved to a NIC the user did not choose.
    /// </summary>
    WindowsRoutingNicUnavailable,
}

public static class AppRouteResolver
{
    /// <param name="usableNics">
    /// Physical NICs that may be selected. Virtual/VPN adapters are never among them, so a rule
    /// naming one resolves to <see cref="AppRouteOutcome.WindowsRoutingNicUnavailable"/>.
    /// </param>
    public static AppRouteOutcome Resolve(AppRouteRule rule, IEnumerable<string> usableNics)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(usableNics);
        return rule.Mode switch
        {
            AppRouteMode.Auto => AppRouteOutcome.Distributed,
            AppRouteMode.SpecificNic => usableNics.Contains(rule.NicName, StringComparer.OrdinalIgnoreCase)
                ? AppRouteOutcome.Pinned
                : AppRouteOutcome.WindowsRoutingNicUnavailable,
            _ => AppRouteOutcome.WindowsRouting,
        };
    }
}
