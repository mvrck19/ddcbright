using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DdcBright;

public enum AppRuleAction
{
    PauseColorAndDim,
    ApplyScene,
}

public sealed record AppLightingRule(string ProcessName, AppRuleAction Action, string? SceneId = null);

internal sealed record AppRuleMatch(AppRuleAction Action, string? SceneId);

internal static class AppRuleEvaluator
{
    internal static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed.Trim();
    }

    internal static bool IsDesktopShellClass(string? className) =>
        className is not null
        && (string.Equals(className, "Progman", StringComparison.OrdinalIgnoreCase)
            || string.Equals(className, "WorkerW", StringComparison.OrdinalIgnoreCase)
            || string.Equals(className, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
            || string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase));

    internal static AppRuleMatch? Evaluate(
        string? processName,
        bool isFullscreen,
        bool pauseInFullscreen,
        IReadOnlyList<AppLightingRule> rules)
    {
        var normalized = NormalizeProcessName(processName);
        if (!string.IsNullOrEmpty(normalized))
        {
            foreach (var rule in rules)
            {
                if (string.Equals(NormalizeProcessName(rule.ProcessName), normalized, StringComparison.OrdinalIgnoreCase))
                    return new AppRuleMatch(rule.Action, rule.SceneId);
            }
        }

        if (pauseInFullscreen && isFullscreen)
            return new AppRuleMatch(AppRuleAction.PauseColorAndDim, null);

        return null;
    }
}

/// <summary>
/// Polls the foreground window every 1.5s only while fullscreen pause or
/// per-app rules are configured, reporting transitions to App.
/// </summary>
internal sealed class AppRulesWatcher : IDisposable
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint MonitorDefaultToNearest = 2;
    private const int FullscreenTolerancePx = 2;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly uint OwnProcessId = (uint)Environment.ProcessId;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly Settings _settings;
    private readonly Action<AppRuleMatch?> _onMatchChanged;
    private readonly object _lock = new();
    private System.Threading.Timer? _timer;
    private AppRuleMatch? _lastMatch;
    private bool _disposed;

    public AppRulesWatcher(Settings settings, Action<AppRuleMatch?> onMatchChanged)
    {
        _settings = settings;
        _onMatchChanged = onMatchChanged;
    }

    public void RefreshSubscription()
    {
        bool shouldRun;
        lock (_lock)
        {
            if (_disposed)
                return;

            shouldRun = _settings.PauseInFullscreen || _settings.AppRules.Count > 0;
            if (shouldRun && _timer is null)
            {
                _timer = new System.Threading.Timer(_ => Poll(), null, TimeSpan.Zero, PollInterval);
            }
            else if (!shouldRun && _timer is not null)
            {
                _timer.Dispose();
                _timer = null;
                if (_lastMatch is not null)
                {
                    _lastMatch = null;
                    _onMatchChanged(null);
                }
            }
        }
    }

    private void Poll()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return;

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == OwnProcessId)
                return;

            var classBuilder = new StringBuilder(128);
            _ = GetClassNameW(hwnd, classBuilder, classBuilder.Capacity);
            var isShell = AppRuleEvaluator.IsDesktopShellClass(classBuilder.ToString());

            var processName = TryGetProcessName(pid);
            var isFullscreen = !isShell && IsWindowFullscreen(hwnd);

            AppRuleMatch? match;
            lock (_lock)
            {
                if (_disposed)
                    return;

                match = AppRuleEvaluator.Evaluate(processName, isFullscreen, _settings.PauseInFullscreen, _settings.AppRules);
                if (Equals(match, _lastMatch))
                    return;

                _lastMatch = match;
            }

            _onMatchChanged(match);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsWindowFullscreen(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect))
            return false;

        var hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (hMonitor == IntPtr.Zero)
            return false;

        var info = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(hMonitor, ref info))
            return false;

        var mon = info.RcMonitor;
        return rect.Left <= mon.Left + FullscreenTolerancePx
            && rect.Top <= mon.Top + FullscreenTolerancePx
            && rect.Right >= mon.Right - FullscreenTolerancePx
            && rect.Bottom >= mon.Bottom - FullscreenTolerancePx;
    }

    private static string? TryGetProcessName(uint pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, pid);
        if (handle == IntPtr.Zero)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                return proc.ProcessName;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        try
        {
            var sb = new StringBuilder(512);
            var size = (uint)sb.Capacity;
            if (!QueryFullProcessImageNameW(handle, 0, sb, ref size))
                return null;

            return Path.GetFileNameWithoutExtension(sb.ToString());
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            _lastMatch = null;
        }
    }
}
