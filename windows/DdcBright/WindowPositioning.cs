using System.Windows;

namespace DdcBright;

/// <summary>
/// Positions a transient popup window near the tray icon -- approximated by
/// the mouse cursor, since that's where the user just clicked/scrolled/
/// right-clicked the tray icon, and WinForms NotifyIcon exposes no direct
/// coordinates of its own. Converts WinForms physical pixels into WPF DIPs
/// so HiDPI and mixed-DPI multi-monitor setups land cleanly.
/// </summary>
internal static class WindowPositioning
{
    private const double BottomMarginDip = 8;

    public static void NearCursor(Window window)
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var workArea = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
        var (scaleX, scaleY) = GetDpiScale(window);

        var (left, top) = ComputePosition(
            cursor.X,
            cursor.Y,
            workArea.Left,
            workArea.Top,
            workArea.Right,
            workArea.Bottom,
            window.ActualWidth,
            window.ActualHeight,
            scaleX,
            scaleY);

        window.Left = left;
        window.Top = top;
    }

    public static void AnchorToWorkAreaBottom(Window window)
    {
        var (scaleX, scaleY) = GetDpiScale(window);
        var physicalPoint = new System.Drawing.Point(
            (int)Math.Round(window.Left * scaleX),
            (int)Math.Round(window.Top * scaleY));
        var workArea = System.Windows.Forms.Screen.FromPoint(physicalPoint).WorkingArea;

        window.Top = ComputeBottomAnchoredTop(workArea.Top, workArea.Bottom, window.ActualHeight, scaleY);
    }

    internal static (double Left, double Top) ComputePosition(
        int cursorX,
        int cursorY,
        int workLeft,
        int workTop,
        int workRight,
        int workBottom,
        double windowWidthDip,
        double windowHeightDip,
        double dpiScaleX,
        double dpiScaleY)
    {
        var scaleX = dpiScaleX > 0 ? dpiScaleX : 1.0;
        var scaleY = dpiScaleY > 0 ? dpiScaleY : 1.0;

        var cursorXDip = cursorX / scaleX;
        var workLeftDip = workLeft / scaleX;
        var workRightDip = workRight / scaleX;
        var workTopDip = workTop / scaleY;
        var workBottomDip = workBottom / scaleY;

        var x = cursorXDip - windowWidthDip / 2.0;
        var y = workBottomDip - windowHeightDip - BottomMarginDip;

        var maxLeft = Math.Max(workLeftDip, workRightDip - windowWidthDip);
        var maxTop = Math.Max(workTopDip, workBottomDip - windowHeightDip);
        x = Math.Clamp(x, workLeftDip, maxLeft);
        y = Math.Clamp(y, workTopDip, maxTop);

        return (x, y);
    }

    internal static double ComputeBottomAnchoredTop(
        int workTop,
        int workBottom,
        double windowHeightDip,
        double dpiScaleY)
    {
        var scaleY = dpiScaleY > 0 ? dpiScaleY : 1.0;
        var workTopDip = workTop / scaleY;
        var workBottomDip = workBottom / scaleY;

        var y = workBottomDip - windowHeightDip - BottomMarginDip;
        var maxTop = Math.Max(workTopDip, workBottomDip - windowHeightDip);
        return Math.Clamp(y, workTopDip, maxTop);
    }

    private static (double ScaleX, double ScaleY) GetDpiScale(Window window)
    {
        var matrix = PresentationSource.FromVisual(window)?.CompositionTarget?.TransformToDevice;
        if (matrix is { } m && m.M11 > 0 && m.M22 > 0)
            return (m.M11, m.M22);

        return (1.0, 1.0);
    }
}
