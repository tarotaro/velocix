using System.Globalization;
using System.Xml.Linq;
using MultiLAN.Presentation.Windowing;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// VELO-114: size of the main window across monitors of different DPI. These tests drive the rules
/// with simulated messages and rectangles; what WPF and Windows really send is a Windows check
/// (docs/ACCEPTANCE_RUNBOOK.md §12).
/// </summary>
public class MainWindowSizerTests
{
    private static readonly LogicalSize Initial = new(1080, 720);
    private static readonly LogicalSize Minimum = new(820, 520);

    // A 100% monitor with a 4K monitor to its right, and a Full HD one to the right of that.
    private static readonly PixelRect Left = new(0, 0, 2560, 1400);
    private static readonly PixelRect Right4K = new(2560, 0, 3840, 2064);
    private static readonly PixelRect SmallRight = new(6400, 0, 1920, 1032);

    /// <summary>A window that keeps its pixels when the DPI changes, as seen in VELO-112.</summary>
    private sealed class FakeWindow
    {
        private readonly MainWindowSizer _sizer = new(Initial, Minimum);

        public FakeWindow(PixelRect rect, uint dpi, PixelRect workArea)
        {
            (Rect, Dpi, WorkArea) = (rect, dpi, workArea);
            Settle();
        }

        public PixelRect Rect { get; set; }
        public uint Dpi { get; set; }
        public PixelRect WorkArea { get; set; }
        public bool FreelySized { get; set; } = true;
        public int Changes { get; private set; }

        public void Settle()
        {
            // Applying a size sends WM_SIZE, which asks again. That has to end.
            for (int i = 0; i < 5; i++)
            {
                if (_sizer.Settle(Rect, Dpi, WorkArea, FreelySized) is not { } target) return;
                Rect = target;
                Changes++;
                Assert.True(Send(MainWindowSizer.WmSize));
            }
            Assert.Fail("The size does not settle.");
        }

        public bool Send(int message) => _sizer.OnMessage(message);

        public void MoveTo(int x, int y, uint dpi, PixelRect workArea)
        {
            (Rect, Dpi, WorkArea) = (Rect with { X = x, Y = y }, dpi, workArea);
            Settle();
        }

        public void ResizeByUser(int width, int height)
        {
            Assert.False(Send(MainWindowSizer.WmEnterSizeMove));
            Assert.False(Send(MainWindowSizer.WmSizing));
            Rect = Rect with { Width = width, Height = height };
            Assert.False(Send(MainWindowSizer.WmSize));
            Assert.True(Send(MainWindowSizer.WmExitSizeMove));
            Settle();
        }
    }

    private static FakeWindow OnLeft() => new(new PixelRect(100, 100, 1080, 720), 96, Left);

    [Fact]
    public void FirstShow_AtTheRightSize_IsLeftAlone()
    {
        Assert.Equal(0, OnLeft().Changes);
        Assert.Equal(0, new FakeWindow(new PixelRect(2600, 50, 2160, 1440), 192, Right4K).Changes);
    }

    [Fact]
    public void FirstShow_WithUnscaledPixels_GetsTheDeclaredSize()
        => Assert.Equal(new PixelRect(2600, 50, 2160, 1440),
            new FakeWindow(new PixelRect(2600, 50, 1080, 720), 192, Right4K).Rect);

    [Fact]
    public void MoveFrom96To192Dpi_DoublesThePixels_AndBackRestoresThem()
    {
        FakeWindow window = OnLeft();

        window.MoveTo(2700, 100, 192, Right4K);
        Assert.Equal(new PixelRect(2700, 100, 2160, 1440), window.Rect);

        window.MoveTo(200, 150, 96, Left);
        Assert.Equal(new PixelRect(200, 150, 1080, 720), window.Rect);
    }

    [Fact]
    public void SizeAlreadyScaledByWindows_IsLeftAlone()
    {
        FakeWindow window = OnLeft();
        window.Rect = new PixelRect(2700, 100, 2160, 1440);
        window.MoveTo(2700, 100, 192, Right4K);
        Assert.Equal(0, window.Changes);
    }

    [Theory]
    [InlineData(120u, 1025, 650)]
    [InlineData(144u, 1230, 780)]
    [InlineData(168u, 1435, 910)]
    [InlineData(192u, 1640, 1040)]
    public void WindowAtItsMinimum_StaysAtItsMinimum(uint dpi, int width, int height)
    {
        FakeWindow window = OnLeft();
        window.ResizeByUser(820, 520);

        window.MoveTo(2700, 100, dpi, Right4K);

        Assert.Equal((width, height), (window.Rect.Width, window.Rect.Height));
    }

    [Fact]
    public void OnePixelBelowTheMinimum_IsCorrected_ButOneAboveIsNot()
    {
        FakeWindow window = OnLeft();
        window.ResizeByUser(820, 520);
        window.Rect = window.Rect with { Width = 1639, Height = 1041 };
        window.MoveTo(2700, 100, 192, Right4K);
        Assert.Equal((1640, 1041), (window.Rect.Width, window.Rect.Height));
    }

    [Fact]
    public void SmallerMonitor_LimitsTheSize_TheMinimumWins_AndThePreferredSizeReturns()
    {
        FakeWindow window = OnLeft();

        window.MoveTo(6500, 100, 192, SmallRight);
        // 1440 pixels do not fit into 1032, and the minimum is 1040.
        Assert.Equal(new PixelRect(6400, 0, 1920, 1040), window.Rect);

        window.MoveTo(100, 100, 96, Left);
        Assert.Equal((1080, 720), (window.Rect.Width, window.Rect.Height));
    }

    [Fact]
    public void ManualResize_IsKept_AndCarriedToTheOtherMonitor()
    {
        FakeWindow window = OnLeft();
        window.ResizeByUser(1300, 900);
        Assert.Equal((1300, 900), (window.Rect.Width, window.Rect.Height));

        window.MoveTo(2600, 50, 192, Right4K);
        Assert.Equal((2600, 1800), (window.Rect.Width, window.Rect.Height));

        window.ResizeByUser(2000, 1800);
        window.MoveTo(100, 100, 96, Left);
        Assert.Equal((1000, 900), (window.Rect.Width, window.Rect.Height));
    }

    [Fact]
    public void ManualResizeOfOneAxis_KeepsThePreferredSizeOfTheOther()
    {
        FakeWindow window = OnLeft();
        window.MoveTo(6500, 100, 192, SmallRight); // height limited to 1040
        window.ResizeByUser(1700, 1040);

        window.MoveTo(100, 100, 96, Left);

        Assert.Equal((850, 720), (window.Rect.Width, window.Rect.Height));
    }

    [Fact]
    public void ResizeAcrossTheBorder_TakesTheSizeTheUserChose()
    {
        FakeWindow window = OnLeft();
        window.Send(MainWindowSizer.WmEnterSizeMove);
        window.Send(MainWindowSizer.WmSizing);
        (window.Rect, window.Dpi, window.WorkArea) = (new PixelRect(1500, 100, 3000, 720), 192, Right4K);
        window.Settle(); // from the DPI change
        Assert.Equal(0, window.Changes);
        window.Send(MainWindowSizer.WmExitSizeMove);
        window.Settle();

        // The width is the user's; the height was below the minimum at 192 DPI.
        Assert.Equal((3000, 1040), (window.Rect.Width, window.Rect.Height));
    }

    [Fact]
    public void WhileDragging_NothingChanges_UntilTheButtonIsReleased()
    {
        FakeWindow window = OnLeft();
        window.Send(MainWindowSizer.WmEnterSizeMove);
        window.MoveTo(2300, 100, 192, Right4K);
        Assert.Equal(0, window.Changes);

        Assert.True(window.Send(MainWindowSizer.WmExitSizeMove));
        window.Settle();

        // Moved fully onto the monitor whose DPI was used, so the DPI cannot flip back.
        Assert.Equal(new PixelRect(2560, 100, 2160, 1440), window.Rect);
        Assert.Equal(1, window.Changes);
    }

    [Fact]
    public void DroppedAcrossTheBorder_ShrinksOntoTheMonitorItWasDroppedOn()
    {
        var window = new FakeWindow(new PixelRect(2600, 50, 2160, 1440), 192, Right4K);
        // Coming from the right, most of the window is on the left monitor but its right part is not.
        window.MoveTo(1400, 50, 96, Left);
        Assert.Equal(new PixelRect(1400, 50, 1080, 720), window.Rect);

        // To the right of the 4K monitor, with the top-left corner still on the 4K one.
        window = new FakeWindow(new PixelRect(2600, 50, 2160, 1440), 192, Right4K);
        window.MoveTo(5300, 50, 96, SmallRight);
        Assert.Equal(new PixelRect(6400, 50, 1080, 720), window.Rect);
    }

    [Fact]
    public void MaximizedMinimizedOrSnapped_IsLeftAlone_AndFittedWhenBackToNormal()
    {
        FakeWindow window = OnLeft();
        window.FreelySized = false;
        window.Rect = new PixelRect(2552, -8, 3856, 2080); // maximized on the 200% monitor
        window.MoveTo(2552, -8, 192, Right4K);
        Assert.Equal(0, window.Changes);

        window.FreelySized = true;
        window.Rect = new PixelRect(2700, 100, 1080, 720); // Windows restores the old pixels
        Assert.True(window.Send(MainWindowSizer.WmSize));
        window.Settle();

        Assert.Equal(new PixelRect(2700, 100, 2160, 1440), window.Rect);
    }

    [Fact]
    public void MaximizeAndRestore_OnOneMonitor_DoesNotChangeTheSize()
    {
        FakeWindow window = OnLeft();
        window.ResizeByUser(1300, 900);
        PixelRect normal = window.Rect;

        (window.FreelySized, window.Rect) = (false, new PixelRect(-8, -8, 2576, 1416));
        window.Settle();
        (window.FreelySized, window.Rect) = (true, normal);
        window.Settle();
        window.MoveTo(2600, 50, 192, Right4K);

        Assert.Equal((2600, 1800), (window.Rect.Width, window.Rect.Height));
        Assert.Equal(1, window.Changes); // only the move
    }

    [Fact]
    public void MovingWithinOneDpi_NeverMovesOrResizes()
    {
        FakeWindow window = OnLeft();
        window.MoveTo(-600, 1300, 96, Left); // mostly off screen, as the user left it
        Assert.Equal(0, window.Changes);
    }

    [Fact]
    public void ManyMoves_DoNotAddUpRoundingErrors()
    {
        FakeWindow window = OnLeft();
        window.ResizeByUser(1001, 701);
        for (int i = 0; i < 50; i++)
        {
            window.MoveTo(2700, 100, i % 2 == 0 ? 120u : 168u, Right4K);
            window.Rect = window.Rect with { Width = window.Rect.Width + (i % 2) }; // WPF rounds differently
            window.Settle();
            window.MoveTo(100, 100, 96, Left);
        }
        Assert.Equal((1001, 701), (window.Rect.Width, window.Rect.Height));
    }

    [Fact]
    public void UnknownDpi_ChangesNothing()
        => Assert.Null(new MainWindowSizer(Initial, Minimum).Settle(new PixelRect(0, 0, 100, 100), 0, Left, true));

    [Fact]
    public void TheseTests_UseTheSizesDeclaredInXaml()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MultiLAN.sln"))) root = root.Parent;
        Assert.NotNull(root);
        XElement window = XDocument.Load(Path.Combine(root.FullName, "src", "MultiLAN.Desktop", "MainWindow.xaml")).Root!;
        double Value(string name) => double.Parse(window.Attribute(name)!.Value, CultureInfo.InvariantCulture);

        Assert.Equal(Initial, new LogicalSize(Value("Width"), Value("Height")));
        Assert.Equal(Minimum, new LogicalSize(Value("MinWidth"), Value("MinHeight")));
    }
}
