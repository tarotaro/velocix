namespace MultiLAN.Presentation.Nics;

/// <summary>
/// A fixed NIC inventory for the WPF designer and unit tests: two physical 2.5GbE candidates
/// plus a Tailscale virtual adapter that is excluded, mirroring the shapes Core's filter
/// produces on a real machine.
/// </summary>
public sealed class MockNicInventory : INicInventory
{
    private readonly IReadOnlyList<NicDisplay> _all;

    public MockNicInventory()
    {
        _all = new List<NicDisplay>
        {
            new()
            {
                Name = "Ethernet (Killer E3100G 2.5G)",
                Description = "Killer E3100G 2.5 Gigabit Ethernet Controller",
                IsCandidate = true,
                IsVirtual = false,
                IsPhysicalWiredLan = true,
                ReportedLinkSpeedBitsPerSecond = 2_500_000_000,
                Address = "192.168.1.20",
            },
            new()
            {
                Name = "Ethernet 2 (USB 2.5GbE)",
                Description = "USB 2.5GbE Family Controller",
                IsCandidate = true,
                IsVirtual = false,
                IsPhysicalWiredLan = true,
                ReportedLinkSpeedBitsPerSecond = 2_500_000_000,
                Address = "192.168.1.21",
            },
            new()
            {
                Name = "Tailscale",
                Description = "Tailscale Tunnel",
                IsCandidate = false,
                ExclusionReason = "virtual/VPN adapter",
                IsVirtual = true,
                ReportedLinkSpeedBitsPerSecond = -1,
                Address = "100.101.102.103",
            },
        };
    }

    public IReadOnlyList<NicDisplay> GetAll() => _all;

    public IReadOnlyList<NicDisplay> GetCandidates() => _all.Where(n => n.IsCandidate).ToList();
}
