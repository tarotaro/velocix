using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Settings;
using MultiLAN.Presentation.ViewModels;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>Stored GUI settings: update interval and mini monitor (VELO-103).</summary>
public sealed class GuiSettingsTests : IDisposable
{

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("velocix-settings-");
    private readonly LocalizationManager _loc = new(AppLanguage.English);

    private string FilePath => Path.Combine(_directory.FullName, "sub", "gui-settings.json");
    private GuiSettingsSession Open() => new(new JsonFileGuiSettingsStore(FilePath));

    public void Dispose() => _directory.Delete(recursive: true);

    private void WriteFile(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
    }

    private DashboardViewModel Dashboard(GuiSettingsSession settings, Action<TimeSpan>? applyInterval = null)
        => new(new MockNicInventory(), new MockServiceConnection(ServiceSnapshot.Unavailable()), _loc,
            settings: settings, applyUpdateInterval: applyInterval);

    // ---- file ---------------------------------------------------------------------------------

    [Fact]
    public void MissingFile_GivesDefaults_WithoutAProblem()
    {
        GuiSettingsSession session = Open();
        Assert.Null(session.Problem);
        Assert.Equal(1, session.Current.UpdateIntervalSeconds);
        Assert.False(session.Current.MiniMonitor.IsVisible);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void EverySetting_SurvivesARestart()
    {
        var mini = new MiniMonitorSettings
        {
            IsVisible = true, AlwaysOnTop = false, OpacityPercent = 55, ClickThrough = true, Position = new ScreenPoint(-1900, 40),
        };
        Open().Update(s => s with { UpdateIntervalSeconds = 2.5, MiniMonitor = mini });

        GuiSettings loaded = Open().Current;
        Assert.Equal(2.5, loaded.UpdateIntervalSeconds);
        Assert.Equal(mini, loaded.MiniMonitor);
    }

    [Fact]
    public void Save_PreservesExistingTemporaryFile_AndReplacesSettings()
    {
        WriteFile("{}");
        string existing = FilePath + ".tmp";
        File.WriteAllText(existing, "keep me");

        var store = new JsonFileGuiSettingsStore(FilePath);
        var settings = new GuiSettings { UpdateIntervalSeconds = 3 };
        store.Save(settings);

        Assert.Equal(settings, store.Load());
        Assert.Equal("keep me", File.ReadAllText(existing));
    }

    [Fact]
    public void FailedReplacement_RemovesOnlyTheTemporaryFileCreatedBySave()
    {
        Directory.CreateDirectory(FilePath); // A file cannot replace this directory.
        string existing = FilePath + ".tmp";
        File.WriteAllText(existing, "keep me");

        GuiSettingsSession session = Open();
        session.Update(s => s with { UpdateIntervalSeconds = 3 });

        Assert.True(session.Problem?.IsSaveFailure);
        Assert.True(Directory.Exists(FilePath));
        Assert.Equal(existing, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!)));
        Assert.Equal("keep me", File.ReadAllText(existing));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("""{"schema":2,"updateIntervalSeconds":5}""")]
    [InlineData("""{"miniMonitor":{"isVisible":"yes"}}""")]
    public void UnreadableFile_GivesDefaults_ReportsIt_AndIsKeptAsBackup(string content)
    {
        WriteFile(content);
        GuiSettingsSession session = Open();
        Assert.False(session.Problem!.IsSaveFailure);
        Assert.Equal(1, session.Current.UpdateIntervalSeconds);
        Assert.Equal(content, File.ReadAllText(FilePath)); // loading alone changes nothing

        using DashboardViewModel vm = Dashboard(session);
        Assert.StartsWith("The settings file could not be read", vm.Settings.ProblemText);

        vm.MiniMonitor.AlwaysOnTop = false;
        Assert.Equal(content, File.ReadAllText(FilePath + ".bak"));
        Assert.Empty(vm.Settings.ProblemText);
        Assert.False(Open().Current.MiniMonitor.AlwaysOnTop);
    }

    [Fact]
    public void UnusableValues_AreReplaced_WithoutLosingTheRest()
    {
        WriteFile("""
            {"schema":1,"updateIntervalSeconds":0,"unknown":1,"miniMonitor":{"opacityPercent":0,"clickThrough":true}}
            """);
        GuiSettings settings = Open().Current;
        Assert.Equal(1, settings.UpdateIntervalSeconds);
        Assert.Equal(MiniMonitorSettings.MinOpacityPercent, settings.MiniMonitor.OpacityPercent);
        Assert.True(settings.MiniMonitor.ClickThrough);
    }

    [Fact]
    public void FailedSave_IsReported_AndTheChangeStillAppliesToThisRun()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "sub"), "a file where the directory should be");
        using DashboardViewModel vm = Dashboard(Open());
        vm.MiniMonitor.IsVisible = true;
        Assert.True(vm.MiniMonitor.IsVisible);
        Assert.StartsWith("The settings could not be saved", vm.Settings.ProblemText);
    }

    [Fact]
    public void ClickThrough_AnswersTheHitTest_AndRestoreEndsIt()
    {
        const int hitTest = 0x84, transparent = -1, mouseMove = 0x200;
        using DashboardViewModel vm = Dashboard(Open());
        Assert.Null(vm.MiniMonitor.AnswerHitTest(hitTest)); // draggable by default

        vm.MiniMonitor.ClickThrough = true;
        Assert.Equal(transparent, vm.MiniMonitor.AnswerHitTest(hitTest));
        Assert.Null(vm.MiniMonitor.AnswerHitTest(mouseMove));

        vm.MiniMonitor.ClickThrough = false;
        Assert.Null(vm.MiniMonitor.AnswerHitTest(hitTest));

        vm.MiniMonitor.ClickThrough = true;
        vm.MiniMonitor.RestoreCommand.Execute(null);
        Assert.Null(vm.MiniMonitor.AnswerHitTest(hitTest));
    }

    // ---- update interval ----------------------------------------------------------------------

    [Theory]
    [InlineData("0.5", 0.5)]
    [InlineData(" 10 ", 10)]
    [InlineData("2.25", 2.25)]
    public void Interval_InRange_IsAppliedAndStored(string text, double seconds)
    {
        var applied = new List<TimeSpan>();
        using DashboardViewModel vm = Dashboard(Open(), applyInterval: applied.Add);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1) }, applied); // the stored interval, at startup
        Assert.False(vm.Settings.ApplyIntervalCommand.CanExecute(null)); // nothing changed yet

        vm.Settings.IntervalText = text;
        Assert.Empty(vm.Settings.IntervalError);
        Assert.Single(applied); // typing alone has no effect
        vm.Settings.ApplyIntervalCommand.Execute(null);

        Assert.Equal(TimeSpan.FromSeconds(seconds), applied[^1]);
        using DashboardViewModel next = Dashboard(Open(), applyInterval: applied.Add);
        Assert.Equal(TimeSpan.FromSeconds(seconds), applied[^1]);
        Assert.Equal(3, applied.Count);
    }

    [Theory]
    [InlineData("0.49")]
    [InlineData("10.01")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("0,5")]
    [InlineData("1e0")]
    [InlineData("NaN")]
    [InlineData("")]
    [InlineData("abc")]
    public void Interval_OutOfRangeOrMalformed_IsRejected(string text)
    {
        var applied = new List<TimeSpan>();
        using DashboardViewModel vm = Dashboard(Open(), applyInterval: applied.Add);
        vm.Settings.IntervalText = text;
        vm.Settings.ApplyIntervalCommand.Execute(null);

        Assert.Equal("Enter a number from 0.5 to 10, with “.” as the decimal separator.", vm.Settings.IntervalError);
        Assert.False(vm.Settings.CanApplyInterval);
        Assert.Single(applied);
        Assert.False(File.Exists(FilePath));
    }

    // ---- mini monitor -------------------------------------------------------------------------

    [Fact]
    public void MiniMonitor_ComesBackAsItWas_AndCanBeReset()
    {
        using (DashboardViewModel vm = Dashboard(Open()))
        {
            vm.MiniMonitor.IsVisible = true;
            vm.MiniMonitor.ClickThrough = true;
            vm.MiniMonitor.AlwaysOnTop = false;
            vm.MiniMonitor.OpacityPercent = 1;
            vm.MiniMonitor.Position = new ScreenPoint(5, 6);
        }

        using DashboardViewModel next = Dashboard(Open());
        MiniMonitorViewModel mini = next.MiniMonitor;
        Assert.True(mini.IsVisible && mini.ClickThrough && !mini.AlwaysOnTop);
        Assert.Equal(0.2, mini.Opacity); // never invisible
        Assert.Equal(new ScreenPoint(5, 6), mini.Position);

        int resets = 0;
        mini.PlacementReset += (_, _) => resets++;
        mini.RestoreCommand.Execute(null);
        mini.RestoreCommand.Execute(null); // also when only the window itself has moved
        Assert.Equal(2, resets);
        Assert.True(mini.IsVisible && !mini.ClickThrough && mini.AlwaysOnTop);
        Assert.Equal(1, mini.Opacity);
        Assert.Null(Open().Current.MiniMonitor.Position);
    }

    private static readonly ScreenRect Primary = new(0, 0, 1920, 1040);
    private static readonly ScreenRect Left = new(-2560, -200, 2560, 1400);

    [Theory]
    [InlineData(100, 200, 100, 200)] // unchanged
    [InlineData(-2000, 50, -2000, 50)] // unchanged on the second monitor
    [InlineData(1900, 1030, 1660, 940)] // partly off-screen: moved in
    [InlineData(-100, 50, 0, 50)] // spans both: the one with the larger part
    [InlineData(5000, 50, 1644, 16)] // monitor gone: default corner
    [InlineData(int.MaxValue, int.MinValue, 1644, 16)]
    public void SavedPosition_IsAlwaysBroughtOnScreen(int x, int y, int expectedX, int expectedY)
        => Assert.Equal(new ScreenPoint(expectedX, expectedY),
            WindowPlacement.Restore(new ScreenPoint(x, y), 260, 100, new[] { Primary, Left }));

    [Fact]
    public void Position_WithoutASavedOne_IsTheTopRightOfThePrimaryMonitor()
    {
        Assert.Equal(new ScreenPoint(1644, 16), WindowPlacement.Restore(null, 260, 100, new[] { Primary, Left }));
        Assert.Equal(new ScreenPoint(0, 0), WindowPlacement.Restore(null, 4000, 4000, new[] { Primary }));
        Assert.Equal(new ScreenPoint(3, 4), WindowPlacement.Restore(new ScreenPoint(3, 4), 1, 1, Array.Empty<ScreenRect>()));
        Assert.Equal(new ScreenPoint(3, 4), WindowPlacement.Resize(new ScreenRect(3, 4, 1, 1), 2, 2, Array.Empty<ScreenRect>()));
    }

    [Theory]
    [InlineData(260, 96, 260)]
    [InlineData(260, 192, 520)]
    [InlineData(112.4, 144, 169)] // rounded up: nothing is cut off
    [InlineData(112.3, 120, 141)]
    [InlineData(100.00000001, 96, 100)]
    public void LogicalSize_IsScaledToTheMonitor(double logical, uint dpi, int pixels)
        => Assert.Equal(pixels, WindowPlacement.ToPixels(logical, dpi));

    // Left is at 200 % here, Primary at 100 %: the window is 260 x 112 on one and 520 x 224 on the other.
    [Theory]
    [InlineData(-2000, 50, 260, 112, 520, 224, -2000, 50)] // grows in place
    [InlineData(-140, 50, 260, 112, 520, 224, -520, 50)] // dropped across the border, more of it on Left: stays on Left
    [InlineData(-300, 1150, 260, 112, 520, 224, -520, 976)] // grows in the corner
    [InlineData(-200, 50, 520, 224, 260, 112, 0, 50)] // shrinks on Primary
    [InlineData(5000, 50, 520, 224, 260, 112, 1644, 16)] // nowhere on screen
    public void Resize_KeepsTheWindowOnItsMonitor(int x, int y, int width, int height, int newWidth, int newHeight, int expectedX, int expectedY)
        => Assert.Equal(new ScreenPoint(expectedX, expectedY),
            WindowPlacement.Resize(new ScreenRect(x, y, width, height), newWidth, newHeight, new[] { Primary, Left }));

    [Fact]
    public void Reset_FromAnotherDpi_EndsAtTheDefaultPosition()
    {
        ScreenRect[] areas = { Primary, Left };
        ScreenPoint first = WindowPlacement.Restore(null, 520, 224, areas); // still the size of the 200 % monitor
        ScreenPoint resized = WindowPlacement.Resize(new ScreenRect(first.X, first.Y, 520, 224), 260, 112, areas);
        Assert.Equal(new ScreenPoint(1384, 16), resized); // 260 px short, as found in VELO-112 ...
        Assert.Equal(new ScreenPoint(1644, 16), WindowPlacement.Restore(null, 260, 112, areas)); // ... so the target is used again
    }
}
