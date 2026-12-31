using System.IO;
using System.Management;
using System.Runtime.InteropServices;

namespace DdcBright;

internal sealed record WmiDisplayInfo(string InstanceName, int CurrentBrightness, byte[] Levels);

/// <summary>
/// Controls laptop built-in panel brightness through WMI (root\wmi
/// WmiMonitorBrightness / WmiMonitorBrightnessMethods), since internal eDP
/// panels do not speak DDC/CI over dxva2.dll.
/// </summary>
internal static class WmiBrightness
{
    private const string ScopePath = @"\\.\root\wmi";

    internal static List<WmiDisplayInfo> QueryDisplays()
    {
        var results = new List<WmiDisplayInfo>();
        try
        {
            var scope = new ManagementScope(ScopePath);
            var query = new ObjectQuery("SELECT InstanceName, CurrentBrightness, Level FROM WmiMonitorBrightness WHERE Active = TRUE");
            using var searcher = new ManagementObjectSearcher(scope, query);
            using var collection = searcher.Get();
            foreach (var obj in collection)
            {
                using (obj)
                {
                    if (obj["InstanceName"] is not string instanceName || string.IsNullOrWhiteSpace(instanceName))
                        continue;

                    var current = obj["CurrentBrightness"] is { } rawCurrent
                        ? MonitorControl.ClampPercent(Convert.ToInt32(rawCurrent, System.Globalization.CultureInfo.InvariantCulture))
                        : 50;
                    var levels = obj["Level"] as byte[] ?? [];
                    results.Add(new WmiDisplayInfo(instanceName, current, levels));
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or PlatformNotSupportedException or TypeInitializationException or DllNotFoundException or FileNotFoundException)
        {
            return [];
        }

        return results;
    }

    internal static int? GetBrightness(string instanceName)
    {
        try
        {
            var scope = new ManagementScope(ScopePath);
            var query = new ObjectQuery("SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness WHERE Active = TRUE");
            using var searcher = new ManagementObjectSearcher(scope, query);
            using var collection = searcher.Get();
            foreach (var obj in collection)
            {
                using (obj)
                {
                    if (obj["InstanceName"] is string name
                        && string.Equals(name, instanceName, StringComparison.OrdinalIgnoreCase)
                        && obj["CurrentBrightness"] is { } current)
                    {
                        return MonitorControl.ClampPercent(Convert.ToInt32(current, System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or PlatformNotSupportedException or TypeInitializationException or DllNotFoundException or FileNotFoundException)
        {
            return null;
        }

        return null;
    }

    internal static bool SetBrightness(string instanceName, int percent, byte[]? supportedLevels = null)
    {
        var level = SnapToSupportedLevel(percent, supportedLevels);
        try
        {
            var scope = new ManagementScope(ScopePath);
            var query = new ObjectQuery("SELECT InstanceName FROM WmiMonitorBrightnessMethods WHERE Active = TRUE");
            using var searcher = new ManagementObjectSearcher(scope, query);
            using var collection = searcher.Get();
            foreach (var obj in collection)
            {
                using (obj)
                {
                    if (obj is ManagementObject mo
                        && mo["InstanceName"] is string name
                        && string.Equals(name, instanceName, StringComparison.OrdinalIgnoreCase))
                    {
                        mo.InvokeMethod("WmiSetBrightness", new object[] { 1u, level });
                        return true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or PlatformNotSupportedException or TypeInitializationException or DllNotFoundException or FileNotFoundException)
        {
            return false;
        }

        return false;
    }

    internal static byte SnapToSupportedLevel(int percent, byte[]? supportedLevels)
    {
        var clamped = MonitorControl.ClampPercent(percent);
        if (supportedLevels is null || supportedLevels.Length == 0)
            return (byte)clamped;

        var best = supportedLevels[0];
        var bestDistance = Math.Abs(best - clamped);
        for (var i = 1; i < supportedLevels.Length; i++)
        {
            var candidate = supportedLevels[i];
            var distance = Math.Abs(candidate - clamped);
            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        return best;
    }

    internal static WmiDisplayInfo? MatchWmiDisplay(
        string? monitorDevicePath,
        bool isInternal,
        IReadOnlyList<WmiDisplayInfo> wmiDisplays,
        ISet<string> alreadyClaimed)
    {
        var prefix = DisplayConfig.ExtractInstanceIdFromDevicePath(monitorDevicePath);
        if (prefix is not null)
        {
            foreach (var display in wmiDisplays)
            {
                if (alreadyClaimed.Contains(display.InstanceName))
                    continue;

                if (display.InstanceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && (display.InstanceName.Length == prefix.Length || display.InstanceName[prefix.Length] == '_'))
                {
                    return display;
                }
            }
        }

        if (isInternal)
        {
            WmiDisplayInfo? candidate = null;
            var unclaimedCount = 0;
            foreach (var display in wmiDisplays)
            {
                if (alreadyClaimed.Contains(display.InstanceName))
                    continue;

                candidate = display;
                unclaimedCount++;
            }

            if (unclaimedCount == 1)
                return candidate;
        }

        return null;
    }
}
