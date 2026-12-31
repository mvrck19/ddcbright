namespace DdcBright.Tests;

public class HotkeyGestureTests
{
    [Theory]
    [InlineData("Ctrl+Alt+Up", "Ctrl+Alt+Up")]
    [InlineData("ctrl + alt + pageup", "Ctrl+Alt+PageUp")]
    [InlineData("Win+Shift+f12", "Shift+Win+F12")]
    [InlineData("Control+Alt+Shift+Win+a", "Ctrl+Alt+Shift+Win+A")]
    public void TryParseAndFormat_RoundTripsInCanonicalOrder(string input, string expectedFormatted)
    {
        var ok = HotkeyGesture.TryParse(input, out var gesture);

        Assert.True(ok);
        Assert.Equal(expectedFormatted, gesture.Format());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Up")]
    [InlineData("A")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+Alt+UnknownKey")]
    [InlineData("Ctrl+A+B")]
    public void TryParse_RejectsInvalidOrModifierlessBindings(string? input)
    {
        Assert.False(HotkeyGesture.TryParse(input, out _));
    }

    [Theory]
    [InlineData(AutoBrightnessMode.Schedule, AutoBrightnessMode.Ambient, AutoBrightnessMode.Off)]
    [InlineData(AutoBrightnessMode.Ambient, AutoBrightnessMode.Schedule, AutoBrightnessMode.Off)]
    [InlineData(AutoBrightnessMode.Off, AutoBrightnessMode.Ambient, AutoBrightnessMode.Ambient)]
    [InlineData(AutoBrightnessMode.Off, AutoBrightnessMode.Schedule, AutoBrightnessMode.Schedule)]
    [InlineData(AutoBrightnessMode.Off, AutoBrightnessMode.Off, AutoBrightnessMode.Schedule)]
    public void GetNextToggledAutoMode_RestoresLastActiveModeOrTurnsOff(
        AutoBrightnessMode current,
        AutoBrightnessMode lastActive,
        AutoBrightnessMode expected)
    {
        Assert.Equal(expected, App.GetNextToggledAutoMode(current, lastActive));
    }
}
