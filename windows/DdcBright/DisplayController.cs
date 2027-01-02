using System.Collections.Concurrent;

namespace DdcBright;

/// <summary>
/// Unified display output controller coordinating hardware DDC/CI/WMI
/// brightness, automatic dark-room hardware contrast (VCP 0x12), sub-zero
/// dimming overlays, software GDI gamma warmth, and hardware RGB gain
/// (VCP 0x14 User preset + 0x16/0x18/0x1A) warmth.
/// </summary>
public sealed class DisplayController : IDisposable
{
    internal const int AutoContrastThresholdBrightness = 45;
    internal const double MinAutoContrastFactor = 0.76;
    private const int ContrastDeadbandUnits = 2;

    internal readonly record struct RgbGainBaseline(
        uint R,
        uint G,
        uint B,
        uint MaxR,
        uint MaxG,
        uint MaxB,
        uint? OriginalColorPreset,
        uint ActiveUserPreset);

    private readonly DimOverlayManager _overlays = new();
    private readonly object _rgbLock = new();
    private readonly ConcurrentDictionary<string, RgbGainBaseline> _rgbGainBaselines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (uint R, uint G, uint B)> _lastAppliedRgb = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _hardwareRgbUnsupported = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hardwareRgbActive = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _contrastLock = new();
    private readonly ConcurrentDictionary<string, (uint Current, uint Max)> _contrastBaselines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, uint> _lastAppliedContrast = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _hardwareContrastUnsupported = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hardwareContrastActive = new(StringComparer.OrdinalIgnoreCase);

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

    public void SetAllMonitorsAutoContrast(Settings settings, int baseBrightnessPercent)
    {
        if (!settings.AutoAdjustContrast)
        {
            RestoreAllContrast();
            return;
        }

        foreach (var monitor in MonitorControl.GetMonitors())
        {
            if (monitor.IsInternal || _hardwareContrastUnsupported.ContainsKey(monitor.DeviceId))
                continue;

            var effectiveBrightness = settings.GetEffectiveBrightness(
                monitor.DeviceId,
                baseBrightnessPercent,
                settings.AllowSubZeroDimming);
            if (effectiveBrightness >= AutoContrastThresholdBrightness)
            {
                RestoreMonitorContrastIfActive(monitor);
                continue;
            }

            lock (_contrastLock)
            {
                if (!_contrastBaselines.TryGetValue(monitor.DeviceId, out var baseline))
                {
                    var contrastRead = MonitorControl.GetVcpFeature(monitor, MonitorControl.VcpCodeContrast);
                    if (contrastRead is not { Max: > 0 } read)
                    {
                        _hardwareContrastUnsupported[monitor.DeviceId] = true;
                        continue;
                    }

                    baseline = (read.Current, read.Max);
                    _contrastBaselines[monitor.DeviceId] = baseline;
                }

                var target = ScaleContrastBaseline(baseline.Current, baseline.Max, effectiveBrightness);
                if (target >= baseline.Current)
                {
                    RestoreMonitorContrastLocked(monitor);
                    continue;
                }

                if (_hardwareContrastActive.Contains(monitor.DeviceId)
                    && _lastAppliedContrast.TryGetValue(monitor.DeviceId, out var prev)
                    && Math.Abs((int)target - (int)prev) < ContrastDeadbandUnits)
                {
                    continue;
                }

                if (MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeContrast, target))
                {
                    _hardwareContrastActive.Add(monitor.DeviceId);
                    _lastAppliedContrast[monitor.DeviceId] = target;
                }
                else
                {
                    _hardwareContrastUnsupported[monitor.DeviceId] = true;
                }
            }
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
            && !_hardwareRgbUnsupported.ContainsKey(monitor.DeviceId)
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
        RestoreAllContrast();
    }

    public void RestoreAllContrast()
    {
        foreach (var monitor in MonitorControl.GetMonitors())
            RestoreMonitorContrastIfActive(monitor);
    }

    internal static uint ResolveUserColorPreset(MonitorCapabilities? capabilities)
    {
        if (capabilities is not null
            && capabilities.VcpFeatures.TryGetValue(MonitorControl.VcpCodeColorPreset, out var presets)
            && presets.Count > 0)
        {
            if (presets.Contains((byte)MonitorControl.VcpColorPresetUser1))
                return MonitorControl.VcpColorPresetUser1;
            if (presets.Contains((byte)0x0C))
                return 0x0C;
            if (presets.Contains((byte)0x0D))
                return 0x0D;
        }

        return MonitorControl.VcpColorPresetUser1;
    }

    internal static uint ScaleContrastBaseline(uint baselineCurrent, uint baselineMax, int targetBrightnessPercent)
    {
        if (baselineCurrent == 0 || targetBrightnessPercent >= AutoContrastThresholdBrightness)
            return baselineCurrent;

        var clampedBrightness = Math.Clamp(targetBrightnessPercent, 0, AutoContrastThresholdBrightness);
        var ratio = clampedBrightness / (double)AutoContrastThresholdBrightness;
        var factor = MinAutoContrastFactor + (1.0 - MinAutoContrastFactor) * ratio;
        var scaled = (uint)Math.Round(baselineCurrent * factor);
        var floor = Math.Min(baselineCurrent, (uint)Math.Round(Math.Max(1u, baselineMax) * 0.25));
        return Math.Clamp(scaled, floor, baselineCurrent);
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
                    _lastAppliedRgb.TryRemove(monitor.DeviceId, out _);
                    var okR = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeRedGain, saved.R);
                    var okG = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeGreenGain, saved.G);
                    var okB = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeBlueGain, saved.B);
                    if (saved.OriginalColorPreset is { } origPreset && origPreset != saved.ActiveUserPreset)
                        _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeColorPreset, origPreset);
                    return okR && okG && okB;
                }
                return false;
            }

            if (!_rgbGainBaselines.TryGetValue(monitor.DeviceId, out var baseline))
            {
                var caps = MonitorControl.GetCapabilities(monitor);
                var userPreset = ResolveUserColorPreset(caps);
                var presetRead = MonitorControl.GetVcpFeature(monitor, MonitorControl.VcpCodeColorPreset);
                uint? originalPreset = presetRead?.Current;
                var switchedPreset = false;

                if (originalPreset != userPreset)
                {
                    switchedPreset = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeColorPreset, userPreset);
                    if (switchedPreset)
                        Thread.Sleep(MonitorControl.MinDdcWriteSpacingMs);
                }

                var rRead = MonitorControl.GetVcpFeature(monitor, MonitorControl.VcpCodeRedGain);
                var gRead = MonitorControl.GetVcpFeature(monitor, MonitorControl.VcpCodeGreenGain);
                var bRead = MonitorControl.GetVcpFeature(monitor, MonitorControl.VcpCodeBlueGain);
                if (rRead is not { Max: > 0 } r || gRead is not { Max: > 0 } g || bRead is not { Max: > 0 } b)
                {
                    if (switchedPreset && originalPreset is { } prevPreset)
                        _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeColorPreset, prevPreset);
                    _hardwareRgbUnsupported[monitor.DeviceId] = true;
                    return false;
                }

                var baseR = r.Current;
                var baseG = g.Current;
                var baseB = b.Current;
                if (switchedPreset && baseR > 0 && baseB < baseR * 0.8)
                {
                    // Avoid double-tinting when switching into a User preset that
                    // still holds stale warm gains in monitor EEPROM.
                    baseG = baseG < baseR * 0.85 ? baseR : baseG;
                    baseB = baseR;
                }

                baseline = new RgbGainBaseline(baseR, baseG, baseB, r.Max, g.Max, b.Max, originalPreset, userPreset);
                _rgbGainBaselines[monitor.DeviceId] = baseline;
            }

            var target = ScaleRgbBaseline((baseline.R, baseline.G, baseline.B, baseline.MaxR, baseline.MaxG, baseline.MaxB), kelvin);
            var isActive = _hardwareRgbActive.Contains(monitor.DeviceId);
            var hasLast = _lastAppliedRgb.TryGetValue(monitor.DeviceId, out var lastRgb);
            if (isActive && hasLast && lastRgb == target)
                return true;

            var setR = (isActive && hasLast && lastRgb.R == target.R)
                || MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeRedGain, target.R);
            var setG = (isActive && hasLast && lastRgb.G == target.G)
                || MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeGreenGain, target.G);
            var setB = (isActive && hasLast && lastRgb.B == target.B)
                || MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeBlueGain, target.B);
            if (setR && setG && setB)
            {
                _hardwareRgbActive.Add(monitor.DeviceId);
                _lastAppliedRgb[monitor.DeviceId] = target;
                return true;
            }

            _hardwareRgbUnsupported[monitor.DeviceId] = true;
            return false;
        }
    }

    private void RestoreHardwareRgbIfActive(MonitorHandle monitor)
    {
        lock (_rgbLock)
        {
            if (!_hardwareRgbActive.Remove(monitor.DeviceId))
                return;

            _lastAppliedRgb.TryRemove(monitor.DeviceId, out _);
            if (_rgbGainBaselines.TryRemove(monitor.DeviceId, out var saved))
            {
                _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeRedGain, saved.R);
                _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeGreenGain, saved.G);
                _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeBlueGain, saved.B);
                if (saved.OriginalColorPreset is { } origPreset && origPreset != saved.ActiveUserPreset)
                    _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeColorPreset, origPreset);
            }
        }
    }

    private void RestoreMonitorContrastIfActive(MonitorHandle monitor)
    {
        lock (_contrastLock)
            RestoreMonitorContrastLocked(monitor);
    }

    private void RestoreMonitorContrastLocked(MonitorHandle monitor)
    {
        if (!_hardwareContrastActive.Remove(monitor.DeviceId))
            return;

        _lastAppliedContrast.TryRemove(monitor.DeviceId, out _);
        if (_contrastBaselines.TryRemove(monitor.DeviceId, out var saved))
            _ = MonitorControl.SetVcpFeature(monitor, MonitorControl.VcpCodeContrast, saved.Current);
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
