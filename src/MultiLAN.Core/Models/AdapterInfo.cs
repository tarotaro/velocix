namespace MultiLAN.Core.Models;

/// <summary>
/// An adapter after the detection/filter pass, annotated with whether it is a
/// usable physical candidate and (when excluded) the reason why.
/// </summary>
public sealed class AdapterInfo
{
    public required AdapterDescriptor Descriptor { get; init; }

    /// <summary>True when the adapter is a usable physical candidate for NIC-bound traffic.</summary>
    public required bool IsCandidate { get; init; }

    /// <summary>Human-readable reason the adapter was excluded; empty when it is a candidate.</summary>
    public string ExclusionReason { get; init; } = string.Empty;

    /// <summary>True when the adapter is judged virtual/VPN/tunnel.</summary>
    public bool IsVirtual { get; init; }

    /// <summary>Physical adapter allowed by an explicit selection; Wi-Fi is excluded from automatic mode.</summary>
    public bool IsExplicitlySelectable { get; init; }

    public string Name => Descriptor.Name;
    public string Description => Descriptor.Description;
}
