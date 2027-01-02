using System.IO;
using System.Text.Json;

namespace DdcBright;

public enum ThemePreference { System, Light, Dark }

public enum AutoBrightnessMode { Off, Schedule, Ambient }

public enum ScheduleTransitionMode { Instant, Gradual }

public enum ScheduleTimingMode { Fixed, Solar }

public class Settings
{
    internal const int MinMonitorOffset = -50;
    internal const int MaxMonitorOffset = 50;
    internal const int CurrentAutomationDefaultsVersion = 1;

    public ThemePreference Theme { get; set; } = ThemePreference.System;

    public AutoBrightnessMode AutoBrightnessMode { get; set; } = AutoBrightnessMode.Off;
    public ScheduleTimingMode ScheduleTiming { get; set; } = ScheduleTimingMode.Fixed;
    public TimeOnly DayTime { get; set; } = new(8, 0);
    public TimeOnly NightTime { get; set; } = new(20, 0);
    public double? SolarLatitude { get; set; }
    public double? SolarLongitude { get; set; }
    public int DayBrightness { get; set; } = 80;
    public int NightBrightness { get; set; } = 30;

    public string? AmbientCameraId { get; set; } // null = system default camera
    public List<AmbientCalibrationPoint> AmbientCalibration { get; set; } = [];
    public int AmbientMaxBrightness { get; set; } = AmbientLightSensor.DefaultMaxBrightness;
    public int AmbientBrightnessBias { get; set; } = 0;
    public bool AmbientAdjustColorTemp { get; set; } = true;

    public Dictionary<string, int> MonitorBrightnessOffsets { get; set; } = [];

    public bool HotkeysEnabled { get; set; } = false;
    public string BrightnessUpHotkey { get; set; } = "Ctrl+Alt+Up";
    public string BrightnessDownHotkey { get; set; } = "Ctrl+Alt+Down";
    public string ToggleAutoModeHotkey { get; set; } = "Ctrl+Alt+A";

    public bool AllowSubZeroDimming { get; set; } = false;
    public bool PreferHardwareColorTemp { get; set; } = true;
    public bool AutoAdjustContrast { get; set; } = true;
    public bool ScheduleAdjustColorTemp { get; set; } = true;
    public int DayColorTempKelvin { get; set; } = DisplayGamma.NeutralColorTempKelvin;
    public int NightColorTempKelvin { get; set; } = 3800;
    public int ManualColorTempKelvin { get; set; } = DisplayGamma.NeutralColorTempKelvin;
    public string? ActiveSceneId { get; set; }
    public bool PauseInFullscreen { get; set; } = false;
    public List<AppLightingRule> AppRules { get; set; } = [];

    public bool SyncMonitors { get; set; } = false;
    public bool LaunchAtStartup { get; set; } = true;
    public ScheduleTransitionMode ScheduleTransition { get; set; } = ScheduleTransitionMode.Instant;
    public int TransitionMinutes { get; set; } = 30;

    public bool RoomLightingEnabled { get; set; } = false;
    public RoomLightingProvider RoomLightingProvider { get; set; } = RoomLightingProvider.Tapo;
    public string TapoHost { get; set; } = string.Empty;
    public string TapoEmail { get; set; } = string.Empty;
    public string TapoPasswordProtected { get; set; } = string.Empty;
    public string HomeAssistantUrl { get; set; } = string.Empty;
    public string HomeAssistantTokenProtected { get; set; } = string.Empty;
    public string HomeAssistantEntityId { get; set; } = string.Empty;
    public string HomeAssistantLuxEntityId { get; set; } = string.Empty;
    public string WledHost { get; set; } = string.Empty;
    public bool RoomLightingApplyWithScenes { get; set; } = true;
    public bool RoomLightingFollowSchedule { get; set; } = true;
    public int DayLampBrightness { get; set; } = 0;
    public int NightLampBrightness { get; set; } = 30;
    public bool RoomLightingFollowAmbient { get; set; } = true;
    public int AmbientLampThresholdPercent { get; set; } = AmbientLampEvaluator.DefaultDarkThresholdPercent;
    public int AmbientLampBrightBrightness { get; set; } = AmbientLampEvaluator.DefaultBrightLampBrightness;
    public int AmbientLampDarkBrightness { get; set; } = AmbientLampEvaluator.DefaultDarkLampBrightness;
    public bool LocalApiEnabled { get; set; } = false;
    public int LocalApiPort { get; set; } = LocalApiServer.DefaultPort;
    public int? AutomationDefaultsVersion { get; set; }

    internal void ApplyAutomationDefaults()
    {
        PreferHardwareColorTemp = true;
        ScheduleAdjustColorTemp = true;
        AmbientAdjustColorTemp = true;
        AutoAdjustContrast = true;
        RoomLightingFollowSchedule = true;
        RoomLightingFollowAmbient = true;
        AutomationDefaultsVersion = CurrentAutomationDefaultsVersion;
    }

    internal string GetTapoPassword() => SecretProtector.Unprotect(TapoPasswordProtected);
    internal void SetTapoPassword(string plaintext) => TapoPasswordProtected = SecretProtector.Protect(plaintext);
    internal string GetHomeAssistantToken() => SecretProtector.Unprotect(HomeAssistantTokenProtected);
    internal void SetHomeAssistantToken(string plaintext) => HomeAssistantTokenProtected = SecretProtector.Protect(plaintext);

    internal int GetMonitorOffset(string deviceId) =>
        MonitorBrightnessOffsets.TryGetValue(deviceId, out var offset)
            ? Math.Clamp(offset, MinMonitorOffset, MaxMonitorOffset)
            : 0;

    internal void SetMonitorOffset(string deviceId, int offset)
    {
        var clamped = Math.Clamp(offset, MinMonitorOffset, MaxMonitorOffset);
        if (clamped == 0)
            MonitorBrightnessOffsets.Remove(deviceId);
        else
            MonitorBrightnessOffsets[deviceId] = clamped;
    }

    internal int GetEffectiveBrightness(string deviceId, int baseBrightness, bool allowSubZero = false) =>
        ApplyMonitorOffset(baseBrightness, GetMonitorOffset(deviceId), allowSubZero);

    internal static int ApplyMonitorOffset(int baseBrightness, int offset, bool allowSubZero = false)
    {
        var min = allowSubZero ? DimOverlayManager.MinSubZeroBrightness : 0;
        return Math.Clamp(baseBrightness + Math.Clamp(offset, MinMonitorOffset, MaxMonitorOffset), min, 100);
    }

    // DDCBRIGHT_SETTINGS_PATH lets DdcBright.UiTests point Save()/Load() at
    // an isolated file -- without it, every Settings instance (including a
    // throwaway one built for --ui-test-settings) writes to the same real
    // path, which corrupted a real settings.json the first time this was
    // tried by hand.
    private static readonly string FilePath = Environment.GetEnvironmentVariable("DDCBRIGHT_SETTINGS_PATH")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ddcbright",
            "settings.json");

    public static Settings Load() => Load(FilePath);

    // Path-parameterized so unit tests can exercise load/save without going
    // through the static, env-var-resolved-once FilePath -- DdcBright.Tests
    // runs many tests in one process, unlike DdcBright.UiTests which
    // launches a separate ddcbright.exe with the env var set before launch.
    internal static Settings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var settings = JsonSerializer.Deserialize<Settings>(json);
                if (settings is not null)
                {
                    if (settings.AutomationDefaultsVersion is null)
                        settings.ApplyAutomationDefaults();
                    return settings;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new Settings();
    }

    public void Save() => Save(FilePath);

    internal void Save(string path)
    {
        AutomationDefaultsVersion ??= CurrentAutomationDefaultsVersion;
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
