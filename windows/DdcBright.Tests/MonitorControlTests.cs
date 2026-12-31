namespace DdcBright.Tests;

public class MonitorControlTests
{
    // ClampPercent is internal (not public), reached via InternalsVisibleTo.

    [Theory]
    [InlineData(-50, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(50, 50)]
    [InlineData(100, 100)]
    [InlineData(101, 100)]
    [InlineData(255, 100)]
    public void ClampPercent_ClampsToZeroToOneHundred(int input, int expected)
    {
        Assert.Equal(expected, MonitorControl.ClampPercent(input));
    }

    [Theory]
    [InlineData(0u, 100u, 0)]
    [InlineData(50u, 100u, 50)]
    [InlineData(100u, 0u, 100)]
    [InlineData(128u, 255u, 50)]
    [InlineData(255u, 255u, 100)]
    [InlineData(20u, 40u, 50)]
    public void ScaleRawToPercent_RescalesAgainstMaximum(uint current, uint maximum, int expected)
    {
        Assert.Equal(expected, MonitorControl.ScaleRawToPercent(current, maximum));
    }

    [Theory]
    [InlineData(0, 100u, 0u)]
    [InlineData(50, 100u, 50u)]
    [InlineData(50, 0u, 50u)]
    [InlineData(50, 255u, 128u)]
    [InlineData(100, 255u, 255u)]
    [InlineData(150, 255u, 255u)]
    public void ScalePercentToRaw_RescalesAgainstMaximum(int percent, uint maximum, uint expected)
    {
        Assert.Equal(expected, MonitorControl.ScalePercentToRaw(percent, maximum));
    }

    [Theory]
    [InlineData("Dell U2723QE", "Generic PnP Monitor", false, "Dell U2723QE")]
    [InlineData("  LG UltraFine  ", "Generic PnP Monitor", true, "LG UltraFine")]
    [InlineData("", "Generic PnP Monitor", true, "Built-in Display")]
    [InlineData("   ", "", true, "Built-in Display")]
    [InlineData("", "Generic PnP Monitor", false, "Generic PnP Monitor")]
    [InlineData("", "Custom Monitor", true, "Custom Monitor")]
    [InlineData(null, null, false, "Monitor")]
    public void SelectDisplayName_PrefersFriendlyNameAndLabelsGenericInternalPanels(
        string? friendlyName,
        string? physicalDescription,
        bool isInternal,
        string expected)
    {
        Assert.Equal(expected, MonitorControl.SelectDisplayName(friendlyName, physicalDescription, isInternal));
    }

    [Fact]
    public void DisambiguateNames_NumbersOnlyDuplicates()
    {
        var input = new List<MonitorHandle>
        {
            new(IntPtr.Zero, "Dell U2723QE", "id-1"),
            new(IntPtr.Zero, "Generic PnP Monitor", "id-2"),
            new(IntPtr.Zero, "Dell U2723QE", "id-3"),
        };

        var result = MonitorControl.DisambiguateNames(input);

        Assert.Equal("Dell U2723QE (1)", result[0].Description);
        Assert.Equal("Generic PnP Monitor", result[1].Description);
        Assert.Equal("Dell U2723QE (2)", result[2].Description);
    }

    [Theory]
    [InlineData(6u, true)]
    [InlineData(11u, true)]
    [InlineData(13u, true)]
    [InlineData(0x80000000u, true)]
    [InlineData(5u, false)]
    [InlineData(10u, false)]
    public void DisplayConfig_IsInternalTechnology_MatchesEmbeddedAndInternalValues(uint outputTechnology, bool expected)
    {
        Assert.Equal(expected, DisplayConfig.IsInternalTechnology(outputTechnology));
    }

    [Theory]
    [InlineData(@"\\?\DISPLAY#LEN40A9#4&123456&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}", @"DISPLAY\LEN40A9\4&123456&0&UID256")]
    [InlineData(@"\\.\DISPLAY#DELA123#5&abcdef&0&UID1", @"DISPLAY\DELA123\5&abcdef&0&UID1")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void DisplayConfig_ExtractInstanceIdFromDevicePath_NormalizesPath(string? devicePath, string? expected)
    {
        Assert.Equal(expected, DisplayConfig.ExtractInstanceIdFromDevicePath(devicePath));
    }

    [Theory]
    [InlineData(50, null, 50)]
    [InlineData(50, new byte[] { }, 50)]
    [InlineData(52, new byte[] { 0, 25, 50, 75, 100 }, 50)]
    [InlineData(63, new byte[] { 0, 25, 50, 75, 100 }, 75)]
    [InlineData(120, new byte[] { 10, 40, 80 }, 80)]
    public void WmiBrightness_SnapToSupportedLevel_PicksClosestSupportedValue(int percent, byte[]? levels, byte expected)
    {
        Assert.Equal(expected, WmiBrightness.SnapToSupportedLevel(percent, levels));
    }

    [Fact]
    public void WmiBrightness_MatchWmiDisplay_MatchesExactPrefixAndAvoidsUidSubstringCollision()
    {
        var displays = new List<WmiDisplayInfo>
        {
            new(@"DISPLAY\LEN40A9\4&123&0&UID10_0", 60, []),
            new(@"DISPLAY\LEN40A9\4&123&0&UID1_0", 40, []),
        };
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var matched = WmiBrightness.MatchWmiDisplay(
            @"\\?\DISPLAY#LEN40A9#4&123&0&UID1#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
            isInternal: true,
            displays,
            claimed);

        Assert.NotNull(matched);
        Assert.Equal(@"DISPLAY\LEN40A9\4&123&0&UID1_0", matched.InstanceName);
    }

    [Fact]
    public void WmiBrightness_MatchWmiDisplay_FallsBackToSingleUnclaimedInternalDisplay()
    {
        var displays = new List<WmiDisplayInfo>
        {
            new(@"DISPLAY\BOE08B1\4&abc&0&UID8388688_0", 70, []),
        };
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var matched = WmiBrightness.MatchWmiDisplay(null, isInternal: true, displays, claimed);

        Assert.NotNull(matched);
        Assert.Equal(displays[0].InstanceName, matched.InstanceName);

        claimed.Add(matched.InstanceName);
        Assert.Null(WmiBrightness.MatchWmiDisplay(null, isInternal: true, displays, claimed));
    }

    [Fact]
    public void WmiBrightness_MatchWmiDisplay_DoesNotFallbackForExternalDisplay()
    {
        var displays = new List<WmiDisplayInfo>
        {
            new(@"DISPLAY\BOE08B1\4&abc&0&UID8388688_0", 70, []),
        };
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Null(WmiBrightness.MatchWmiDisplay(null, isInternal: false, displays, claimed));
    }

    // Guards the handle-leak fix: repeated calls must reuse the cached
    // physical-monitor handles, and only invalidation opens fresh ones.
    // (Trivially passes with no DDC/CI monitors attached, e.g. on CI.)
    [Fact]
    public void GetMonitors_ReusesHandlesUntilInvalidated()
    {
        var first = MonitorControl.GetMonitors();
        Assert.Equal(first, MonitorControl.GetMonitors());

        MonitorControl.InvalidateMonitors();
        Assert.Equal(first.Count, MonitorControl.GetMonitors().Count);
    }

    [Fact]
    public void NoPhysicalHandle_IsDistinctFromZero()
    {
        Assert.NotEqual(IntPtr.Zero, MonitorControl.NoPhysicalHandle);
    }

    [Fact]
    public void PopulateActiveHandles_IncludesZeroHandleForExternalMonitorsAndSkipsInternalPanels()
    {
        var monitors = new List<MonitorHandle>
        {
            new(IntPtr.Zero, "Primary External", "ext-0"),
            new(new IntPtr(1), "Secondary External", "ext-1"),
            new(MonitorControl.NoPhysicalHandle, "Built-in Display", "int-0", @"DISPLAY\LEN40A9\4&123&0&UID1_0"),
        };
        var active = new HashSet<IntPtr> { new IntPtr(99) };

        MonitorControl.PopulateActiveHandles(monitors, active);

        Assert.Contains(IntPtr.Zero, active);
        Assert.Contains(new IntPtr(1), active);
        Assert.DoesNotContain(MonitorControl.NoPhysicalHandle, active);
        Assert.DoesNotContain(new IntPtr(99), active);
    }
}
