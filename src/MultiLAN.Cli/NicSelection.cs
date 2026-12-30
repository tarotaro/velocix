using System.Globalization;
using System.Net.Sockets;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;

namespace MultiLAN.Cli;

/// <summary>Outcome of resolving a <c>--nic-exact</c> specifier against the detected adapters (VELO-12).</summary>
internal enum NicExactOutcome
{
    /// <summary>Exactly one usable candidate adapter resolved, with a binding in the selected address family.</summary>
    Found,

    /// <summary>No adapter matched the specifier.</summary>
    NotFound,

    /// <summary>More than one adapter matched; the selection is ambiguous and must not be guessed.</summary>
    Ambiguous,

    /// <summary>Exactly one adapter matched, but it is not a usable candidate (excluded by the filter).</summary>
    Excluded,

    /// <summary>Exactly one candidate matched, but it has no usable address to bind in the selected family.</summary>
    NoUsableAddress,
}

/// <summary>
/// Result of <see cref="NicSelection.ResolveExact"/>: the outcome, plus the resolved
/// adapter/binding (only on <see cref="NicExactOutcome.Found"/>), every adapter the
/// specifier matched (for ambiguity reporting), and a human-readable detail
/// (exclusion reason on <see cref="NicExactOutcome.Excluded"/>).
/// </summary>
internal sealed record NicExactResolution(
    NicExactOutcome Outcome,
    AdapterInfo? Adapter,
    NicBinding? Binding,
    IReadOnlyList<AdapterInfo> Matches,
    string? Detail);

/// <summary>
/// NIC selection for the CLI data-path commands (<c>transfer</c> / <c>benchmark</c>, VELO-12).
///
/// <c>--nic</c> (legacy, kept for backward compatibility): case-insensitive
/// <i>substring</i> filter on the NIC name. It may match several adapters
/// ("Ethernet" also matches "Ethernet 2"); that ambiguity is inherent to the
/// flag and callers needing exactly one NIC must use <c>--nic-exact</c>.
///
/// <c>--nic-exact</c> (VELO-12) selects exactly one adapter. Documented rules:
/// <list type="number">
///   <item>The specifier is compared by <b>exact string equality</b> (no substring,
///   no trimming), <b>case-insensitively</b> (ordinal, ignore case), against each
///   adapter's <see cref="AdapterDescriptor.Name"/> and against its
///   <see cref="AdapterDescriptor.Id"/> (the adapter GUID on Windows).</item>
///   <item>If the specifier is a plain decimal integer, it is additionally compared
///   against the selected family’s interface index (<c>IPv4InterfaceIndex</c> by
///   default, <c>IPv6InterfaceIndex</c> for IPv6), as shown by <c>multilan list --json</c>. The value 0
///   means "unknown index" and never matches.</item>
///   <item>All matching adapters are collected. Resolution succeeds only when
///   <b>exactly one</b> adapter matches and it is a usable candidate with a usable
///   address in the selected family. Zero matches (<see cref="NicExactOutcome.NotFound"/>), multiple
///   matches (<see cref="NicExactOutcome.Ambiguous"/>), a non-candidate match
///   (<see cref="NicExactOutcome.Excluded"/>) and a candidate without a usable address in that family
///   (<see cref="NicExactOutcome.NoUsableAddress"/>) are distinct failures — the
///   caller must stop before sending any traffic (CLI exit code 2).</item>
/// </list>
/// </summary>
internal static class NicSelection
{
    /// <summary>
    /// Legacy <c>--nic</c> behaviour, unchanged: case-insensitive substring filter on
    /// the NIC name of each binding. Kept as-is for backward compatibility.
    /// </summary>
    public static IReadOnlyList<NicBinding> ApplyPartialFilter(IReadOnlyList<NicBinding> bindings, string filter)
        => bindings.Where(b => b.NicName.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Validates the <c>--nic</c> / <c>--nic-exact</c> argument pair. Returns an error
    /// message when both are given (they are mutually exclusive), else <c>null</c>.
    /// </summary>
    public static string? ValidateMutuallyExclusive(string? nic, string? nicExact)
        => nic is not null && nicExact is not null
            ? "--nic and --nic-exact are mutually exclusive; use only one of them."
            : null;

    /// <summary>
    /// Resolves a <c>--nic-exact</c> specifier against all detected adapters
    /// (candidates and excluded ones, so a non-candidate match can be reported
    /// distinctly from "not found"). See the type remarks for the matching rules.
    /// </summary>
    public static NicExactResolution ResolveExact(IReadOnlyList<AdapterInfo> adapters, string specifier,
        AddressFamily family = AddressFamily.InterNetwork)
    {
        ArgumentNullException.ThrowIfNull(adapters);

        bool isIndex = int.TryParse(specifier, NumberStyles.None, CultureInfo.InvariantCulture, out int ifIndex)
                       && ifIndex > 0;

        var matches = adapters
            .Where(a => MatchesSpecifier(a, specifier, isIndex, ifIndex, family))
            .ToList();

        if (matches.Count == 0)
            return new NicExactResolution(NicExactOutcome.NotFound, null, null, matches, null);

        if (matches.Count > 1)
            return new NicExactResolution(NicExactOutcome.Ambiguous, null, null, matches, null);

        AdapterInfo adapter = matches[0];
        if (!adapter.IsCandidate)
            return new NicExactResolution(NicExactOutcome.Excluded, adapter, null, matches, adapter.ExclusionReason);

        NicBinding? binding = NicBinding.FromAdapter(adapter, family);
        if (binding is null)
            return new NicExactResolution(NicExactOutcome.NoUsableAddress, adapter, null, matches, null);

        return new NicExactResolution(NicExactOutcome.Found, adapter, binding, matches, null);
    }

    private static bool MatchesSpecifier(AdapterInfo adapter, string specifier, bool isIndex, int ifIndex, AddressFamily family)
    {
        AdapterDescriptor d = adapter.Descriptor;
        if (string.Equals(d.Name, specifier, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(d.Id, specifier, StringComparison.OrdinalIgnoreCase)) return true;
        return isIndex && InterfaceIndex(d, family) == ifIndex;
    }

    public static int InterfaceIndex(AdapterDescriptor adapter, AddressFamily family) =>
        family == AddressFamily.InterNetworkV6 ? adapter.IPv6InterfaceIndex : adapter.IPv4InterfaceIndex;
}
