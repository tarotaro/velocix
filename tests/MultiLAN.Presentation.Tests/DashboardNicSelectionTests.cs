using MultiLAN.Core.Health;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// VELO-56: the dashboard's NIC-selection wiring — draft checkboxes synced from the service's
/// reported selection, explicit apply / automatic fallback, disconnect/recovery visibility via
/// the service-side NIC health view, and the "older service never gets fake selection UI"
/// contract. Driven through <see cref="MockServiceConnection"/> (in-memory selection state).
/// </summary>
public sealed class DashboardNicSelectionTests
{
    private const string NicA = "Ethernet (Killer E3100G 2.5G)";
    private const string NicB = "Ethernet 2 (USB 2.5GbE)";
    private const string Tailscale = "Tailscale";

    private static (DashboardViewModel vm, MockServiceConnection service) Build(
        ServiceSnapshot? initial = null,
        INicInventory? inventory = null)
    {
        var service = new MockServiceConnection(initial ?? MockServiceConnection.SampleConnected());
        var vm = new DashboardViewModel(inventory ?? new MockNicInventory(), service, new LocalizationManager());
        return (vm, service);
    }

    private static ServiceSnapshot WithSelection(IpcNicSelection? selection)
    {
        ServiceSnapshot baseSnapshot = MockServiceConnection.SampleConnected();
        return new ServiceSnapshot
        {
            Availability = baseSnapshot.Availability,
            IsAccelerationActive = baseSnapshot.IsAccelerationActive,
            Detail = baseSnapshot.Detail,
            Statistics = baseSnapshot.Statistics,
            Proxy = baseSnapshot.Proxy,
            ProxyControlSupported = baseSnapshot.ProxyControlSupported,
            NicSelection = selection,
            ServiceNics = baseSnapshot.ServiceNics,
        };
    }

    // ---- Support detection (older service contract) ----------------------------------------

    [Fact]
    public void ServiceWithoutSelection_ControlsDisabled_ExplicitHintShown()
    {
        // A service older than the selection field reports no selection: null never means
        // "automatic" — the GUI must disable the controls and say so.
        (DashboardViewModel vm, _) = Build(WithSelection(null));

        Assert.False(vm.HasNicSelectionSupport);
        Assert.Equal(string.Empty, vm.NicSelectionStateText);
        foreach (NicRowViewModel row in vm.Nics)
            Assert.False(row.SelectionCheckBoxEnabled);
        Assert.NotEmpty(vm.NicSelectionUnsupportedText);
    }

    [Fact]
    public void ServiceDisconnected_SupportFollowsTheSnapshot()
    {
        (DashboardViewModel vm, _) = Build(new ServiceSnapshot { Availability = ServiceAvailability.Unavailable });

        Assert.False(vm.HasNicSelectionSupport);
        Assert.False(vm.CanApplyNicSelection);
        Assert.False(vm.CanUseAutoNicSelection);
    }

    // ---- Draft sync from the service's selection -------------------------------------------

    [Fact]
    public void AutoMode_AllCandidateRowsChecked_ExcludedRowsNever()
    {
        (DashboardViewModel vm, _) = Build(); // SampleConnected reports automatic mode

        Assert.True(vm.HasNicSelectionSupport);
        foreach (NicRowViewModel row in vm.Nics)
        {
            if (row.IsCandidate)
            {
                Assert.True(row.IsChecked);
                Assert.True(row.SelectionCheckBoxEnabled);
            }
            else
            {
                Assert.False(row.IsChecked);
                Assert.False(row.SelectionCheckBoxEnabled); // excluded adapters are never selectable
            }
        }
        Assert.Contains("2", vm.NicSelectionStateText); // automatic state names the candidate count
        Assert.False(vm.HasPendingSelectionChange);
        Assert.False(vm.CanApplyNicSelection); // nothing unapplied
    }

    [Fact]
    public void ExplicitMode_OnlySelectedRowsChecked()
    {
        (DashboardViewModel vm, _) = Build(WithSelection(new IpcNicSelection
        {
            Mode = IpcNicSelectionMode.Explicit,
            Names = new[] { NicB },
            ActiveNames = new[] { NicB },
        }));

        Assert.True(vm.Nics.First(n => n.Name == NicB).IsChecked);
        Assert.False(vm.Nics.First(n => n.Name == NicA).IsChecked);
        Assert.Contains(NicB, vm.NicSelectionStateText);
    }

    [Fact]
    public void UserEdit_MarksPending_AndServiceReSync_DoesNot()
    {
        (DashboardViewModel vm, MockServiceConnection service) = Build();

        vm.Nics.First(n => n.Name == NicA).IsChecked = false; // user unchecks a candidate
        Assert.True(vm.HasPendingSelectionChange);
        Assert.True(vm.CanApplyNicSelection);

        // A snapshot with the SAME (still automatic) selection must not silently discard the
        // user's unapplied edit.
        service.Push(WithSelection(new IpcNicSelection { Mode = IpcNicSelectionMode.Auto }));
        Assert.True(vm.HasPendingSelectionChange);
        Assert.False(vm.Nics.First(n => n.Name == NicA).IsChecked);
    }

    // ---- Apply / automatic ------------------------------------------------------------------

    [Fact]
    public async Task ApplySelection_SendsCheckedCandidateNames_AndResyncsFromService()
    {
        (DashboardViewModel vm, MockServiceConnection service) = Build();

        vm.Nics.First(n => n.Name == NicA).IsChecked = false; // user narrows to NicB only
        await vm.ApplyNicSelectionAsync();

        Assert.Equal(new[] { NicB }, service.LastSelectedNames);
        // The mock pushed a snapshot with the explicit selection: draft re-synced, no longer pending.
        Assert.False(vm.HasPendingSelectionChange);
        Assert.True(vm.Nics.First(n => n.Name == NicB).IsChecked);
        Assert.False(vm.Nics.First(n => n.Name == NicA).IsChecked);
        Assert.Equal(string.Empty, vm.NicSelectionMessage);
    }

    [Fact]
    public async Task ApplySelection_WithNoCandidateChecked_IsBlocked()
    {
        (DashboardViewModel vm, MockServiceConnection service) = Build();

        vm.Nics.First(n => n.Name == NicA).IsChecked = false;
        vm.Nics.First(n => n.Name == NicB).IsChecked = false;
        Assert.False(vm.CanApplyNicSelection); // guard: at least one NIC must stay checked

        await vm.ApplyNicSelectionAsync(); // inert while CanApplyNicSelection is false
        Assert.Null(service.LastSelectedNames);
    }

    [Fact]
    public async Task UseAuto_SendsEmptySelection()
    {
        (DashboardViewModel vm, MockServiceConnection service) = Build(WithSelection(new IpcNicSelection
        {
            Mode = IpcNicSelectionMode.Explicit,
            Names = new[] { NicB },
            ActiveNames = new[] { NicB },
        }));

        await vm.ApplyAutoNicSelectionAsync();

        Assert.NotNull(service.LastSelectedNames);
        Assert.Empty(service.LastSelectedNames!);
        // The mock's automatic-mode snapshot re-synced the rows: every candidate is checked again.
        Assert.True(vm.Nics.First(n => n.Name == NicA).IsChecked);
        Assert.True(vm.Nics.First(n => n.Name == NicB).IsChecked);
    }

    // ---- Disconnect / recovery visibility ----------------------------------------------------

    [Fact]
    public void ServiceHealth_ShownPerRow_AndNeverFabricatedWhenUntracked()
    {
        ServiceSnapshot snapshot = WithSelection(new IpcNicSelection { Mode = IpcNicSelectionMode.Auto });
        snapshot = new ServiceSnapshot
        {
            Availability = snapshot.Availability,
            IsAccelerationActive = snapshot.IsAccelerationActive,
            Detail = snapshot.Detail,
            Statistics = snapshot.Statistics,
            Proxy = snapshot.Proxy,
            ProxyControlSupported = snapshot.ProxyControlSupported,
            NicSelection = snapshot.NicSelection,
            ServiceNics = new[]
            {
                new IpcNicInfo { Name = NicA, Description = "d", IsCandidate = true, HealthState = NicHealthState.Stopped, HealthReason = "link down" },
                new IpcNicInfo { Name = NicB, Description = "d", IsCandidate = true, HealthState = NicHealthState.Available },
                // Tailscale intentionally absent: untracked means "no information", not unhealthy.
            },
        };
        (DashboardViewModel vm, _) = Build(snapshot);

        NicRowViewModel a = vm.Nics.First(n => n.Name == NicA);
        NicRowViewModel b = vm.Nics.First(n => n.Name == NicB);
        NicRowViewModel t = vm.Nics.First(n => n.Name == Tailscale);

        // The stopped NIC is no longer shown as a plain candidate; the reason is a sub-line.
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "Nic.Health.Stopped"), a.StatusText);
        Assert.Contains("link down", a.StatusDetailText);
        // The healthy NIC keeps its candidate label and shows no reason.
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "Nic.Candidate"), b.StatusText);
        Assert.Equal(string.Empty, b.StatusDetailText);
        // The untracked adapter reports exclusion, never a fabricated health state.
        Assert.Equal(LocalizationManager.Get(AppLanguage.Japanese, "Nic.Virtual"), t.StatusText);
    }

    [Fact]
    public void SelectionWarning_ListsUnavailableSelectedNics()
    {
        (DashboardViewModel vm, _) = Build(WithSelection(new IpcNicSelection
        {
            Mode = IpcNicSelectionMode.Explicit,
            Names = new[] { NicA, "Removed NIC" },
            ActiveNames = new[] { NicA },
            UnavailableNames = new[] { "Removed NIC" },
        }));

        Assert.Contains("Removed NIC", vm.NicSelectionWarning);
    }

    [Fact]
    public void SelectionWarning_WhenNothingUsable()
    {
        (DashboardViewModel vm, _) = Build(WithSelection(new IpcNicSelection
        {
            Mode = IpcNicSelectionMode.Explicit,
            Names = new[] { "Gone NIC" },
        }));

        Assert.Equal(
            LocalizationManager.Get(AppLanguage.Japanese, "Nic.Selection.NoneActiveWarning"),
            vm.NicSelectionWarning);
    }
}
