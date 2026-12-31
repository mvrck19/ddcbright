namespace DdcBright.Tests;

public class WindowPositioningTests
{
    [Fact]
    public void ComputePosition_At100PercentDpi_CentersOnCursorAboveTaskbar()
    {
        var (left, top) = WindowPositioning.ComputePosition(
            cursorX: 1600,
            cursorY: 1060,
            workLeft: 0,
            workTop: 0,
            workRight: 1920,
            workBottom: 1040,
            windowWidthDip: 320,
            windowHeightDip: 200,
            dpiScaleX: 1.0,
            dpiScaleY: 1.0);

        Assert.Equal(1440, left);
        Assert.Equal(832, top);
    }

    [Fact]
    public void ComputePosition_At150PercentDpi_ConvertsPhysicalPixelsToDips()
    {
        var (left, top) = WindowPositioning.ComputePosition(
            cursorX: 3000,
            cursorY: 2100,
            workLeft: 0,
            workTop: 0,
            workRight: 3840,
            workBottom: 2088,
            windowWidthDip: 320,
            windowHeightDip: 200,
            dpiScaleX: 1.5,
            dpiScaleY: 1.5);

        // cursorX in DIPs = 2000, centered => 1840; workBottom in DIPs = 1392 => 1392 - 200 - 8 = 1184.
        Assert.Equal(1840, left);
        Assert.Equal(1184, top);
    }

    [Fact]
    public void ComputePosition_At200PercentDpi_ClampsInsideRightEdge()
    {
        var (left, top) = WindowPositioning.ComputePosition(
            cursorX: 3820,
            cursorY: 2120,
            workLeft: 0,
            workTop: 0,
            workRight: 3840,
            workBottom: 2080,
            windowWidthDip: 320,
            windowHeightDip: 200,
            dpiScaleX: 2.0,
            dpiScaleY: 2.0);

        // workRight in DIPs = 1920 => maxLeft = 1600; workBottom in DIPs = 1040 => top = 832.
        Assert.Equal(1600, left);
        Assert.Equal(832, top);
    }

    [Fact]
    public void ComputePosition_OnNegativeCoordinateLeftMonitor_ClampsCorrectly()
    {
        var (left, top) = WindowPositioning.ComputePosition(
            cursorX: -1900,
            cursorY: 1050,
            workLeft: -1920,
            workTop: 0,
            workRight: 0,
            workBottom: 1040,
            windowWidthDip: 320,
            windowHeightDip: 200,
            dpiScaleX: 1.0,
            dpiScaleY: 1.0);

        Assert.Equal(-1920, left);
        Assert.Equal(832, top);
    }

    [Fact]
    public void ComputeBottomAnchoredTop_ScalesAndClampsToWorkTop()
    {
        var topAt150 = WindowPositioning.ComputeBottomAnchoredTop(
            workTop: 0,
            workBottom: 1500,
            windowHeightDip: 200,
            dpiScaleY: 1.5);
        Assert.Equal(792, topAt150);

        var clampedToTop = WindowPositioning.ComputeBottomAnchoredTop(
            workTop: 100,
            workBottom: 200,
            windowHeightDip: 200,
            dpiScaleY: 1.0);
        Assert.Equal(100, clampedToTop);
    }
}
