namespace DdcBright.Tests;

public class AutoModeStatusTests
{
    private static readonly DateOnly TestDate = new(2026, 12, 31);
    private static readonly TimeSpan AthensOffset = TimeSpan.FromHours(2);

    [Fact]
    public void GetText_ForOffMode_DescribesManualControl()
    {
        var settings = new Settings { AutoBrightnessMode = AutoBrightnessMode.Off };
        Assert.Equal("Adjust brightness manually.", AutoModeStatus.GetText(settings, TestDate, AthensOffset));
    }

    [Fact]
    public void GetText_ForFixedSchedule_MatchesInstantAndGradualCopy()
    {
        var instant = new Settings
        {
            AutoBrightnessMode = AutoBrightnessMode.Schedule,
            ScheduleTiming = ScheduleTimingMode.Fixed,
            ScheduleTransition = ScheduleTransitionMode.Instant,
            DayTime = new TimeOnly(8, 0),
            NightTime = new TimeOnly(20, 0),
            DayBrightness = 80,
            NightBrightness = 30,
        };
        var instantText = AutoModeStatus.GetText(instant, TestDate, AthensOffset);
        Assert.Contains("30%", instantText);
        Assert.Contains("80%", instantText);
        Assert.Contains("8:00", instantText);
        Assert.Contains("8:00", instantText);

        instant.ScheduleTransition = ScheduleTransitionMode.Gradual;
        instant.TransitionMinutes = 45;
        var gradualText = AutoModeStatus.GetText(instant, TestDate, AthensOffset);
        Assert.Contains("Fades to 30% over 45 min", gradualText);
    }

    [Fact]
    public void GetText_ForSolarScheduleWithCoordinates_ShowsSunriseAndSunset()
    {
        var settings = new Settings
        {
            AutoBrightnessMode = AutoBrightnessMode.Schedule,
            ScheduleTiming = ScheduleTimingMode.Solar,
            ScheduleTransition = ScheduleTransitionMode.Instant,
            SolarLatitude = 37.9838,
            SolarLongitude = 23.7275,
            DayBrightness = 85,
            NightBrightness = 25,
        };

        var text = AutoModeStatus.GetText(settings, TestDate, AthensOffset);
        Assert.Contains("sunset", text);
        Assert.Contains("sunrise", text);
        Assert.Contains("5:15", text);
        Assert.Contains("7:41", text);

        settings.ScheduleTransition = ScheduleTransitionMode.Gradual;
        settings.TransitionMinutes = 30;
        var gradualText = AutoModeStatus.GetText(settings, TestDate, AthensOffset);
        Assert.Contains("Fades to 25% over 30 min at sunset", gradualText);
    }

    [Fact]
    public void GetText_ForSolarScheduleWithoutCoordinates_ShowsFallbackHint()
    {
        var settings = new Settings
        {
            AutoBrightnessMode = AutoBrightnessMode.Schedule,
            ScheduleTiming = ScheduleTimingMode.Solar,
        };

        var text = AutoModeStatus.GetText(settings, TestDate, AthensOffset);
        Assert.Contains("Set your location in Settings", text);
    }

    [Fact]
    public void GetText_ForAmbientMode_MentionsLightSensorAndWebcam()
    {
        var settings = new Settings { AutoBrightnessMode = AutoBrightnessMode.Ambient };
        var text = AutoModeStatus.GetText(settings, TestDate, AthensOffset);
        Assert.Contains("light sensor or webcam", text);
        Assert.Contains("30 seconds", text);
        Assert.Contains("warmth", text);
        Assert.Contains("contrast", text);
        Assert.DoesNotContain("Room lamp follows ambient light", text);

        settings.RoomLightingEnabled = true;
        settings.RoomLightingFollowAmbient = true;
        var withLamp = AutoModeStatus.GetText(settings, TestDate, AthensOffset);
        Assert.Contains("Room lamp follows ambient light", withLamp);
    }
}
