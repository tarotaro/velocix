using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Settings;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

public sealed class GuiStartupRegistrationTests
{
    private const string Executable = @"C:\Program Files\VELOCIX\MultiLAN.Desktop.exe";
    private const string ExpectedCommand = "\"C:\\Program Files\\VELOCIX\\MultiLAN.Desktop.exe\"";

    [Fact]
    public void MissingRegistrationIsOffUntilExplicitlyEnabled()
    {
        var store = new FakeStore();
        using SettingsViewModel settings = Open(store);

        Assert.Equal("Not registered (off)", settings.StartupStateText);
        Assert.Empty(settings.StartupProblemText);
        Assert.True(settings.EnableStartupCommand.CanExecute(null));
        Assert.False(settings.DisableStartupCommand.CanExecute(null));
        Assert.Empty(store.Writes);

        settings.EnableStartupCommand.Execute(null);
        Assert.Equal(ExpectedCommand, Assert.Single(store.Writes));
        Assert.Equal("Registered", settings.StartupStateText);
        Assert.False(settings.EnableStartupCommand.CanExecute(null));
        Assert.True(settings.DisableStartupCommand.CanExecute(null));

        settings.EnableStartupCommand.Execute(null);
        Assert.Single(store.Writes);

        settings.DisableStartupCommand.Execute(null);
        Assert.Null(store.Command);
        Assert.Equal(new[] { ExpectedCommand, null }, store.Writes);
        Assert.Equal("Not registered (off)", settings.StartupStateText);
    }

    [Fact]
    public void ExistingRegistrationIsReadAndCanBeRefreshedWithoutWriting()
    {
        var store = new FakeStore { Command = ExpectedCommand };
        using SettingsViewModel settings = Open(store);
        Assert.Equal("Registered", settings.StartupStateText);

        store.Command = null;
        settings.RefreshStartupRegistration();
        Assert.Equal("Not registered (off)", settings.StartupStateText);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public void DifferentTargetIsReportedAndOnlyReplacedOnRequest()
    {
        var store = new FakeStore { Command = "\"D:\\Old Install\\MultiLAN.Desktop.exe\"" };
        using SettingsViewModel settings = Open(store);
        Assert.Equal("A different startup target is registered", settings.StartupStateText);
        Assert.True(settings.DisableStartupCommand.CanExecute(null));
        Assert.Empty(store.Writes);

        settings.EnableStartupCommand.Execute(null);
        Assert.Equal(ExpectedCommand, Assert.Single(store.Writes));
        Assert.Equal("Registered", settings.StartupStateText);
    }

    [Theory]
    [InlineData(true, "Could not register VELOCIX to start at sign-in.", "VELOCIX をスタートアップに登録できませんでした。", "Not registered (off)")]
    [InlineData(false, "Could not remove the VELOCIX startup registration.", "VELOCIX のスタートアップ登録を解除できませんでした。", "Registered")]
    public void FailedChangeReportsTheErrorAndRetainsTheReadBackState(
        bool enable, string englishError, string japaneseError, string state)
    {
        var store = new FakeStore { Command = enable ? null : ExpectedCommand, DenyWrite = true };
        var localizer = new LocalizationManager(AppLanguage.English);
        using SettingsViewModel settings = Open(store, localizer);
        var command = enable ? settings.EnableStartupCommand : settings.DisableStartupCommand;

        command.Execute(null);
        Assert.Equal(state, settings.StartupStateText);
        Assert.Equal(englishError, settings.StartupProblemText);
        Assert.Empty(store.Writes);
        Assert.True(command.CanExecute(null));

        localizer.Language = AppLanguage.Japanese;
        Assert.Equal(japaneseError, settings.StartupProblemText);

        store.DenyWrite = false;
        command.Execute(null);
        Assert.Empty(settings.StartupProblemText);
        Assert.Equal(enable ? ExpectedCommand : null, store.Command);
    }

    [Fact]
    public void ReadFailureIsUnknownAndRecoversOnRefresh()
    {
        var store = new FakeStore { Command = ExpectedCommand, DenyRead = true };
        using SettingsViewModel settings = Open(store);
        Assert.Equal("Registration status unavailable", settings.StartupStateText);
        Assert.Equal("Could not read the startup registration for the current user.", settings.StartupProblemText);
        Assert.False(settings.EnableStartupCommand.CanExecute(null));
        Assert.False(settings.DisableStartupCommand.CanExecute(null));

        store.DenyRead = false;
        settings.RefreshStartupRegistration();
        Assert.Equal("Registered", settings.StartupStateText);
        Assert.Empty(settings.StartupProblemText);
        Assert.Empty(store.Writes);
    }

    private static SettingsViewModel Open(FakeStore store, LocalizationManager? localizer = null) =>
        new(new GuiSettingsSession(), localizer ?? new LocalizationManager(AppLanguage.English), _ => { },
            new GuiStartupRegistration(Executable, store.Read, store.Write));

    private sealed class FakeStore
    {
        public string? Command { get; set; }
        public bool DenyRead { get; set; }
        public bool DenyWrite { get; set; }
        public List<string?> Writes { get; } = [];

        public object? Read() => DenyRead ? throw new UnauthorizedAccessException() : Command;

        public void Write(string? command)
        {
            if (DenyWrite)
                throw new UnauthorizedAccessException();

            Writes.Add(command);
            Command = command;
        }
    }
}
