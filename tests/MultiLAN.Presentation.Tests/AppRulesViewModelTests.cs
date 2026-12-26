using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>Per-application rules on the dashboard: the service's state is what is shown (VELO-103).</summary>
public sealed class AppRulesViewModelTests
{
    private const string NicA = "Ethernet (Killer E3100G 2.5G)"; // candidates of MockNicInventory
    private const string NicB = "Ethernet 2 (USB 2.5GbE)";
    private const string Vpn = "Tailscale";
    private const string App = @"C:\Program Files\App\app.exe";

    private readonly LocalizationManager _loc = new(AppLanguage.English);

    private static IpcNicInfo Nic(string name, bool candidate = true, bool selectable = false) => new()
    {
        Name = name, Description = "", IsCandidate = candidate, IsExplicitlySelectable = selectable,
    };

    private static ServiceSnapshot Connected(IpcAppRulesResult? rules, params IpcNicInfo[] nics) => new()
    {
        Availability = ServiceAvailability.Connected,
        Statistics = MockServiceConnection.SampleStatistics(),
        ServiceNics = nics.Length > 0 ? nics : new[] { Nic(NicA), Nic(NicB) },
        AppRules = rules,
    };

    private DashboardViewModel Dashboard(MockServiceConnection service, Func<string?>? pick = null,
        Func<string, string, bool>? confirm = null, Action<Action>? defer = null)
        => new(new MockNicInventory(), service, _loc, pickExecutable: pick, confirm: confirm ?? ((_, _) => true), defer: defer);

    [Fact]
    public void Rules_AreAddedEditedAndRemoved_ThroughTheService()
    {
        var service = new MockServiceConnection(Connected(MockServiceConnection.SampleAppRules()));
        using DashboardViewModel vm = Dashboard(service);
        AppRulesViewModel rules = vm.AppRules;
        Assert.True(rules.CanEdit && rules.ShowsEmptyText);

        rules.NewPath = "app.exe";
        rules.AddCommand.Execute(null);
        Assert.StartsWith("Enter the full path", rules.Message);
        Assert.Empty(rules.Rows);

        rules.NewPath = App;
        rules.AddCommand.Execute(null);
        Assert.Empty(rules.Message);
        Assert.Empty(rules.NewPath);
        Assert.False(rules.ShowsEmptyText);
        AppRuleRowViewModel row = Assert.Single(rules.Rows);
        Assert.Equal("app.exe", row.FileName);
        Assert.Equal("Automatic", row.SelectedOption!.Label);

        rules.NewPath = App.ToUpperInvariant();
        rules.AddCommand.Execute(null);
        Assert.Equal("This app has already been added.", rules.Message);
        Assert.Single(rules.Rows);

        Assert.Equal(new[] { null, null, NicA, NicB }, row.Options.Select(o => o.NicName));
        row.SelectedOption = row.Options.Single(o => o.NicName == NicB);
        row.SelectedOption = null; // pushed by WPF while the items are replaced
        Assert.Equal(new AppRouteRule(App, AppRouteMode.SpecificNic, NicB), Assert.Single(service.Current.AppRules!.Rules));
        Assert.Same(row, Assert.Single(rules.Rows)); // edited in place: the control keeps its focus

        row.SelectedOption = row.Options.Single(o => o.Mode == AppRouteMode.Excluded);
        Assert.Equal("When applied: normal Windows routing", row.OutcomeText);

        row.RemoveCommand.Execute(null);
        Assert.Empty(rules.Rows);
        Assert.Empty(service.Current.AppRules!.Rules);
    }

    [Fact]
    public void EveryEdit_AsksFirst_AndDecliningSendsNothing()
    {
        var service = new MockServiceConnection(Connected(MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.Auto))));
        var questions = new List<string>();
        bool answer = false;
        using DashboardViewModel vm = Dashboard(service, pick: () => @"C:\picked.exe", confirm: (_, message) => { questions.Add(message); return answer; });
        AppRulesViewModel rules = vm.AppRules;
        AppRuleRowViewModel row = rules.Rows[0];
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        void EditEverything()
        {
            row.SelectedOption = row.Options.Single(o => o.NicName == NicB);
            rules.NewPath = @"C:\typed.exe";
            rules.AddCommand.Execute(null);
            rules.BrowseCommand.Execute(null);
            rules.Rows[0].RemoveCommand.Execute(null);
        }

        EditEverything();
        Assert.Collection(questions,
            q => Assert.True(q.Contains(App) && q.Contains(NicB)),
            q => Assert.Contains(@"C:\typed.exe", q),
            q => Assert.Contains(@"C:\picked.exe", q),
            q => Assert.Contains(App, q));
        Assert.Empty(service.AppRulesEdits);
        Assert.Equal(AppRouteMode.Auto, Assert.Single(rules.Rows).SelectedOption!.Mode);
        Assert.Contains(nameof(row.SelectedOption), raised); // makes the control drop the declined choice
        Assert.Equal("The change was cancelled.", rules.Message);
        Assert.True(rules.CanEdit);

        answer = true;
        EditEverything();
        Assert.Equal(4, service.AppRulesEdits.Count);
        Assert.All(service.AppRulesEdits, e => Assert.True(e.UserConsent));
        Assert.Equal(new[] { @"C:\typed.exe", @"C:\picked.exe" }, rules.Rows.Select(r => r.ExecutablePath));
    }

    [Fact]
    public void WithoutAWayToAsk_NothingIsSent()
    {
        var service = new MockServiceConnection(Connected(MockServiceConnection.SampleAppRules()));
        using var vm = new DashboardViewModel(new MockNicInventory(), service, _loc);
        vm.AppRules.NewPath = App;
        vm.AppRules.AddCommand.Execute(null);
        Assert.Empty(service.AppRulesEdits);
        Assert.StartsWith("Nothing was changed", vm.AppRules.Message);
    }

    [Fact]
    public void Consent_CoversOnlyTheRulesTheUserSaw()
    {
        IpcAppRulesResult seen = MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.Auto));
        var service = new MockServiceConnection(Connected(seen));
        // Another client's change arrives while the dialog is open.
        using DashboardViewModel vm = Dashboard(service, confirm: (_, _) =>
        {
            service.Push(Connected(MockServiceConnection.SampleAppRules(new AppRouteRule(@"C:\other.exe", AppRouteMode.Auto))));
            return true;
        });
        vm.AppRules.Rows[0].RemoveCommand.Execute(null);
        Assert.Equal(seen.Revision, Assert.Single(service.AppRulesEdits).BaseRevision); // a conflict for the real service
    }

    [Fact]
    public void RouteChange_AsksOnlyAfterTheSelectorIsDone()
    {
        var service = new MockServiceConnection(Connected(MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.Auto))));
        var deferred = new Queue<Action>();
        int asked = 0;
        using DashboardViewModel vm = Dashboard(service, confirm: (_, _) => ++asked > 0, defer: deferred.Enqueue);
        AppRuleRowViewModel row = vm.AppRules.Rows[0];
        row.SelectedOption = row.Options.Single(o => o.Mode == AppRouteMode.Excluded);
        Assert.Equal(0, asked);

        service.Push(Connected(MockServiceConnection.SampleAppRules()));
        deferred.Dequeue()();
        Assert.Equal(0, asked); // the application is gone: nothing to ask about
        Assert.Empty(service.AppRulesEdits);
    }

    /// <summary>
    /// Stand-in for a WPF ComboBox bound to a row: when its items are replaced it keeps the item equal to its
    /// selection and writes that back through the TwoWay binding. The binding re-reads the source after a write
    /// without correcting the control, and later ignores a notification that brings the value it already read.
    /// Modelled on what was seen on Windows; not proof of how WPF behaves (VELO-109).
    /// </summary>
    private sealed class FakeSelector
    {
        private readonly AppRuleRowViewModel _row;
        private IReadOnlyList<AppRouteOption> _items;
        private AppRouteOption? _lastRead;

        public FakeSelector(AppRuleRowViewModel row)
        {
            (_row, _items, _lastRead, Selected) = (row, row.Options, row.SelectedOption, row.SelectedOption);
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(row.SelectedOption) && row.SelectedOption != _lastRead) Selected = _lastRead = row.SelectedOption;
                if (e.PropertyName != nameof(row.Options) || ReferenceEquals(_items, row.Options)) return;
                _items = row.Options;
                Choose(_items.FirstOrDefault(o => o == Selected));
            };
        }

        public AppRouteOption? Selected { get; private set; }

        public void Choose(AppRouteOption? option)
        {
            _row.SelectedOption = Selected = option;
            _lastRead = _row.SelectedOption;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RouteChange_AsksOnce_AndDecliningRestoresTheSelector(bool nicsChangeMeanwhile)
    {
        IpcAppRulesResult stored = MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.Auto));
        var service = new MockServiceConnection(Connected(stored));
        var deferred = new Queue<Action>();
        int asked = 0;
        using DashboardViewModel vm = Dashboard(service, confirm: (_, _) => ++asked < 0, defer: deferred.Enqueue);
        AppRuleRowViewModel row = vm.AppRules.Rows[0];
        var selector = new FakeSelector(row);

        for (int attempt = 1; attempt <= 2; attempt++) // the same choice can be made again
        {
            selector.Choose(row.Options.Single(o => o.NicName == NicB));
            if (nicsChangeMeanwhile) // the options really are replaced while the choice is pending
                service.Push(attempt == 1 ? Connected(stored, Nic(NicB)) : Connected(stored));
            for (int i = 0; i < 5 && deferred.TryDequeue(out Action? action); i++) action();

            Assert.Equal(attempt, asked);
            Assert.Empty(deferred);
            Assert.Equal(AppRouteMode.Auto, selector.Selected!.Mode);
            Assert.Empty(service.AppRulesEdits);
        }
    }

    [Fact]
    public void RefusedEdit_IsReported_AndTheServiceStateIsShownAgain()
    {
        var service = new MockServiceConnection(Connected(MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.Auto))));
        using DashboardViewModel vm = Dashboard(service);
        AppRuleRowViewModel row = vm.AppRules.Rows[0];
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        service.FailAppRulesWith = "disk full";
        row.SelectedOption = row.Options.Single(o => o.Mode == AppRouteMode.Excluded);

        Assert.Equal("Could not change the per-app settings: disk full", vm.AppRules.Message);
        Assert.Equal(AppRouteMode.Auto, row.SelectedOption!.Mode);
        Assert.Contains(nameof(row.SelectedOption), raised); // makes the control drop the refused choice

        service.FailAppRulesWith = "disk full";
        vm.AppRules.NewPath = @"C:\other.exe";
        vm.AppRules.AddCommand.Execute(null);
        Assert.Equal(@"C:\other.exe", vm.AppRules.NewPath); // kept for a retry
        Assert.True(vm.AppRules.CanEdit);
    }

    [Fact]
    public void ServiceWithoutTheFeature_AndNoService_AreExplained_AndNotEditable()
    {
        var service = new MockServiceConnection(Connected(rules: null));
        using DashboardViewModel vm = Dashboard(service, pick: () => App);
        Assert.Equal("The connected service does not support per-app settings.", vm.AppRules.UnavailableText);
        Assert.False(vm.AppRules.AddCommand.CanExecute(null) || vm.AppRules.BrowseCommand.CanExecute(null) || vm.AppRules.ShowsEmptyText);

        service.Push(Connected(MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.Auto))));
        Assert.Empty(vm.AppRules.UnavailableText);
        Assert.Single(vm.AppRules.Rows);

        service.Push(ServiceSnapshot.Unavailable());
        Assert.Equal("Connect to the service to view and edit these settings.", vm.AppRules.UnavailableText);
        Assert.Empty(vm.AppRules.Rows); // nothing stale
    }

    [Fact]
    public void StorageProblems_AreShown()
    {
        var service = new MockServiceConnection(Connected(new IpcAppRulesResult { Rules = Array.Empty<AppRouteRule>(), Revision = "r" }));
        using DashboardViewModel vm = Dashboard(service);
        Assert.StartsWith("The connected service does not save", vm.AppRules.NoticeText);

        service.Push(Connected(new IpcAppRulesResult { Rules = Array.Empty<AppRouteRule>(), Revision = "r", IsPersistent = true, Detail = "why" }));
        Assert.Equal("There is a problem with the saved settings: why", vm.AppRules.NoticeText);
    }

    [Fact]
    public void Rule_KeepsItsNic_WhileUnavailable_AndRecovers()
    {
        IpcAppRulesResult rules = MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.SpecificNic, NicB));
        var service = new MockServiceConnection(Connected(rules));
        using DashboardViewModel vm = Dashboard(service);
        AppRuleRowViewModel row = vm.AppRules.Rows[0];
        Assert.Equal($"When applied: {NicB} only", row.OutcomeText);

        service.Push(Connected(rules, Nic(NicA), Nic(NicB, candidate: false)));
        Assert.Equal($"NIC: {NicB} (unavailable)", row.SelectedOption!.Label);
        Assert.StartsWith("When applied: normal Windows routing", row.OutcomeText);

        _loc.Language = AppLanguage.Japanese;
        Assert.Equal($"NIC: {NicB}（利用不可）", row.SelectedOption!.Label);
        _loc.Language = AppLanguage.English;

        service.Push(Connected(rules));
        Assert.Equal($"When applied: {NicB} only", row.OutcomeText);
    }

    [Fact]
    public void VirtualNic_IsNeitherOfferedNorPinned_EvenIfTheServiceCallsItSelectable()
    {
        var service = new MockServiceConnection(Connected(
            MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.SpecificNic, Vpn)), Nic(NicA), Nic(Vpn, selectable: true)));
        using DashboardViewModel vm = Dashboard(service);
        AppRuleRowViewModel row = Assert.Single(vm.AppRules.Rows);
        Assert.StartsWith("When applied: normal Windows routing", row.OutcomeText);
        Assert.Equal($"NIC: {Vpn} (unavailable)", row.Options.Single(o => o.NicName == Vpn).Label);
    }

    [Fact]
    public void Polling_WithoutAChange_DoesNotReplaceTheOptions()
    {
        IpcAppRulesResult rules = MockServiceConnection.SampleAppRules(new AppRouteRule(App, AppRouteMode.Auto));
        var service = new MockServiceConnection(Connected(rules));
        using DashboardViewModel vm = Dashboard(service);
        IReadOnlyList<AppRouteOption> options = vm.AppRules.Rows[0].Options;
        service.Push(Connected(rules));
        Assert.Same(options, vm.AppRules.Rows[0].Options); // an open drop-down stays open
    }

    [Fact]
    public void Browse_AddsThePickedFile_AndCancelDoesNothing()
    {
        string? picked = null;
        var service = new MockServiceConnection(Connected(MockServiceConnection.SampleAppRules()));
        using DashboardViewModel vm = Dashboard(service, pick: () => picked);
        vm.AppRules.BrowseCommand.Execute(null);
        Assert.Empty(vm.AppRules.Rows);
        picked = App;
        vm.AppRules.BrowseCommand.Execute(null);
        Assert.Equal(App, Assert.Single(vm.AppRules.Rows).ExecutablePath);
    }
}
