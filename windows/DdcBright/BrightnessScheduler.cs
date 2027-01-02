namespace DdcBright;

internal enum ScheduleAction { None, ApplyImmediate, StartFade, RetargetFade }

/// <summary>
/// Applies Day/Night brightness (and optional color temperature) from Settings
/// on a fixed or solar schedule. Reacts to live Settings edits via
/// NotifySettingsChanged() and re-evaluates after sleep resume.
/// </summary>
public class BrightnessScheduler
{
    private const int LampFadeMinDeltaPercent = 5;

    private readonly Settings _settings;
    private readonly Action<int>? _onBrightnessApplied;
    private readonly DisplayController? _displayController;
    private readonly Action<int>? _onLampBrightnessApplied;
    private readonly Action<int>? _onColorTempApplied;
    private readonly object _tickLock = new();
    private readonly Debouncer _settingsRefreshDebouncer = new(TimeSpan.FromMilliseconds(200));

    private System.Threading.Timer? _timer;
    private System.Threading.Timer? _resumeTimer;
    private bool _powerSubscribed;
    private bool? _lastAppliedIsDay;
    private int? _lastAppliedTarget;
    private int? _lastAppliedLampTarget;
    private int _lastAppliedColorTemp = DisplayGamma.NeutralColorTempKelvin;

    // Gradual-transition fade state. Null _fadeStartUtc means no fade in
    // progress. A fade is only ever started on a day/night transition edge,
    // and always reaches exactly _fadeTargetBrightness at _fadeEndUtc.
    private DateTime? _fadeStartUtc;
    private DateTime? _fadeEndUtc;
    // Keyed by MonitorHandle.DeviceId so unplugging or reordering monitors
    // mid-fade does not pair a monitor with another monitor's start value.
    private Dictionary<string, int> _fadeStartBrightnessByDeviceId = [];
    private int _fadeTargetBrightness;
    private int _fadeStartColorTemp = DisplayGamma.NeutralColorTempKelvin;
    private int _fadeTargetColorTemp = DisplayGamma.NeutralColorTempKelvin;
    private int _fadeStartLampBrightness;
    private int _fadeTargetLampBrightness;
    private int? _lastFadeLampSent;

    public BrightnessScheduler(
        Settings settings,
        Action<int>? onBrightnessApplied = null,
        DisplayController? displayController = null,
        Action<int>? onLampBrightnessApplied = null,
        Action<int>? onColorTempApplied = null)
    {
        _settings = settings;
        _onBrightnessApplied = onBrightnessApplied;
        _displayController = displayController;
        _onLampBrightnessApplied = onLampBrightnessApplied;
        _onColorTempApplied = onColorTempApplied;
    }

    public void Start()
    {
        Stop();
        lock (_tickLock)
        {
            _lastAppliedIsDay = null;
            _lastAppliedTarget = null;
            _lastAppliedLampTarget = null;
            _lastAppliedColorTemp = _settings.ManualColorTempKelvin;
            _fadeStartUtc = null;
            _fadeEndUtc = null;
            _fadeStartBrightnessByDeviceId = [];
            _lastFadeLampSent = null;
        }

        if (!_powerSubscribed)
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _powerSubscribed = true;
        }

        _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        _resumeTimer?.Dispose();
        _resumeTimer = null;

        if (_powerSubscribed)
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _powerSubscribed = false;
        }
    }

    public void NotifySettingsChanged(bool forceReapply = false)
    {
        if (forceReapply)
        {
            lock (_tickLock)
            {
                _lastAppliedTarget = null;
                _lastAppliedLampTarget = null;
            }
        }

        if (_timer is null)
            return;

        _settingsRefreshDebouncer.Trigger(() =>
        {
            if (_timer is not null)
                Tick();
        });
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume || _timer is null)
            return;

        lock (_tickLock)
        {
            _lastAppliedIsDay = null;
            _lastAppliedTarget = null;
            _lastAppliedLampTarget = null;
            _fadeStartUtc = null;
            _fadeEndUtc = null;
            _fadeStartBrightnessByDeviceId = [];
            _lastFadeLampSent = null;
        }

        // Wait briefly for displays to finish waking and MonitorControl's
        // Resume handler to invalidate stale physical handles.
        _resumeTimer?.Dispose();
        _resumeTimer = new System.Threading.Timer(_ =>
        {
            if (_timer is not null)
                Tick();
        }, null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    private void Tick()
    {
        using var perf = Perf.Measure("scheduler.tick");
        DdcBrightEventSource.Log.SchedulerTickStart();
        try
        {
            int? appliedBrightness = null;
            int? appliedLampBrightness = null;
            lock (_tickLock)
            {
                var nowDateTime = DateTime.Now;
                var today = DateOnly.FromDateTime(nowDateTime);
                var now = TimeOnly.FromDateTime(nowDateTime);
                var utcOffset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(today.Year, today.Month, today.Day, 12, 0, 0));
                var (dayStart, nightStart, _) = GetEffectiveScheduleTimes(_settings, today, utcOffset);
                var isDay = IsDayPeriod(now, dayStart, nightStart);
                var target = isDay ? _settings.DayBrightness : _settings.NightBrightness;
                var targetColorTemp = isDay ? _settings.DayColorTempKelvin : _settings.NightColorTempKelvin;
                var targetLamp = Math.Clamp(isDay ? _settings.DayLampBrightness : _settings.NightLampBrightness, 0, 100);
                var fadeInProgress = _fadeStartUtc is not null && _fadeEndUtc is not null;
                var action = DecideAction(
                    _lastAppliedIsDay,
                    _lastAppliedTarget,
                    isDay,
                    target,
                    _settings.ScheduleTransition,
                    fadeInProgress);

                switch (action)
                {
                    case ScheduleAction.ApplyImmediate:
                        _lastAppliedIsDay = isDay;
                        _lastAppliedTarget = target;
                        _fadeStartUtc = null;
                        _fadeEndUtc = null;
                        _fadeStartBrightnessByDeviceId = [];
                        _lastFadeLampSent = null;
                        ApplyToAllMonitors(target, _settings.ScheduleAdjustColorTemp ? targetColorTemp : null);
                        appliedBrightness = target;
                        if (ShouldEmitScheduleLamp(_settings.RoomLightingEnabled, _settings.RoomLightingFollowSchedule, _lastAppliedLampTarget, targetLamp))
                        {
                            _lastAppliedLampTarget = targetLamp;
                            appliedLampBrightness = targetLamp;
                        }
                        break;
                    case ScheduleAction.StartFade:
                        _lastAppliedIsDay = isDay;
                        _lastAppliedTarget = target;
                        StartFade(target, targetColorTemp, targetLamp);
                        break;
                    case ScheduleAction.RetargetFade:
                        _lastAppliedTarget = target;
                        _fadeTargetBrightness = target;
                        _fadeTargetColorTemp = targetColorTemp;
                        _fadeTargetLampBrightness = targetLamp;
                        break;
                }

                var (fadeApplied, fadeLampApplied) = AdvanceFade();
                if (fadeApplied is not null)
                    appliedBrightness = fadeApplied;
                if (fadeLampApplied is not null)
                    appliedLampBrightness = fadeLampApplied;
            }

            if (appliedBrightness is { } percent)
                _onBrightnessApplied?.Invoke(percent);
            if (appliedLampBrightness is { } lampPercent)
                _onLampBrightnessApplied?.Invoke(lampPercent);
        }
        finally
        {
            DdcBrightEventSource.Log.SchedulerTickStop();
        }
    }

    private void StartFade(int baseTarget, int targetColorTemp, int targetLampBrightness)
    {
        var monitors = MonitorControl.GetMonitors();
        // A failed read falls back to each monitor's effective target so that
        // monitor jumps straight to its target instead of guessing a start.
        var starts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var monitor in monitors)
        {
            var effectiveTarget = _settings.GetEffectiveBrightness(monitor.DeviceId, baseTarget, _settings.AllowSubZeroDimming);
            starts[monitor.DeviceId] = MonitorControl.GetBrightness(monitor) ?? effectiveTarget;
        }

        _fadeStartBrightnessByDeviceId = starts;
        _fadeStartUtc = DateTime.UtcNow;
        _fadeEndUtc = _fadeStartUtc.Value.AddMinutes(_settings.TransitionMinutes);
        _fadeTargetBrightness = baseTarget;
        _fadeStartColorTemp = _lastAppliedColorTemp;
        _fadeTargetColorTemp = targetColorTemp;
        _fadeStartLampBrightness = _lastAppliedLampTarget ?? targetLampBrightness;
        _fadeTargetLampBrightness = targetLampBrightness;
        _lastFadeLampSent = null;
    }

    private (int? MonitorBrightness, int? LampBrightness) AdvanceFade()
    {
        if (_fadeStartUtc is not { } start || _fadeEndUtc is not { } end)
            return (null, null);

        var now = DateTime.UtcNow;
        if (now >= end)
        {
            var finalTarget = _fadeTargetBrightness;
            var finalLamp = _fadeTargetLampBrightness;
            int? emitLamp = null;
            ApplyToAllMonitors(finalTarget, _settings.ScheduleAdjustColorTemp ? _fadeTargetColorTemp : null);
            if (_settings.RoomLightingEnabled && _settings.RoomLightingFollowSchedule
                && ShouldEmitFadeLamp(_lastFadeLampSent, finalLamp, finalLamp, isFinal: true))
            {
                _lastAppliedLampTarget = finalLamp;
                emitLamp = finalLamp;
            }
            _fadeStartUtc = null;
            _fadeEndUtc = null;
            _fadeStartBrightnessByDeviceId = [];
            _lastFadeLampSent = null;
            return (finalTarget, emitLamp);
        }

        var t = (now - start).TotalSeconds / (end - start).TotalSeconds;
        var monitors = MonitorControl.GetMonitors();
        foreach (var monitor in monitors)
        {
            var effectiveTarget = _settings.GetEffectiveBrightness(monitor.DeviceId, _fadeTargetBrightness, _settings.AllowSubZeroDimming);
            var startBrightness = _fadeStartBrightnessByDeviceId.TryGetValue(monitor.DeviceId, out var saved)
                ? saved
                : effectiveTarget;
            var brightness = InterpolateBrightness(startBrightness, effectiveTarget, t);
            if (_displayController is not null)
                _ = _displayController.SetMonitorBrightness(monitor, brightness, _settings.AllowSubZeroDimming);
            else
                _ = MonitorControl.SetBrightness(monitor, brightness);
        }

        var monitorValue = monitors.Count > 0
            ? InterpolateBrightness(
                _fadeStartBrightnessByDeviceId.TryGetValue(monitors[0].DeviceId, out var firstStart)
                    ? firstStart
                    : _fadeTargetBrightness,
                _fadeTargetBrightness,
                t)
            : (int?)null;

        _displayController?.SetAllMonitorsAutoContrast(_settings, monitorValue ?? _fadeTargetBrightness);

        if (_settings.ScheduleAdjustColorTemp && _displayController is not null)
        {
            var kelvin = InterpolateColorTemp(_fadeStartColorTemp, _fadeTargetColorTemp, t);
            _displayController.SetAllMonitorsColorTemp(_settings, kelvin);
            _lastAppliedColorTemp = kelvin;
            _onColorTempApplied?.Invoke(kelvin);
        }

        int? fadeLampEmit = null;
        if (_settings.RoomLightingEnabled && _settings.RoomLightingFollowSchedule)
        {
            var interpolatedLamp = Math.Clamp(InterpolateBrightness(_fadeStartLampBrightness, _fadeTargetLampBrightness, t), 0, 100);
            if (ShouldEmitFadeLamp(_lastFadeLampSent, interpolatedLamp, _fadeTargetLampBrightness, isFinal: false))
            {
                _lastFadeLampSent = interpolatedLamp;
                _lastAppliedLampTarget = interpolatedLamp;
                fadeLampEmit = interpolatedLamp;
            }
        }

        return (monitorValue, fadeLampEmit);
    }

    internal static bool ShouldEmitScheduleLamp(
        bool roomLightingEnabled,
        bool followSchedule,
        int? lastAppliedLamp,
        int targetLamp) =>
        roomLightingEnabled && followSchedule && lastAppliedLamp != targetLamp;

    internal static bool ShouldEmitFadeLamp(
        int? lastSent,
        int interpolated,
        int target,
        bool isFinal) =>
        isFinal
        || lastSent is null
        || Math.Abs(interpolated - lastSent.Value) >= LampFadeMinDeltaPercent
        || (interpolated == target && lastSent.Value != target);

    internal static (TimeOnly DayStart, TimeOnly NightStart, bool UsedSolar) GetEffectiveScheduleTimes(
        Settings settings,
        DateOnly date,
        TimeSpan utcOffset)
    {
        if (settings.ScheduleTiming == ScheduleTimingMode.Solar
            && settings.SolarLatitude is { } lat
            && settings.SolarLongitude is { } lon
            && SolarCalculator.TryGetSunriseSunset(date, lat, lon, utcOffset, out var sunrise, out var sunset))
        {
            return (sunrise, sunset, true);
        }

        return (settings.DayTime, settings.NightTime, false);
    }

    internal static ScheduleAction DecideAction(
        bool? lastAppliedIsDay,
        int? lastAppliedTarget,
        bool isDay,
        int target,
        ScheduleTransitionMode transition,
        bool fadeInProgress)
    {
        if (lastAppliedIsDay != isDay)
            return transition == ScheduleTransitionMode.Gradual
                ? ScheduleAction.StartFade
                : ScheduleAction.ApplyImmediate;

        if (fadeInProgress && transition == ScheduleTransitionMode.Instant)
            return ScheduleAction.ApplyImmediate;

        if (lastAppliedTarget != target)
            return fadeInProgress
                ? ScheduleAction.RetargetFade
                : ScheduleAction.ApplyImmediate;

        return ScheduleAction.None;
    }

    /// <summary>Pure fade math, pulled out of AdvanceFade so it's testable/benchmarkable without a real timer or wall clock.</summary>
    internal static int InterpolateBrightness(int start, int target, double t) =>
        (int)Math.Round(start + (target - start) * t);

    internal static int InterpolateColorTemp(int startKelvin, int targetKelvin, double t) =>
        Math.Clamp(
            (int)Math.Round(startKelvin + (targetKelvin - startKelvin) * t),
            DisplayGamma.MinColorTempKelvin,
            DisplayGamma.NeutralColorTempKelvin);

    private void ApplyToAllMonitors(int baseBrightness, int? colorTempKelvin)
    {
        if (_displayController is not null)
        {
            _displayController.SetAllMonitorsBrightness(_settings, baseBrightness);
            _displayController.SetAllMonitorsAutoContrast(_settings, baseBrightness);
            if (colorTempKelvin is { } kelvin)
            {
                _displayController.SetAllMonitorsColorTemp(_settings, kelvin);
                _lastAppliedColorTemp = kelvin;
                _onColorTempApplied?.Invoke(kelvin);
            }
            return;
        }

        foreach (var monitor in MonitorControl.GetMonitors())
            MonitorControl.SetBrightness(monitor, _settings.GetEffectiveBrightness(monitor.DeviceId, baseBrightness));
    }

    internal static bool IsDayPeriod(TimeOnly now, TimeOnly dayStart, TimeOnly nightStart)
    {
        if (dayStart < nightStart)
            return now >= dayStart && now < nightStart;
        return now >= dayStart || now < nightStart; // schedule wraps past midnight
    }
}
