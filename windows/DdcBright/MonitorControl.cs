using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace DdcBright;

public record MonitorHandle(
    IntPtr Handle,
    string Description,
    string DeviceId,
    string? WmiInstanceName = null,
    string? GdiDeviceName = null)
{
    public bool IsInternal => WmiInstanceName is not null;
}

/// <summary>
/// Monitor brightness and VCP control via dxva2.dll (DDC/CI) for external
/// displays and WMI (WmiBrightness) for laptop internal panels. Monitors are
/// identified by their CCD device path so duplicate "Generic PnP Monitor"
/// descriptions never collide in caches or UI rows.
/// </summary>
public static class MonitorControl
{
    internal const byte VcpCodeBrightness = 0x10;
    internal const byte VcpCodeContrast = 0x12;
    internal const byte VcpCodeColorPreset = 0x14;
    internal const byte VcpCodeRedGain = 0x16;
    internal const byte VcpCodeGreenGain = 0x18;
    internal const byte VcpCodeBlueGain = 0x1A;
    internal const byte VcpCodeInputSource = 0x60;
    internal const byte VcpCodePowerMode = 0xD6;
    internal const byte VcpCodeDisplayMode = 0xDC;
    internal const uint VcpColorPresetUser1 = 0x0B;
    internal const int MinDdcWriteSpacingMs = 50;

    // Last brightness and VCP maximum observed per monitor, keyed by DeviceId
    // (handles are re-issued on every enumeration and descriptions can match
    // across identical monitors). Lets callers like the flyout render
    // instantly from a known-good value instead of blocking the UI thread on
    // a fresh DDC/CI read every time they open.
    private static readonly ConcurrentDictionary<string, int> LastKnown = new();
    private static readonly ConcurrentDictionary<string, uint> LastKnownMax = new();
    private static readonly ConcurrentDictionary<string, byte[]> WmiLevels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, MonitorCapabilities> CapabilitiesCache = new();
    private static readonly ConcurrentDictionary<string, long> LastDdcWriteTickMs = new(StringComparer.OrdinalIgnoreCase);

    private static void PaceDdcWrite(string deviceId)
    {
        if (LastDdcWriteTickMs.TryGetValue(deviceId, out var lastTick))
        {
            var elapsed = Environment.TickCount64 - lastTick;
            if (elapsed is >= 0 and < MinDdcWriteSpacingMs)
                Thread.Sleep((int)(MinDdcWriteSpacingMs - elapsed));
        }
    }

    private static void RecordDdcWrite(string deviceId) =>
        LastDdcWriteTickMs[deviceId] = Environment.TickCount64;

    public static bool TryGetLastKnownBrightness(MonitorHandle monitor, out int percent) =>
        LastKnown.TryGetValue(monitor.DeviceId, out percent);

    internal static bool TryGetCachedCapabilities(MonitorHandle monitor, out MonitorCapabilities capabilities) =>
        CapabilitiesCache.TryGetValue(monitor.DeviceId, out capabilities!);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("dxva2.dll")]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll")]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll")]
    private static extern bool DestroyPhysicalMonitor(IntPtr hMonitor);

    [DllImport("dxva2.dll")]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr hMonitor, byte bVCPCode, IntPtr pvct, out uint pdwCurrentValue, out uint pdwMaximumValue);

    [DllImport("dxva2.dll")]
    private static extern bool SetVCPFeature(IntPtr hMonitor, byte bVCPCode, uint dwNewValue);

    [DllImport("dxva2.dll")]
    private static extern bool GetCapabilitiesStringLength(IntPtr hMonitor, out uint pdwCapabilitiesStringLengthInCharacters);

    [DllImport("dxva2.dll")]
    private static extern bool CapabilitiesRequestAndCapabilitiesReply(
        IntPtr hMonitor,
        [Out] byte[] pszASCIICapabilitiesString,
        uint dwCapabilitiesStringLengthInCharacters);

    // Physical monitor handles are real OS resources that must be released
    // with DestroyPhysicalMonitor -- enumerating fresh ones on every flyout
    // open / scheduler tick (as this used to) leaked a set each time. A
    // ReaderWriterLockSlim guards ActiveHandles so InvalidateMonitors() never
    // destroys a handle while an in-flight DDC/CI call is still using it.
    // dxva2.dll physical monitor handles are 0-based table indices, so
    // IntPtr.Zero is a valid handle for the first external monitor. Use -1
    // as the sentinel for WMI-backed internal panels instead of zero.
    internal static readonly IntPtr NoPhysicalHandle = new(-1);

    private static readonly ReaderWriterLockSlim HandlesLock = new();
    private static readonly HashSet<IntPtr> ActiveHandles = [];
    private static List<MonitorHandle>? _monitors;

    internal static void PopulateActiveHandles(IReadOnlyList<MonitorHandle> monitors, ISet<IntPtr> target)
    {
        target.Clear();
        foreach (var monitor in monitors)
        {
            if (!monitor.IsInternal)
                target.Add(monitor.Handle);
        }
    }

    static MonitorControl()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => InvalidateMonitors();
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume) InvalidateMonitors();
        };
    }

    public static List<MonitorHandle> GetMonitors()
    {
        HandlesLock.EnterReadLock();
        try
        {
            if (_monitors is not null)
                return [.. _monitors];
        }
        finally
        {
            HandlesLock.ExitReadLock();
        }

        HandlesLock.EnterWriteLock();
        try
        {
            if (_monitors is null)
            {
                var enumerated = EnumerateMonitors();
                PopulateActiveHandles(enumerated, ActiveHandles);
                _monitors = enumerated;
            }
            return [.. _monitors];
        }
        finally
        {
            HandlesLock.ExitWriteLock();
        }
    }

    internal static void InvalidateMonitors()
    {
        HandlesLock.EnterWriteLock();
        try
        {
            var old = _monitors;
            _monitors = null;
            ActiveHandles.Clear();
            foreach (var monitor in old ?? [])
            {
                if (!monitor.IsInternal)
                    DestroyPhysicalMonitor(monitor.Handle);
            }
        }
        finally
        {
            HandlesLock.ExitWriteLock();
        }
    }

    private static List<MonitorHandle> EnumerateMonitors()
    {
        using var _ = Perf.Measure("ddc.get_monitors");
        var results = new List<MonitorHandle>();
        var activeTargets = DisplayConfig.QueryActiveTargets();
        var wmiDisplays = WmiBrightness.QueryDisplays();
        var claimedWmi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out var count) || count == 0)
                return true;

            var gdiName = DisplayConfig.GetGdiDeviceName(hMonitor);
            List<DisplayTargetInfo>? targets = null;
            if (!string.IsNullOrWhiteSpace(gdiName))
                activeTargets.TryGetValue(gdiName, out targets);

            var physicalMonitors = new PhysicalMonitor[count];
            if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
            {
                for (var i = 0; i < physicalMonitors.Length; i++)
                {
                    var pm = physicalMonitors[i];
                    var target = targets is not null && i < targets.Count ? targets[i] : null;
                    var deviceId = !string.IsNullOrWhiteSpace(target?.DevicePath)
                        ? target.DevicePath
                        : (!string.IsNullOrWhiteSpace(gdiName) ? $"{gdiName}#{i}" : $"monitor:{results.Count}");

                    var wmiMatch = WmiBrightness.MatchWmiDisplay(
                        target?.DevicePath,
                        target?.IsInternal ?? false,
                        wmiDisplays,
                        claimedWmi);

                    var name = SelectDisplayName(
                        target?.FriendlyName,
                        pm.szPhysicalMonitorDescription,
                        isInternal: wmiMatch is not null || (target?.IsInternal ?? false));

                    if (wmiMatch is not null)
                    {
                        claimedWmi.Add(wmiMatch.InstanceName);
                        WmiLevels[wmiMatch.InstanceName] = wmiMatch.Levels;
                        LastKnown[deviceId] = wmiMatch.CurrentBrightness;
                        DestroyPhysicalMonitor(pm.hPhysicalMonitor);
                        results.Add(new MonitorHandle(NoPhysicalHandle, name, deviceId, wmiMatch.InstanceName, gdiName));
                    }
                    else
                    {
                        results.Add(new MonitorHandle(pm.hPhysicalMonitor, name, deviceId, null, gdiName));
                    }
                }
            }
            return true;
        }, IntPtr.Zero);

        return DisambiguateNames(results);
    }

    /// <summary>Returns null if the monitor didn't respond -- distinct from a
    /// genuine 0% reading, which a plain int couldn't represent.</summary>
    public static int? GetBrightness(MonitorHandle monitor)
    {
        using var perf = Perf.Measure("ddc.get_brightness");
        DdcBrightEventSource.Log.GetBrightnessStart(monitor.Handle.ToInt64());
        int? result = null;
        try
        {
            if (monitor.WmiInstanceName is { } wmiName)
            {
                result = WmiBrightness.GetBrightness(wmiName);
                if (result is { } wmiValue)
                    LastKnown[monitor.DeviceId] = wmiValue;
                else
                    DdcBrightEventSource.Log.GetBrightnessFailed(monitor.Handle.ToInt64());
                return result;
            }

            uint current = 0;
            uint max = 0;
            var ok = false;
            HandlesLock.EnterReadLock();
            try
            {
                if (ActiveHandles.Contains(monitor.Handle))
                    ok = GetVCPFeatureAndVCPFeatureReply(monitor.Handle, VcpCodeBrightness, IntPtr.Zero, out current, out max);
            }
            finally
            {
                HandlesLock.ExitReadLock();
            }

            if (ok)
            {
                if (max > 0)
                    LastKnownMax[monitor.DeviceId] = max;
                result = ScaleRawToPercent(current, max);
                LastKnown[monitor.DeviceId] = result.Value;
            }
            else
            {
                DdcBrightEventSource.Log.GetBrightnessFailed(monitor.Handle.ToInt64());
            }
            return result;
        }
        finally
        {
            // -1 sentinel keeps this event's on-disk int arg unchanged for a
            // failed read; GetBrightnessFailed above is what actually flags it.
            DdcBrightEventSource.Log.GetBrightnessStop(result ?? -1);
        }
    }

    /// <summary>Returns whether the monitor actually accepted the write.</summary>
    public static bool SetBrightness(MonitorHandle monitor, int percent)
    {
        var clamped = ClampPercent(percent);
        using var perf = Perf.Measure("ddc.set_brightness");
        DdcBrightEventSource.Log.SetBrightnessStart(monitor.Handle.ToInt64(), clamped);
        try
        {
            bool success;
            if (monitor.WmiInstanceName is { } wmiName)
            {
                WmiLevels.TryGetValue(wmiName, out var levels);
                success = WmiBrightness.SetBrightness(wmiName, clamped, levels);
            }
            else
            {
                var max = LastKnownMax.TryGetValue(monitor.DeviceId, out var cachedMax) ? cachedMax : 100u;
                var raw = ScalePercentToRaw(clamped, max);
                success = false;
                PaceDdcWrite(monitor.DeviceId);
                HandlesLock.EnterReadLock();
                try
                {
                    if (ActiveHandles.Contains(monitor.Handle))
                    {
                        success = SetVCPFeature(monitor.Handle, VcpCodeBrightness, raw);
                        RecordDdcWrite(monitor.DeviceId);
                    }
                }
                finally
                {
                    HandlesLock.ExitReadLock();
                }
            }

            if (success)
                LastKnown[monitor.DeviceId] = clamped;
            else
                DdcBrightEventSource.Log.SetBrightnessFailed(monitor.Handle.ToInt64());
            return success;
        }
        finally
        {
            DdcBrightEventSource.Log.SetBrightnessStop();
        }
    }

    internal static MonitorCapabilities? GetCapabilities(MonitorHandle monitor)
    {
        if (monitor.IsInternal)
            return null;

        if (CapabilitiesCache.TryGetValue(monitor.DeviceId, out var cached))
            return cached;

        HandlesLock.EnterReadLock();
        try
        {
            if (!ActiveHandles.Contains(monitor.Handle))
                return null;

            if (!GetCapabilitiesStringLength(monitor.Handle, out var length) || length == 0)
                return null;

            var buffer = new byte[length];
            if (!CapabilitiesRequestAndCapabilitiesReply(monitor.Handle, buffer, length))
                return null;

            var raw = Encoding.ASCII.GetString(buffer).TrimEnd('\0');
            var parsed = VcpCapabilities.Parse(raw);
            CapabilitiesCache[monitor.DeviceId] = parsed;
            return parsed;
        }
        finally
        {
            HandlesLock.ExitReadLock();
        }
    }

    internal static (uint Current, uint Max)? GetVcpFeature(MonitorHandle monitor, byte vcpCode)
    {
        if (monitor.IsInternal)
            return null;

        HandlesLock.EnterReadLock();
        try
        {
            if (!ActiveHandles.Contains(monitor.Handle))
                return null;

            return GetVCPFeatureAndVCPFeatureReply(monitor.Handle, vcpCode, IntPtr.Zero, out var current, out var max)
                ? (current, max)
                : null;
        }
        finally
        {
            HandlesLock.ExitReadLock();
        }
    }

    internal static bool SetVcpFeature(MonitorHandle monitor, byte vcpCode, uint value)
    {
        if (monitor.IsInternal)
            return false;

        PaceDdcWrite(monitor.DeviceId);
        HandlesLock.EnterReadLock();
        try
        {
            if (!ActiveHandles.Contains(monitor.Handle))
                return false;

            var ok = SetVCPFeature(monitor.Handle, vcpCode, value);
            RecordDdcWrite(monitor.DeviceId);
            return ok;
        }
        finally
        {
            HandlesLock.ExitReadLock();
        }
    }

    internal static int ClampPercent(int percent) => Math.Clamp(percent, 0, 100);

    internal static int ScaleRawToPercent(uint current, uint maximum) =>
        maximum is 0 or 100
            ? ClampPercent((int)current)
            : ClampPercent((int)Math.Round(current * 100.0 / maximum));

    internal static uint ScalePercentToRaw(int percent, uint maximum)
    {
        var clamped = ClampPercent(percent);
        return maximum is 0 or 100
            ? (uint)clamped
            : (uint)Math.Round(clamped / 100.0 * maximum);
    }

    internal static string SelectDisplayName(string? friendlyName, string? physicalDescription, bool isInternal)
    {
        if (!string.IsNullOrWhiteSpace(friendlyName))
            return friendlyName.Trim();

        if (isInternal
            && (string.IsNullOrWhiteSpace(physicalDescription)
                || string.Equals(physicalDescription.Trim(), "Generic PnP Monitor", StringComparison.OrdinalIgnoreCase)))
        {
            return "Built-in Display";
        }

        if (!string.IsNullOrWhiteSpace(physicalDescription))
            return physicalDescription.Trim();

        return "Monitor";
    }

    internal static List<MonitorHandle> DisambiguateNames(IReadOnlyList<MonitorHandle> monitors)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var monitor in monitors)
            counts[monitor.Description] = counts.TryGetValue(monitor.Description, out var count) ? count + 1 : 1;

        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<MonitorHandle>(monitors.Count);
        foreach (var monitor in monitors)
        {
            if (counts[monitor.Description] > 1)
            {
                var index = seen.TryGetValue(monitor.Description, out var prev) ? prev + 1 : 1;
                seen[monitor.Description] = index;
                result.Add(monitor with { Description = $"{monitor.Description} ({index})" });
            }
            else
            {
                result.Add(monitor);
            }
        }

        return result;
    }
}
