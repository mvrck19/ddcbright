namespace DdcBright.Tests;

public class LightingSceneTests
{
    [Theory]
    [InlineData("day", "Day", 85, 6500, 0)]
    [InlineData("READING", "Reading", 55, 4200, 70)]
    [InlineData("Night", "Night", 15, 3200, 25)]
    [InlineData("cinema", "Cinema", 45, 6500, 0)]
    public void FindById_MatchesBuiltInScenesCaseInsensitively(
        string id,
        string expectedName,
        int expectedBrightness,
        int expectedKelvin,
        int expectedLampBrightness)
    {
        var scene = LightingScenes.FindById(id);

        Assert.NotNull(scene);
        Assert.Equal(expectedName, scene.Name);
        Assert.Equal(expectedBrightness, scene.Brightness);
        Assert.Equal(expectedKelvin, scene.ColorTempKelvin);
        Assert.Equal(expectedLampBrightness, scene.DefaultLampBrightness);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonexistent")]
    public void FindById_ReturnsNull_ForUnknownId(string? id)
    {
        Assert.Null(LightingScenes.FindById(id));
    }

    [Theory]
    [InlineData("photoshop.exe", "photoshop")]
    [InlineData("  VLC.EXE  ", "VLC")]
    [InlineData("code", "code")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void NormalizeProcessName_StripsExeAndWhitespace(string? input, string expected)
    {
        Assert.Equal(expected, AppRuleEvaluator.NormalizeProcessName(input));
    }

    [Theory]
    [InlineData("Progman", true)]
    [InlineData("WorkerW", true)]
    [InlineData("Shell_TrayWnd", true)]
    [InlineData("shell_secondarytraywnd", true)]
    [InlineData("Chrome_WidgetWin_1", false)]
    [InlineData(null, false)]
    public void IsDesktopShellClass_IdentifiesWindowsShellSurfaces(string? className, bool expected)
    {
        Assert.Equal(expected, AppRuleEvaluator.IsDesktopShellClass(className));
    }

    [Fact]
    public void Evaluate_PrefersExplicitRuleOverFullscreenPause()
    {
        var rules = new List<AppLightingRule>
        {
            new("vlc", AppRuleAction.ApplyScene, "cinema"),
            new("photoshop.exe", AppRuleAction.PauseColorAndDim),
        };

        var vlcMatch = AppRuleEvaluator.Evaluate("vlc.exe", isFullscreen: true, pauseInFullscreen: true, rules);
        Assert.NotNull(vlcMatch);
        Assert.Equal(AppRuleAction.ApplyScene, vlcMatch.Action);
        Assert.Equal("cinema", vlcMatch.SceneId);

        var psMatch = AppRuleEvaluator.Evaluate("Photoshop", isFullscreen: false, pauseInFullscreen: false, rules);
        Assert.NotNull(psMatch);
        Assert.Equal(AppRuleAction.PauseColorAndDim, psMatch.Action);

        var fsMatch = AppRuleEvaluator.Evaluate("somegame", isFullscreen: true, pauseInFullscreen: true, rules);
        Assert.NotNull(fsMatch);
        Assert.Equal(AppRuleAction.PauseColorAndDim, fsMatch.Action);

        Assert.Null(AppRuleEvaluator.Evaluate("notepad", isFullscreen: false, pauseInFullscreen: true, rules));
    }
}
