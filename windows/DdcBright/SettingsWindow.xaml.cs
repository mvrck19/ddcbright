using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace DdcBright;

public partial class SettingsWindow : FluentWindow
{
    private readonly Settings _settings;
    private bool _suppressEvents;
    private List<(string Id, string Name)>? _cameras;
    private HotkeyAction? _recordingHotkey;

    public SettingsWindow(Settings settings)
    {
        _settings = settings;
        InitializeComponent();
        ApplicationThemeManager.Apply(this);

        SegmentedControlHelper.SetSelected(ThemeButtons, (int)_settings.Theme);
        SegmentedControlHelper.WireExclusive(ThemeButtons, i =>
        {
            _settings.Theme = (ThemePreference)i;
            _settings.Save();
            App.ApplyTheme(_settings.Theme);

            // ApplyTheme swaps the global resource dictionaries, so DynamicResource-
            // bound content updates everywhere immediately -- but re-calling
            // ApplicationThemeManager.Apply(window) on an already-initialized
            // window only re-swaps resources again, it doesn't re-trigger the
            // native Mica material, which is what actually left this window
            // with re-themed content sitting on a backdrop tinted for the old
            // theme. WindowBackgroundManager.UpdateBackground is WPF-UI's own
            // explicit "re-apply the backdrop effect" call for that case.
            ApplicationThemeManager.Apply(this);
            WindowBackgroundManager.UpdateBackground(this, ApplicationThemeManager.GetAppTheme(), WindowBackdropType.Mica);
        });

        LaunchAtStartupToggle.IsChecked = _settings.LaunchAtStartup;

        SegmentedControlHelper.WireExclusive(ModeButtons, i =>
        {
            _settings.AutoBrightnessMode = (AutoBrightnessMode)i;
            _settings.Save();
            ((App)System.Windows.Application.Current).ApplyAutoBrightnessMode();
            RefreshAutoModeUi();
        });

        SegmentedControlHelper.WireExclusive(ScheduleTimingButtons, i =>
        {
            _settings.ScheduleTiming = (ScheduleTimingMode)i;
            _settings.Save();
            RefreshAutoModeUi();
            NotifyScheduleChangedIfActive(forceReapply: true);
        });

        SegmentedControlHelper.WireExclusive(TransitionButtons, i =>
        {
            _settings.ScheduleTransition = (ScheduleTransitionMode)i;
            _settings.Save();
            RefreshAutoModeUi();
            NotifyScheduleChangedIfActive();
        });

        SolarLatBox.Text = _settings.SolarLatitude?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty;
        SolarLonBox.Text = _settings.SolarLongitude?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty;

        HotkeysEnabledToggle.IsChecked = _settings.HotkeysEnabled;

        AppRuleActionSelector.Items.Add("Pause warmth & dim");
        foreach (var scene in LightingScenes.BuiltIn)
            AppRuleActionSelector.Items.Add(scene.Name);
        AppRuleActionSelector.SelectedIndex = 0;

        SegmentedControlHelper.WireExclusive(RoomProviderButtons, i =>
        {
            _settings.RoomLightingProvider = (RoomLightingProvider)i;
            _settings.Save();
            RoomLightingStatusText.Text = string.Empty;
            RefreshRoomLightingUi();
            ((App)System.Windows.Application.Current).OnRoomLightingSettingsChanged();
        });

        LoadRoomLightingFields();

        RefreshAutoModeUi();
        RefreshHotkeysUi();
        RefreshEyeComfortUi();
        RefreshRoomLightingUi();
        RebuildAppRulesUi();
        RebuildMonitorOffsetsUi();
    }

    private void LaunchAtStartupToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.LaunchAtStartup = LaunchAtStartupToggle.IsChecked == true;
        _settings.Save();
        if (_settings.LaunchAtStartup) Autostart.Register(); else Autostart.Unregister();
    }

    private ToggleButton[] ThemeButtons => [ThemeSystemBtn, ThemeLightBtn, ThemeDarkBtn];
    private ToggleButton[] ModeButtons => [AutoOffBtn, AutoScheduleBtn, AutoAmbientBtn];
    private ToggleButton[] ScheduleTimingButtons => [ScheduleTimingFixedBtn, ScheduleTimingSolarBtn];
    private ToggleButton[] TransitionButtons => [TransitionInstantBtn, TransitionGradualBtn];
    private ToggleButton[] RoomProviderButtons => [RoomProviderTapoBtn, RoomProviderHaBtn, RoomProviderWledBtn];

    // SettingsWindow is a long-lived, lazily-reused window (App.ShowSettings)
    // that can stay open while the flyout changes AutoBrightnessMode --
    // refresh on reactivation so the two windows stay in sync.
    private void SettingsWindow_Activated(object sender, EventArgs e)
    {
        RefreshAutoModeUi();
        RefreshHotkeysUi();
        RefreshEyeComfortUi();
        RefreshRoomLightingUi();
        RebuildAppRulesUi();
        RebuildMonitorOffsetsUi();
    }

    private void SettingsWindow_Closed(object sender, EventArgs e)
    {
        if (_recordingHotkey is not null)
        {
            _recordingHotkey = null;
            _ = ((App)System.Windows.Application.Current).ApplyHotkeys();
        }
    }

    private void RefreshAutoModeUi()
    {
        SegmentedControlHelper.SetSelected(ModeButtons, (int)_settings.AutoBrightnessMode);
        SegmentedControlHelper.SetSelected(ScheduleTimingButtons, (int)_settings.ScheduleTiming);
        SegmentedControlHelper.SetSelected(TransitionButtons, (int)_settings.ScheduleTransition);

        var isSchedule = _settings.AutoBrightnessMode == AutoBrightnessMode.Schedule;
        var isAmbient = _settings.AutoBrightnessMode == AutoBrightnessMode.Ambient;
        var isSolar = _settings.ScheduleTiming == ScheduleTimingMode.Solar;
        var isGradual = _settings.ScheduleTransition == ScheduleTransitionMode.Gradual;

        TransitionCard.Visibility = isSchedule ? Visibility.Visible : Visibility.Collapsed;
        ScheduleCardsRow.Visibility = isSchedule ? Visibility.Visible : Visibility.Collapsed;
        SolarLocationPanel.Visibility = isSchedule && isSolar ? Visibility.Visible : Visibility.Collapsed;
        FadeDurationRow.Visibility = isSchedule && isGradual ? Visibility.Visible : Visibility.Collapsed;
        ScheduleColorTempToggle.IsChecked = _settings.ScheduleAdjustColorTemp;
        NightColorTempRow.Visibility = isSchedule && _settings.ScheduleAdjustColorTemp ? Visibility.Visible : Visibility.Collapsed;
        AmbientColorTempToggle.IsChecked = _settings.AmbientAdjustColorTemp;
        AmbientCard.Visibility = isAmbient ? Visibility.Visible : Visibility.Collapsed;

        var stepperVisibility = isSolar ? Visibility.Collapsed : Visibility.Visible;
        DayTimeDown.Visibility = stepperVisibility;
        DayTimeUp.Visibility = stepperVisibility;
        NightTimeDown.Visibility = stepperVisibility;
        NightTimeUp.Visibility = stepperVisibility;
        DayStartsAtHeader.Text = isSolar ? "Sunrise" : "Starts at";
        NightStartsAtHeader.Text = isSolar ? "Sunset" : "Starts at";

        if (isAmbient && _cameras is null)
            _ = PopulateCameraListAsync();

        RefreshScheduleFields();
    }

    private async Task PopulateCameraListAsync()
    {
        _cameras = await AmbientLightSensor.GetAvailableCamerasAsync();

        _suppressEvents = true;
        AmbientCameraSelector.Items.Clear();
        AmbientCameraSelector.Items.Add("System default");
        foreach (var camera in _cameras)
            AmbientCameraSelector.Items.Add(camera.Name);

        var selectedIndex = string.IsNullOrEmpty(_settings.AmbientCameraId)
            ? 0
            : _cameras.FindIndex(c => c.Id == _settings.AmbientCameraId) + 1;
        AmbientCameraSelector.SelectedIndex = selectedIndex < 0 ? 0 : selectedIndex;
        _suppressEvents = false;
    }

    private void AmbientCameraSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || _cameras is null) return;

        var index = AmbientCameraSelector.SelectedIndex;
        _settings.AmbientCameraId = index <= 0 ? null : _cameras[index - 1].Id;
        _settings.Save();
        AmbientTestResultText.Text = string.Empty;
    }

    private async void AmbientTestButton_Click(object sender, RoutedEventArgs e)
    {
        AmbientTestButton.IsEnabled = false;
        AmbientTestResultText.Text = "Testing…";

        var app = (App)System.Windows.Application.Current;
        Func<CancellationToken, Task<float?>>? luxReader = app.RoomLighting is { } roomLighting
            ? ct => roomLighting.ReadExternalLuxAsync(ct)
            : null;
        var result = await AmbientLightSensor.CaptureOnceAsync(
            _settings.AmbientCameraId,
            calibration: _settings.AmbientCalibration,
            externalLuxReader: luxReader,
            maxBrightness: _settings.AmbientMaxBrightness,
            bias: _settings.AmbientBrightnessBias,
            adjustColorTemp: _settings.AmbientAdjustColorTemp,
            nightColorTempKelvin: _settings.NightColorTempKelvin);
        AmbientTestResultText.Text = result.Message;

        AmbientTestButton.IsEnabled = true;
    }

    private void AmbientMaxBrightnessDown_Click(object sender, RoutedEventArgs e) => AdjustAmbientMaxBrightness(-5);
    private void AmbientMaxBrightnessUp_Click(object sender, RoutedEventArgs e) => AdjustAmbientMaxBrightness(5);
    private void AmbientBiasDown_Click(object sender, RoutedEventArgs e) => AdjustAmbientBias(-5);
    private void AmbientBiasUp_Click(object sender, RoutedEventArgs e) => AdjustAmbientBias(5);

    private void AmbientColorTempToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.AmbientAdjustColorTemp = AmbientColorTempToggle.IsChecked == true;
        _settings.Save();
        RefreshScheduleFields();
        NotifyAmbientChangedIfActive();
    }

    private void AdjustAmbientMaxBrightness(int delta)
    {
        _settings.AmbientMaxBrightness = Math.Clamp(
            _settings.AmbientMaxBrightness + delta,
            AmbientLightSensor.MinMaxBrightness,
            100);
        _settings.Save();
        RefreshScheduleFields();
        NotifyAmbientChangedIfActive();
    }

    private void AdjustAmbientBias(int delta)
    {
        _settings.AmbientBrightnessBias = Math.Clamp(
            _settings.AmbientBrightnessBias + delta,
            AmbientLightSensor.MinBias,
            AmbientLightSensor.MaxBias);
        _settings.Save();
        RefreshScheduleFields();
        NotifyAmbientChangedIfActive();
    }

    private void AmbientResetButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.AmbientCalibration = [];
        _settings.Save();
        RefreshScheduleFields();
        NotifyAmbientChangedIfActive();
    }

    private void NotifyAmbientChangedIfActive(bool reapplyLamp = false)
    {
        if (_settings.AutoBrightnessMode == AutoBrightnessMode.Ambient)
            ((App)System.Windows.Application.Current).NotifyAmbientSettingsChanged(reapplyLamp);
    }

    private void RefreshScheduleFields()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var utcOffset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(today.Year, today.Month, today.Day, 12, 0, 0));
        var (dayStart, nightStart, usedSolar) = BrightnessScheduler.GetEffectiveScheduleTimes(_settings, today, utcOffset);

        DayTimeLabel.Text = dayStart.ToString("h:mm tt");
        NightTimeLabel.Text = nightStart.ToString("h:mm tt");
        DayBrightnessLabel.Text = $"{_settings.DayBrightness}%";
        NightBrightnessLabel.Text = $"{_settings.NightBrightness}%";
        TransitionMinutesLabel.Text = $"{_settings.TransitionMinutes} min";
        NightColorTempLabel.Text = FormatWarmthLevel(_settings.NightColorTempKelvin);
        AmbientMaxBrightnessLabel.Text = $"{Math.Clamp(_settings.AmbientMaxBrightness, AmbientLightSensor.MinMaxBrightness, 100)}%";
        AmbientBiasLabel.Text = FormatOffset(Math.Clamp(_settings.AmbientBrightnessBias, AmbientLightSensor.MinBias, AmbientLightSensor.MaxBias));
        AutoModeStatusText.Text = AutoModeStatus.GetText(_settings, today, utcOffset);

        if (_settings.ScheduleTiming == ScheduleTimingMode.Solar)
        {
            SolarStatusText.Text = usedSolar
                ? $"Today: sunrise {dayStart:h:mm tt}, sunset {nightStart:h:mm tt}."
                : (_settings.SolarLatitude is not null && _settings.SolarLongitude is not null
                    ? "Couldn't compute sunrise/sunset for these coordinates today; using fixed times."
                    : "Enter latitude/longitude or click Detect (using fixed times until set).");
        }

        var learned = _settings.AmbientCalibration.Count;
        AmbientCalibrationText.Text = learned == 0
            ? "No adjustments learned yet — drag a brightness slider while Ambient is on to teach it."
            : $"Learned from {learned} adjustment{(learned == 1 ? "" : "s")}.";
        AmbientResetButton.IsEnabled = learned > 0;
    }

    private void SolarCoordBox_LostFocus(object sender, RoutedEventArgs e) => CommitSolarCoordinates();

    private void SolarCoordBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitSolarCoordinates();
            e.Handled = true;
        }
    }

    private void CommitSolarCoordinates()
    {
        var latText = SolarLatBox.Text;
        var lonText = SolarLonBox.Text;

        if (string.IsNullOrWhiteSpace(latText) && string.IsNullOrWhiteSpace(lonText))
        {
            _settings.SolarLatitude = null;
            _settings.SolarLongitude = null;
            _settings.Save();
            RefreshScheduleFields();
            NotifyScheduleChangedIfActive(forceReapply: true);
            return;
        }

        var latOk = SolarCalculator.TryParseCoordinate(latText, -90.0, 90.0, out var lat);
        var lonOk = SolarCalculator.TryParseCoordinate(lonText, -180.0, 180.0, out var lon);
        if (!latOk || !lonOk)
        {
            SolarStatusText.Text = "Enter valid latitude (-90 to 90) and longitude (-180 to 180).";
            return;
        }

        _settings.SolarLatitude = lat;
        _settings.SolarLongitude = lon;
        _settings.Save();
        RefreshScheduleFields();
        NotifyScheduleChangedIfActive(forceReapply: true);
    }

    private async void SolarDetectButton_Click(object sender, RoutedEventArgs e)
    {
        SolarDetectButton.IsEnabled = false;
        SolarStatusText.Text = "Detecting location…";

        var result = await SolarCalculator.TryDetectLocationAsync();
        if (result.Success && result.Latitude is { } lat && result.Longitude is { } lon)
        {
            _settings.SolarLatitude = lat;
            _settings.SolarLongitude = lon;
            _settings.Save();
            SolarLatBox.Text = lat.ToString("0.00", CultureInfo.InvariantCulture);
            SolarLonBox.Text = lon.ToString("0.00", CultureInfo.InvariantCulture);
            RefreshScheduleFields();
            NotifyScheduleChangedIfActive(forceReapply: true);
        }
        else
        {
            SolarStatusText.Text = result.Message;
        }

        SolarDetectButton.IsEnabled = true;
    }

    private void HotkeysEnabledToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_recordingHotkey is not null)
            _recordingHotkey = null;

        _settings.HotkeysEnabled = HotkeysEnabledToggle.IsChecked == true;
        _settings.Save();
        _ = ((App)System.Windows.Application.Current).ApplyHotkeys();
        RefreshHotkeysUi();
    }

    private void HotkeyUpButton_Click(object sender, RoutedEventArgs e) => BeginHotkeyRecording(HotkeyAction.BrightnessUp);
    private void HotkeyDownButton_Click(object sender, RoutedEventArgs e) => BeginHotkeyRecording(HotkeyAction.BrightnessDown);
    private void HotkeyToggleAutoButton_Click(object sender, RoutedEventArgs e) => BeginHotkeyRecording(HotkeyAction.ToggleAutoMode);

    private void BeginHotkeyRecording(HotkeyAction action)
    {
        _recordingHotkey = action;
        ((App)System.Windows.Application.Current).SuspendHotkeys();
        RefreshHotkeysUi();
    }

    private void SettingsWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_recordingHotkey is not { } action)
            return;

        var actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (actualKey is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        e.Handled = true;
        var app = (App)System.Windows.Application.Current;

        if (actualKey == Key.Escape)
        {
            _recordingHotkey = null;
            _ = app.ApplyHotkeys();
            RefreshHotkeysUi();
            return;
        }

        if (actualKey is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            SetHotkeyBinding(action, string.Empty);
            _recordingHotkey = null;
            _settings.Save();
            _ = app.ApplyHotkeys();
            RefreshHotkeysUi();
            return;
        }

        if (!HotkeyGesture.TryFromWpfKey(e.Key, e.SystemKey, Keyboard.Modifiers, out var gesture))
        {
            HotkeyStatusText.Text = "Include Ctrl, Alt, Shift, or Win with a supported key (Esc to cancel).";
            return;
        }

        SetHotkeyBinding(action, gesture.Format());
        _recordingHotkey = null;
        _settings.Save();
        _ = app.ApplyHotkeys();
        RefreshHotkeysUi();
    }

    private void SetHotkeyBinding(HotkeyAction action, string binding)
    {
        switch (action)
        {
            case HotkeyAction.BrightnessUp:
                _settings.BrightnessUpHotkey = binding;
                break;
            case HotkeyAction.BrightnessDown:
                _settings.BrightnessDownHotkey = binding;
                break;
            case HotkeyAction.ToggleAutoMode:
                _settings.ToggleAutoModeHotkey = binding;
                break;
        }
    }

    private void RefreshHotkeysUi()
    {
        HotkeysEnabledToggle.IsChecked = _settings.HotkeysEnabled;
        HotkeysBindingsPanel.Visibility = _settings.HotkeysEnabled ? Visibility.Visible : Visibility.Collapsed;

        HotkeyUpButton.Content = FormatHotkeyButtonLabel(HotkeyAction.BrightnessUp, _settings.BrightnessUpHotkey);
        HotkeyDownButton.Content = FormatHotkeyButtonLabel(HotkeyAction.BrightnessDown, _settings.BrightnessDownHotkey);
        HotkeyToggleAutoButton.Content = FormatHotkeyButtonLabel(HotkeyAction.ToggleAutoMode, _settings.ToggleAutoModeHotkey);

        if (_recordingHotkey is not null)
        {
            HotkeyStatusText.Text = "Press a shortcut (Esc to cancel, Backspace to clear)…";
            return;
        }

        var status = ((App)System.Windows.Application.Current).HotkeyRegistrationStatus;
        var failed = new List<string>();
        if (status.TryGetValue(HotkeyAction.BrightnessUp, out var upOk) && !upOk) failed.Add("Brightness up");
        if (status.TryGetValue(HotkeyAction.BrightnessDown, out var downOk) && !downOk) failed.Add("Brightness down");
        if (status.TryGetValue(HotkeyAction.ToggleAutoMode, out var toggleOk) && !toggleOk) failed.Add("Toggle auto mode");

        HotkeyStatusText.Text = failed.Count == 0
            ? "Click a shortcut to change it."
            : $"Already in use by another app or invalid: {string.Join(", ", failed)}.";
    }

    private string FormatHotkeyButtonLabel(HotkeyAction action, string? binding)
    {
        if (_recordingHotkey == action)
            return "Press keys…";

        return string.IsNullOrWhiteSpace(binding) ? "None" : binding;
    }

    private void RebuildMonitorOffsetsUi()
    {
        MonitorOffsetsPanel.Children.Clear();
        var monitors = MonitorControl.GetMonitors();
        if (monitors.Count <= 1)
        {
            MonitorOffsetsSection.Visibility = Visibility.Collapsed;
            return;
        }

        MonitorOffsetsSection.Visibility = Visibility.Visible;
        var stepperStyle = (Style)FindResource("StepperButtonStyle");
        var secondaryBrush = (System.Windows.Media.Brush)FindResource("TextFillColorTertiaryBrush");

        for (var i = 0; i < monitors.Count; i++)
        {
            var monitor = monitors[i];
            var row = new Grid
            {
                Background = System.Windows.Media.Brushes.Transparent,
                Margin = new Thickness(0, 0, 0, i < monitors.Count - 1 ? 8 : 0),
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var labelPanel = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };
            labelPanel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(monitor.Description) ? "Monitor" : monitor.Description,
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var capTag = FormatCapabilityTag(monitor);
            if (capTag is not null)
            {
                labelPanel.Children.Add(new TextBlock
                {
                    Text = capTag,
                    FontSize = 11,
                    Foreground = secondaryBrush,
                });
            }
            Grid.SetColumn(labelPanel, 0);

            var controls = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            Grid.SetColumn(controls, 1);

            var valueLabel = new TextBlock
            {
                Text = FormatOffset(_settings.GetMonitorOffset(monitor.DeviceId)),
                FontSize = 13,
                Width = 48,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0),
            };

            var downBtn = new Button { Content = "−", Style = stepperStyle };
            var upBtn = new Button { Content = "+", Style = stepperStyle };

            void Adjust(int delta)
            {
                var next = _settings.GetMonitorOffset(monitor.DeviceId) + delta;
                _settings.SetMonitorOffset(monitor.DeviceId, next);
                _settings.Save();
                valueLabel.Text = FormatOffset(_settings.GetMonitorOffset(monitor.DeviceId));
                ((App)System.Windows.Application.Current).NotifyMonitorOffsetsChanged();
            }

            downBtn.Click += (_, _) => Adjust(-5);
            upBtn.Click += (_, _) => Adjust(5);
            row.MouseWheel += (_, e) =>
            {
                Adjust(Math.Sign(e.Delta) * 5);
                e.Handled = true;
            };

            controls.Children.Add(downBtn);
            controls.Children.Add(valueLabel);
            controls.Children.Add(upBtn);

            row.Children.Add(labelPanel);
            row.Children.Add(controls);
            MonitorOffsetsPanel.Children.Add(row);
        }
    }

    private static string? FormatCapabilityTag(MonitorHandle monitor)
    {
        if (monitor.IsInternal)
            return "Built-in (WMI)";

        if (!MonitorControl.TryGetCachedCapabilities(monitor, out var caps))
            return null;

        return caps.SupportsRgbGain ? "DDC/CI · RGB" : "DDC/CI";
    }

    private void RefreshEyeComfortUi()
    {
        AutoContrastToggle.IsChecked = _settings.AutoAdjustContrast;
        AllowSubZeroDimmingToggle.IsChecked = _settings.AllowSubZeroDimming;
        PreferHardwareColorTempToggle.IsChecked = _settings.PreferHardwareColorTemp;
        PauseInFullscreenToggle.IsChecked = _settings.PauseInFullscreen;
    }

    private void AutoContrastToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoAdjustContrast = AutoContrastToggle.IsChecked == true;
        _settings.Save();
        RefreshScheduleFields();
        ((App)System.Windows.Application.Current).OnAutoContrastSettingChanged();
    }

    private void ScheduleColorTempToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.ScheduleAdjustColorTemp = ScheduleColorTempToggle.IsChecked == true;
        _settings.Save();
        RefreshAutoModeUi();
        NotifyScheduleChangedIfActive(forceReapply: true);
    }

    private void NightColorTempDown_Click(object sender, RoutedEventArgs e) => AdjustNightWarmthPercent(-5);
    private void NightColorTempUp_Click(object sender, RoutedEventArgs e) => AdjustNightWarmthPercent(5);

    private void AdjustNightWarmthPercent(int deltaPercent)
    {
        var currentPercent = DisplayGamma.KelvinToWarmthPercent(_settings.NightColorTempKelvin);
        var nextPercent = Math.Clamp(currentPercent + deltaPercent, 0, 100);
        _settings.NightColorTempKelvin = DisplayGamma.WarmthPercentToKelvin(nextPercent);
        _settings.Save();
        RefreshScheduleFields();
        NotifyScheduleChangedIfActive(forceReapply: true);
        NotifyAmbientChangedIfActive();
    }

    private static string FormatWarmthLevel(int kelvin)
    {
        var percent = DisplayGamma.KelvinToWarmthPercent(kelvin);
        return percent <= 0 ? "Off" : $"{percent}%";
    }

    private void AllowSubZeroDimmingToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.AllowSubZeroDimming = AllowSubZeroDimmingToggle.IsChecked == true;
        _settings.Save();
        ((App)System.Windows.Application.Current).OnSubZeroSettingChanged();
    }

    private void PreferHardwareColorTempToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.PreferHardwareColorTemp = PreferHardwareColorTempToggle.IsChecked == true;
        _settings.Save();
        ((App)System.Windows.Application.Current).OnColorTempBackendChanged();
    }

    private void PauseInFullscreenToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.PauseInFullscreen = PauseInFullscreenToggle.IsChecked == true;
        _settings.Save();
        ((App)System.Windows.Application.Current).RefreshAppRulesWatcher();
    }

    private void AppRuleProcessBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddAppRuleFromInputs();
            e.Handled = true;
        }
    }

    private void AppRuleAddButton_Click(object sender, RoutedEventArgs e) => AddAppRuleFromInputs();

    private void AddAppRuleFromInputs()
    {
        var processName = AppRuleEvaluator.NormalizeProcessName(AppRuleProcessBox.Text);
        if (string.IsNullOrWhiteSpace(processName))
            return;

        var selectedIndex = AppRuleActionSelector.SelectedIndex;
        AppLightingRule rule;
        if (selectedIndex <= 0 || selectedIndex - 1 >= LightingScenes.BuiltIn.Count)
        {
            rule = new AppLightingRule(processName, AppRuleAction.PauseColorAndDim);
        }
        else
        {
            var scene = LightingScenes.BuiltIn[selectedIndex - 1];
            rule = new AppLightingRule(processName, AppRuleAction.ApplyScene, scene.Id);
        }

        _settings.AppRules.RemoveAll(r =>
            string.Equals(AppRuleEvaluator.NormalizeProcessName(r.ProcessName), processName, StringComparison.OrdinalIgnoreCase));
        _settings.AppRules.Add(rule);
        _settings.Save();

        AppRuleProcessBox.Text = string.Empty;
        RebuildAppRulesUi();
        ((App)System.Windows.Application.Current).RefreshAppRulesWatcher();
    }

    private void RebuildAppRulesUi()
    {
        AppRulesListPanel.Children.Clear();
        var secondaryBrush = (System.Windows.Media.Brush)FindResource("TextFillColorTertiaryBrush");

        foreach (var rule in _settings.AppRules)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameText = new TextBlock
            {
                Text = rule.ProcessName,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(nameText, 0);

            var actionLabel = rule.Action == AppRuleAction.PauseColorAndDim
                ? "Pause"
                : (LightingScenes.FindById(rule.SceneId)?.Name ?? rule.SceneId ?? "Scene");
            var actionText = new TextBlock
            {
                Text = actionLabel,
                FontSize = 11.5,
                Foreground = secondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0),
            };
            Grid.SetColumn(actionText, 1);

            var removeBtn = new Button
            {
                Content = "×",
                Style = (Style)FindResource("StepperButtonStyle"),
                ToolTip = $"Remove rule for {rule.ProcessName}",
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(removeBtn, $"RemoveAppRule_{rule.ProcessName}");
            var ruleToRemove = rule;
            removeBtn.Click += (_, _) =>
            {
                _settings.AppRules.Remove(ruleToRemove);
                _settings.Save();
                RebuildAppRulesUi();
                ((App)System.Windows.Application.Current).RefreshAppRulesWatcher();
            };
            Grid.SetColumn(removeBtn, 2);

            row.Children.Add(nameText);
            row.Children.Add(actionText);
            row.Children.Add(removeBtn);
            AppRulesListPanel.Children.Add(row);
        }
    }

    private void RefreshRoomLightingUi()
    {
        RoomLightingEnabledToggle.IsChecked = _settings.RoomLightingEnabled;
        RoomLightingPanel.Visibility = _settings.RoomLightingEnabled ? Visibility.Visible : Visibility.Collapsed;

        SegmentedControlHelper.SetSelected(RoomProviderButtons, (int)_settings.RoomLightingProvider);
        TapoConfigPanel.Visibility = _settings.RoomLightingProvider == RoomLightingProvider.Tapo ? Visibility.Visible : Visibility.Collapsed;
        HomeAssistantConfigPanel.Visibility = _settings.RoomLightingProvider == RoomLightingProvider.HomeAssistant ? Visibility.Visible : Visibility.Collapsed;
        WledConfigPanel.Visibility = _settings.RoomLightingProvider == RoomLightingProvider.Wled ? Visibility.Visible : Visibility.Collapsed;

        RoomLightingScenesToggle.IsChecked = _settings.RoomLightingApplyWithScenes;
        RoomLightingScheduleToggle.IsChecked = _settings.RoomLightingFollowSchedule;
        RoomLightingScheduleRow.Visibility = _settings.RoomLightingFollowSchedule ? Visibility.Visible : Visibility.Collapsed;
        DayLampLabel.Text = FormatLampLevel(_settings.DayLampBrightness);
        NightLampLabel.Text = FormatLampLevel(_settings.NightLampBrightness);
        RoomLightingAmbientToggle.IsChecked = _settings.RoomLightingFollowAmbient;
        RoomLightingAmbientRow.Visibility = _settings.RoomLightingFollowAmbient ? Visibility.Visible : Visibility.Collapsed;
        AmbientBrightLampLabel.Text = FormatLampLevel(_settings.AmbientLampBrightBrightness);
        AmbientDarkLampLabel.Text = FormatLampLevel(_settings.AmbientLampDarkBrightness);
        AmbientLampThresholdLabel.Text = $"{Math.Clamp(_settings.AmbientLampThresholdPercent, AmbientLampEvaluator.MinDarkThresholdPercent, AmbientLampEvaluator.MaxDarkThresholdPercent)}%";

        LocalApiEnabledToggle.IsChecked = _settings.LocalApiEnabled;
        LocalApiConfigRow.Visibility = _settings.LocalApiEnabled ? Visibility.Visible : Visibility.Collapsed;
        RefreshLocalApiStatus();
    }

    private void LoadRoomLightingFields()
    {
        TapoHostBox.Text = _settings.TapoHost;
        TapoEmailBox.Text = _settings.TapoEmail;
        TapoPasswordBox.Password = _settings.GetTapoPassword();
        HaUrlBox.Text = _settings.HomeAssistantUrl;
        HaTokenBox.Password = _settings.GetHomeAssistantToken();
        HaEntityBox.Text = _settings.HomeAssistantEntityId;
        HaLuxEntityBox.Text = _settings.HomeAssistantLuxEntityId;
        WledHostBox.Text = _settings.WledHost;
        LocalApiPortBox.Text = _settings.LocalApiPort.ToString(CultureInfo.InvariantCulture);
    }

    private void CommitRoomLightingFields()
    {
        _settings.TapoHost = TapoHostBox.Text.Trim();
        _settings.TapoEmail = TapoEmailBox.Text.Trim();
        _settings.SetTapoPassword(TapoPasswordBox.Password);
        _settings.HomeAssistantUrl = HaUrlBox.Text.Trim();
        _settings.SetHomeAssistantToken(HaTokenBox.Password);
        _settings.HomeAssistantEntityId = HaEntityBox.Text.Trim();
        _settings.HomeAssistantLuxEntityId = HaLuxEntityBox.Text.Trim();
        _settings.WledHost = WledHostBox.Text.Trim();
        _settings.Save();
        ((App)System.Windows.Application.Current).OnRoomLightingSettingsChanged();
    }

    private void RoomLightingEnabledToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.RoomLightingEnabled = RoomLightingEnabledToggle.IsChecked == true;
        _settings.Save();
        RefreshRoomLightingUi();
        RefreshScheduleFields();
        ((App)System.Windows.Application.Current).OnRoomLightingSettingsChanged();
    }

    private void RoomLightingField_LostFocus(object sender, RoutedEventArgs e) => CommitRoomLightingFields();

    private void RoomLightingField_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitRoomLightingFields();
            e.Handled = true;
        }
    }

    private async void RoomLightingTestButton_Click(object sender, RoutedEventArgs e)
    {
        CommitRoomLightingFields();
        RoomLightingTestButton.IsEnabled = false;
        RoomLightingStatusText.Text = "Testing…";

        var app = (App)System.Windows.Application.Current;
        LampStatusResult result;
        if (app.RoomLighting is { } existing)
        {
            result = await existing.TestConnectionAsync();
        }
        else
        {
            using var tempController = new RoomLightingController(_settings);
            result = await tempController.TestConnectionAsync();
        }

        RoomLightingStatusText.Text = result.Message;
        RoomLightingTestButton.IsEnabled = true;
    }

    private void RoomLightingScenesToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.RoomLightingApplyWithScenes = RoomLightingScenesToggle.IsChecked == true;
        _settings.Save();
    }

    private void RoomLightingScheduleToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.RoomLightingFollowSchedule = RoomLightingScheduleToggle.IsChecked == true;
        _settings.Save();
        RefreshRoomLightingUi();
        ((App)System.Windows.Application.Current).OnRoomLightingSettingsChanged();
    }

    private void RoomLightingAmbientToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.RoomLightingFollowAmbient = RoomLightingAmbientToggle.IsChecked == true;
        _settings.Save();
        RefreshRoomLightingUi();
        RefreshScheduleFields();
        ((App)System.Windows.Application.Current).OnRoomLightingSettingsChanged();
    }

    private void DayLampDown_Click(object sender, RoutedEventArgs e) => AdjustDayLamp(-5);
    private void DayLampUp_Click(object sender, RoutedEventArgs e) => AdjustDayLamp(5);
    private void NightLampDown_Click(object sender, RoutedEventArgs e) => AdjustNightLamp(-5);
    private void NightLampUp_Click(object sender, RoutedEventArgs e) => AdjustNightLamp(5);

    private void AmbientBrightLampDown_Click(object sender, RoutedEventArgs e) => AdjustAmbientBrightLamp(-5);
    private void AmbientBrightLampUp_Click(object sender, RoutedEventArgs e) => AdjustAmbientBrightLamp(5);
    private void AmbientDarkLampDown_Click(object sender, RoutedEventArgs e) => AdjustAmbientDarkLamp(-5);
    private void AmbientDarkLampUp_Click(object sender, RoutedEventArgs e) => AdjustAmbientDarkLamp(5);
    private void AmbientLampThresholdDown_Click(object sender, RoutedEventArgs e) => AdjustAmbientLampThreshold(-5);
    private void AmbientLampThresholdUp_Click(object sender, RoutedEventArgs e) => AdjustAmbientLampThreshold(5);

    private void AdjustDayLamp(int delta)
    {
        _settings.DayLampBrightness = Math.Clamp(_settings.DayLampBrightness + delta, 0, 100);
        _settings.Save();
        RefreshRoomLightingUi();
        NotifyScheduleChangedIfActive(forceReapply: true);
    }

    private void AdjustNightLamp(int delta)
    {
        _settings.NightLampBrightness = Math.Clamp(_settings.NightLampBrightness + delta, 0, 100);
        _settings.Save();
        RefreshRoomLightingUi();
        NotifyScheduleChangedIfActive(forceReapply: true);
    }

    private void AdjustAmbientBrightLamp(int delta)
    {
        _settings.AmbientLampBrightBrightness = Math.Clamp(_settings.AmbientLampBrightBrightness + delta, 0, 100);
        _settings.Save();
        RefreshRoomLightingUi();
        NotifyAmbientChangedIfActive(reapplyLamp: true);
    }

    private void AdjustAmbientDarkLamp(int delta)
    {
        _settings.AmbientLampDarkBrightness = Math.Clamp(_settings.AmbientLampDarkBrightness + delta, 0, 100);
        _settings.Save();
        RefreshRoomLightingUi();
        NotifyAmbientChangedIfActive(reapplyLamp: true);
    }

    private void AdjustAmbientLampThreshold(int delta)
    {
        _settings.AmbientLampThresholdPercent = Math.Clamp(
            _settings.AmbientLampThresholdPercent + delta,
            AmbientLampEvaluator.MinDarkThresholdPercent,
            AmbientLampEvaluator.MaxDarkThresholdPercent);
        _settings.Save();
        RefreshRoomLightingUi();
        NotifyAmbientChangedIfActive(reapplyLamp: true);
    }

    private void LocalApiEnabledToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.LocalApiEnabled = LocalApiEnabledToggle.IsChecked == true;
        _settings.Save();
        ((App)System.Windows.Application.Current).ApplyLocalApiSettings();
        RefreshRoomLightingUi();
    }

    private void LocalApiPortBox_LostFocus(object sender, RoutedEventArgs e) => CommitLocalApiPort();

    private void LocalApiPortBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitLocalApiPort();
            e.Handled = true;
        }
    }

    private void CommitLocalApiPort()
    {
        if (!int.TryParse(LocalApiPortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            || port < LocalApiServer.MinPort
            || port > LocalApiServer.MaxPort)
        {
            LocalApiStatusText.Text = $"Enter a port between {LocalApiServer.MinPort} and {LocalApiServer.MaxPort}.";
            return;
        }

        _settings.LocalApiPort = port;
        _settings.Save();
        ((App)System.Windows.Application.Current).ApplyLocalApiSettings();
        RefreshLocalApiStatus();
    }

    private void RefreshLocalApiStatus()
    {
        var api = ((App)System.Windows.Application.Current).LocalApi;
        if (!_settings.LocalApiEnabled)
        {
            LocalApiStatusText.Text = string.Empty;
            return;
        }

        if (api is null)
        {
            LocalApiStatusText.Text = $"http://127.0.0.1:{_settings.LocalApiPort}";
            return;
        }

        LocalApiStatusText.Text = api.IsRunning && api.BoundPort is { } boundPort
            ? $"Listening on http://127.0.0.1:{boundPort}"
            : (api.LastError ?? "Not running.");
    }

    private static string FormatLampLevel(int percent) => percent <= 0 ? "Off" : $"{percent}%";

    private static string FormatOffset(int offset) => offset switch
    {
        > 0 => $"+{offset}%",
        < 0 => $"{offset}%",
        _ => "0%",
    };

    private void DayTimeDown_Click(object sender, RoutedEventArgs e) => AdjustDayTime(-15);
    private void DayTimeUp_Click(object sender, RoutedEventArgs e) => AdjustDayTime(15);
    private void NightTimeDown_Click(object sender, RoutedEventArgs e) => AdjustNightTime(-15);
    private void NightTimeUp_Click(object sender, RoutedEventArgs e) => AdjustNightTime(15);

    private void DayBrightnessDown_Click(object sender, RoutedEventArgs e) => AdjustDayBrightness(-5);
    private void DayBrightnessUp_Click(object sender, RoutedEventArgs e) => AdjustDayBrightness(5);
    private void NightBrightnessDown_Click(object sender, RoutedEventArgs e) => AdjustNightBrightness(-5);
    private void NightBrightnessUp_Click(object sender, RoutedEventArgs e) => AdjustNightBrightness(5);

    private void DayBrightnessRow_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        AdjustDayBrightness(Math.Sign(e.Delta) * 5);
        e.Handled = true;
    }

    private void NightBrightnessRow_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        AdjustNightBrightness(Math.Sign(e.Delta) * 5);
        e.Handled = true;
    }

    private void TransitionMinutesDown_Click(object sender, RoutedEventArgs e) => AdjustTransitionMinutes(-15);
    private void TransitionMinutesUp_Click(object sender, RoutedEventArgs e) => AdjustTransitionMinutes(15);

    private void AdjustDayTime(int deltaMinutes)
    {
        _settings.DayTime = AdjustTime(_settings.DayTime, deltaMinutes);
        _settings.Save();
        RefreshScheduleFields();
        NotifyScheduleChangedIfActive();
    }

    private void AdjustNightTime(int deltaMinutes)
    {
        _settings.NightTime = AdjustTime(_settings.NightTime, deltaMinutes);
        _settings.Save();
        RefreshScheduleFields();
        NotifyScheduleChangedIfActive();
    }

    private void AdjustDayBrightness(int delta)
    {
        _settings.DayBrightness = Math.Clamp(_settings.DayBrightness + delta, 0, 100);
        _settings.Save();
        RefreshScheduleFields();
        NotifyScheduleChangedIfActive();
    }

    private void AdjustNightBrightness(int delta)
    {
        _settings.NightBrightness = Math.Clamp(_settings.NightBrightness + delta, 0, 100);
        _settings.Save();
        RefreshScheduleFields();
        NotifyScheduleChangedIfActive();
    }

    private void AdjustTransitionMinutes(int delta)
    {
        _settings.TransitionMinutes = Math.Clamp(_settings.TransitionMinutes + delta, 15, 120);
        _settings.Save();
        RefreshScheduleFields();
        NotifyScheduleChangedIfActive();
    }

    private void NotifyScheduleChangedIfActive(bool forceReapply = false)
    {
        if (_settings.AutoBrightnessMode == AutoBrightnessMode.Schedule)
            ((App)System.Windows.Application.Current).NotifyScheduleSettingsChanged(forceReapply);
    }

    private static TimeOnly AdjustTime(TimeOnly time, int deltaMinutes)
    {
        var total = time.Hour * 60 + time.Minute + deltaMinutes;
        total = ((total % 1440) + 1440) % 1440;
        return new TimeOnly(total / 60, total % 60);
    }
}
