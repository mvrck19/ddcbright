using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;

namespace DdcBright.UiTests;

/// <summary>
/// Drives the real Settings window via FlaUI/UI Automation, launched through
/// `ddcbright.exe --ui-test-settings` (an isolated in-memory Settings object
/// -- never touches the real settings.json). Covers the exact mode-switching
/// behavior that turned out brittle to poke by hand with raw UI Automation.
///
/// Note: AmbientCard/TransitionCard (plain XAML &lt;Border&gt; elements) never
/// get a WPF automation peer at all -- Border doesn't override
/// OnCreateAutomationPeer(), so it's invisible to UI Automation regardless of
/// Visibility. Assertions below check a real Control inside each card
/// instead (e.g. AmbientCameraSelector, TransitionInstantBtn).
/// </summary>
public class SettingsWindowTests
{
    [Fact]
    public void SwitchingToAmbientMode_ShowsCameraCard()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        var ambientBtn = window.FindFirstDescendant(cf => cf.ByAutomationId("AutoAmbientBtn"))!;
        app.ClickUntil(ambientBtn,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientCameraSelector")) is not null);

        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientTestButton")));
        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientMaxBrightnessUp")));
        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientBiasDown")));

        var ambientWarmthToggle = window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientColorTempToggle"));
        Assert.NotNull(ambientWarmthToggle);
        Assert.Equal(ToggleState.On, ambientWarmthToggle!.Patterns.Toggle.Pattern.ToggleState.Value);
    }

    [Fact]
    public void SwitchingToScheduleMode_ShowsTransitionCard()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        var scheduleBtn = window.FindFirstDescendant(cf => cf.ByAutomationId("AutoScheduleBtn"))!;
        app.ClickUntil(scheduleBtn,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("TransitionInstantBtn")) is not null);

        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("TransitionGradualBtn")));
    }

    [Fact]
    public void ClickingTestNow_UpdatesResultText()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        var ambientBtn = window.FindFirstDescendant(cf => cf.ByAutomationId("AutoAmbientBtn"))!;
        app.ClickUntil(ambientBtn,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientTestButton")) is not null);

        var testButton = window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientTestButton"))!;
        var resultElement = window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientTestResultText"))!;

        // AmbientTestButton_Click sets the text to "Testing…" synchronously,
        // before the (slow, up to 8s) capture even starts -- a fast, cheap
        // signal that the click itself landed, independent of how long the
        // real capture then takes to settle.
        app.ClickUntil(testButton, () => !string.IsNullOrEmpty(resultElement.Name));

        // The sensor's own capture timeout is 8s -- give it comfortable room
        // for the result text to settle past the "Testing…" placeholder.
        Retry.WhileTrue(() => string.IsNullOrEmpty(resultElement.Name) || resultElement.Name == "Testing…",
            TimeSpan.FromSeconds(15));

        Assert.False(string.IsNullOrEmpty(resultElement.Name));
        Assert.NotEqual("Testing…", resultElement.Name);
    }

    [Fact]
    public void ClickingAlreadySelectedSegment_StaysChecked()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        // Off is the default in a fresh in-memory Settings -- click it again
        // and confirm SegmentedControlHelper's "keep it checked" branch holds,
        // rather than a plain ToggleButton's default click-to-uncheck behavior.
        var offBtn = window.FindFirstDescendant(cf => cf.ByAutomationId("AutoOffBtn"))!;
        Assert.Equal(ToggleState.On, offBtn.Patterns.Toggle.Pattern.ToggleState.Value);

        app.ClickUntil(offBtn, () => offBtn.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On);

        Assert.Equal(ToggleState.On, offBtn.Patterns.Toggle.Pattern.ToggleState.Value);
    }

    [Fact]
    public void SwitchingToSolarSchedule_ShowsLocationInputs()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        var scheduleBtn = window.FindFirstDescendant(cf => cf.ByAutomationId("AutoScheduleBtn"))!;
        app.ClickUntil(scheduleBtn,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("ScheduleTimingSolarBtn")) is not null);

        var solarBtn = window.FindFirstDescendant(cf => cf.ByAutomationId("ScheduleTimingSolarBtn"))!;
        app.ClickUntil(solarBtn,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("SolarLatBox")) is not null);

        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("SolarLonBox")));
        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("SolarDetectButton")));
    }

    [Fact]
    public void EnablingHotkeys_ShowsShortcutButtons()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        var toggle = window.FindFirstDescendant(cf => cf.ByAutomationId("HotkeysEnabledToggle"))!;
        app.ClickUntil(toggle,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("HotkeyUpButton")) is not null);

        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("HotkeyDownButton")));
        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("HotkeyToggleAutoButton")));
    }

    [Fact]
    public void AddingAppRule_AppearsInRulesList()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        var processBox = window.FindFirstDescendant(cf => cf.ByAutomationId("AppRuleProcessBox"))!;
        ScrollIntoViewport(window, processBox);
        processBox.Focus();
        processBox.AsTextBox().Text = "photoshop";

        var addBtn = window.FindFirstDescendant(cf => cf.ByAutomationId("AppRuleAddButton"))!;
        ScrollIntoViewport(window, addBtn);
        app.ClickUntil(addBtn,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("RemoveAppRule_photoshop")) is not null);

        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("RemoveAppRule_photoshop")));
    }

    [Fact]
    public void EnablingRoomLighting_ShowsProviderAndConfigControls()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        var toggle = window.FindFirstDescendant(cf => cf.ByAutomationId("RoomLightingEnabledToggle"))!;
        ScrollIntoViewport(window, toggle);

        try
        {
            app.ClickUntil(toggle,
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("RoomProviderTapoBtn")) is not null);
        }
        catch (TimeoutException ex)
        {
            var scrollViewer = window.FindFirstDescendant(cf => cf.ByAutomationId("SettingsScrollViewer"));
            var scrollInfo = scrollViewer is not null && scrollViewer.Patterns.Scroll.IsSupported
                ? $"rect={scrollViewer.BoundingRectangle}, scrollable={scrollViewer.Patterns.Scroll.Pattern.VerticallyScrollable.Value}, pct={scrollViewer.Patterns.Scroll.Pattern.VerticalScrollPercent.Value}"
                : "missing";
            var toggleState = toggle.Patterns.Toggle.IsSupported
                ? toggle.Patterns.Toggle.Pattern.ToggleState.Value.ToString()
                : "unsupported";
            throw new TimeoutException(
                $"{ex.Message} [window={window.BoundingRectangle}; toggle={toggle.BoundingRectangle}, state={toggleState}; scrollViewer=({scrollInfo})]",
                ex);
        }

        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("TapoHostBox")));
        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("RoomLightingTestButton")));

        var haBtn = window.FindFirstDescendant(cf => cf.ByAutomationId("RoomProviderHaBtn"))!;
        ScrollIntoViewport(window, haBtn);

        app.ClickUntil(haBtn,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("HaEntityBox")) is not null);

        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("HaEntityBox")));
    }

    [Fact]
    public void EnablingRoomLightingFollowAmbient_ShowsAmbientLampControls()
    {
        using var app = DdcBrightApp.Launch("--ui-test-settings");
        var window = app.MainWindow;

        var toggle = window.FindFirstDescendant(cf => cf.ByAutomationId("RoomLightingEnabledToggle"))!;
        ScrollIntoViewport(window, toggle);
        app.ClickUntil(toggle,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("RoomLightingAmbientToggle")) is not null);

        var ambientToggle = window.FindFirstDescendant(cf => cf.ByAutomationId("RoomLightingAmbientToggle"))!;
        ScrollIntoViewport(window, ambientToggle);
        Assert.Equal(ToggleState.On, ambientToggle.Patterns.Toggle.Pattern.ToggleState.Value);
        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientDarkLampUp")));
        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientLampThresholdUp")));

        app.ClickUntil(ambientToggle,
            () => window.FindFirstDescendant(cf => cf.ByAutomationId("AmbientDarkLampUp")) is null);
        Assert.Equal(ToggleState.Off, ambientToggle.Patterns.Toggle.Pattern.ToggleState.Value);
    }

    [Fact]
    public void FullStartupWithSettings_InitializesAppAndShowsSettingsWindow()
    {
        using var app = DdcBrightApp.Launch("--settings");
        var window = app.MainWindow;

        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("AutoOffBtn")));
        Assert.NotNull(window.FindFirstDescendant(cf => cf.ByAutomationId("RoomLightingEnabledToggle")));
    }

    private static void ScrollIntoViewport(Window window, AutomationElement element)
    {
        var scrollViewer = window.FindFirstDescendant(cf => cf.ByAutomationId("SettingsScrollViewer"));
        if (scrollViewer is null || !scrollViewer.Patterns.Scroll.IsSupported)
            return;

        var scroll = scrollViewer.Patterns.Scroll.Pattern;
        if (!scroll.VerticallyScrollable.Value)
            return;

        var initialElemRect = element.BoundingRectangle;
        var initialViewRect = scrollViewer.BoundingRectangle;
        if (initialElemRect.Top >= initialViewRect.Top && initialElemRect.Bottom <= initialViewRect.Bottom)
            return;

        for (var i = 0; i < 30; i++)
        {
            var elemRect = element.BoundingRectangle;
            var viewRect = scrollViewer.BoundingRectangle;
            if (elemRect.Top >= viewRect.Top && elemRect.Bottom <= viewRect.Bottom)
                return;

            var direction = elemRect.Top < viewRect.Top ? ScrollAmount.SmallDecrement : ScrollAmount.SmallIncrement;
            scroll.Scroll(ScrollAmount.NoAmount, direction);
            Thread.Sleep(50);
        }
    }
}
