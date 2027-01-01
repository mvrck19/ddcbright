namespace DdcBright;

/// <summary>
/// Pure ambient-light policy for switching the room lamp between bright-room
/// and dark-room levels with hysteresis and automatic lamp-reflection boost
/// learning so turning the lamp on does not immediately trigger turning it off.
/// </summary>
internal sealed class AmbientLampEvaluator
{
    internal const int DefaultDarkThresholdPercent = 35;
    internal const int MinDarkThresholdPercent = 10;
    internal const int MaxDarkThresholdPercent = 80;
    internal const int DefaultBrightLampBrightness = 0;
    internal const int DefaultDarkLampBrightness = 35;
    internal const int HysteresisLuma = 38; // ~15% room light
    internal const int LampBoostMarginLuma = 20; // ~8% extra headroom above lamp-lit room reading
    internal const int MaxLampBoostLuma = 65; // cap so sunrise still turns lamp off
    internal const int MaxTurnOffLuma = 240;

    private bool? _isDark;
    private bool _awaitingPostTurnOnSample;
    private int _preTurnOnRawLuma;
    private int _measuredLampBoostLuma;

    internal bool? IsDark => _isDark;
    internal int MeasuredLampBoostLuma => _measuredLampBoostLuma;

    internal static int ThresholdPercentToLuma(int percent) =>
        (int)Math.Round(Math.Clamp(percent, MinDarkThresholdPercent, MaxDarkThresholdPercent) / 100.0 * 255.0);

    internal static int LumaToRoomLightPercent(int luma) =>
        (int)Math.Round(Math.Clamp(luma, 0, 255) / 255.0 * 100.0);

    public void Reset()
    {
        _isDark = null;
        _awaitingPostTurnOnSample = false;
        _preTurnOnRawLuma = 0;
        _measuredLampBoostLuma = 0;
    }

    public void NotifyManualOverride() => _awaitingPostTurnOnSample = false;

    public int? Evaluate(
        int smoothedLuma,
        int rawLuma,
        int darkThresholdPercent,
        int brightLampBrightness,
        int darkLampBrightness,
        bool forceReapply = false)
    {
        var luma = Math.Clamp(smoothedLuma, 0, 255);
        var clampedRaw = Math.Clamp(rawLuma, 0, 255);
        var turnOnLuma = ThresholdPercentToLuma(darkThresholdPercent);
        var brightTarget = Math.Clamp(brightLampBrightness, 0, 100);
        var darkTarget = Math.Clamp(darkLampBrightness, 0, 100);

        if (_isDark is null)
        {
            _isDark = luma <= turnOnLuma;
            if (_isDark == true && darkTarget > brightTarget)
            {
                _awaitingPostTurnOnSample = true;
                _preTurnOnRawLuma = clampedRaw;
                _measuredLampBoostLuma = 0;
            }
            return _isDark == true ? darkTarget : brightTarget;
        }

        if (_isDark == true)
        {
            if (_awaitingPostTurnOnSample && !forceReapply)
            {
                _awaitingPostTurnOnSample = false;
                _measuredLampBoostLuma = Math.Clamp(clampedRaw - _preTurnOnRawLuma, 0, MaxLampBoostLuma);
            }

            var boostMargin = _measuredLampBoostLuma > 0
                ? Math.Max(HysteresisLuma, _measuredLampBoostLuma + LampBoostMarginLuma)
                : HysteresisLuma;
            var turnOffLuma = Math.Min(MaxTurnOffLuma, turnOnLuma + boostMargin);

            if (luma >= turnOffLuma)
            {
                _isDark = false;
                _measuredLampBoostLuma = 0;
                return brightTarget;
            }

            return forceReapply ? darkTarget : null;
        }

        if (luma <= turnOnLuma)
        {
            _isDark = true;
            if (darkTarget > brightTarget)
            {
                _awaitingPostTurnOnSample = true;
                _preTurnOnRawLuma = clampedRaw;
                _measuredLampBoostLuma = 0;
            }
            else
            {
                _awaitingPostTurnOnSample = false;
                _measuredLampBoostLuma = 0;
            }

            return darkTarget;
        }

        return forceReapply ? brightTarget : null;
    }
}
