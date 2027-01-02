namespace DdcBright;

/// <summary>
/// Computes the human-readable auto-brightness status line shown under the
/// mode selector in both FlyoutWindow and SettingsWindow, so the copy lives
/// in exactly one place.
/// </summary>
internal static class AutoModeStatus
{
    public static string GetText(Settings settings)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var utcOffset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(today.Year, today.Month, today.Day, 12, 0, 0));
        return GetText(settings, today, utcOffset);
    }

    internal static string GetText(Settings settings, DateOnly date, TimeSpan utcOffset)
    {
        switch (settings.AutoBrightnessMode)
        {
            case AutoBrightnessMode.Off:
                return "Adjust brightness manually.";
            case AutoBrightnessMode.Schedule:
                var (day, night, usedSolar) = BrightnessScheduler.GetEffectiveScheduleTimes(settings, date, utcOffset);
                if (settings.ScheduleTiming == ScheduleTimingMode.Solar)
                {
                    if (!usedSolar)
                        return $"Set your location in Settings to follow sunrise and sunset (using {Format(day)} / {Format(night)}).";

                    return settings.ScheduleTransition == ScheduleTransitionMode.Gradual
                        ? $"Fades to {settings.NightBrightness}% over {settings.TransitionMinutes} min at sunset ({Format(night)}), " +
                          $"and to {settings.DayBrightness}% at sunrise ({Format(day)})."
                        : $"Dims to {settings.NightBrightness}% at sunset ({Format(night)}), brightens to {settings.DayBrightness}% at sunrise ({Format(day)}).";
                }

                return settings.ScheduleTransition == ScheduleTransitionMode.Gradual
                    ? $"Fades to {settings.NightBrightness}% over {settings.TransitionMinutes} min starting at {Format(night)}, " +
                      $"and to {settings.DayBrightness}% over {settings.TransitionMinutes} min starting at {Format(day)}."
                    : $"Dims to {settings.NightBrightness}% at {Format(night)}, brightens to {settings.DayBrightness}% at {Format(day)}.";
            case AutoBrightnessMode.Ambient:
                var lampNote = settings.RoomLightingEnabled && settings.RoomLightingFollowAmbient
                    ? " Room lamp follows ambient light."
                    : string.Empty;
                var targets = (settings.AmbientAdjustColorTemp, settings.AutoAdjustContrast) switch
                {
                    (true, true) => "brightness, warmth, and contrast",
                    (true, false) => "brightness and warmth",
                    (false, true) => "brightness and contrast",
                    _ => "brightness",
                };
                return $"Uses your light sensor or webcam every {AmbientLightSensor.SampleIntervalSeconds} seconds to adjust {targets} automatically. " +
                       "Drag a slider anytime to fine-tune." + lampNote;
            default:
                return string.Empty;
        }
    }

    private static string Format(TimeOnly time) => time.ToString("h:mm tt");
}
