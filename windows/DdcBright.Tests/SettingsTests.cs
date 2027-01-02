namespace DdcBright.Tests;

public class SettingsTests
{
    // The path-parameterized Load(path)/Save(path) overloads are internal,
    // reached via InternalsVisibleTo.

    [Fact]
    public void SaveThenLoad_RoundTripsEveryField()
    {
        var path = Path.GetTempFileName();
        try
        {
            var original = new Settings
            {
                Theme = ThemePreference.Dark,
                AutoBrightnessMode = AutoBrightnessMode.Schedule,
                ScheduleTiming = ScheduleTimingMode.Solar,
                DayTime = new TimeOnly(6, 30),
                NightTime = new TimeOnly(21, 15),
                SolarLatitude = 37.98,
                SolarLongitude = 23.73,
                DayBrightness = 90,
                NightBrightness = 15,
                AmbientCameraId = "cam-123",
                AmbientCalibration = [new(12, 0), new(60, 50)],
                AmbientMaxBrightness = 65,
                AmbientBrightnessBias = -10,
                AmbientAdjustColorTemp = false,
                MonitorBrightnessOffsets = new Dictionary<string, int>
                {
                    ["mon-a"] = 10,
                    ["mon-b"] = -15,
                },
                HotkeysEnabled = true,
                BrightnessUpHotkey = "Ctrl+Shift+Up",
                BrightnessDownHotkey = "Ctrl+Shift+Down",
                ToggleAutoModeHotkey = "Ctrl+Shift+A",
                AllowSubZeroDimming = true,
                PreferHardwareColorTemp = false,
                AutoAdjustContrast = false,
                ScheduleAdjustColorTemp = false,
                DayColorTempKelvin = 6200,
                NightColorTempKelvin = 3400,
                ManualColorTempKelvin = 4200,
                ActiveSceneId = "reading",
                PauseInFullscreen = true,
                AppRules =
                [
                    new AppLightingRule("photoshop", AppRuleAction.PauseColorAndDim),
                    new AppLightingRule("vlc", AppRuleAction.ApplyScene, "cinema"),
                ],
                SyncMonitors = true,
                ScheduleTransition = ScheduleTransitionMode.Gradual,
                TransitionMinutes = 45,
                LaunchAtStartup = false,
                RoomLightingEnabled = true,
                RoomLightingProvider = RoomLightingProvider.HomeAssistant,
                TapoHost = "192.168.1.50",
                TapoEmail = "user@example.com",
                TapoPasswordProtected = "dpapi:tapo-secret",
                HomeAssistantUrl = "http://homeassistant.local:8123",
                HomeAssistantTokenProtected = "dpapi:ha-token",
                HomeAssistantEntityId = "light.desk_lamp",
                HomeAssistantLuxEntityId = "sensor.desk_lux",
                WledHost = "192.168.1.60",
                RoomLightingApplyWithScenes = false,
                RoomLightingFollowSchedule = false,
                DayLampBrightness = 15,
                NightLampBrightness = 40,
                RoomLightingFollowAmbient = false,
                AmbientLampThresholdPercent = 45,
                AmbientLampBrightBrightness = 10,
                AmbientLampDarkBrightness = 55,
                LocalApiEnabled = true,
                LocalApiPort = 18500,
                AutomationDefaultsVersion = Settings.CurrentAutomationDefaultsVersion,
            };

            original.Save(path);
            var loaded = Settings.Load(path);

            Assert.Equal(original.Theme, loaded.Theme);
            Assert.Equal(original.AutoBrightnessMode, loaded.AutoBrightnessMode);
            Assert.Equal(original.ScheduleTiming, loaded.ScheduleTiming);
            Assert.Equal(original.DayTime, loaded.DayTime);
            Assert.Equal(original.NightTime, loaded.NightTime);
            Assert.Equal(original.SolarLatitude, loaded.SolarLatitude);
            Assert.Equal(original.SolarLongitude, loaded.SolarLongitude);
            Assert.Equal(original.DayBrightness, loaded.DayBrightness);
            Assert.Equal(original.NightBrightness, loaded.NightBrightness);
            Assert.Equal(original.AmbientCameraId, loaded.AmbientCameraId);
            Assert.Equal(original.AmbientCalibration, loaded.AmbientCalibration);
            Assert.Equal(original.AmbientMaxBrightness, loaded.AmbientMaxBrightness);
            Assert.Equal(original.AmbientBrightnessBias, loaded.AmbientBrightnessBias);
            Assert.Equal(original.AmbientAdjustColorTemp, loaded.AmbientAdjustColorTemp);
            Assert.Equal(original.MonitorBrightnessOffsets, loaded.MonitorBrightnessOffsets);
            Assert.Equal(original.HotkeysEnabled, loaded.HotkeysEnabled);
            Assert.Equal(original.BrightnessUpHotkey, loaded.BrightnessUpHotkey);
            Assert.Equal(original.BrightnessDownHotkey, loaded.BrightnessDownHotkey);
            Assert.Equal(original.ToggleAutoModeHotkey, loaded.ToggleAutoModeHotkey);
            Assert.Equal(original.AllowSubZeroDimming, loaded.AllowSubZeroDimming);
            Assert.Equal(original.PreferHardwareColorTemp, loaded.PreferHardwareColorTemp);
            Assert.Equal(original.AutoAdjustContrast, loaded.AutoAdjustContrast);
            Assert.Equal(original.ScheduleAdjustColorTemp, loaded.ScheduleAdjustColorTemp);
            Assert.Equal(original.DayColorTempKelvin, loaded.DayColorTempKelvin);
            Assert.Equal(original.NightColorTempKelvin, loaded.NightColorTempKelvin);
            Assert.Equal(original.ManualColorTempKelvin, loaded.ManualColorTempKelvin);
            Assert.Equal(original.ActiveSceneId, loaded.ActiveSceneId);
            Assert.Equal(original.PauseInFullscreen, loaded.PauseInFullscreen);
            Assert.Equal(original.AppRules, loaded.AppRules);
            Assert.Equal(original.SyncMonitors, loaded.SyncMonitors);
            Assert.Equal(original.ScheduleTransition, loaded.ScheduleTransition);
            Assert.Equal(original.TransitionMinutes, loaded.TransitionMinutes);
            Assert.Equal(original.LaunchAtStartup, loaded.LaunchAtStartup);
            Assert.Equal(original.RoomLightingEnabled, loaded.RoomLightingEnabled);
            Assert.Equal(original.RoomLightingProvider, loaded.RoomLightingProvider);
            Assert.Equal(original.TapoHost, loaded.TapoHost);
            Assert.Equal(original.TapoEmail, loaded.TapoEmail);
            Assert.Equal(original.TapoPasswordProtected, loaded.TapoPasswordProtected);
            Assert.Equal(original.HomeAssistantUrl, loaded.HomeAssistantUrl);
            Assert.Equal(original.HomeAssistantTokenProtected, loaded.HomeAssistantTokenProtected);
            Assert.Equal(original.HomeAssistantEntityId, loaded.HomeAssistantEntityId);
            Assert.Equal(original.HomeAssistantLuxEntityId, loaded.HomeAssistantLuxEntityId);
            Assert.Equal(original.WledHost, loaded.WledHost);
            Assert.Equal(original.RoomLightingApplyWithScenes, loaded.RoomLightingApplyWithScenes);
            Assert.Equal(original.RoomLightingFollowSchedule, loaded.RoomLightingFollowSchedule);
            Assert.Equal(original.DayLampBrightness, loaded.DayLampBrightness);
            Assert.Equal(original.NightLampBrightness, loaded.NightLampBrightness);
            Assert.Equal(original.RoomLightingFollowAmbient, loaded.RoomLightingFollowAmbient);
            Assert.Equal(original.AmbientLampThresholdPercent, loaded.AmbientLampThresholdPercent);
            Assert.Equal(original.AmbientLampBrightBrightness, loaded.AmbientLampBrightBrightness);
            Assert.Equal(original.AmbientLampDarkBrightness, loaded.AmbientLampDarkBrightness);
            Assert.Equal(original.LocalApiEnabled, loaded.LocalApiEnabled);
            Assert.Equal(original.LocalApiPort, loaded.LocalApiPort);
            Assert.Equal(original.AutomationDefaultsVersion, loaded.AutomationDefaultsVersion);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MonitorOffsets_ClampAndRemoveZeroEntries()
    {
        var settings = new Settings();

        settings.SetMonitorOffset("mon-1", 80);
        Assert.Equal(Settings.MaxMonitorOffset, settings.GetMonitorOffset("mon-1"));

        settings.SetMonitorOffset("mon-1", -80);
        Assert.Equal(Settings.MinMonitorOffset, settings.GetMonitorOffset("mon-1"));

        settings.SetMonitorOffset("mon-1", 0);
        Assert.Equal(0, settings.GetMonitorOffset("mon-1"));
        Assert.DoesNotContain("mon-1", settings.MonitorBrightnessOffsets.Keys);
    }

    [Theory]
    [InlineData(50, 10, 60)]
    [InlineData(95, 20, 100)]
    [InlineData(5, -20, 0)]
    [InlineData(50, 80, 100)]
    [InlineData(50, -80, 0)]
    public void ApplyMonitorOffset_ClampsResultToZeroToOneHundred(int baseBrightness, int offset, int expected)
    {
        Assert.Equal(expected, Settings.ApplyMonitorOffset(baseBrightness, offset));
    }

    [Fact]
    public void GetEffectiveBrightness_UsesStoredOffsetAndRespectsSubZeroFlag()
    {
        var settings = new Settings();
        settings.SetMonitorOffset("mon-a", -15);
        Assert.Equal(65, settings.GetEffectiveBrightness("mon-a", 80));
        Assert.Equal(80, settings.GetEffectiveBrightness("mon-unknown", 80));
        Assert.Equal(0, settings.GetEffectiveBrightness("mon-a", 5, allowSubZero: false));
        Assert.Equal(-10, settings.GetEffectiveBrightness("mon-a", 5, allowSubZero: true));
        Assert.Equal(-50, settings.GetEffectiveBrightness("mon-a", -45, allowSubZero: true));
    }

    [Fact]
    public void Load_ReturnsDefaults_WhenFileDoesNotExist()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ddcbright-settings-test-{Guid.NewGuid()}.json");

        var loaded = Settings.Load(path);

        Assert.Equal(new Settings().AutoBrightnessMode, loaded.AutoBrightnessMode);
    }

    [Fact]
    public void Load_ReturnsDefaults_WhenFileIsCorrupt()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{ not valid json ");

            var loaded = Settings.Load(path);

            Assert.Equal(new Settings().AutoBrightnessMode, loaded.AutoBrightnessMode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Save_OverwritesExistingFileWithoutLeavingTempFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ddcbright-settings-atomic-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "settings.json");
        try
        {
            new Settings { DayBrightness = 75 }.Save(path);
            new Settings { DayBrightness = 42 }.Save(path);

            Assert.Equal(42, Settings.Load(path).DayBrightness);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_UpgradesLegacySettingsWithoutAutomationDefaultsVersion()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {
                  "PreferHardwareColorTemp": false,
                  "ScheduleAdjustColorTemp": false,
                  "RoomLightingFollowSchedule": false,
                  "RoomLightingFollowAmbient": false
                }
                """);

            var upgraded = Settings.Load(path);
            Assert.Equal(Settings.CurrentAutomationDefaultsVersion, upgraded.AutomationDefaultsVersion);
            Assert.True(upgraded.PreferHardwareColorTemp);
            Assert.True(upgraded.ScheduleAdjustColorTemp);
            Assert.True(upgraded.AmbientAdjustColorTemp);
            Assert.True(upgraded.AutoAdjustContrast);
            Assert.True(upgraded.RoomLightingFollowSchedule);
            Assert.True(upgraded.RoomLightingFollowAmbient);

            upgraded.PreferHardwareColorTemp = false;
            upgraded.AmbientAdjustColorTemp = false;
            upgraded.Save(path);

            var reloaded = Settings.Load(path);
            Assert.False(reloaded.PreferHardwareColorTemp);
            Assert.False(reloaded.AmbientAdjustColorTemp);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
