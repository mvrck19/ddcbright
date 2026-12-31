namespace DdcBright.Tests;

public class VcpCapabilitiesTests
{
    [Fact]
    public void Parse_ExtractsFeaturesAndDiscreteValuesFromMccsString()
    {
        const string sample =
            "(prot(monitor)type(lcd)model(U2723QE)cmds(01 02 03 07 0C E3 F3)" +
            "vcp(02 04 05 08 10 12 14(01 04 05 08 0B) 16 18 1A 60(11 12 0F) D6(01 04 05) DC(00 02 03 05))" +
            "mswhql(1)mccs_ver(2.1))";

        var caps = VcpCapabilities.Parse(sample);

        Assert.True(caps.SupportsBrightness);
        Assert.True(caps.SupportsContrast);
        Assert.True(caps.SupportsColorPreset);
        Assert.True(caps.SupportsRgbGain);
        Assert.True(caps.SupportsInputSource);
        Assert.True(caps.SupportsPowerMode);
        Assert.True(caps.SupportsDisplayMode);

        Assert.Equal<byte>([0x01, 0x04, 0x05, 0x08, 0x0B], caps.VcpFeatures[0x14]);
        Assert.Equal<byte>([0x11, 0x12, 0x0F], caps.VcpFeatures[0x60]);
        Assert.Equal<byte>([0x00, 0x02, 0x03, 0x05], caps.VcpFeatures[0xDC]);
        Assert.Empty(caps.VcpFeatures[0x10]);
    }

    [Fact]
    public void Parse_HandlesLowercaseAndWhitespaceBeforeParentheses()
    {
        var caps = VcpCapabilities.Parse("VCP(10 14 (01 0b) 16 18)");

        Assert.True(caps.SupportsBrightness);
        Assert.True(caps.SupportsColorPreset);
        Assert.False(caps.SupportsRgbGain); // missing 1A (blue gain)
        Assert.Equal<byte>([0x01, 0x0B], caps.VcpFeatures[0x14]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a capabilities string")]
    [InlineData("vcp(10 12")]
    [InlineData("vcp(ZZ 10(01 02")]
    public void Parse_ReturnsSafelyWithoutThrowing_ForEmptyOrMalformedInput(string? raw)
    {
        var caps = VcpCapabilities.Parse(raw);

        Assert.NotNull(caps);
        Assert.NotNull(caps.VcpFeatures);
    }
}
