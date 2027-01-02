using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Brush = System.Windows.Media.Brush;
using TextBlock = System.Windows.Controls.TextBlock;

namespace DdcBright;

public partial class FlyoutWindow : FluentWindow
{
    private const int WheelStepPercent = 5;
    private const int WarmthWheelStepPercent = 5;

    private List<MonitorHandle> _monitors = [];
    private readonly Settings _settings;
    private readonly Debouncer _warmthDebouncer = new(TimeSpan.FromMilliseconds(80));
    private readonly Debouncer _lampDebouncer = new(TimeSpan.FromMilliseconds(180));
    private ThemePreference _lastAppliedTheme;
    private int _rowGeneration;
    private bool _suppressWarmthEvent;
    private bool _suppressLampEvent;
    private bool _lampUserInteracted;

    public FlyoutWindow(Settings settings)
    {
        _settings = settings;
        _suppressWarmthEvent = true;
        _suppressLampEvent = true;
        InitializeComponent();
        _suppressWarmthEvent = false;
        _suppressLampEvent = false;
        ApplicationThemeManager.Apply(this);
        _lastAppliedTheme = _settings.Theme;
    }

    // Used by --render-preview: builds the same content ShowNearCursor()
    // would, without the cursor-position/Show() machinery a headless render
    // doesn't need.
    internal void PrepareForPreview()
    {
        RebuildMonitorRows();
        RefreshAutoModeUi();
    }

    public void ShowNearCursor()
    {
        using var perf = Perf.Measure("flyout.open", logAlways: true);
        if (_settings.Theme != _lastAppliedTheme)
        {
            using var _ = Perf.Measure("flyout.apply_theme", logAlways: true);
            ApplicationThemeManager.Apply(this);
            WindowBackgroundManager.UpdateBackground(this, ApplicationThemeManager.GetAppTheme(), WindowBackdropType.Mica);
            _lastAppliedTheme = _settings.Theme;
        }
        using (Perf.Measure("flyout.build_content", logAlways: true))
        {
            _lampUserInteracted = false;
            RebuildMonitorRows();
            RefreshAutoModeUi();
        }
        RefreshRoomLampStateInBackground();

        Opacity = 0;
        using (Perf.Measure("flyout.show", logAlways: true))
            Show();

        using (Perf.Measure("flyout.layout", logAlways: true))
            ResizeToFitContent();

        WindowPositioning.NearCursor(this);
        Opacity = 1;
        Activate();
    }

    private void Window_Deactivated(object sender, EventArgs e) => Hide();

    private void ResizeToFitContent()
    {
        Width = double.NaN;
        Height = double.NaN;
        InvalidateMeasure();
        InvalidateArrange();
        UpdateLayout();
    }

    // internal (not private): App's --test-flyout-resize self-check exercises
    // this directly to simulate an in-place header-icon mode toggle.
    internal void RefreshAutoModeUi()
    {
        ScheduleModeToggle.IsChecked = _settings.AutoBrightnessMode == AutoBrightnessMode.Schedule;
        AmbientModeToggle.IsChecked = _settings.AutoBrightnessMode == AutoBrightnessMode.Ambient;

        var isOff = _settings.AutoBrightnessMode == AutoBrightnessMode.Off;
        AutoBrightnessSection.Visibility = isOff ? Visibility.Collapsed : Visibility.Visible;

        if (!isOff)
        {
            AutoStatusText.Text = AutoModeStatus.GetText(_settings);
            AutoModeBadgeText.Text = _settings.AutoBrightnessMode == AutoBrightnessMode.Schedule ? "Schedule" : "Ambient";
            AutoModeBadgeText.Foreground = (Brush)FindResource("AccentTextFillColorPrimaryBrush");
        }

        RefreshSceneUi();
        RefreshWarmthUi();
        RefreshRoomLampUi();

        if (IsVisible)
        {
            ResizeToFitContent();
            WindowPositioning.AnchorToWorkAreaBottom(this);
        }
    }

    private void RefreshSceneUi()
    {
        var active = _settings.ActiveSceneId;
        SetChecked(SceneDayBtn, active, "day");
        SetChecked(SceneReadingBtn, active, "reading");
        SetChecked(SceneNightBtn, active, "night");
        SetChecked(SceneCinemaBtn, active, "cinema");
    }

    private static void SetChecked(ToggleButton button, string? activeId, string sceneId) =>
        button.IsChecked = string.Equals(activeId, sceneId, StringComparison.OrdinalIgnoreCase);

    internal void RefreshWarmthUi()
    {
        var app = System.Windows.Application.Current as App;
        var kelvin = app?.DisplayController is not null ? app.CurrentColorTempKelvin : _settings.ManualColorTempKelvin;
        var percent = DisplayGamma.KelvinToWarmthPercent(kelvin);
        _suppressWarmthEvent = true;
        WarmthSlider.Value = percent;
        WarmthValueLabel.Text = percent <= 0 ? "Off" : $"{percent}%";
        _suppressWarmthEvent = false;

        var isAuto = (_settings.AutoBrightnessMode == AutoBrightnessMode.Ambient && _settings.AmbientAdjustColorTemp)
            || (_settings.AutoBrightnessMode == AutoBrightnessMode.Schedule && _settings.ScheduleAdjustColorTemp);
        WarmthAutoBadge.Visibility = isAuto ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void RefreshRoomLampUi()
    {
        if (!_settings.RoomLightingEnabled)
        {
            RoomLampRow.Visibility = Visibility.Collapsed;
            return;
        }

        RoomLampRow.Visibility = Visibility.Visible;
        var isAuto = (_settings.AutoBrightnessMode == AutoBrightnessMode.Ambient && _settings.RoomLightingFollowAmbient)
            || (_settings.AutoBrightnessMode == AutoBrightnessMode.Schedule && _settings.RoomLightingFollowSchedule);
        RoomLampAutoBadge.Visibility = isAuto ? Visibility.Visible : Visibility.Collapsed;

        var controller = ((App)System.Windows.Application.Current).RoomLighting;
        var state = controller?.LastKnownState;
        ApplyRoomLampUiState(state?.On == true ? state.BrightnessPercent : 0, controller?.LastError);
    }

    private void ApplyRoomLampUiState(int percent, string? error)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        _suppressLampEvent = true;
        RoomLampSlider.Value = clamped;
        RoomLampPowerToggle.IsChecked = clamped > 0;
        RoomLampValueLabel.Text = clamped > 0 ? $"{clamped}%" : "Off";
        _suppressLampEvent = false;

        if (string.IsNullOrEmpty(error))
        {
            RoomLampWarningIcon.Visibility = Visibility.Collapsed;
        }
        else
        {
            RoomLampWarningIcon.Visibility = Visibility.Visible;
            RoomLampWarningIcon.ToolTip = error;
        }
    }

    private void RefreshRoomLampStateInBackground()
    {
        if (!_settings.RoomLightingEnabled)
            return;

        var controller = ((App)System.Windows.Application.Current).RoomLighting;
        if (controller is null)
            return;

        var generation = _rowGeneration;
        _ = Task.Run(() => controller.GetStateAsync()).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
                return;

            var result = t.Result;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_lampUserInteracted || generation != _rowGeneration || !_settings.RoomLightingEnabled)
                    return;

                if (result.Success && result.State is { } state)
                    ApplyRoomLampUiState(state.On ? state.BrightnessPercent : 0, null);
                else if (!result.Success)
                    ApplyRoomLampUiState((int)RoomLampSlider.Value, result.Message);
            });
        }, TaskScheduler.Default);
    }

    private void RebuildMonitorRows()
    {
        _rowGeneration++;
        MonitorRowsPanel.Children.Clear();
        _monitors = MonitorControl.GetMonitors();

        LinkMonitorsToggle.Visibility = _monitors.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        LinkMonitorsToggle.IsChecked = _settings.SyncMonitors;

        if (_monitors.Count == 0)
        {
            MonitorRowsPanel.Children.Add(new TextBlock
            {
                Text = "No monitors detected",
                FontSize = 13,
                Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
                Margin = new Thickness(0, 0, 0, 16),
            });
            return;
        }

        var minBrightness = _settings.AllowSubZeroDimming ? DimOverlayManager.MinSubZeroBrightness : 0;
        var controller = ((App)System.Windows.Application.Current).DisplayController;

        if (_settings.SyncMonitors && _monitors.Count > 1)
        {
            var firstMonitor = _monitors[0];
            var firstOffset = _settings.GetMonitorOffset(firstMonitor.DeviceId);
            var brightness = MonitorControl.TryGetLastKnownBrightness(firstMonitor, out var cached)
                ? Math.Clamp(cached - firstOffset, minBrightness, 100)
                : 50;
            MonitorRowsPanel.Children.Add(BuildMonitorRow("All Monitors", brightness, minBrightness, value =>
            {
                var success = true;
                foreach (var monitor in _monitors)
                {
                    var effective = _settings.GetEffectiveBrightness(monitor.DeviceId, value, _settings.AllowSubZeroDimming);
                    success &= controller is not null
                        ? controller.SetMonitorBrightness(monitor, effective, _settings.AllowSubZeroDimming)
                        : MonitorControl.SetBrightness(monitor, effective);
                }
                return success;
            }, () => MonitorControl.GetBrightness(firstMonitor) is { } raw
                ? Math.Clamp(raw - _settings.GetMonitorOffset(firstMonitor.DeviceId), minBrightness, 100)
                : null));
            return;
        }

        foreach (var monitor in _monitors)
        {
            var name = string.IsNullOrWhiteSpace(monitor.Description) ? "Monitor" : monitor.Description;
            var brightness = MonitorControl.TryGetLastKnownBrightness(monitor, out var cached)
                ? Math.Clamp(cached, minBrightness, 100)
                : 50;
            MonitorRowsPanel.Children.Add(BuildMonitorRow(name, brightness, minBrightness,
                value => controller is not null
                    ? controller.SetMonitorBrightness(monitor, value, _settings.AllowSubZeroDimming)
                    : MonitorControl.SetBrightness(monitor, value),
                () => MonitorControl.GetBrightness(monitor)));
        }
    }

    private FrameworkElement BuildMonitorRow(string name, int brightness, int minBrightness, Func<int, bool> onChanged, Func<int?> readFresh)
    {
        var secondaryBrush = (Brush)FindResource("TextFillColorSecondaryBrush");

        var header = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(new SymbolIcon
        {
            Symbol = SymbolRegular.Desktop24,
            FontSize = 14,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(new TextBlock { Text = name, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var percentLabel = new TextBlock { Text = $"{brightness}%", FontSize = 13, Foreground = secondaryBrush, VerticalAlignment = VerticalAlignment.Center };

        var warningIcon = new TextBlock
        {
            Text = "⚠",
            FontSize = 12,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = System.Windows.Media.Brushes.OrangeRed,
            Visibility = Visibility.Collapsed,
            ToolTip = "This monitor didn't respond to the brightness change.",
        };

        var sliderRow = new Grid();
        sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var slider = new Slider
        {
            Minimum = minBrightness,
            Maximum = 100,
            Value = brightness,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(slider, 0);

        var generation = _rowGeneration;
        var userInteracted = false;
        var writeDebouncer = new Debouncer(TimeSpan.FromMilliseconds(80));
        var syncingFromHardware = false;
        slider.ValueChanged += (_, e) =>
        {
            if (syncingFromHardware)
            {
                percentLabel.Text = $"{(int)e.NewValue}%";
                return;
            }
            userInteracted = true;
            var value = (int)e.NewValue;
            percentLabel.Text = $"{value}%";
            var app = (App)System.Windows.Application.Current;
            app.NotifyBrightnessUpdated(value);

            var isAmbient = _settings.AutoBrightnessMode == AutoBrightnessMode.Ambient;
            if (!isAmbient)
            {
                app.OnManualBrightnessChange(value);
                RefreshAutoModeUi();
            }

            writeDebouncer.Trigger(() =>
            {
                if (isAmbient)
                {
                    app.OnManualBrightnessChange(value);
                    _ = Dispatcher.BeginInvoke(RefreshAutoModeUi);
                }

                var success = onChanged(value);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (generation == _rowGeneration)
                        warningIcon.Visibility = success ? Visibility.Collapsed : Visibility.Visible;
                });
            });
        };

        var percentPanel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0) };
        Grid.SetColumn(percentPanel, 1);
        percentPanel.Children.Add(percentLabel);
        percentPanel.Children.Add(warningIcon);

        sliderRow.Children.Add(slider);
        sliderRow.Children.Add(percentPanel);

        Task.Run(readFresh).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result is int fresh)
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (userInteracted || generation != _rowGeneration || fresh == (int)slider.Value)
                        return;
                    syncingFromHardware = true;
                    slider.Value = Math.Clamp(fresh, minBrightness, 100);
                    syncingFromHardware = false;
                });
        }, TaskScheduler.Default);

        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        row.Children.Add(header);
        row.Children.Add(sliderRow);

        row.PreviewMouseWheel += (_, e) =>
        {
            slider.Value = Math.Clamp(slider.Value + Math.Sign(e.Delta) * WheelStepPercent, slider.Minimum, slider.Maximum);
            e.Handled = true;
        };

        return row;
    }

    private void WarmthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressWarmthEvent || !IsInitialized)
            return;

        var percent = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        WarmthValueLabel.Text = percent <= 0 ? "Off" : $"{percent}%";
        var kelvin = DisplayGamma.WarmthPercentToKelvin(percent);
        RefreshSceneUi();

        _warmthDebouncer.Trigger(() =>
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                ((App)System.Windows.Application.Current).ApplyManualColorTemp(kelvin);
                RefreshSceneUi();
            });
        });
    }

    private void WarmthRow_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        WarmthSlider.Value = Math.Clamp(
            WarmthSlider.Value + Math.Sign(e.Delta) * WarmthWheelStepPercent,
            WarmthSlider.Minimum,
            WarmthSlider.Maximum);
        e.Handled = true;
    }

    private void RoomLampSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressLampEvent || !IsInitialized)
            return;

        _lampUserInteracted = true;
        var percent = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        RoomLampValueLabel.Text = percent > 0 ? $"{percent}%" : "Off";
        _suppressLampEvent = true;
        RoomLampPowerToggle.IsChecked = percent > 0;
        _suppressLampEvent = false;
        RefreshSceneUi();

        var generation = _rowGeneration;
        _lampDebouncer.Trigger(() => DispatchRoomLampState(percent > 0, percent, generation));
    }

    private void RoomLampPowerToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressLampEvent || !IsInitialized)
            return;

        _lampUserInteracted = true;
        var app = (App)System.Windows.Application.Current;
        var turnOn = RoomLampPowerToggle.IsChecked == true;
        var targetPercent = turnOn ? (app.RoomLighting?.LastNonZeroBrightness ?? 50) : 0;

        _suppressLampEvent = true;
        RoomLampSlider.Value = targetPercent;
        RoomLampValueLabel.Text = targetPercent > 0 ? $"{targetPercent}%" : "Off";
        _suppressLampEvent = false;

        var generation = _rowGeneration;
        _ = Task.Run(() => DispatchRoomLampState(turnOn, targetPercent, generation));
    }

    private void RoomLampRow_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        RoomLampSlider.Value = Math.Clamp(
            RoomLampSlider.Value + Math.Sign(e.Delta) * WheelStepPercent,
            RoomLampSlider.Minimum,
            RoomLampSlider.Maximum);
        e.Handled = true;
    }

    private void DispatchRoomLampState(bool on, int percent, int generation)
    {
        _ = Dispatcher.BeginInvoke(async () =>
        {
            var app = (App)System.Windows.Application.Current;
            var result = await app.ApplyManualLampStateAsync(on, percent);
            if (generation != _rowGeneration)
                return;

            if (result.Success)
            {
                RoomLampWarningIcon.Visibility = Visibility.Collapsed;
            }
            else
            {
                RoomLampWarningIcon.Visibility = Visibility.Visible;
                RoomLampWarningIcon.ToolTip = result.Message;
            }
            RefreshSceneUi();
        });
    }

    private void SceneDayBtn_Click(object sender, RoutedEventArgs e) => ApplySceneById("day");
    private void SceneReadingBtn_Click(object sender, RoutedEventArgs e) => ApplySceneById("reading");
    private void SceneNightBtn_Click(object sender, RoutedEventArgs e) => ApplySceneById("night");
    private void SceneCinemaBtn_Click(object sender, RoutedEventArgs e) => ApplySceneById("cinema");

    private void ApplySceneById(string sceneId)
    {
        var scene = LightingScenes.FindById(sceneId);
        if (scene is null)
            return;

        ((App)System.Windows.Application.Current).ApplyScene(scene);
        RebuildMonitorRows();
        RefreshAutoModeUi();
        if (_settings.RoomLightingEnabled && _settings.RoomLightingApplyWithScenes && scene.DefaultLampBrightness is { } lampPct)
            ApplyRoomLampUiState(lampPct, null);
    }

    private void LinkMonitorsToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.SyncMonitors = LinkMonitorsToggle.IsChecked == true;
        _settings.Save();
        RebuildMonitorRows();
        if (IsVisible)
        {
            ResizeToFitContent();
            WindowPositioning.AnchorToWorkAreaBottom(this);
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
        => ((App)System.Windows.Application.Current).ShowSettings();

    private void ScheduleModeToggle_Click(object sender, RoutedEventArgs e) => SetAutoBrightnessMode(AutoBrightnessMode.Schedule);
    private void AmbientModeToggle_Click(object sender, RoutedEventArgs e) => SetAutoBrightnessMode(AutoBrightnessMode.Ambient);

    private void SetAutoBrightnessMode(AutoBrightnessMode mode)
    {
        _settings.AutoBrightnessMode = _settings.AutoBrightnessMode == mode ? AutoBrightnessMode.Off : mode;
        _settings.ActiveSceneId = null;
        _settings.Save();
        ((App)System.Windows.Application.Current).ApplyAutoBrightnessMode();
        RefreshAutoModeUi();
    }
}
