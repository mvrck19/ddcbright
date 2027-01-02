using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace DdcBright.Tests;

public class AmbientLightSensorTests
{
    [Theory]
    [InlineData(0, AmbientLightSensor.MinBrightness)] // never auto-dim below MinBrightness
    [InlineData(128, 40)]
    [InlineData(255, AmbientLightSensor.DefaultMaxBrightness)] // default curve caps at 70%
    public void MapLumaToBrightness_ScalesIntoTheDefaultRange(int luma, int expected)
    {
        Assert.Equal(expected, AmbientLightSensor.MapLumaToBrightness(luma));
    }

    [Theory]
    [InlineData(0, AmbientLightSensor.MinBrightness)]
    [InlineData(128, 55)]
    [InlineData(255, 100)]
    public void MapLumaToBrightness_WithMaxBrightness100_ScalesToFullRange(int luma, int expected)
    {
        Assert.Equal(expected, AmbientLightSensor.MapLumaToBrightness(luma, maxBrightness: 100));
    }

    [Theory]
    [InlineData(128, 70, -15, 25)]
    [InlineData(0, 70, -20, 0)]   // negative bias can reach 0%
    [InlineData(128, 70, 15, 55)]
    [InlineData(255, 70, 20, 70)] // still clamped to maxBrightness
    [InlineData(255, 50, 0, 50)]
    public void MapLumaToBrightness_AppliesBiasAndMaxBrightnessCap(int luma, int maxBrightness, int bias, int expected)
    {
        Assert.Equal(expected, AmbientLightSensor.MapLumaToBrightness(luma, maxBrightness: maxBrightness, bias: bias));
    }

    // Learned calibration: corrections the user made while Ambient was on.

    [Fact]
    public void MapLumaToBrightness_AtALearnedPoint_ReturnsExactlyWhatTheUserChose()
    {
        Assert.Equal(50, AmbientLightSensor.MapLumaToBrightness(60, [new(60, 50)]));
    }

    [Fact]
    public void MapLumaToBrightness_BeyondTheLearnedPoints_FollowsTheDefaultSlopeShiftedThroughTheNearestPoint()
    {
        // With maxBrightness=100, the base curve rises 63 - 31 = 32 points between luma 60 and 150.
        Assert.Equal(82, AmbientLightSensor.MapLumaToBrightness(150, [new(60, 50)], maxBrightness: 100));
        // With default maxBrightness=70, the shifted result (71) caps at 70.
        Assert.Equal(70, AmbientLightSensor.MapLumaToBrightness(150, [new(60, 50)]));
    }

    [Fact]
    public void MapLumaToBrightness_WithCalibrationAndBias_AppliesBiasAndCapsAtMaxBrightness()
    {
        Assert.Equal(40, AmbientLightSensor.MapLumaToBrightness(60, [new(60, 50)], maxBrightness: 70, bias: -10));
        Assert.Equal(70, AmbientLightSensor.MapLumaToBrightness(60, [new(60, 50)], maxBrightness: 70, bias: 30));
    }

    [Fact]
    public void MapLumaToBrightness_BetweenTwoLearnedPoints_Interpolates()
    {
        Assert.Equal(25, AmbientLightSensor.MapLumaToBrightness(36, [new(12, 0), new(60, 50)]));
    }

    [Theory]
    [InlineData(12, 0)]
    [InlineData(5, 0)] // darker than the learned 0% point: clamps at 0, not MinBrightness
    public void MapLumaToBrightness_CanLearnZeroPercent(int luma, int expected)
    {
        Assert.Equal(expected, AmbientLightSensor.MapLumaToBrightness(luma, [new(12, 0)]));
    }

    [Fact]
    public void MapLumaToBrightness_WithCalibration_RespectsMaxBrightness()
    {
        Assert.Equal(100, AmbientLightSensor.MapLumaToBrightness(200, [new(60, 100)], maxBrightness: 100));
        Assert.Equal(70, AmbientLightSensor.MapLumaToBrightness(200, [new(60, 100)]));
    }

    [Fact]
    public void AddCalibrationPoint_ReplacesAPointAtNearlyTheSameLightLevel()
    {
        Assert.Equal<AmbientCalibrationPoint>([new(65, 50)], AmbientLightSensor.AddCalibrationPoint([new(60, 30)], 65, 50));
    }

    [Fact]
    public void AddCalibrationPoint_KeepsConsistentPointsSortedByLightLevel()
    {
        Assert.Equal<AmbientCalibrationPoint>([new(12, 0), new(60, 50)], AmbientLightSensor.AddCalibrationPoint([new(60, 50)], 12, 0));
    }

    [Fact]
    public void AddCalibrationPoint_DropsOlderPointsTheNewCorrectionContradicts()
    {
        // (60, 50) says a darker room wants a brighter screen than the new
        // (100, 40) does -- the newest correction wins.
        Assert.Equal<AmbientCalibrationPoint>([new(12, 20), new(100, 40)],
            AmbientLightSensor.AddCalibrationPoint([new(12, 20), new(60, 50)], 100, 40));
    }

    [Fact]
    public void Calibrate_BeforeAnyCameraReading_LearnsNothing()
    {
        var settings = new Settings();
        Assert.False(new AmbientLightSensor(settings).Calibrate(50));
        Assert.Empty(settings.AmbientCalibration);
    }

    [Fact]
    public void ComputeAverageLuma_AveragesAUniformColorImageToItsWeightedLuma()
    {
        const byte r = 200, g = 150, b = 50;
        const int width = 8, height = 8;

        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255; // alpha
        }

        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, width, height);

        // Every sampled pixel is identical, so the average equals the
        // per-pixel weighted luma exactly (matching ComputeAverageLuma's
        // own truncating cast, not a rounded value).
        var expectedLuma = (int)(0.299 * r + 0.587 * g + 0.114 * b);
        Assert.Equal(expectedLuma, AmbientLightSensor.ComputeAverageLuma(bitmap));
    }

    [Theory]
    [InlineData(-5f, 0)]
    [InlineData(0f, 0)]
    [InlineData(10f, 80)]
    [InlineData(300f, 191)]
    [InlineData(2000f, 255)]
    [InlineData(50000f, 255)]
    public void LuxToEquivalentLuma_ScalesLogarithmicallyAndClamps(float lux, int expected)
    {
        Assert.Equal(expected, AmbientLightSensor.LuxToEquivalentLuma(lux));
    }

    [Theory]
    [InlineData(5, 26)]  // clamped to 10%
    [InlineData(35, 89)]
    [InlineData(80, 204)]
    [InlineData(95, 204)] // clamped to 80%
    public void AmbientLampEvaluator_ThresholdPercentToLuma_ClampsAndConverts(int percent, int expectedLuma)
    {
        Assert.Equal(expectedLuma, AmbientLampEvaluator.ThresholdPercentToLuma(percent));
    }

    [Theory]
    [InlineData(-10, 0)]
    [InlineData(0, 0)]
    [InlineData(128, 50)]
    [InlineData(255, 100)]
    [InlineData(300, 100)]
    public void AmbientLampEvaluator_LumaToRoomLightPercent_ClampsAndConverts(int luma, int expectedPercent)
    {
        Assert.Equal(expectedPercent, AmbientLampEvaluator.LumaToRoomLightPercent(luma));
    }

    [Fact]
    public void AmbientLampEvaluator_InitializesFromThresholdAndHoldsWithHysteresis()
    {
        var evaluator = new AmbientLampEvaluator();

        // Starts bright (above 89).
        Assert.Equal(0, evaluator.Evaluate(smoothedLuma: 150, rawLuma: 150, darkThresholdPercent: 35, brightLampBrightness: 0, darkLampBrightness: 35));
        Assert.False(evaluator.IsDark);
        // Stays bright without emitting changes until it drops to/below 89.
        Assert.Null(evaluator.Evaluate(100, 100, 35, 0, 35));
        // Drops below threshold -> turns lamp on.
        Assert.Equal(35, evaluator.Evaluate(80, 80, 35, 0, 35));
        Assert.True(evaluator.IsDark);
        // First sample after turn-on shows no boost; stays dark inside hysteresis band (89 + 38 = 127).
        Assert.Null(evaluator.Evaluate(85, 80, 35, 0, 35));
        Assert.Null(evaluator.Evaluate(120, 120, 35, 0, 35));
        // Rises past hysteresis band -> turns lamp off.
        Assert.Equal(0, evaluator.Evaluate(127, 127, 35, 0, 35));
        Assert.False(evaluator.IsDark);
    }

    [Fact]
    public void AmbientLampEvaluator_LearnsLampBoostAndPreservesPendingSampleOnForceReapply()
    {
        var evaluator = new AmbientLampEvaluator();

        Assert.Equal(35, evaluator.Evaluate(smoothedLuma: 70, rawLuma: 70, darkThresholdPercent: 35, brightLampBrightness: 0, darkLampBrightness: 35));
        Assert.True(evaluator.IsDark);

        // forceReapply returns the dark target without consuming the post-turn-on sample.
        Assert.Equal(40, evaluator.Evaluate(smoothedLuma: 75, rawLuma: 90, darkThresholdPercent: 35, brightLampBrightness: 0, darkLampBrightness: 40, forceReapply: true));
        Assert.Equal(0, evaluator.MeasuredLampBoostLuma);

        // First real post-turn-on sample measures a +50 luma boost -> turn-off rises to 89 + (50 + 20) = 159.
        Assert.Null(evaluator.Evaluate(smoothedLuma: 120, rawLuma: 120, darkThresholdPercent: 35, brightLampBrightness: 0, darkLampBrightness: 40));
        Assert.Equal(50, evaluator.MeasuredLampBoostLuma);
        Assert.True(evaluator.IsDark);

        // Still below boosted threshold -> stays dark.
        Assert.Null(evaluator.Evaluate(smoothedLuma: 158, rawLuma: 158, darkThresholdPercent: 35, brightLampBrightness: 0, darkLampBrightness: 40));

        // Sunrise crosses boosted threshold -> turns off and clears measured boost.
        Assert.Equal(0, evaluator.Evaluate(smoothedLuma: 160, rawLuma: 160, darkThresholdPercent: 35, brightLampBrightness: 0, darkLampBrightness: 40));
        Assert.False(evaluator.IsDark);
        Assert.Equal(0, evaluator.MeasuredLampBoostLuma);
    }

    [Fact]
    public void AmbientLampEvaluator_NotifyManualOverrideCancelsBoostLearning()
    {
        var evaluator = new AmbientLampEvaluator();

        Assert.Equal(35, evaluator.Evaluate(70, 70, 35, 0, 35));
        evaluator.NotifyManualOverride();

        // After manual override, the next sample does not learn a lamp boost.
        Assert.Null(evaluator.Evaluate(120, 120, 35, 0, 35));
        Assert.Equal(0, evaluator.MeasuredLampBoostLuma);
        // Uses default hysteresis (89 + 38 = 127) to turn off.
        Assert.Equal(0, evaluator.Evaluate(128, 128, 35, 0, 35));
        Assert.False(evaluator.IsDark);
    }

    [Theory]
    [InlineData(20, 3800, 3800)]
    [InlineData(35, 3800, 3800)]
    [InlineData(90, 3800, 5150)]
    [InlineData(145, 3800, 6500)]
    [InlineData(200, 3800, 6500)]
    [InlineData(10, 3200, 3200)]
    public void MapLumaToColorTemp_InterpolatesBetweenDarkRoomAndDaylight(int luma, int nightKelvin, int expectedKelvin)
    {
        Assert.Equal(expectedKelvin, AmbientLightSensor.MapLumaToColorTemp(luma, nightKelvin));
    }
}
