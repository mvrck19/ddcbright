namespace DdcBright.Tests;

public class DisplayGammaTests
{
    [Fact]
    public void KelvinToRgb_IsNeutralAt6500K_AndWarmsMonotonically()
    {
        var neutral = DisplayGamma.KelvinToRgb(6500);
        Assert.Equal(1.0, neutral.R);
        Assert.Equal(1.0, neutral.G);
        Assert.Equal(1.0, neutral.B);

        var mid = DisplayGamma.KelvinToRgb(4500);
        var warm = DisplayGamma.KelvinToRgb(2700);

        Assert.Equal(1.0, mid.R);
        Assert.Equal(1.0, warm.R);
        Assert.True(warm.G < mid.G && mid.G < neutral.G);
        Assert.True(warm.B < mid.B && mid.B < neutral.B);
    }

    [Fact]
    public void KelvinToRgb_ClampsOutOfRangeInputs()
    {
        Assert.Equal(DisplayGamma.KelvinToRgb(2700), DisplayGamma.KelvinToRgb(1000));
        Assert.Equal(DisplayGamma.KelvinToRgb(6500), DisplayGamma.KelvinToRgb(9000));
    }

    [Fact]
    public void BuildGammaRamp_IdentityAndWin32SafetyClamp()
    {
        var identity = DisplayGamma.BuildGammaRamp(null, 1.0, 1.0, 1.0, clampForWin32Safety: false);
        Assert.Equal(0, identity.Red[0]);
        Assert.Equal(255 * 257, identity.Red[255]);
        Assert.Equal(128 * 257, identity.Blue[128]);

        var safe = DisplayGamma.BuildGammaRamp(null, 1.0, 0.2, 0.0, clampForWin32Safety: true);
        for (var i = 0; i < 256; i++)
        {
            var expectedIdentity = i * 257;
            Assert.True(Math.Abs(safe.Red[i] - expectedIdentity) <= DisplayGamma.Win32SafeMaxDeviation);
            Assert.True(Math.Abs(safe.Green[i] - expectedIdentity) <= DisplayGamma.Win32SafeMaxDeviation);
            Assert.True(Math.Abs(safe.Blue[i] - expectedIdentity) <= DisplayGamma.Win32SafeMaxDeviation);
        }
    }

    [Theory]
    [InlineData(100, 0.0)]
    [InlineData(0, 0.0)]
    [InlineData(-25, 0.325)]
    [InlineData(-50, 0.65)]
    [InlineData(-100, 0.65)]
    public void ComputeOverlayOpacity_MapsSubZeroLinearlyAndClamps(int brightnessPercent, double expected)
    {
        Assert.Equal(expected, DimOverlayManager.ComputeOverlayOpacity(brightnessPercent), precision: 4);
    }

    [Fact]
    public void ScaleRgbBaseline_RestoresExactBaselineAt6500K_AndScalesBlueDownWhenWarm()
    {
        var baseline = (R: 90u, G: 85u, B: 80u, MaxR: 100u, MaxG: 100u, MaxB: 100u);

        Assert.Equal((90u, 85u, 80u), DisplayController.ScaleRgbBaseline(baseline, 6500));

        var warm = DisplayController.ScaleRgbBaseline(baseline, 3000);
        Assert.Equal(90u, warm.R);
        Assert.True(warm.G < baseline.G);
        Assert.True(warm.B < baseline.B);
    }
}
