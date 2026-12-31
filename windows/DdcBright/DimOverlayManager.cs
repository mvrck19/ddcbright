using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DdcBright;

/// <summary>
/// Per-monitor click-through dark overlay for sub-zero dimming (below 0%
/// hardware backlight). Excluded from screenshots/screen shares via
/// SetWindowDisplayAffinity and completely closed when brightness >= 0%.
/// </summary>
internal sealed class DimOverlayManager : IDisposable
{
    internal const int MinSubZeroBrightness = -50;
    internal const double MaxOverlayOpacity = 0.65;

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const uint WdaExcludeFromCapture = 0x00000011;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private readonly Dictionary<string, Window> _overlays = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal static double ComputeOverlayOpacity(int brightnessPercent)
    {
        if (brightnessPercent >= 0)
            return 0.0;

        var clamped = Math.Clamp(brightnessPercent, MinSubZeroBrightness, 0);
        var ratio = -clamped / (double)(-MinSubZeroBrightness);
        return Math.Clamp(ratio * MaxOverlayOpacity, 0.0, MaxOverlayOpacity);
    }

    public void SetDimLevel(MonitorHandle monitor, int effectivePercent)
    {
        var opacity = ComputeOverlayOpacity(effectivePercent);
        var app = System.Windows.Application.Current;
        if (app is null)
            return;

        if (!app.Dispatcher.CheckAccess())
        {
            _ = app.Dispatcher.BeginInvoke(() => SetDimLevelOnUiThread(monitor, opacity));
            return;
        }

        SetDimLevelOnUiThread(monitor, opacity);
    }

    public void ClearAll()
    {
        var app = System.Windows.Application.Current;
        if (app is null)
            return;

        if (!app.Dispatcher.CheckAccess())
        {
            _ = app.Dispatcher.BeginInvoke(ClearAllOnUiThread);
            return;
        }

        ClearAllOnUiThread();
    }

    private void SetDimLevelOnUiThread(MonitorHandle monitor, double opacity)
    {
        if (_disposed)
            return;

        if (opacity <= 0.0)
        {
            if (_overlays.Remove(monitor.DeviceId, out var existing))
                existing.Close();
            return;
        }

        var screen = FindScreenForMonitor(monitor);
        if (screen is null)
            return;

        if (!_overlays.TryGetValue(monitor.DeviceId, out var overlay))
        {
            overlay = CreateOverlayWindow();
            _overlays[monitor.DeviceId] = overlay;
            overlay.Show();
            ApplyClickThroughAndCaptureAffinity(overlay);
        }

        var bounds = screen.Bounds;
        var (scaleX, scaleY) = GetDpiScale(overlay);
        overlay.Left = bounds.Left / scaleX;
        overlay.Top = bounds.Top / scaleY;
        overlay.Width = bounds.Width / scaleX;
        overlay.Height = bounds.Height / scaleY;
        overlay.Opacity = opacity;
    }

    private void ClearAllOnUiThread()
    {
        foreach (var overlay in _overlays.Values)
            overlay.Close();
        _overlays.Clear();
    }

    private static System.Windows.Forms.Screen? FindScreenForMonitor(MonitorHandle monitor)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        if (!string.IsNullOrWhiteSpace(monitor.GdiDeviceName))
        {
            foreach (var screen in screens)
            {
                if (string.Equals(screen.DeviceName, monitor.GdiDeviceName, StringComparison.OrdinalIgnoreCase))
                    return screen;
            }
        }

        return screens.Length > 0 ? System.Windows.Forms.Screen.PrimaryScreen : null;
    }

    private static Window CreateOverlayWindow() => new()
    {
        WindowStyle = WindowStyle.None,
        AllowsTransparency = true,
        Background = System.Windows.Media.Brushes.Black,
        ShowInTaskbar = false,
        ShowActivated = false,
        Topmost = true,
        IsHitTestVisible = false,
        ResizeMode = ResizeMode.NoResize,
        Focusable = false,
    };

    private static void ApplyClickThroughAndCaptureAffinity(Window overlay)
    {
        var hwnd = new WindowInteropHelper(overlay).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var style = GetWindowLong(hwnd, GwlExStyle);
        _ = SetWindowLong(hwnd, GwlExStyle, style | WsExTransparent | WsExToolWindow | WsExNoActivate);
        _ = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    private static (double ScaleX, double ScaleY) GetDpiScale(Window window)
    {
        var matrix = PresentationSource.FromVisual(window)?.CompositionTarget?.TransformToDevice;
        if (matrix is { } m && m.M11 > 0 && m.M22 > 0)
            return (m.M11, m.M22);

        return (1.0, 1.0);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ClearAll();
    }
}
