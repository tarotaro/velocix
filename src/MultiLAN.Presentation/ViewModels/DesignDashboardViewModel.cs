using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>
/// Design-time instance for the WPF designer and manual smoke runs: mock NIC inventory and a
/// mock connected service so the dashboard renders populated. Clearly synthetic sample data —
/// not a measured result.
/// </summary>
public sealed class DesignDashboardViewModel : DashboardViewModel
{
    public DesignDashboardViewModel()
        : base(new MockNicInventory(), new MockServiceConnection(), new LocalizationManager(),
            systemProxy: new MockSystemProxyService())
    {
    }
}
