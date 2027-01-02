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

    [Theory]
    [InlineData(6500, 0)]
    [InlineData(4600, 50)]
    [InlineData(2700, 100)]
    public void WarmthPercent_RoundTripsWithKelvin(int kelvin, int expectedPercent)
    {
        Assert.Equal(expectedPercent, DisplayGamma.KelvinToWarmthPercent(kelvin));
        Assert.Equal(kelvin, DisplayGamma.WarmthPercentToKelvin(expectedPercent));
    }

    [Fact]
    public void ExceedsWin32SafeEnvelope_FlagsSteepUnclampedWarmRamps()
    {
        var mild = DisplayGamma.KelvinToRgb(5000);
        var mildRamp = DisplayGamma.BuildGammaRamp(null, mild.R, mild.G, mild.B, clampForWin32Safety: false);
        Assert.False(DisplayGamma.ExceedsWin32SafeEnvelope(mildRamp));

        var night = DisplayGamma.KelvinToRgb(3200);
        var nightRamp = DisplayGamma.BuildGammaRamp(null, night.R, night.G, night.B, clampForWin32Safety: false);
        Assert.True(DisplayGamma.ExceedsWin32SafeEnvelope(nightRamp));

        var warm = DisplayGamma.KelvinToRgb(2700);
        var warmRamp = DisplayGamma.BuildGammaRamp(null, warm.R, warm.G, warm.B, clampForWin32Safety: false);
        Assert.True(DisplayGamma.ExceedsWin32SafeEnvelope(warmRamp));

        var clampedRamp = DisplayGamma.BuildGammaRamp(null, warm.R, warm.G, warm.B, clampForWin32Safety: true);
        Assert.False(DisplayGamma.ExceedsWin32SafeEnvelope(clampedRamp));
    }

    [Theory]
    [InlineData(70u, 100u, 80, 70u)]
    [InlineData(70u, 100u, 45, 70u)]
    [InlineData(70u, 100u, 0, 53u)]
    [InlineData(20u, 100u, 0, 20u)] // never drops below already-low baseline / 25% safety floor
    [InlineData(0u, 100u, 0, 0u)]
    public void ScaleContrastBaseline_SoftensOnlyInDarkRooms(uint current, uint max, int brightness, uint expected)
    {
        Assert.Equal(expected, DisplayController.ScaleContrastBaseline(current, max, brightness));
    }

    [Fact]
    public void ResolveUserColorPreset_PrefersUser1ThenFallbackPresets()
    {
        Assert.Equal(MonitorControl.VcpColorPresetUser1, DisplayController.ResolveUserColorPreset(null));
        Assert.Equal(0x0Cu, DisplayController.ResolveUserColorPreset(VcpCapabilities.Parse("(vcp(14(05 0C)))")));
        Assert.Equal(0x0Bu, DisplayController.ResolveUserColorPreset(VcpCapabilities.Parse("(vcp(14(05 0B 0C)))")));
        Assert.Equal(0x0Du, DisplayController.ResolveUserColorPreset(VcpCapabilities.Parse("(vcp(14(05 0D)))")));
    }
}
