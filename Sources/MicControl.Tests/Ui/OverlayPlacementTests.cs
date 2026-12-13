using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MicControl.Controls;
using MicControl.Settings;
using MicControl.Views;

namespace MicControl.Tests.Ui;

public sealed class OverlayPlacementTests
{
    private static readonly PixelSize Badge = new(110, 52);

    // Primary 1920x1080 with a 40px bottom taskbar; a second monitor to its right and one to its left.
    private static readonly OverlayScreen Primary = Screen(0, 0, isPrimary: true);
    private static readonly OverlayScreen Right = Screen(1920, 0);
    private static readonly OverlayScreen Left = Screen(-1920, 0);

    [Theory]
    [InlineData(OverlayCorner.TopLeft, 1920 + 16, 16)]
    [InlineData(OverlayCorner.TopRight, 3840 - 110 - 16, 16)]
    [InlineData(OverlayCorner.BottomLeft, 1920 + 16, 1040 - 52 - 16)]
    [InlineData(OverlayCorner.BottomRight, 3840 - 110 - 16, 1040 - 52 - 16)]
    public void Corner_OnMonitorToTheRight(OverlayCorner corner, int x, int y)
    {
        Assert.Equal(new PixelPoint(x, y), OverlayPlacement.CornerPosition(corner, Right.WorkingArea, Badge, 16));
    }

    [Theory]
    [InlineData(OverlayCorner.TopLeft, -1920 + 16, 16)]
    [InlineData(OverlayCorner.TopRight, -110 - 16, 16)]
    [InlineData(OverlayCorner.BottomLeft, -1920 + 16, 1040 - 52 - 16)]
    [InlineData(OverlayCorner.BottomRight, -110 - 16, 1040 - 52 - 16)]
    public void Corner_OnMonitorToTheLeft(OverlayCorner corner, int x, int y)
    {
        Assert.Equal(new PixelPoint(x, y), OverlayPlacement.CornerPosition(corner, Left.WorkingArea, Badge, 16));
    }

    [Theory]
    [InlineData(0, 40, 1920, 1040, OverlayCorner.TopRight, 1920 - 110 - 16, 40 + 16)] // taskbar at the top
    [InlineData(60, 0, 1860, 1080, OverlayCorner.TopLeft, 60 + 16, 16)] // taskbar on the left
    [InlineData(0, 0, 1860, 1080, OverlayCorner.BottomRight, 1860 - 110 - 16, 1080 - 52 - 16)] // taskbar on the right
    public void Corner_StaysInsideTheWorkArea(int x, int y, int width, int height, OverlayCorner corner, int expectedX, int expectedY)
    {
        var point = OverlayPlacement.CornerPosition(corner, new PixelRect(x, y, width, height), Badge, 16);

        Assert.Equal(new PixelPoint(expectedX, expectedY), point);
    }

    [Fact]
    public void ChooseScreen_UsesTheMonitorUnderTheOverlay()
    {
        var onRight = new PixelRect(new PixelPoint(2500, 300), Badge);

        Assert.Same(Right, OverlayPlacement.ChooseScreen([Primary, Right, Left], OverlayPlacement.ToBounds(Primary.Bounds), onRight));
        Assert.Same(Left, OverlayPlacement.ChooseScreen([Primary, Right, Left], null, new PixelRect(new PixelPoint(-300, 500), Badge)));
    }

    [Fact]
    public void ChooseScreen_UsesTheRememberedMonitor_WhenConnected()
    {
        Assert.Same(Right, OverlayPlacement.ChooseScreen([Primary, Right], OverlayPlacement.ToBounds(Right.Bounds), null));
    }

    [Fact]
    public void ChooseScreen_FallsBackToPrimary_WhenTheRememberedMonitorIsGone()
    {
        var unplugged = OverlayPlacement.ToBounds(Right.Bounds);

        Assert.Same(Primary, OverlayPlacement.ChooseScreen([Left, Primary], unplugged, null));
    }

    [Fact]
    public void ChooseScreen_IgnoresAnOffScreenOverlay()
    {
        var offScreen = new PixelRect(new PixelPoint(9000, 9000), Badge);

        Assert.Same(Right, OverlayPlacement.ChooseScreen([Primary, Right], OverlayPlacement.ToBounds(Right.Bounds), offScreen));
        Assert.Same(Primary, OverlayPlacement.ChooseScreen([Right, Primary], null, offScreen));
    }

    [Fact]
    public void ChooseScreen_NoScreens_ReturnsNull()
    {
        Assert.Null(OverlayPlacement.ChooseScreen([], null, null));
    }

    [AvaloniaTheory]
    [InlineData(OverlayCorner.TopLeft)]
    [InlineData(OverlayCorner.TopRight)]
    [InlineData(OverlayCorner.BottomLeft)]
    [InlineData(OverlayCorner.BottomRight)]
    public void Overlay_OpensInItsCorner(OverlayCorner corner)
    {
        using var harness = new TestHarness(s => s.Overlay.Corner = corner);
        var overlay = new OverlayWindow(harness.ViewModel, harness.Settings, new FakeWindowInterop());

        overlay.Show();
        Dispatcher.UIThread.RunJobs();

        var screen = Assert.Single(overlay.Screens.All);
        var size = PixelSize.FromSize(overlay.ClientSize, screen.Scaling);
        var expected = OverlayPlacement.CornerPosition(corner, screen.WorkingArea, size, (int)(16 * screen.Scaling));
        Assert.Equal(expected, overlay.Position);
        overlay.Close();
    }

    [AvaloniaFact]
    public void Overlay_ReappliesTransparency_OnOpenAndEveryResize()
    {
        // A graphics driver reset can drop software rendering's transparency (an opaque box behind the pill);
        // every mute change resizes the overlay, so it comes back on the next one.
        using var harness = new TestHarness();
        var interop = new FakeWindowInterop();
        var overlay = new OverlayWindow(harness.ViewModel, harness.Settings, interop);

        overlay.Show();
        Dispatcher.UIThread.RunJobs();
        var afterOpen = interop.TransparencyRefreshes;
        Assert.True(afterOpen > 0);

        var size = overlay.ClientSize;
        harness.ViewModel.OverlayShowLabel = !harness.ViewModel.OverlayShowLabel;
        Dispatcher.UIThread.RunJobs();
        Assert.NotEqual(size, overlay.ClientSize);
        Assert.True(interop.TransparencyRefreshes > afterOpen);

        overlay.Close();
    }

    [AvaloniaFact]
    public void Overlay_FadesEverything_ButKeepsAStrongerOutlineOnTheLabel()
    {
        // Like Discord: the pill, icon and label fill fade with the opacity setting; a dark outline around the letters fades
        // less, so they stay readable over busy backgrounds (2026-12-12: the faded label was unreadable).
        using var harness = new TestHarness(s => s.Overlay.Opacity = 0.4);
        var overlay = new OverlayWindow(harness.ViewModel, harness.Settings, new FakeWindowInterop());

        overlay.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, overlay.Opacity);
        var background = Assert.Single(overlay.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("overlayPillBackground"));
        Assert.Equal(0.4, background.Opacity, 3);
        var label = overlay.GetVisualDescendants().OfType<OutlinedText>().First(t => t.Text == harness.ViewModel.StateLabel);
        Assert.Equal(0.4, label.FillOpacity, 3);
        Assert.Equal(0.64, label.OutlineOpacity, 3);
        Assert.All(label.GetVisualAncestors().OfType<Visual>(), v => Assert.Equal(1, v.Opacity));
        Assert.True(label.DesiredSize.Width > 0);
        overlay.Close();
    }

    [Theory]
    [InlineData(0.2, 0.32)]
    [InlineData(0.52, 0.832)]
    [InlineData(1, 1)]
    public void OutlineOpacity_FadesLessThanTheFill(double setting, double expected) =>
        Assert.Equal(expected, MicControl.ViewModels.MainViewModel.OutlineOpacity(setting), 3);
    private static OverlayScreen Screen(int x, int y, bool isPrimary = false) =>
        new(new PixelRect(x, y, 1920, 1080), new PixelRect(x, y, 1920, 1040), 1, isPrimary);
}
