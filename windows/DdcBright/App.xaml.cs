using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using Wpf.Ui.Appearance;

namespace DdcBright;

public partial class App : System.Windows.Application
{
    private const int TrayScrollStepPercent = 5;
    private const string ReleasesUrl = "https://github.com/mvrck19/ddcbright/releases";
    private static readonly HttpClient UpdateHttpClient = new();
    private static readonly IReadOnlyDictionary<HotkeyAction, bool> EmptyHotkeyStatus = new Dictionary<HotkeyAction, bool>();

    private Mutex? _singleInstanceMutex;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private TrayIconScrollHook? _trayScrollHook;
    private GlobalHotkeyManager? _hotkeys;
    private readonly Debouncer _trayScrollDebouncer = new(TimeSpan.FromMilliseconds(80));
    private readonly Debouncer _calibrationSaveDebouncer = new(TimeSpan.FromMilliseconds(500));
    private readonly Debouncer _colorTempSaveDebouncer = new(TimeSpan.FromMilliseconds(300));
    private int? _trayBrightnessEstimate;
    private int _currentColorTempKelvin = DisplayGamma.NeutralColorTempKelvin;
    private AppRuleMatch? _activeRuleOverride;
    private int? _savedBrightnessBeforeRule;
    private int? _savedColorTempBeforeRule;
    private LampState? _savedLampStateBeforeRule;
    private AutoBrightnessMode _lastActiveAutoMode = AutoBrightnessMode.Schedule;
    private FlyoutWindow? _flyout;
    private SettingsWindow? _settingsWindow;
    private Settings? _settings;
    private DisplayController? _displayController;
    private AppRulesWatcher? _appRulesWatcher;
    private RoomLightingController? _roomLighting;
    private LocalApiServer? _localApiServer;
    private BrightnessScheduler? _scheduler;
    private AmbientLightSensor? _ambientSensor;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        CrashReporting.Initialize();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // `ddcbright.exe --render-preview <dir>` renders the flyout/settings
        // windows to PNG without showing them, for eyeballing XAML changes
        // in a script or a locked/headless session -- skips tray icon,
        // autostart, and scheduler setup entirely.
        if (GetArgValue(e.Args, "--render-preview") is { } previewDir)
        {
            RenderPreview(previewDir);
            Shutdown();
            return;
        }

        if (e.Args.Contains("--test-debouncer"))
        {
            TestDebouncer();
            return;
        }

        if (e.Args.Contains("--test-flyout-resize"))
        {
            TestFlyoutResize();
            return;
        }

        if (e.Args.Contains("--test-hook-stall"))
        {
            TestHookStall();
            return;
        }

        // `ddcbright.exe --ui-test-settings` opens the Settings window on a
        // throwaway in-memory Settings object (never touches settings.json)
        // and keeps running -- for the DdcBright.UiTests project (FlaUI) to
        // attach to and drive via real UI Automation. No Shutdown() here:
        // unlike the other self-checks below, this one needs the Dispatcher
        // to keep pumping so the external tool can interact with it.
        //
        // _settings/_scheduler/_ambientSensor must be set up for real (not
        // skipped along with the tray/mutex/autostart below) -- clicking a
        // mode button in Settings calls ApplyAutoBrightnessMode() on this
        // App instance, which NullReferenceExceptions without them. Found by
        // the very first UI test run against this flag.
        if (e.Args.Contains("--ui-test-settings"))
        {
            _settings = new Settings();
            _scheduler = new BrightnessScheduler(_settings);
            _ambientSensor = new AmbientLightSensor(_settings);
            _settingsWindow = new SettingsWindow(_settings)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 40,
                Top = 10,
            };
            _settingsWindow.Show();
            return;
        }

        // `ddcbright.exe --test-ambient-light` does one webcam capture using
        // the saved camera choice and reports exactly what happened --
        // useful for checking whether an unsupported/old webcam is even
        // detected, without opening the UI or needing Ambient mode running.
        if (e.Args.Contains("--test-ambient-light"))
        {
            TestAmbientLight();
            return;
        }

        // Used by the installer's uninstaller, run before the exe it points
        // at gets deleted -- the app registers its own autostart entry on
        // every launch, so it also owns cleaning it up.
        if (e.Args.Contains("--unregister-autostart"))
        {
            Autostart.Unregister();
            Shutdown();
            return;
        }

        // Prevents duplicate tray icons if launched twice, and doubles as
        // the AppMutex the installer checks before install/uninstall so it
        // can prompt to close a running instance first. Only kept (and
        // later released) when this instance actually owns it -- a mutex
        // object that lost the race still gets a real handle back, and
        // ReleaseMutex() on one you don't own throws.
        var mutex = new Mutex(true, "DdcBright-SingleInstance", out var createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }
        _singleInstanceMutex = mutex;

        _settings = Settings.Load();
        ApplyTheme(_settings.Theme);

        // Reconciled on every startup, not just when the Settings toggle is
        // clicked -- also cleans up the Run key for anyone who had it
        // registered under an older version (always-on) and then turns it off.
        // Skip during isolated test runs (DDCBRIGHT_SETTINGS_PATH set).
        if (Environment.GetEnvironmentVariable("DDCBRIGHT_SETTINGS_PATH") is null)
        {
            if (_settings.LaunchAtStartup) Autostart.Register(); else Autostart.Unregister();
        }

        _displayController = new DisplayController();
        _roomLighting = new RoomLightingController(_settings);
        _currentColorTempKelvin = _settings.ManualColorTempKelvin;
        _scheduler = new BrightnessScheduler(
            _settings,
            percent => NotifyBrightnessUpdated(percent),
            _displayController,
            onLampBrightnessApplied: lampPct => _ = ApplyAutoLampBrightnessAsync(lampPct),
            onColorTempApplied: NotifyColorTempUpdated);
        _ambientSensor = new AmbientLightSensor(
            _settings,
            percent => NotifyBrightnessUpdated(percent),
            _displayController,
            externalLuxReader: ct => _roomLighting.ReadExternalLuxAsync(ct),
            isInLampCooldown: () => _roomLighting.IsWithinAmbientCooldown(),
            onLampBrightnessApplied: lampPct => _ = ApplyAutoLampBrightnessAsync(lampPct),
            onColorTempApplied: NotifyColorTempUpdated);
        if (_settings.AutoBrightnessMode != AutoBrightnessMode.Off)
            _lastActiveAutoMode = _settings.AutoBrightnessMode;
        ApplyAutoBrightnessMode();

        _localApiServer = new LocalApiServer(new AppLocalApiHandler(this));
        ApplyLocalApiSettings();

        _appRulesWatcher = new AppRulesWatcher(_settings, OnAppRuleMatchChanged);
        _appRulesWatcher.RefreshSubscription();

        _flyout = new FlyoutWindow(_settings);
        _hotkeys = new GlobalHotkeyManager(OnHotkeyPressed);
        _ = ApplyHotkeys();

        using var iconStream = System.Reflection.Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("sun.ico")!;
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(iconStream),
            Visible = true,
            Text = "DDCBright",
        };

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Settings…", null, (_, _) => ShowSettings());
        menu.Items.Add("About", null, (_, _) => ShowAbout());
        menu.Items.Add("Check for Updates", null, async (_, _) => await CheckForUpdatesAsync());
        menu.Items.Add("Quit", null, (_, _) => Shutdown());
        _trayIcon.ContextMenuStrip = menu;

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == System.Windows.Forms.MouseButtons.Left)
            {
                _flyout!.ShowNearCursor();
            }
        };

        // Scroll wheel over the tray icon adjusts every monitor's brightness
        // directly, without opening the flyout. The running percentage shows
        // in the tray tooltip -- no separate OSD popup, since that just
        // duplicated it on screen. The hook callback runs synchronously on
        // the low-level global input pipeline -- ALL system mouse input
        // stalls while it runs, so it must never touch hardware directly.
        // Each notch only updates an in-memory target (cheap: no hardware
        // I/O, safe to do inline) and refreshes the OSD from it; a debounced
        // flush (on a thread-pool thread, well after the hook returns)
        // writes that settled target to the monitors once scrolling pauses.
        // Tracking a target in software like this -- rather than reading
        // hardware brightness and adding a delta on every notch -- also
        // sidesteps a real DDC/CI quirk: many monitors don't commit a
        // SetBrightness write in time for an immediate re-read, so
        // Get-then-Set once per notch in quick succession can make separate
        // notches race the hardware and stomp on each other.
        // Skip installing the hook entirely while a debugger is attached.
        // Windows serializes global mouse input through WH_MOUSE_LL hooks:
        // if the owning thread stops responding -- suspended at
        // a breakpoint (which pauses every thread, the hook's own included), or torn down mid-restart during an edit/rebuild/
        // relaunch cycle -- system-wide mouse input can stall until this
        // hook responds or Windows' hook-timeout kicks in
        // (HKCU\Control Panel\Desktop\LowLevelHooksTimeout). Scroll-to-
        // adjust over the tray icon is a nicety, not worth that risk during
        // development.
        if (!System.Diagnostics.Debugger.IsAttached)
        {
            // BeginInvoke, not Invoke: the hook runs on its own thread and
            // must return immediately even while the UI thread is busy.
            _trayScrollHook = new TrayIconScrollHook(_trayIcon, direction => Dispatcher.BeginInvoke(() => NudgeBrightness(direction)));
        }

        // Seed the estimate and warm LastKnown/LastKnownMax caches for every
        // monitor once, off the UI thread, so the very first hook invocation
        // and flyout open don't have to block on DDC/CI reads. Then warm VCP
        // capabilities (slow over I2C) and apply any saved color temperature.
        Task.Run(() =>
        {
            var monitors = MonitorControl.GetMonitors();
            int? firstReading = null;
            for (var i = 0; i < monitors.Count; i++)
            {
                var reading = MonitorControl.GetBrightness(monitors[i]);
                if (i == 0)
                    firstReading = reading;
            }
            NotifyBrightnessUpdated(firstReading ?? 50, onlyIfUnset: true);

            if (_settings.PreferHardwareColorTemp)
            {
                foreach (var monitor in monitors)
                {
                    if (!monitor.IsInternal)
                        _ = MonitorControl.GetCapabilities(monitor);
                }
            }

            if (_settings.ManualColorTempKelvin < DisplayGamma.NeutralColorTempKelvin
                && _settings.AutoBrightnessMode == AutoBrightnessMode.Off)
            {
                _displayController.SetAllMonitorsColorTemp(_settings, _settings.ManualColorTempKelvin);
            }
        });

        // Debug affordance: `ddcbright.exe --show` opens the flyout
        // immediately instead of waiting for a tray click, so it can be
        // screenshotted/tested without simulating a click on the tray icon
        // (notoriously unreliable to automate -- it lives in the shell's
        // process, not this one).
        if (e.Args.Contains("--show"))
        {
            _flyout.ShowNearCursor();
        }
        if (e.Args.Contains("--settings"))
        {
            ShowSettings();
        }
        if (e.Args.Contains("--ambient-test"))
        {
            // Test-only: force Ambient mode for this run without touching
            // the persisted settings file.
            _settings.AutoBrightnessMode = AutoBrightnessMode.Ambient;
            ApplyAutoBrightnessMode();
        }

        // `ddcbright.exe --test-crash` deliberately throws once the message
        // loop is pumping, to verify CrashReporting end-to-end (local
        // crash.log). Deferred via BeginInvoke
        // rather than thrown synchronously here -- OnStartup runs before
        // the Dispatcher starts pumping, so a synchronous throw would hit
        // AppDomain.UnhandledException instead of the far more common
        // real-world path, DispatcherUnhandledException.
        if (e.Args.Contains("--test-crash"))
        {
            Dispatcher.BeginInvoke(new Action(() =>
                throw new InvalidOperationException("Test crash via --test-crash")));
        }
    }

    public void ShowSettings()
    {
        if (_settingsWindow is null || !_settingsWindow.IsLoaded)
            _settingsWindow = new SettingsWindow(_settings!);

        // Same show-hidden-then-measure-then-reposition trick as
        // FlyoutWindow.ShowNearCursor -- ActualHeight isn't known until
        // after a real Show(), and this needs it to land next to the tray
        // icon instead of wherever Windows would otherwise default a new
        // window to.
        _settingsWindow.Opacity = 0;
        _settingsWindow.Show();
        _settingsWindow.UpdateLayout();
        WindowPositioning.NearCursor(_settingsWindow);
        _settingsWindow.Opacity = 1;
        _settingsWindow.Activate();
    }

    public static void ApplyTheme(ThemePreference preference)
    {
        switch (preference)
        {
            case ThemePreference.Light:
                ApplicationThemeManager.Apply(ApplicationTheme.Light);
                break;
            case ThemePreference.Dark:
                ApplicationThemeManager.Apply(ApplicationTheme.Dark);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme();
                break;
        }
    }

    public void ApplyAutoBrightnessMode()
    {
        _scheduler?.Stop();
        _ambientSensor?.Stop();

        if (_settings!.AutoBrightnessMode != AutoBrightnessMode.Off)
            _lastActiveAutoMode = _settings.AutoBrightnessMode;

        switch (_settings.AutoBrightnessMode)
        {
            case AutoBrightnessMode.Schedule:
                _scheduler!.Start();
                break;
            case AutoBrightnessMode.Ambient:
                _ambientSensor!.Start();
                break;
            default:
                if (_displayController is not null)
                {
                    _currentColorTempKelvin = _settings.ManualColorTempKelvin;
                    var manualKelvin = _settings.ManualColorTempKelvin;
                    _ = Task.Run(() =>
                    {
                        _displayController.RestoreAllContrast();
                        _displayController.SetAllMonitorsColorTemp(_settings, manualKelvin);
                    });
                }
                break;
        }
    }

    internal DisplayController? DisplayController => _displayController;
    internal RoomLightingController? RoomLighting => _roomLighting;
    internal LocalApiServer? LocalApi => _localApiServer;
    internal int CurrentColorTempKelvin => _currentColorTempKelvin;

    internal void NotifyColorTempUpdated(int kelvin)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => NotifyColorTempUpdated(kelvin));
            return;
        }

        _currentColorTempKelvin = Math.Clamp(kelvin, DisplayGamma.MinColorTempKelvin, DisplayGamma.NeutralColorTempKelvin);
        if (_flyout is { IsVisible: true })
            _flyout.RefreshWarmthUi();
    }

    private async Task ApplyAutoLampBrightnessAsync(int lampPercent)
    {
        if (_roomLighting is null)
            return;

        _ = await _roomLighting.SetBrightnessPercentAsync(lampPercent).ConfigureAwait(false);
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_flyout is { IsVisible: true })
                _flyout.RefreshRoomLampUi();
        });
    }

    internal IReadOnlyDictionary<HotkeyAction, bool> HotkeyRegistrationStatus =>
        _hotkeys?.RegistrationStatus ?? EmptyHotkeyStatus;

    internal IReadOnlyDictionary<HotkeyAction, bool> ApplyHotkeys() =>
        _hotkeys is null ? EmptyHotkeyStatus : _hotkeys.RegisterAll(_settings!);

    internal void SuspendHotkeys() => _hotkeys?.UnregisterAll();

    internal void NotifyScheduleSettingsChanged(bool forceReapply = false) =>
        _scheduler?.NotifySettingsChanged(forceReapply);

    internal void NotifyAmbientSettingsChanged(bool reapplyLamp = false) =>
        _ambientSensor?.NotifySettingsChanged(reapplyLamp);

    internal void RefreshAppRulesWatcher() => _appRulesWatcher?.RefreshSubscription();

    internal void OnRoomLightingSettingsChanged()
    {
        _roomLighting?.InvalidateClient();
        if (_settings?.AutoBrightnessMode == AutoBrightnessMode.Schedule)
            _scheduler?.NotifySettingsChanged(forceReapply: true);
        else if (_settings?.AutoBrightnessMode == AutoBrightnessMode.Ambient)
            _ambientSensor?.NotifySettingsChanged(reapplyLamp: true);
    }

    internal void ApplyLocalApiSettings()
    {
        if (_localApiServer is null || _settings is null)
            return;

        if (_settings.LocalApiEnabled)
            _ = _localApiServer.Start(_settings.LocalApiPort);
        else
            _localApiServer.Stop();
    }

    internal Task<LampStatusResult> ApplyManualLampStateAsync(bool on, int brightness)
    {
        if (_roomLighting is null || _settings is null)
            return Task.FromResult(new LampStatusResult(false, null, "Room lighting is unavailable."));

        _ambientSensor?.NotifyManualLampOverride();

        if (_settings.ActiveSceneId is not null)
        {
            _settings.ActiveSceneId = null;
            _calibrationSaveDebouncer.Trigger(_settings.Save);
        }

        return _roomLighting.SetStateAsync(on, brightness);
    }

    internal void ApplyScene(LightingScene scene)
    {
        _settings!.ActiveSceneId = scene.Id;
        _settings.AutoBrightnessMode = AutoBrightnessMode.Off;
        _settings.ManualColorTempKelvin = scene.ColorTempKelvin;
        _settings.Save();
        ApplyAutoBrightnessMode();

        _currentColorTempKelvin = scene.ColorTempKelvin;
        NotifyBrightnessUpdated(scene.Brightness);

        if (_displayController is not null)
        {
            _ = Task.Run(() =>
            {
                _displayController.SetAllMonitorsBrightness(_settings, scene.Brightness);
                _displayController.SetAllMonitorsAutoContrast(_settings, scene.Brightness);
                _displayController.SetAllMonitorsColorTemp(_settings, scene.ColorTempKelvin);
            });
        }

        if (_settings.RoomLightingEnabled
            && _settings.RoomLightingApplyWithScenes
            && scene.DefaultLampBrightness is { } lampPercent
            && _roomLighting is not null)
        {
            _ = _roomLighting.SetBrightnessPercentAsync(lampPercent);
        }
    }

    internal void ApplyManualColorTemp(int kelvin)
    {
        var clamped = Math.Clamp(kelvin, DisplayGamma.MinColorTempKelvin, DisplayGamma.NeutralColorTempKelvin);
        _settings!.ManualColorTempKelvin = clamped;
        _settings.ActiveSceneId = null;
        _currentColorTempKelvin = clamped;
        _ambientSensor?.NotifyManualColorTempOverride(clamped);
        _colorTempSaveDebouncer.Trigger(_settings.Save);

        if (_displayController is not null)
            _ = Task.Run(() => _displayController.SetAllMonitorsColorTemp(_settings, clamped));
    }

    internal void OnAutoContrastSettingChanged()
    {
        if (!_settings!.AutoAdjustContrast)
            _ = Task.Run(() => _displayController?.RestoreAllContrast());
        else if (_settings.AutoBrightnessMode == AutoBrightnessMode.Ambient)
            _ambientSensor?.NotifySettingsChanged();
        else if (_settings.AutoBrightnessMode == AutoBrightnessMode.Schedule)
            _scheduler?.NotifySettingsChanged(forceReapply: true);
    }

    internal void OnSubZeroSettingChanged()
    {
        if (!_settings!.AllowSubZeroDimming)
        {
            _displayController?.ClearOverlays();
            if (_trayBrightnessEstimate is < 0)
                NotifyBrightnessUpdated(0);
        }
    }

    internal void OnColorTempBackendChanged()
    {
        if (_displayController is null)
            return;

        var kelvin = _currentColorTempKelvin;
        var settings = _settings!;
        _ = Task.Run(() =>
        {
            if (settings.PreferHardwareColorTemp)
            {
                foreach (var monitor in MonitorControl.GetMonitors())
                {
                    if (!monitor.IsInternal)
                        _ = MonitorControl.GetCapabilities(monitor);
                }
            }
            _displayController.SetAllMonitorsColorTemp(settings, kelvin);
        });
    }

    private void OnAppRuleMatchChanged(AppRuleMatch? match)
    {
        if (_displayController is null || _settings is null)
            return;

        if (match is not null)
        {
            if (_activeRuleOverride is null)
            {
                _savedBrightnessBeforeRule = _trayBrightnessEstimate;
                _savedColorTempBeforeRule = _currentColorTempKelvin;
                _savedLampStateBeforeRule = _roomLighting?.LastKnownState;
            }

            _activeRuleOverride = match;
            if (match.Action == AppRuleAction.PauseColorAndDim)
            {
                _displayController.ClearOverlays();
                _displayController.RestoreAllContrast();
                _displayController.SetAllMonitorsColorTemp(_settings, DisplayGamma.NeutralColorTempKelvin);
            }
            else if (match.Action == AppRuleAction.ApplyScene && LightingScenes.FindById(match.SceneId) is { } scene)
            {
                _displayController.SetAllMonitorsBrightness(_settings, scene.Brightness);
                _displayController.SetAllMonitorsColorTemp(_settings, scene.ColorTempKelvin);
                if (_settings.RoomLightingEnabled
                    && _settings.RoomLightingApplyWithScenes
                    && scene.DefaultLampBrightness is { } lampPercent
                    && _roomLighting is not null)
                {
                    _ = _roomLighting.SetBrightnessPercentAsync(lampPercent);
                }
            }
        }
        else if (_activeRuleOverride is not null)
        {
            _activeRuleOverride = null;
            var restoreTemp = _savedColorTempBeforeRule ?? _settings.ManualColorTempKelvin;
            var restoreBrightness = _savedBrightnessBeforeRule;
            var restoreLamp = _savedLampStateBeforeRule;
            _savedBrightnessBeforeRule = null;
            _savedColorTempBeforeRule = null;
            _savedLampStateBeforeRule = null;

            _displayController.SetAllMonitorsColorTemp(_settings, restoreTemp);
            if (_settings.AutoBrightnessMode == AutoBrightnessMode.Schedule)
                _scheduler?.NotifySettingsChanged(forceReapply: true);
            else if (_settings.AutoBrightnessMode == AutoBrightnessMode.Ambient)
                _ambientSensor?.ReapplyLastBrightness();
            else if (restoreBrightness is { } bright)
                _displayController.SetAllMonitorsBrightness(_settings, bright);

            if (restoreLamp is not null
                && _roomLighting is not null
                && _settings.RoomLightingEnabled
                && !(_settings.AutoBrightnessMode == AutoBrightnessMode.Schedule && _settings.RoomLightingFollowSchedule)
                && !(_settings.AutoBrightnessMode == AutoBrightnessMode.Ambient && _settings.RoomLightingFollowAmbient))
            {
                _ = _roomLighting.SetStateAsync(restoreLamp.On, restoreLamp.BrightnessPercent);
            }
        }
    }

    internal void NotifyMonitorOffsetsChanged()
    {
        switch (_settings!.AutoBrightnessMode)
        {
            case AutoBrightnessMode.Schedule:
                _scheduler?.NotifySettingsChanged(forceReapply: true);
                break;
            case AutoBrightnessMode.Ambient:
                _ambientSensor?.ReapplyLastBrightness();
                break;
            default:
                if (_settings.SyncMonitors && _trayBrightnessEstimate is { } current)
                    _trayScrollDebouncer.Trigger(() => SetAllMonitorsBrightness(current));
                break;
        }
    }

    internal static AutoBrightnessMode GetNextToggledAutoMode(AutoBrightnessMode current, AutoBrightnessMode lastActive) =>
        current != AutoBrightnessMode.Off
            ? AutoBrightnessMode.Off
            : (lastActive == AutoBrightnessMode.Off ? AutoBrightnessMode.Schedule : lastActive);

    private void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.BrightnessUp:
                NudgeBrightness(1);
                break;
            case HotkeyAction.BrightnessDown:
                NudgeBrightness(-1);
                break;
            case HotkeyAction.ToggleAutoMode:
                _settings!.AutoBrightnessMode = GetNextToggledAutoMode(_settings.AutoBrightnessMode, _lastActiveAutoMode);
                _settings.ActiveSceneId = null;
                _settings.Save();
                ApplyAutoBrightnessMode();
                if (_flyout is { IsVisible: true })
                    _flyout.RefreshAutoModeUi();
                break;
        }
    }

    private void NudgeBrightness(int direction)
    {
        if (_trayBrightnessEstimate is not { } current) return; // startup read hasn't landed yet
        var min = _settings!.AllowSubZeroDimming ? DimOverlayManager.MinSubZeroBrightness : 0;
        var target = Math.Clamp(current + direction * TrayScrollStepPercent, min, 100);
        NotifyBrightnessUpdated(target);
        _trayScrollDebouncer.Trigger(() =>
        {
            OnManualBrightnessChange(target);
            SetAllMonitorsBrightness(target);
        });
    }

    // A manual brightness change (flyout slider, tray scroll wheel). In
    // Ambient mode it's a correction: the sensor learns "at this room light,
    // I want this" and Ambient keeps running. Otherwise it should stick
    // instead of getting silently overwritten by the scheduler's next tick,
    // so the mode drops back to Off. Callers can invoke this many times per
    // second (slider drag, rapid scroll notches): learning is in-memory and
    // the save is debounced; exiting is a no-op after the first call.
    public void OnManualBrightnessChange(int percent)
    {
        if (_settings!.ActiveSceneId is not null)
        {
            _settings.ActiveSceneId = null;
            _calibrationSaveDebouncer.Trigger(_settings.Save);
        }

        if (_settings.AutoBrightnessMode == AutoBrightnessMode.Ambient && _ambientSensor!.Calibrate(Math.Clamp(percent, 0, 100)))
        {
            _calibrationSaveDebouncer.Trigger(_settings.Save);
            return;
        }
        ExitAutoModeIfActive();
    }

    private void ExitAutoModeIfActive()
    {
        if (_settings!.AutoBrightnessMode == AutoBrightnessMode.Off) return;
        _settings.AutoBrightnessMode = AutoBrightnessMode.Off;
        _settings.Save();
        ApplyAutoBrightnessMode();
    }

    // Hovering the tray icon shows the current brightness rather than the
    // app name -- that's more useful at a glance, and "DdcBright" is
    // already visible from the icon itself being in the tray.
    internal void NotifyBrightnessUpdated(int percent, bool onlyIfUnset = false)
    {
        var min = _settings?.AllowSubZeroDimming == true ? DimOverlayManager.MinSubZeroBrightness : 0;
        var clamped = Math.Clamp(percent, min, 100);
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => NotifyBrightnessUpdated(clamped, onlyIfUnset));
            return;
        }

        if (onlyIfUnset && _trayBrightnessEstimate is not null)
            return;

        _trayBrightnessEstimate = clamped;
        if (_trayIcon is not null)
            _trayIcon.Text = $"{clamped}%";
    }

    private void SetAllMonitorsBrightness(int baseValue)
    {
        if (_displayController is not null)
        {
            _displayController.SetAllMonitorsBrightness(_settings!, baseValue);
            return;
        }

        foreach (var monitor in MonitorControl.GetMonitors())
            MonitorControl.SetBrightness(monitor, _settings!.GetEffectiveBrightness(monitor.DeviceId, baseValue));
    }

    private static void TestFlyoutResize()
    {
        var log = new List<string>();
        try
        {
            // Reported repro: SAME content both times, just open/close/reopen.
            var settings = new Settings { AutoBrightnessMode = AutoBrightnessMode.Off };

            var flyout = new FlyoutWindow(settings);
            flyout.ShowNearCursor();
            var tallHeight = flyout.ActualHeight;
            log.Add($"First open height: {tallHeight:F0}px");

            flyout.Hide();
            flyout.ShowNearCursor();
            var shortHeight = flyout.ActualHeight;
            log.Add($"Second open (same content) height: {shortHeight:F0}px");

            log.Add(Math.Abs(shortHeight - tallHeight) < 1
                ? "RESULT: PASS (same height both opens)"
                : $"RESULT: FAIL (height changed by {shortHeight - tallHeight:F0}px on re-open with identical content)");

            // Reported repro #2: toggling a mode on then off again IN PLACE
            // (header icon click, not a Hide/Show cycle) used to leave the
            // window stuck at the taller "mode on" height instead of
            // shrinking back down once AutoBrightnessSection collapsed again.
            // The meaningful invariant isn't "matches some earlier
            // measurement" (ShowNearCursor's own reset turned out to settle
            // at a slightly-too-wide/tall fixed point across repeated opens
            // in testing, unrelated to this fix) -- it's "shrinking removes
            // exactly what the section was contributing," i.e. no leftover
            // blank gap where its content used to be.
            settings.AutoBrightnessMode = AutoBrightnessMode.Schedule;
            flyout.RefreshAutoModeUi();
            var onHeight = flyout.ActualHeight;
            var sectionHeight = flyout.AutoBrightnessSection.ActualHeight;
            log.Add($"On (Schedule) height: {onHeight:F0}px, section height: {sectionHeight:F0}px");

            settings.AutoBrightnessMode = AutoBrightnessMode.Off;
            flyout.RefreshAutoModeUi();
            var backToOffHeight = flyout.ActualHeight;
            var expectedOffHeight = onHeight - sectionHeight;
            log.Add($"Back to Off height: {backToOffHeight:F0}px (expected {expectedOffHeight:F0}px)");

            log.Add(Math.Abs(backToOffHeight - expectedOffHeight) < 1
                ? "RESULT: PASS (shrinks back by exactly the section's height, no leftover gap)"
                : $"RESULT: FAIL (leftover gap of {backToOffHeight - expectedOffHeight:F0}px after in-place mode toggle)");

            flyout.Close();
        }
        catch (Exception ex)
        {
            log.Add($"RESULT: FAIL - {ex}");
        }

        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "ddcbright_flyout_resize_test.txt"), log);
        Current.Shutdown();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    // Reported repro: the PC "froze" while the flyout was slow to open.
    // Windows routes every system-wide mouse event through each WH_MOUSE_LL
    // hook's owning thread and waits for it -- so if that's the UI thread,
    // any UI stall stalls the mouse for the whole desktop. Checks that the
    // tray scroll hook keeps answering while the UI thread is busy.
    private static void TestHookStall()
    {
        var log = new List<string>();
        try
        {
            using var icon = new System.Windows.Forms.NotifyIcon();
            using var hook = new TrayIconScrollHook(icon, _ => { });

            // Nudge the cursor and time how long until it actually moves --
            // Windows only moves it once every LL hook has let the event
            // through, so this is exactly the freeze that was reported.
            var start = System.Windows.Forms.Cursor.Position;
            var stopwatch = Stopwatch.StartNew();
            long latency = -1;
            // From another thread: when the hook's own thread injects input,
            // Windows services the hook right there inside mouse_event.
            new Thread(() => mouse_event(0x0001 /* MOUSEEVENTF_MOVE */, 10, 0, 0, UIntPtr.Zero)).Start();
            // Busy-wait, not Sleep/Wait: an STA wait can pump messages and
            // service the hook, which a genuinely stuck UI thread wouldn't.
            while (stopwatch.ElapsedMilliseconds < 1500)
            {
                if (latency < 0 && System.Windows.Forms.Cursor.Position != start) latency = stopwatch.ElapsedMilliseconds;
                Thread.SpinWait(1000);
            }
            System.Windows.Forms.Cursor.Position = start;

            log.Add($"Cursor moved {latency}ms after the mouse event (-1 = not within the 1500ms block) while the UI thread was blocked for 1500ms");
            log.Add(latency is >= 0 and < 100
                ? "RESULT: PASS (mouse input not held up by a busy UI thread)"
                : "RESULT: FAIL (a busy UI thread stalls system-wide mouse input)");
        }
        catch (Exception ex)
        {
            log.Add($"RESULT: FAIL - {ex}");
        }

        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "ddcbright_hook_stall_test.txt"), log);
        Current.Shutdown();
    }

    private static void TestDebouncer()
    {
        var log = new List<string>();
        var fireCount = 0;
        var lastValue = 0;
        var debouncer = new Debouncer(TimeSpan.FromMilliseconds(50));

        try
        {
            for (var burst = 1; burst <= 3; burst++)
            {
                var b = burst;
                for (var i = 0; i < 5; i++)
                {
                    debouncer.Trigger(() =>
                    {
                        Interlocked.Increment(ref fireCount);
                        lastValue = b;
                    });
                    Thread.Sleep(10);
                }
                Thread.Sleep(150); // let it settle and fire before starting the next burst
                log.Add($"Burst {burst}: fireCount={fireCount} (expected {burst}), lastValue={lastValue} (expected {burst})");
            }
            log.Add("RESULT: PASS (no exception across 3 settle-then-trigger-again cycles)");
        }
        catch (Exception ex)
        {
            log.Add($"RESULT: FAIL - {ex}");
        }

        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "ddcbright_debouncer_test.txt"), log);
        Current.Shutdown();
    }

    private static void TestAmbientLight()
    {
        var log = new List<string>();
        try
        {
            var settings = Settings.Load();

            // Task.Run, not a direct .GetAwaiter().GetResult(), matters here:
            // this runs during OnStartup, before Application.Run has started
            // pumping the Dispatcher. A direct blocking wait would capture
            // the (not-yet-pumping) DispatcherSynchronizationContext for each
            // `await` inside AmbientLightSensor, and every continuation would
            // then sit queued forever waiting for a message loop that can't
            // run because this very call is blocking it -- a classic
            // sync-over-async deadlock. Task.Run hops onto a thread-pool
            // thread with no captured context, so awaits resume there instead.
            var cameras = Task.Run(AmbientLightSensor.GetAvailableCamerasAsync).GetAwaiter().GetResult();
            log.Add(cameras.Count == 0
                ? "Cameras detected by Windows: none"
                : $"Cameras detected by Windows: {string.Join(", ", cameras.Select(c => c.Name))}");

            var result = Task.Run(() => AmbientLightSensor.CaptureOnceAsync(
                settings.AmbientCameraId,
                calibration: settings.AmbientCalibration,
                maxBrightness: settings.AmbientMaxBrightness,
                bias: settings.AmbientBrightnessBias)).GetAwaiter().GetResult();
            log.Add(result.Success
                ? $"RESULT: PASS - {result.Message} (luma={result.Luma})"
                : $"RESULT: FAIL - {result.Message}");
        }
        catch (Exception ex)
        {
            log.Add($"RESULT: FAIL - {ex}");
        }

        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "ddcbright_ambient_test.txt"), log);
        Current.Shutdown();
    }

    private static void RenderPreview(string outputDir)
    {
        Directory.CreateDirectory(outputDir);

        var settings = Settings.Load();
        ApplyTheme(settings.Theme);

        var flyout = new FlyoutWindow(settings);
        flyout.PrepareForPreview();
        PreviewRenderer.Render(flyout, Path.Combine(outputDir, "flyout.png"), width: 400);

        var settingsWindow = new SettingsWindow(settings);
        PreviewRenderer.Render(settingsWindow, Path.Combine(outputDir, "settings.png"), width: 460);
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        var index = Array.IndexOf(args, flag);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static async Task CheckForUpdatesAsync()
    {
        var currentVersion = typeof(App).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var result = await UpdateChecker.CheckAsync(UpdateHttpClient, currentVersion);

        switch (result.Status)
        {
            case UpdateCheckStatus.UpdateAvailable:
                var openReleases = System.Windows.MessageBox.Show(
                    $"v{result.LatestVersion} is available (you have v{currentVersion}).\n\nOpen the releases page?",
                    "Update Available", MessageBoxButton.YesNo);
                if (openReleases == MessageBoxResult.Yes)
                    Process.Start(new ProcessStartInfo(ReleasesUrl) { UseShellExecute = true });
                break;
            case UpdateCheckStatus.UpToDate:
                System.Windows.MessageBox.Show($"You're up to date (v{result.LatestVersion}).", "Check for Updates");
                break;
            default:
                System.Windows.MessageBox.Show("Couldn't check for updates. Please try again later.", "Check for Updates");
                break;
        }
    }

    private static void ShowAbout()
    {
        var rawVersion = typeof(App).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = string.IsNullOrWhiteSpace(rawVersion) ? "dev" : rawVersion.Split('+')[0];
        System.Windows.MessageBox.Show(
            $"DDCBright v{version}\n\n" +
            "This is a brightness control application.\n\n" +
            "For more information, please visit the project's GitHub page:\n" +
            "https://github.com/mvrck19/ddcbright\n\n" +
            "Icon made by Iconic Panda from Flaticon:\n" +
            "https://www.flaticon.com/free-icons/brightness",
            "About DDCBright");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _localApiServer?.Dispose();
        _appRulesWatcher?.Dispose();
        _hotkeys?.Dispose();
        _scheduler?.Stop();
        _ambientSensor?.Stop();
        _roomLighting?.Dispose();
        _displayController?.RestoreAll();
        _displayController?.Dispose();
        _trayScrollHook?.Dispose();
        _trayIcon?.Dispose();
        if (_singleInstanceMutex is not null)
        {
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();
        }
        base.OnExit(e);
    }

    private sealed class AppLocalApiHandler(App app) : ILocalApiHandler
    {
        public async Task<object> GetStatusAsync(CancellationToken ct)
        {
            return await app.Dispatcher.InvokeAsync(() =>
            {
                var settings = app._settings;
                var lamp = app._roomLighting?.LastKnownState;
                return (object)new
                {
                    brightness = app._trayBrightnessEstimate,
                    colorTempKelvin = app._currentColorTempKelvin,
                    autoMode = settings?.AutoBrightnessMode.ToString() ?? nameof(AutoBrightnessMode.Off),
                    activeScene = settings?.ActiveSceneId,
                    roomLightingEnabled = settings?.RoomLightingEnabled == true,
                    lamp = lamp is null
                        ? null
                        : new { on = lamp.On, brightness = lamp.BrightnessPercent },
                };
            });
        }

        public async Task<(int StatusCode, object Body)> SetBrightnessAsync(int value, CancellationToken ct)
        {
            var applied = await app.Dispatcher.InvokeAsync(() =>
            {
                var min = app._settings?.AllowSubZeroDimming == true ? DimOverlayManager.MinSubZeroBrightness : 0;
                var clamped = Math.Clamp(value, min, 100);
                app.NotifyBrightnessUpdated(clamped);
                app.OnManualBrightnessChange(clamped);
                _ = Task.Run(() => app.SetAllMonitorsBrightness(clamped));
                return clamped;
            });
            return (200, new { brightness = applied });
        }

        public async Task<(int StatusCode, object Body)> SetWarmthAsync(int kelvin, CancellationToken ct)
        {
            var applied = await app.Dispatcher.InvokeAsync(() =>
            {
                var clamped = Math.Clamp(kelvin, DisplayGamma.MinColorTempKelvin, DisplayGamma.NeutralColorTempKelvin);
                app.ApplyManualColorTemp(clamped);
                if (app._flyout is { IsVisible: true })
                    app._flyout.RefreshAutoModeUi();
                return clamped;
            });
            return (200, new { kelvin = applied });
        }

        public async Task<(int StatusCode, object Body)> ApplySceneAsync(string sceneId, CancellationToken ct)
        {
            var scene = LightingScenes.FindById(sceneId);
            if (scene is null)
                return (400, new { error = $"Unknown scene '{sceneId}'." });

            await app.Dispatcher.InvokeAsync(() =>
            {
                app.ApplyScene(scene);
                if (app._flyout is { IsVisible: true })
                    app._flyout.RefreshAutoModeUi();
            });
            return (200, new { scene = scene.Id, brightness = scene.Brightness, kelvin = scene.ColorTempKelvin, lampBrightness = scene.DefaultLampBrightness });
        }

        public async Task<(int StatusCode, object Body)> SetLampAsync(bool? on, int? brightness, CancellationToken ct)
        {
            var (enabled, targetOn, targetBrightness) = await app.Dispatcher.InvokeAsync(() =>
            {
                if (app._settings?.RoomLightingEnabled != true || app._roomLighting is null)
                    return (false, false, 0);

                var current = app._roomLighting.LastKnownState;
                var fallbackBrightness = app._roomLighting.LastNonZeroBrightness;
                var resolvedOn = on ?? (brightness is { } b ? b > 0 : current?.On ?? true);
                var resolvedBrightness = brightness ?? (resolvedOn ? (current is { On: true, BrightnessPercent: > 0 } ? current.BrightnessPercent : fallbackBrightness) : 0);
                if (!resolvedOn || resolvedBrightness <= 0)
                    return (true, false, 0);

                return (true, true, Math.Clamp(resolvedBrightness, 1, 100));
            });

            if (!enabled)
                return (400, new { error = "Room lighting is disabled." });

            var result = await app.ApplyManualLampStateAsync(targetOn, targetBrightness).ConfigureAwait(false);
            if (!result.Success)
                return (502, new { error = result.Message });

            var state = result.State ?? RoomLightingController.NormalizeState(targetOn, targetBrightness);
            return (200, new { on = state.On, brightness = state.BrightnessPercent });
        }
    }
}
