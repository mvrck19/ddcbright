using System.Collections.Concurrent;

namespace DdcBright;

/// <summary>
/// Unified display output controller coordinating hardware DDC/CI/WMI
/// brightness, sub-zero dimming overlays, software GDI gamma warmth, and
/// optional hardware RGB gain (VCP 0x16/0x18/0x1A) warmth.
/// </summary>
public sealed class DisplayController : IDisposable
{
    private readonly DimOverlayManager _overlays = new();
    private readonly object _rgbLock = new();
    private readonly ConcurrentDictionary<string, (uint R, uint G, uint B, uint MaxR, uint MaxG, uint MaxB)> _rgbGainBaselines = new();
    private readonly HashSet<string> _hardwareRgbActive = new(StringComparer.OrdinalIgnoreCase);

    public bool SetMonitorBrightness(MonitorHandle monitor, int effectivePercent, bool allowSubZero)
    {
        var min = allowSubZero ? DimOverlayManager.MinSubZeroBrightness : 0;
        var clamped = Math.Clamp(effectivePercent, min, 100);

        if (clamped < 0)
        {
            var ok = MonitorControl.SetBrightness(monitor, 0);
            _overlays.SetDimLevel(monitor, clamped);
            return ok;
        }

        _overlays.SetDimLevel(monitor, 0);
        return MonitorControl.SetBrightness(monitor, clamped);
    }

    public void SetAllMonitorsBrightness(Settings settings, int basePercent)
    {
        foreach (var monitor in MonitorControl.GetMonitors())
        {
            var effective = settings.GetEffectiveBrightness(monitor.DeviceId, basePercent, settings.AllowSubZeroDimming);
            _ = SetMonitorBrightness(monitor, effective, settings.AllowSubZeroDimming);
        }
    }

    public void SetAllMonitorsColorTemp(Settings settings, int kelvin)
    {
        foreach (var monitor in MonitorControl.GetMonitors())
            SetMonitorColorTemp(monitor, kelvin, settings.PreferHardwareColorTemp);
    }

    public void SetMonitorColorTemp(MonitorHandle monitor, int kelvin, bool preferHardwareRgbGain)
    {
        var clamped = Math.Clamp(kelvin, DisplayGamma.MinColorTempKelvin, DisplayGamma.NeutralColorTempKelvin);

        if (preferHardwareRgbGain
            && !monitor.IsInternal
            && MonitorControl.TryGetCachedCapabilities(monitor, out var caps)
            && caps.SupportsRgbGain
            && TryApplyHardwareRgbGain(monitor, clamped))
        {
            DisplayGamma.RestoreMonitor(monitor.GdiDeviceName);
            return;
        }

        RestoreHardwareRgbIfActive(monitor);
        _ = DisplayGamma.ApplyColorTemp(monitor.GdiDeviceName, clamped);
    }

    public void ClearOverlays() => _overlays.ClearAll();

    public void RestoreAll()
    {
        _overlays.ClearAll();
        DisplayGamma.RestoreAll();
        RestoreAllHardwareRgb();
    }

    internal static (uint R, uint G, uint B) ScaleRgbBaseline(
        (uint R, uint G, uint B, uint MaxR, uint MaxG, uint MaxB) baseline,
        int kelvin)
    {
        if (kelvin >= DisplayGamma.NeutralColorTempKelvin)
            return (baseline.R, baseline.G, baseline.B);

        var (rGain, gGain, bGain) = DisplayGamma.KelvinToRgb(kelvin);
        var r = (uint)Math.Clamp((int)Math.Round(baseline.R * rGain), 0, (int)Math.Max(1u, baseline.MaxR));
        var g = (uint)Math.Clamp((int)Math.Round(baseline.G * gGain), 0, (int)Math.Max(1u, baseline.MaxG));
        var b = (uint)Math.Clamp((int)Math.Round(baseline.B * bGain), 0, (int)Math.Max(1u, baseline.MaxB));
        return (r, g, b);
    }

    private bool TryApplyHardwareRgbGain(MonitorHandle monitor, int kelvin)
    {
        lock (_rgbLock)
        {
            if (kelvin >= DisplayGamma.NeutralColorTempKelvin)
            {
                if (_hardwareRgbActive.Remove(monitor.DeviceId) && _rgbGainBaselines.TryRemove(monitor.DeviceId, out var saved))
                {
                    var okR = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeRedGain, saved.R);
                    var okG = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeGreenGain, saved.G);
                    var okB = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeBlueGain, saved.B);
                    return okR && okG && okB;
                }
                return true;
            }

            if (!_rgbGainBaselines.TryGetValue(monitor.DeviceId, out var baseline))
            {
                var rRead = MonitorControl.GetVcpFeature(monitor, MonitorControl.VcpCodeRedGain);
                var gRead = MonitorControl.GetVcpFeature(monitor, MonitorControl.VcpCodeGreenGain);
                var bRead = MonitorControl.GetVcpFeature(monitor, MonitorControl.VcpCodeBlueGain);
                if (rRead is not { } r || gRead is not { } g || bRead is not { } b)
                    return false;

                baseline = (r.Current, g.Current, b.Current, r.Max, g.Max, b.Max);
                _rgbGainBaselines[monitor.DeviceId] = baseline;
            }

            var target = ScaleRgbBaseline(baseline, kelvin);
            var setR = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeRedGain, target.R);
            var setG = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeGreenGain, target.G);
            var setB = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeBlueGain, target.B);
            if (setR && setG && setB)
            {
                _hardwareRgbActive.Add(monitor.DeviceId);
                return true;
            }

            return false;
        }
    }

    private void RestoreHardwareRgbIfActive(MonitorHandle monitor)
    {
        lock (_rgbLock)
        {
            if (!_hardwareRgbActive.Remove(monitor.DeviceId))
                return;

            if (_rgbGainBaselines.TryRemove(monitor.DeviceId, out var saved))
            {
                _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeRedGain, saved.R);
                _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeGreenGain, saved.G);
                _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeBlueGain, saved.B);
            }
        }
    }

    private void RestoreAllHardwareRgb()
    {
        var monitors = MonitorControl.GetMonitors();
        foreach (var monitor in monitors)
            RestoreHardwareRgbIfActive(monitor);
    }

    public void Dispose()
    {
        RestoreAll();
        _overlays.Dispose();
    }
}
