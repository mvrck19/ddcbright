using System.IO;
using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;
using Windows.Devices.Sensors;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using WinRT;

namespace DdcBright;

/// <summary>
/// Outcome of a single ambient-light capture attempt, used both by the
/// periodic sampling in <see cref="AmbientLightSensor"/> and by on-demand
/// callers (the Settings "Test now" button, the --test-ambient-light CLI
/// flag) that want to check whether the light sensor or webcam is readable.
/// </summary>
public record AmbientCaptureResult(bool Success, int? Luma, int? Brightness, string Message);

/// <summary>One learned correction: "at this room light, I want this brightness".</summary>
public record AmbientCalibrationPoint(int Luma, int Brightness);

/// <summary>
/// Estimates ambient light using Windows' built-in LightSensor when available
/// (and no specific camera is forced), or falls back to a brief single webcam
/// frame grabbed periodically while Ambient mode is active.
/// </summary>
public class AmbientLightSensor
{
    internal const int SampleIntervalSeconds = 30;
    internal const int MinBrightness = 10; // uncalibrated floor; a learned correction or negative bias can go down to 0
    internal const int DefaultMaxBrightness = 70;
    internal const int MinMaxBrightness = 20;
    internal const int MinBias = -40;
    internal const int MaxBias = 40;
    private const int SameLightLevelLuma = 10; // a new correction this close to an old one replaces it
    private const int ChangeThreshold = 5; // ignore small fluctuations
    private const double SmoothingAlpha = 0.3; // EMA weight for each new sample
    private const long MaxLogBytes = 512 * 1024;

    // Some webcam drivers never complete (or fail) MediaCapture's WinRT
    // calls at all -- observed firsthand: InitializeAsync just hangs
    // forever on an old/unsupported device, with no exception, ever, and
    // no response to a CancellationToken either (the native call is
    // blocked, not cooperatively checking for cancellation). Racing it
    // against Task.Delay is the only way to stop *waiting* on it -- the
    // abandoned inner task may itself never finish, which leaks one
    // thread-pool thread on a truly wedged driver, but that beats the
    // whole sensor (and every future tick) freezing forever.
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(8);

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ddcbright",
        "ambient.log");

    internal const int DarkRoomLumaCeiling = 35;
    internal const int DaylightLumaFloor = 145;
    private const int ColorTempChangeThresholdKelvin = 150;
    private const int ManualWarmthResumeLumaDelta = 38;

    private readonly Settings _settings;
    private readonly Action<int>? _onBrightnessApplied;
    private readonly DisplayController? _displayController;
    private readonly Func<CancellationToken, Task<float?>>? _externalLuxReader;
    private readonly Func<bool>? _isInLampCooldown;
    private readonly Action<int>? _onLampBrightnessApplied;
    private readonly Action<int>? _onColorTempApplied;
    private readonly AmbientLampEvaluator _lampEvaluator = new();
    private readonly object _stateLock = new();
    private System.Threading.Timer? _timer;
    private int _lastAppliedBrightness = -1;
    private int? _lastAppliedColorTemp;
    private double? _manualWarmthOverrideAtLuma;
    private double? _smoothedLuma;
    private int? _lastRawLuma;
    private bool _running;

    public AmbientLightSensor(
        Settings settings,
        Action<int>? onBrightnessApplied = null,
        DisplayController? displayController = null,
        Func<CancellationToken, Task<float?>>? externalLuxReader = null,
        Func<bool>? isInLampCooldown = null,
        Action<int>? onLampBrightnessApplied = null,
        Action<int>? onColorTempApplied = null)
    {
        _settings = settings;
        _onBrightnessApplied = onBrightnessApplied;
        _displayController = displayController;
        _externalLuxReader = externalLuxReader;
        _isInLampCooldown = isInLampCooldown;
        _onLampBrightnessApplied = onLampBrightnessApplied;
        _onColorTempApplied = onColorTempApplied;
    }

    internal static int MapLumaToColorTemp(int luma, int nightColorTempKelvin = 3800)
    {
        var clampedLuma = Math.Clamp(luma, 0, 255);
        var darkKelvin = Math.Clamp(
            nightColorTempKelvin,
            DisplayGamma.MinColorTempKelvin,
            DisplayGamma.NeutralColorTempKelvin);

        if (clampedLuma <= DarkRoomLumaCeiling)
            return darkKelvin;
        if (clampedLuma >= DaylightLumaFloor)
            return DisplayGamma.NeutralColorTempKelvin;

        var t = (clampedLuma - DarkRoomLumaCeiling) / (double)(DaylightLumaFloor - DarkRoomLumaCeiling);
        var interpolated = darkKelvin + t * (DisplayGamma.NeutralColorTempKelvin - darkKelvin);
        var rounded = (int)Math.Round(interpolated / 50.0) * 50;
        return Math.Clamp(rounded, darkKelvin, DisplayGamma.NeutralColorTempKelvin);
    }

    public void Start()
    {
        Stop();
        lock (_stateLock)
        {
            _lastAppliedBrightness = -1;
            _lastAppliedColorTemp = null;
            _manualWarmthOverrideAtLuma = null;
            _smoothedLuma = null;
            _lastRawLuma = null;
            _lampEvaluator.Reset();
        }
        _timer = new System.Threading.Timer(
            _ => _ = TickAsync(), null, TimeSpan.Zero, TimeSpan.FromSeconds(SampleIntervalSeconds));
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private async Task TickAsync()
    {
        if (_running) return; // previous capture still running (camera busy, slow device, etc.)
        _running = true;
        try
        {
            if (_isInLampCooldown?.Invoke() == true)
            {
                lock (_stateLock)
                    _smoothedLuma = null;
                Log("tick  SKIPPED (room lamp settling)");
                return;
            }

            List<AmbientCalibrationPoint> calibrationSnapshot;
            int maxBrightness;
            int bias;
            bool adjustColorTemp;
            int nightColorTempKelvin;
            lock (_stateLock)
            {
                calibrationSnapshot = [.. _settings.AmbientCalibration];
                maxBrightness = _settings.AmbientMaxBrightness;
                bias = _settings.AmbientBrightnessBias;
                adjustColorTemp = _settings.AmbientAdjustColorTemp;
                nightColorTempKelvin = _settings.NightColorTempKelvin;
            }

            var result = await CaptureOnceAsync(
                _settings.AmbientCameraId,
                "tick",
                calibrationSnapshot,
                _externalLuxReader,
                maxBrightness,
                bias,
                adjustColorTemp,
                nightColorTempKelvin);
            if (!result.Success || result.Luma is not { } luma)
                return;

            double smoothed;
            int brightness;
            int lastApplied;
            bool applyMonitor;
            int? colorTempTarget = null;
            int? lampTarget = null;
            bool? lampIsDark = null;
            int lampBoost = 0;
            lock (_stateLock)
            {
                // Smooth across ticks (EMA) rather than reacting to a single
                // noisy frame -- the dead-band below then avoids redundant DDC
                // writes once the smoothed value has settled.
                _smoothedLuma = _smoothedLuma is { } prev ? prev * (1 - SmoothingAlpha) + luma * SmoothingAlpha : luma;
                _lastRawLuma = luma;
                smoothed = _smoothedLuma.Value;
                var roundedSmoothed = (int)Math.Round(smoothed);
                brightness = MapLumaToBrightness(
                    roundedSmoothed,
                    _settings.AmbientCalibration,
                    _settings.AmbientMaxBrightness,
                    _settings.AmbientBrightnessBias);
                lastApplied = _lastAppliedBrightness;

                applyMonitor = lastApplied < 0 || Math.Abs(brightness - lastApplied) >= ChangeThreshold;
                if (applyMonitor)
                    _lastAppliedBrightness = brightness;

                if (_manualWarmthOverrideAtLuma is { } overrideLuma
                    && Math.Abs(smoothed - overrideLuma) >= ManualWarmthResumeLumaDelta)
                {
                    _manualWarmthOverrideAtLuma = null;
                }

                if (_settings.AmbientAdjustColorTemp && _manualWarmthOverrideAtLuma is null)
                {
                    var candidateKelvin = MapLumaToColorTemp(roundedSmoothed, _settings.NightColorTempKelvin);
                    if (_lastAppliedColorTemp is null
                        || (candidateKelvin == DisplayGamma.NeutralColorTempKelvin && _lastAppliedColorTemp != DisplayGamma.NeutralColorTempKelvin)
                        || Math.Abs(candidateKelvin - _lastAppliedColorTemp.Value) >= ColorTempChangeThresholdKelvin)
                    {
                        _lastAppliedColorTemp = candidateKelvin;
                        colorTempTarget = candidateKelvin;
                    }
                }

                if (_settings.RoomLightingEnabled && _settings.RoomLightingFollowAmbient && _onLampBrightnessApplied is not null)
                {
                    lampTarget = _lampEvaluator.Evaluate(
                        roundedSmoothed,
                        luma,
                        _settings.AmbientLampThresholdPercent,
                        _settings.AmbientLampBrightBrightness,
                        _settings.AmbientLampDarkBrightness);
                    lampIsDark = _lampEvaluator.IsDark;
                    lampBoost = _lampEvaluator.MeasuredLampBoostLuma;
                }
            }

            if (applyMonitor)
            {
                ApplyMonitorBrightness(brightness);
                _onBrightnessApplied?.Invoke(brightness);
                Log($"tick  smoothed={smoothed:F0} brightness={brightness}% APPLIED");
            }
            else
            {
                Log($"tick  smoothed={smoothed:F0} brightness={brightness}% SKIPPED (within {ChangeThreshold}% of last applied {lastApplied}%)");
            }

            if (colorTempTarget is { } targetKelvin)
            {
                _displayController?.SetAllMonitorsColorTemp(_settings, targetKelvin);
                _onColorTempApplied?.Invoke(targetKelvin);
                Log($"tick  warmth={DisplayGamma.KelvinToWarmthPercent(targetKelvin)}% ({targetKelvin}K) APPLIED");
            }

            if (lampTarget is { } targetLamp)
            {
                _onLampBrightnessApplied?.Invoke(targetLamp);
                Log($"tick  lamp={targetLamp}% (dark={lampIsDark}, boost={lampBoost}) APPLIED");
            }
        }
        finally
        {
            _running = false;
        }
    }

    public void NotifySettingsChanged(bool reapplyLamp = false)
    {
        if (_timer is null)
            return;

        var applyMonitor = false;
        var brightness = 0;
        var reapplyContrast = false;
        var contrastBrightness = 0;
        int? colorTempTarget = null;
        int? lampTarget = null;
        lock (_stateLock)
        {
            if (reapplyLamp && !(_settings.RoomLightingEnabled && _settings.RoomLightingFollowAmbient))
                _lampEvaluator.Reset();

            if (!_settings.AmbientAdjustColorTemp && _lastAppliedColorTemp is not null)
            {
                _lastAppliedColorTemp = null;
                _manualWarmthOverrideAtLuma = null;
                colorTempTarget = _settings.ManualColorTempKelvin;
            }

            if (_smoothedLuma is not { } smoothed)
            {
                if (colorTempTarget is null)
                    return;
            }
            else
            {
                var roundedSmoothed = (int)Math.Round(smoothed);
                brightness = MapLumaToBrightness(
                    roundedSmoothed,
                    _settings.AmbientCalibration,
                    _settings.AmbientMaxBrightness,
                    _settings.AmbientBrightnessBias);
                if (brightness != _lastAppliedBrightness)
                {
                    _lastAppliedBrightness = brightness;
                    applyMonitor = true;
                }

                reapplyContrast = true;
                contrastBrightness = _lastAppliedBrightness >= 0 ? _lastAppliedBrightness : brightness;

                if (_settings.AmbientAdjustColorTemp)
                {
                    _manualWarmthOverrideAtLuma = null;
                    var candidateKelvin = MapLumaToColorTemp(roundedSmoothed, _settings.NightColorTempKelvin);
                    if (candidateKelvin != _lastAppliedColorTemp)
                    {
                        _lastAppliedColorTemp = candidateKelvin;
                        colorTempTarget = candidateKelvin;
                    }
                }

                if (reapplyLamp && _settings.RoomLightingEnabled && _settings.RoomLightingFollowAmbient && _onLampBrightnessApplied is not null)
                {
                    lampTarget = _lampEvaluator.Evaluate(
                        roundedSmoothed,
                        _lastRawLuma ?? roundedSmoothed,
                        _settings.AmbientLampThresholdPercent,
                        _settings.AmbientLampBrightBrightness,
                        _settings.AmbientLampDarkBrightness,
                        forceReapply: true);
                }
            }
        }

        if (applyMonitor)
        {
            var applied = brightness;
            _ = Task.Run(() =>
            {
                ApplyMonitorBrightness(applied);
                _onBrightnessApplied?.Invoke(applied);
            });
        }
        else if (reapplyContrast && _displayController is not null)
        {
            var appliedContrastBrightness = contrastBrightness;
            _ = Task.Run(() => _displayController.SetAllMonitorsAutoContrast(_settings, appliedContrastBrightness));
        }

        if (colorTempTarget is { } targetKelvin)
        {
            _ = Task.Run(() =>
            {
                _displayController?.SetAllMonitorsColorTemp(_settings, targetKelvin);
                _onColorTempApplied?.Invoke(targetKelvin);
            });
        }

        if (lampTarget is { } targetLamp)
            _onLampBrightnessApplied?.Invoke(targetLamp);
    }

    public void NotifyManualColorTempOverride(int kelvin)
    {
        lock (_stateLock)
        {
            var clamped = Math.Clamp(kelvin, DisplayGamma.MinColorTempKelvin, DisplayGamma.NeutralColorTempKelvin);
            _lastAppliedColorTemp = clamped;
            _manualWarmthOverrideAtLuma = _smoothedLuma;
            if (_smoothedLuma is { } smoothed && smoothed <= 100 && _settings.AmbientAdjustColorTemp)
                _settings.NightColorTempKelvin = clamped;
        }
    }

    public void NotifyManualLampOverride()
    {
        lock (_stateLock)
            _lampEvaluator.NotifyManualOverride();
    }

    public void ReapplyLastBrightness()
    {
        if (_timer is null)
            return;

        int lastApplied;
        int? lastColorTemp = null;
        int? lampTarget = null;
        lock (_stateLock)
        {
            lastApplied = _lastAppliedBrightness;
            if (_settings.AmbientAdjustColorTemp)
                lastColorTemp = _lastAppliedColorTemp;
            if (_settings.RoomLightingEnabled
                && _settings.RoomLightingFollowAmbient
                && _onLampBrightnessApplied is not null
                && _smoothedLuma is { } smoothed)
            {
                var roundedSmoothed = (int)Math.Round(smoothed);
                lampTarget = _lampEvaluator.Evaluate(
                    roundedSmoothed,
                    _lastRawLuma ?? roundedSmoothed,
                    _settings.AmbientLampThresholdPercent,
                    _settings.AmbientLampBrightBrightness,
                    _settings.AmbientLampDarkBrightness,
                    forceReapply: true);
            }
        }

        if (lastApplied >= 0)
            _ = Task.Run(() => ApplyMonitorBrightness(lastApplied));

        if (lastColorTemp is { } targetKelvin)
            _ = Task.Run(() => _displayController?.SetAllMonitorsColorTemp(_settings, targetKelvin));

        if (lampTarget is { } targetLamp)
            _onLampBrightnessApplied?.Invoke(targetLamp);
    }

    private void ApplyMonitorBrightness(int brightness)
    {
        if (_displayController is not null)
        {
            _displayController.SetAllMonitorsBrightness(_settings, brightness);
            _displayController.SetAllMonitorsAutoContrast(_settings, brightness);
            return;
        }

        foreach (var monitor in MonitorControl.GetMonitors())
            MonitorControl.SetBrightness(monitor, _settings.GetEffectiveBrightness(monitor.DeviceId, brightness));
    }

    /// <summary>
    /// Does one capture + luma + brightness-mapping pass and reports exactly
    /// what happened, instead of throwing -- this is the single seam shared
    /// by periodic sampling, the Settings "Test now" button, and the
    /// --test-ambient-light CLI flag. Every outcome (including failures) is
    /// appended to ambient.log so camera problems are visible even in a
    /// Release build with no UI open.
    /// </summary>
    public static async Task<AmbientCaptureResult> CaptureOnceAsync(
        string? cameraId,
        string context = "test",
        IReadOnlyList<AmbientCalibrationPoint>? calibration = null,
        Func<CancellationToken, Task<float?>>? externalLuxReader = null,
        int maxBrightness = DefaultMaxBrightness,
        int bias = 0,
        bool adjustColorTemp = false,
        int nightColorTempKelvin = 3800)
    {
        using var timeoutCts = new CancellationTokenSource(CaptureTimeout);
        var captureTask = CaptureOnceInnerAsync(
            cameraId,
            calibration,
            externalLuxReader,
            maxBrightness,
            bias,
            adjustColorTemp,
            nightColorTempKelvin,
            timeoutCts.Token);
        var winner = await Task.WhenAny(captureTask, Task.Delay(CaptureTimeout));

        AmbientCaptureResult result;
        if (winner == captureTask)
        {
            result = await captureTask;
        }
        else
        {
            timeoutCts.Cancel();
            result = new AmbientCaptureResult(false, null, null,
                $"Capture timed out after {CaptureTimeout.TotalSeconds:F0}s -- the camera driver isn't responding.");
            _ = captureTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        Log(result.Success
            ? $"{context}  luma={result.Luma} brightness={result.Brightness}%"
            : $"{context}  FAILED: {result.Message}");
        return result;
    }

    private static string FormatWarmthSuffix(int luma, bool adjustColorTemp, int nightColorTempKelvin)
    {
        if (!adjustColorTemp)
            return string.Empty;

        var warmthPct = DisplayGamma.KelvinToWarmthPercent(MapLumaToColorTemp(luma, nightColorTempKelvin));
        return warmthPct <= 0 ? ", warmth Off" : $", warmth {warmthPct}%";
    }

    private static async Task<AmbientCaptureResult> CaptureOnceInnerAsync(
        string? cameraId,
        IReadOnlyList<AmbientCalibrationPoint>? calibration,
        Func<CancellationToken, Task<float?>>? externalLuxReader,
        int maxBrightness,
        int bias,
        bool adjustColorTemp,
        int nightColorTempKelvin,
        CancellationToken ct)
    {
        if (externalLuxReader is not null)
        {
            var externalLux = await externalLuxReader(ct);
            if (externalLux is { } lux && lux >= 0f)
            {
                var luma = LuxToEquivalentLuma(lux);
                var brightness = MapLumaToBrightness(luma, calibration, maxBrightness, bias);
                var warmth = FormatWarmthSuffix(luma, adjustColorTemp, nightColorTempKelvin);
                return new AmbientCaptureResult(
                    true,
                    luma,
                    brightness,
                    $"Home Assistant sensor OK — {lux:F0} lux (room light {AmbientLampEvaluator.LumaToRoomLightPercent(luma)}% → monitor {brightness}%{warmth}).");
            }
        }

        if (string.IsNullOrEmpty(cameraId) && TryReadHardwareLightSensor(calibration, maxBrightness, bias, adjustColorTemp, nightColorTempKelvin) is { } sensorResult)
            return sensorResult;

        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (devices.Count == 0)
                return new AmbientCaptureResult(false, null, null, "No light sensor or camera detected by Windows.");

            using var mediaCapture = new MediaCapture();
            var initSettings = new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                PhotoCaptureSource = PhotoCaptureSource.VideoPreview,
            };
            if (!string.IsNullOrEmpty(cameraId))
                initSettings.VideoDeviceId = cameraId;

            await mediaCapture.InitializeAsync(initSettings);

            var lowLagCapture = await mediaCapture.PrepareLowLagPhotoCaptureAsync(
                ImageEncodingProperties.CreateUncompressed(MediaPixelFormat.Bgra8));
            try
            {
                var capturedPhoto = await lowLagCapture.CaptureAsync();
                using var bitmap = capturedPhoto.Frame.SoftwareBitmap;
                var luma = ComputeAverageLuma(bitmap);
                var brightness = MapLumaToBrightness(luma, calibration, maxBrightness, bias);
                var warmth = FormatWarmthSuffix(luma, adjustColorTemp, nightColorTempKelvin);
                return new AmbientCaptureResult(
                    true,
                    luma,
                    brightness,
                    $"Camera OK — room light {AmbientLampEvaluator.LumaToRoomLightPercent(luma)}% → monitor {brightness}%{warmth}.");
            }
            finally
            {
                await lowLagCapture.FinishAsync();
            }
        }
        catch (UnauthorizedAccessException)
        {
            return new AmbientCaptureResult(false, null, null,
                "Camera access is turned off in Windows Settings > Privacy > Camera.");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // Unsupported device/format, camera busy, or another driver-level
            // failure -- surface the message rather than guessing further.
            return new AmbientCaptureResult(false, null, null, $"Capture failed: {ex.Message}");
        }
    }

    private static AmbientCaptureResult? TryReadHardwareLightSensor(
        IReadOnlyList<AmbientCalibrationPoint>? calibration,
        int maxBrightness,
        int bias,
        bool adjustColorTemp,
        int nightColorTempKelvin)
    {
        try
        {
            var sensor = LightSensor.GetDefault();
            var reading = sensor?.GetCurrentReading();
            if (reading is null)
                return null;

            var luma = LuxToEquivalentLuma(reading.IlluminanceInLux);
            var brightness = MapLumaToBrightness(luma, calibration, maxBrightness, bias);
            var warmth = FormatWarmthSuffix(luma, adjustColorTemp, nightColorTempKelvin);
            return new AmbientCaptureResult(
                true,
                luma,
                brightness,
                $"Light sensor OK — {reading.IlluminanceInLux:F0} lux (room light {AmbientLampEvaluator.LumaToRoomLightPercent(luma)}% → monitor {brightness}%{warmth}).");
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static int LuxToEquivalentLuma(float lux) =>
        lux <= 0
            ? 0
            : Math.Clamp((int)Math.Round(Math.Log10(1.0 + lux) / Math.Log10(2001.0) * 255.0), 0, 255);

    /// <summary>Cameras Windows currently exposes as video capture devices, for the Settings picker.</summary>
    public static async Task<List<(string Id, string Name)>> GetAvailableCamerasAsync()
    {
        var enumerateTask = DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask();
        var winner = await Task.WhenAny(enumerateTask, Task.Delay(CaptureTimeout));
        if (winner != enumerateTask)
        {
            _ = enumerateTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return [];
        }

        var devices = await enumerateTask;
        return devices.Select(d => (d.Id, d.Name)).ToList();
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                File.Delete(LogPath); // ponytail: simple restart-on-overflow, no rotation
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static unsafe int ComputeAverageLuma(SoftwareBitmap bitmap)
    {
        DdcBrightEventSource.Log.ComputeLumaStart(bitmap.PixelWidth, bitmap.PixelHeight);
        var luma = 128;
        try
        {
            using var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read);
            using var reference = buffer.CreateReference();
            // A plain C# `(IMemoryBufferByteAccess)reference` cast throws
            // InvalidCastException under CsWinRT (net8.0-windows's WinRT
            // projection) -- the RCW is an IInspectable wrapper, not a classic
            // COM object, so it needs CsWinRT's own QueryInterface path via
            // WinRT.CastExtensions.As<T>() instead of a runtime-cast.
            reference.As<IMemoryBufferByteAccess>().GetBuffer(out var data, out var capacity);

            long total = 0;
            long count = 0;
            // Every 8th pixel is plenty for an average -- this only feeds a
            // brightness estimate, not anything that needs per-pixel accuracy.
            for (uint i = 0; i + 4 <= capacity; i += 4 * 8)
            {
                byte b = data[i];
                byte g = data[i + 1];
                byte r = data[i + 2];
                total += (long)(0.299 * r + 0.587 * g + 0.114 * b);
                count++;
            }
            luma = count == 0 ? 128 : (int)(total / count);
            return luma;
        }
        finally
        {
            DdcBrightEventSource.Log.ComputeLumaStop(luma);
        }
    }

    /// <summary>
    /// A manual brightness change while Ambient is on: remember it against
    /// the current room light instead of switching Ambient off. Returns
    /// false (learns nothing) if there's no camera reading yet. Caller saves.
    /// </summary>
    public bool Calibrate(int brightness)
    {
        lock (_stateLock)
        {
            if (_smoothedLuma is not { } luma) return false;
            var clampedBrightness = Math.Clamp(brightness, 0, 100);
            if (clampedBrightness > _settings.AmbientMaxBrightness)
                _settings.AmbientMaxBrightness = Math.Clamp(clampedBrightness, MinMaxBrightness, 100);
            var clampedBias = Math.Clamp(_settings.AmbientBrightnessBias, MinBias, MaxBias);
            _settings.AmbientCalibration = AddCalibrationPoint(
                _settings.AmbientCalibration,
                (int)Math.Round(luma),
                clampedBrightness - clampedBias);
            _lastAppliedBrightness = clampedBrightness; // already applied by the caller -- don't re-apply on the next tick
            return true;
        }
    }

    /// <summary>
    /// Adds a correction, dropping older ones it overrides: any at nearly
    /// the same light level, and any that contradict it (a darker room
    /// wanting a brighter screen, or vice versa) -- so the newest correction
    /// always wins and the curve keeps rising with room light.
    /// </summary>
    internal static List<AmbientCalibrationPoint> AddCalibrationPoint(IReadOnlyList<AmbientCalibrationPoint> points, int luma, int brightness) =>
        [.. points
            .Where(p => Math.Abs(p.Luma - luma) >= SameLightLevelLuma
                && !(p.Luma < luma && p.Brightness > brightness)
                && !(p.Luma > luma && p.Brightness < brightness))
            .Append(new AmbientCalibrationPoint(luma, brightness))
            .OrderBy(p => p.Luma)];

    internal static int BaseCurveBrightness(int luma, int maxBrightness = DefaultMaxBrightness)
    {
        var clampedLuma = Math.Clamp(luma, 0, 255);
        var clampedMax = Math.Clamp(maxBrightness, MinMaxBrightness, 100);
        return MinBrightness + (int)Math.Round(clampedLuma / 255.0 * (clampedMax - MinBrightness));
    }

    /// <summary>
    /// With no corrections: a straight line from MinBrightness (dark) to
    /// <paramref name="maxBrightness"/> (bright). With corrections: straight
    /// lines between them, and beyond the darkest/brightest one the default
    /// line's slope, shifted to pass through it. <paramref name="bias"/>
    /// shifts the result before clamping to [0..maxBrightness]. Expects
    /// <paramref name="calibration"/> sorted by luma, which
    /// AddCalibrationPoint guarantees.
    /// </summary>
    internal static int MapLumaToBrightness(
        int luma,
        IReadOnlyList<AmbientCalibrationPoint>? calibration = null,
        int maxBrightness = DefaultMaxBrightness,
        int bias = 0)
    {
        var clampedLuma = Math.Clamp(luma, 0, 255);
        var clampedMax = Math.Clamp(maxBrightness, MinMaxBrightness, 100);
        var clampedBias = Math.Clamp(bias, MinBias, MaxBias);
        var basePercent = BaseCurveBrightness(clampedLuma, clampedMax);

        if (calibration is not { Count: > 0 } points)
        {
            var floor = clampedBias < 0 ? 0 : MinBrightness;
            return Math.Clamp(basePercent + clampedBias, floor, clampedMax);
        }

        var first = points[0];
        var last = points[^1];
        int calibrated;
        if (clampedLuma <= first.Luma)
        {
            calibrated = first.Brightness + basePercent - BaseCurveBrightness(first.Luma, clampedMax);
        }
        else if (clampedLuma >= last.Luma)
        {
            calibrated = last.Brightness + basePercent - BaseCurveBrightness(last.Luma, clampedMax);
        }
        else
        {
            var upper = points.First(p => p.Luma > clampedLuma);
            var lower = points.Last(p => p.Luma <= clampedLuma);
            calibrated = (int)Math.Round(lower.Brightness + (upper.Brightness - lower.Brightness) * (clampedLuma - lower.Luma) / (double)(upper.Luma - lower.Luma));
        }

        return Math.Clamp(calibrated + clampedBias, 0, clampedMax);
    }

    [ComImport]
    [Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* buffer, out uint capacity);
    }
}
