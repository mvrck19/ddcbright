namespace DdcBright.Tests;

public class BrightnessSchedulerTests
{
    [Theory]
    [InlineData("09:00", "07:00", "19:00", true)]  // normal range, inside
    [InlineData("06:00", "07:00", "19:00", false)] // normal range, before day start
    [InlineData("20:00", "07:00", "19:00", false)] // normal range, after night start
    [InlineData("07:00", "07:00", "19:00", true)]  // inclusive at day start
    [InlineData("19:00", "07:00", "19:00", false)] // exclusive at night start
    [InlineData("23:00", "22:00", "06:00", true)]  // wraps past midnight, inside (before midnight)
    [InlineData("02:00", "22:00", "06:00", true)]  // wraps past midnight, inside (after midnight)
    [InlineData("10:00", "22:00", "06:00", false)] // wraps past midnight, outside
    public void IsDayPeriod_HandlesNormalAndMidnightWrappingRanges(string nowStr, string dayStr, string nightStr, bool expected)
    {
        var now = TimeOnly.Parse(nowStr);
        var day = TimeOnly.Parse(dayStr);
        var night = TimeOnly.Parse(nightStr);

        Assert.Equal(expected, BrightnessScheduler.IsDayPeriod(now, day, night));
    }

    [Theory]
    [InlineData(20, 80, 0.0, 20)]
    [InlineData(20, 80, 1.0, 80)]
    [InlineData(20, 80, 0.5, 50)]
    [InlineData(80, 20, 0.25, 65)] // fading down, not just up
    [InlineData(50, 50, 0.5, 50)]  // no-op fade (same start/target)
    public void InterpolateBrightness_LinearlyInterpolatesAndRounds(int start, int target, double t, int expected)
    {
        Assert.Equal(expected, BrightnessScheduler.InterpolateBrightness(start, target, t));
    }

    [Theory]
    [InlineData(null, null, true, 80, ScheduleTransitionMode.Instant, false, nameof(ScheduleAction.ApplyImmediate))]
    [InlineData(null, null, false, 30, ScheduleTransitionMode.Gradual, false, nameof(ScheduleAction.StartFade))]
    [InlineData(true, 80, false, 30, ScheduleTransitionMode.Instant, false, nameof(ScheduleAction.ApplyImmediate))]
    [InlineData(true, 80, false, 30, ScheduleTransitionMode.Gradual, false, nameof(ScheduleAction.StartFade))]
    [InlineData(true, 80, true, 65, ScheduleTransitionMode.Instant, false, nameof(ScheduleAction.ApplyImmediate))]
    [InlineData(true, 80, true, 65, ScheduleTransitionMode.Gradual, false, nameof(ScheduleAction.ApplyImmediate))]
    [InlineData(true, 80, true, 65, ScheduleTransitionMode.Gradual, true, nameof(ScheduleAction.RetargetFade))]
    [InlineData(true, 80, true, 80, ScheduleTransitionMode.Instant, true, nameof(ScheduleAction.ApplyImmediate))]
    [InlineData(true, 80, true, 80, ScheduleTransitionMode.Instant, false, nameof(ScheduleAction.None))]
    [InlineData(true, 80, true, 80, ScheduleTransitionMode.Gradual, true, nameof(ScheduleAction.None))]
    public void DecideAction_HandlesTransitionsAndLiveTargetEdits(
        bool? lastAppliedIsDay,
        int? lastAppliedTarget,
        bool isDay,
        int target,
        ScheduleTransitionMode transition,
        bool fadeInProgress,
        string expected)
    {
        Assert.Equal(Enum.Parse<ScheduleAction>(expected), BrightnessScheduler.DecideAction(
            lastAppliedIsDay, lastAppliedTarget, isDay, target, transition, fadeInProgress));
    }

    [Fact]
    public void GetEffectiveScheduleTimes_ReturnsFixedTimes_WhenTimingIsFixed()
    {
        var settings = new Settings
        {
            ScheduleTiming = ScheduleTimingMode.Fixed,
            DayTime = new TimeOnly(8, 0),
            NightTime = new TimeOnly(20, 0),
            SolarLatitude = 37.9838,
            SolarLongitude = 23.7275,
        };

        var (day, night, usedSolar) = BrightnessScheduler.GetEffectiveScheduleTimes(
            settings, new DateOnly(2026, 12, 31), TimeSpan.FromHours(2));

        Assert.False(usedSolar);
        Assert.Equal(new TimeOnly(8, 0), day);
        Assert.Equal(new TimeOnly(20, 0), night);
    }

    [Fact]
    public void GetEffectiveScheduleTimes_ReturnsSunriseAndSunset_WhenSolarHasValidCoordinates()
    {
        var settings = new Settings
        {
            ScheduleTiming = ScheduleTimingMode.Solar,
            SolarLatitude = 37.9838,
            SolarLongitude = 23.7275,
        };

        var (day, night, usedSolar) = BrightnessScheduler.GetEffectiveScheduleTimes(
            settings, new DateOnly(2026, 12, 31), TimeSpan.FromHours(2));

        Assert.True(usedSolar);
        Assert.Equal(new TimeOnly(7, 41), day);
        Assert.Equal(new TimeOnly(17, 15), night);
    }

    [Fact]
    public void GetEffectiveScheduleTimes_FallsBackToFixed_WhenSolarCoordinatesMissingOrPolar()
    {
        var missing = new Settings
        {
            ScheduleTiming = ScheduleTimingMode.Solar,
            DayTime = new TimeOnly(7, 30),
            NightTime = new TimeOnly(21, 0),
        };
        var (missingDay, missingNight, missingUsedSolar) = BrightnessScheduler.GetEffectiveScheduleTimes(
            missing, new DateOnly(2026, 12, 31), TimeSpan.FromHours(2));
        Assert.False(missingUsedSolar);
        Assert.Equal(new TimeOnly(7, 30), missingDay);
        Assert.Equal(new TimeOnly(21, 0), missingNight);

        var polar = new Settings
        {
            ScheduleTiming = ScheduleTimingMode.Solar,
            SolarLatitude = 69.6492,
            SolarLongitude = 18.9553,
            DayTime = new TimeOnly(7, 30),
            NightTime = new TimeOnly(21, 0),
        };
        var (polarDay, polarNight, polarUsedSolar) = BrightnessScheduler.GetEffectiveScheduleTimes(
            polar, new DateOnly(2026, 6, 21), TimeSpan.FromHours(2));
        Assert.False(polarUsedSolar);
        Assert.Equal(new TimeOnly(7, 30), polarDay);
        Assert.Equal(new TimeOnly(21, 0), polarNight);
    }

    [Theory]
    [InlineData(false, true, null, 30, false)]
    [InlineData(true, false, null, 30, false)]
    [InlineData(true, true, null, 30, true)]
    [InlineData(true, true, 30, 30, false)]
    [InlineData(true, true, 30, 0, true)]
    public void ShouldEmitScheduleLamp_RespectsFlagsAndDeduplicates(
        bool roomLightingEnabled,
        bool followSchedule,
        int? lastApplied,
        int target,
        bool expected)
    {
        Assert.Equal(expected, BrightnessScheduler.ShouldEmitScheduleLamp(
            roomLightingEnabled, followSchedule, lastApplied, target));
    }

    [Theory]
    [InlineData(null, 20, 30, false, true)]
    [InlineData(20, 22, 30, false, false)]
    [InlineData(20, 25, 30, false, true)]
    [InlineData(28, 30, 30, false, true)]
    [InlineData(30, 30, 30, false, false)]
    [InlineData(30, 30, 30, true, true)]
    public void ShouldEmitFadeLamp_ThrottlesIntermediateStepsAndAlwaysEmitsFinal(
        int? lastSent,
        int interpolated,
        int target,
        bool isFinal,
        bool expected)
    {
        Assert.Equal(expected, BrightnessScheduler.ShouldEmitFadeLamp(
            lastSent, interpolated, target, isFinal));
    }
}
