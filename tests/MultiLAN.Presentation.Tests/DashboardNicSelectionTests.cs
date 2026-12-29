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

    private static ServiceSnapshot WiredAutoSnapshot(bool? candidate) => new()
    {
        Availability = ServiceAvailability.Connected,
        NicSelection = new IpcNicSelection { Mode = IpcNicSelectionMode.Auto },
        ServiceNics = candidate.HasValue
            ? new[] { new IpcNicInfo { Name = NicA, Description = "wired", IsCandidate = candidate.Value } }
            : null,
    };

    [Fact]
    public void WiredAutoSelection_FollowsServiceLossRecoveryAndInventoryFallback()
    {
        var (vm, service) = Build();
        var row = vm.Nics.First(n => n.Name == NicA);
        Assert.True(row.IsChecked);
        foreach (bool? candidate in new bool?[] { false, true, false, null })
        {
            service.Push(WiredAutoSnapshot(candidate));
            bool expected = candidate ?? true;
            Assert.Equal(expected, row.SelectionCheckBoxEnabled);
            Assert.Equal(expected, row.IsChecked);
            Assert.Equal(Ja(expected ? "Nic.Candidate" : "Nic.Excluded"), row.StatusText);
            Assert.Equal(expected ? 2 : 1, vm.CandidateNicCount);
            Assert.False(vm.HasPendingSelectionChange);
        }
    }

    [Fact]
    public void WiredAutoSelection_AddressAndDiagnosticsFollowTheSameSnapshot()
    {
        var (dashboard, service) = Build(WiredAutoSnapshot(true));
        using var vm = dashboard;
        var row = vm.Nics.Single(n => n.Name == NicA);
        Assert.True(row.IsChecked);
        var changed = new HashSet<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var excluded = new IpcNicInfo
        {
            Name = NicA, Description = "wired", IsCandidate = false,
            Address = "2001:db8::42", ExclusionReason = "link down",
        };
        void Verify(IpcNicInfo[] reported, bool candidate, string address, string reason, string speed)
        {
            changed.Clear();
            service.Push(new ServiceSnapshot
            {
                Availability = ServiceAvailability.Connected,
                NicSelection = new IpcNicSelection { Mode = IpcNicSelectionMode.Auto },
                ServiceNics = reported,
            });
            Assert.Same(row, vm.Nics.Single(n => n.Name == NicA));
            Assert.Equal(candidate, row.IsCandidate);
            Assert.Equal(candidate, row.IsExplicitlySelectable);
            Assert.Equal(candidate, row.SelectionCheckBoxEnabled);
            Assert.Equal(candidate, row.IsChecked);
            Assert.Equal(address, row.Address);
            Assert.Equal(speed, row.ReportedLinkSpeedText);
            Assert.Equal(reason, row.ExclusionReason);
            Assert.Equal(Ja(candidate ? "Nic.Candidate" : "Nic.Excluded"), row.StatusText);
            Assert.Equal(reason.Length == 0 ? "" : string.Format(Ja("Nic.ExclusionReason"), reason), row.StatusDetailText);
            Assert.False(vm.HasPendingSelectionChange);
            foreach (var property in new[] { nameof(row.IsCandidate), nameof(row.IsExplicitlySelectable),
                nameof(row.SelectionCheckBoxEnabled), nameof(row.IsChecked), nameof(row.Address), nameof(row.ReportedLinkSpeedText),
                nameof(row.ExclusionReason), nameof(row.StatusText), nameof(row.StatusDetailText) })
                Assert.Contains(property, changed);
        }

        Verify([excluded], false, "2001:db8::42", "link down", Ja("Value.Unknown"));
        Verify([new IpcNicInfo
        {
            Name = NicA, Description = "wired", IsCandidate = true,
            Address = "192.0.2.42", LinkSpeedBitsPerSecond = 1_000_000_000,
        }], true, "192.0.2.42", "", "1 Gbps");
        Verify([excluded], false, "2001:db8::42", "link down", Ja("Value.Unknown"));
        Verify([new IpcNicInfo { Name = NicB, Description = "other", Address = "192.0.2.99", IsCandidate = true }],
            true, "192.168.1.20", "", "2.5 Gbps");
    }

    [Fact]
    public async Task WiredDraft_DropsRejectedNicFromCheckboxCountAndApply()
    {
        var (vm, service) = Build();
        var a = vm.Nics.First(n => n.Name == NicA);
        var b = vm.Nics.First(n => n.Name == NicB);
        b.IsChecked = false;
        Assert.True(vm.CanApplyNicSelection);
        service.Push(WiredAutoSnapshot(false));
        Assert.False(a.IsChecked);
        Assert.False(b.IsChecked);
        Assert.False(vm.CanApplyNicSelection);

        b.IsChecked = true;
        Assert.True(vm.CanApplyNicSelection);
        await vm.ApplyNicSelectionAsync();
        Assert.Equal(new[] { NicB }, service.LastSelectedNames);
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

    [Theory]
    [InlineData(AppLanguage.Japanese)]
    [InlineData(AppLanguage.English)]
    public void ExclusionDetail_FollowsServiceChangesAndInventoryFallback(AppLanguage language)
    {
        var loc = new LocalizationManager(language);
        var service = new MockServiceConnection(MockServiceConnection.SampleConnected());
        using var vm = new DashboardViewModel(new WifiInventory(selectable: true), service, loc);
        var row = vm.Nics.Single(n => n.Name == WifiName);
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        void Push(IpcNicInfo? nic, string expectedReason, string expectedDetail)
        {
            changed.Clear();
            service.Push(new ServiceSnapshot
            {
                Availability = ServiceAvailability.Connected,
                ServiceNics = nic is null ? null : new[] { nic },
            });
            Assert.Equal(expectedDetail, row.StatusDetailText);
            Assert.Equal(expectedReason, row.ExclusionReason);
            Assert.Contains(nameof(row.StatusDetailText), changed);
            Assert.Contains(nameof(row.ExclusionReason), changed);
        }

        string Excluded(string reason) => string.Format(loc.Get("Nic.ExclusionReason"), reason);
        foreach (string reason in new[] { "link down", "no address", string.Empty })
        {
            Push(new IpcNicInfo { Name = WifiName, Description = "wireless", IsCandidate = false, ExclusionReason = reason },
                reason, reason.Length == 0 ? string.Empty : Excluded(reason));
        }
        Push(null, "wireless excluded by default", Excluded("wireless excluded by default"));
        Push(new IpcNicInfo
        {
            Name = WifiName, Description = "wireless", IsCandidate = true,
            HealthState = NicHealthState.Degraded, HealthReason = "connection failures",
        }, string.Empty, string.Format(loc.Get("Nic.HealthReason"), "connection failures"));
        Assert.Equal(loc.Get("Nic.Health.Degraded"), row.StatusText);
    }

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

    // ---- Wi-Fi explicit opt-in (VELO-89) -----------------------------------------------------

    private const string WifiName = "Wi-Fi";

    private sealed class WifiInventory : INicInventory
    {
        private readonly bool _selectable;
        public WifiInventory(bool selectable) => _selectable = selectable;

        public IReadOnlyList<NicDisplay> GetAll() => new MockNicInventory().GetAll().Append(new NicDisplay
        {
            Name = WifiName,
            Description = "Killer Wi-Fi 6E AX1675x",
            IsCandidate = false,
            ExclusionReason = "wireless excluded by default",
            IsVirtual = false,
            IsWireless = true,
            IsExplicitlySelectable = _selectable,
        }).ToList();

        public IReadOnlyList<NicDisplay> GetCandidates() => GetAll().Where(n => n.IsCandidate).ToList();
    }

    private static ServiceSnapshot WifiSnapshot(
        IpcNicSelection selection, bool selectable = true, NicHealthState? health = NicHealthState.Available, string reason = "")
    {
        ServiceSnapshot s = WithSelection(selection);
        return new ServiceSnapshot
        {
            Availability = s.Availability,
            IsAccelerationActive = s.IsAccelerationActive,
            Detail = s.Detail,
            Statistics = s.Statistics,
            Proxy = s.Proxy,
            ProxyControlSupported = s.ProxyControlSupported,
            NicSelection = s.NicSelection,
            ServiceNics = new[]
            {
                new IpcNicInfo { Name = NicA, Description = "d", IsCandidate = true, IsExplicitlySelectable = true },
                new IpcNicInfo { Name = NicB, Description = "d", IsCandidate = true, IsExplicitlySelectable = true },
                new IpcNicInfo
                {
                    Name = WifiName, Description = "d", IsCandidate = false, IsWireless = true,
                    IsExplicitlySelectable = selectable, HealthState = health, HealthReason = reason,
                },
            },
        };
    }

    private static IpcNicSelection WifiSelected(bool active = true) => new()
    {
        Mode = IpcNicSelectionMode.Explicit,
        Names = new[] { NicA, WifiName },
        ActiveNames = active ? new[] { NicA, WifiName } : new[] { NicA },
        UnavailableNames = active ? Array.Empty<string>() : new[] { WifiName },
    };

    private static string Ja(string key) => LocalizationManager.Get(AppLanguage.Japanese, key);

    [Fact]
    public async Task Wifi_AutoMode_UncheckedButSelectable_AndApplySendsIt()
    {
        (DashboardViewModel vm, MockServiceConnection service) = Build(
            WifiSnapshot(new IpcNicSelection { Mode = IpcNicSelectionMode.Auto }), new WifiInventory(selectable: true));
        NicRowViewModel wifi = vm.Nics.First(n => n.Name == WifiName);

        Assert.False(wifi.IsChecked);
        Assert.True(wifi.SelectionCheckBoxEnabled);
        Assert.Equal(Ja("Nic.Excluded"), wifi.StatusText);

        wifi.IsChecked = true;
        await vm.ApplyNicSelectionAsync();

        Assert.Equal(new[] { NicA, NicB, WifiName }, service.LastSelectedNames);
        Assert.True(wifi.IsChecked);
        Assert.Equal(Ja("Nic.Candidate"), wifi.StatusText); // in use: no longer "excluded"
        Assert.Equal(string.Empty, wifi.StatusDetailText);
    }

    [Fact]
    public void Wifi_SelectabilityFollowsTheService_NotTheInventoryLoadedAtStartup()
    {
        // The GUI started while Wi-Fi was disconnected; its own inventory is not re-read.
        (DashboardViewModel vm, MockServiceConnection service) = Build(
            WifiSnapshot(new IpcNicSelection { Mode = IpcNicSelectionMode.Auto }, selectable: false),
            new WifiInventory(selectable: false));
        NicRowViewModel wifi = vm.Nics.First(n => n.Name == WifiName);
        Assert.False(wifi.SelectionCheckBoxEnabled);

        var changed = new List<string?>();
        wifi.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        service.Push(WifiSnapshot(new IpcNicSelection { Mode = IpcNicSelectionMode.Auto }));

        Assert.True(wifi.SelectionCheckBoxEnabled);
        Assert.Contains(nameof(NicRowViewModel.SelectionCheckBoxEnabled), changed);
    }

    [Fact]
    public void Wifi_OlderServiceWithoutTheField_IsNotOfferedForSelection()
    {
        (DashboardViewModel vm, _) = Build(
            WifiSnapshot(new IpcNicSelection { Mode = IpcNicSelectionMode.Auto }, selectable: false, health: null),
            new WifiInventory(selectable: true));

        Assert.False(vm.Nics.First(n => n.Name == WifiName).SelectionCheckBoxEnabled);
    }

    [Fact]
    public void Wifi_SelectedThenDisconnected_ShowsHealthAndWarning_ThenRecovers()
    {
        (DashboardViewModel vm, MockServiceConnection service) = Build(
            WifiSnapshot(WifiSelected()), new WifiInventory(selectable: true));
        NicRowViewModel wifi = vm.Nics.First(n => n.Name == WifiName);
        Assert.True(wifi.IsChecked);

        service.Push(WifiSnapshot(WifiSelected(active: false), selectable: false, NicHealthState.Stopped, "not up (Down)"));
        Assert.Equal(Ja("Nic.Health.Stopped"), wifi.StatusText);
        Assert.Contains("not up", wifi.StatusDetailText);
        Assert.Contains(WifiName, vm.NicSelectionWarning);

        service.Push(WifiSnapshot(WifiSelected()));
        Assert.True(wifi.IsChecked);
        Assert.Equal(Ja("Nic.Candidate"), wifi.StatusText);
        Assert.Equal(string.Empty, vm.NicSelectionWarning);
    }
}
