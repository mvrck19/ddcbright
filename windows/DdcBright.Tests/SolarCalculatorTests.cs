namespace DdcBright.Tests;

public class SolarCalculatorTests
{
    [Theory]
    [InlineData(2026, 12, 31, 37.9838, 23.7275, 2, "07:41", "17:15")] // Athens winter
    [InlineData(2026, 6, 21, 37.9838, 23.7275, 3, "06:03", "20:51")]  // Athens summer
    [InlineData(2026, 6, 21, 51.5074, -0.1278, 1, "04:43", "21:21")]  // London summer
    [InlineData(2026, 12, 21, 40.7128, -74.0060, -5, "07:16", "16:32")] // NYC winter
    [InlineData(2026, 12, 21, -33.8688, 151.2093, 11, "05:41", "20:05")] // Sydney summer
    public void TryGetSunriseSunset_MatchesKnownReferenceTimes(
        int year,
        int month,
        int day,
        double latitude,
        double longitude,
        int utcOffsetHours,
        string expectedSunrise,
        string expectedSunset)
    {
        var ok = SolarCalculator.TryGetSunriseSunset(
            new DateOnly(year, month, day),
            latitude,
            longitude,
            TimeSpan.FromHours(utcOffsetHours),
            out var sunrise,
            out var sunset);

        Assert.True(ok);
        Assert.Equal(TimeOnly.Parse(expectedSunrise), sunrise);
        Assert.Equal(TimeOnly.Parse(expectedSunset), sunset);
    }

    [Fact]
    public void TryGetSunriseSunset_ReturnsFalse_ForPolarMidnightSun()
    {
        var ok = SolarCalculator.TryGetSunriseSunset(
            new DateOnly(2026, 6, 21),
            latitude: 69.6492,
            longitude: 18.9553,
            TimeSpan.FromHours(2),
            out _,
            out _);

        Assert.False(ok);
    }

    [Theory]
    [InlineData(95.0, 23.7)]
    [InlineData(37.9, -200.0)]
    [InlineData(double.NaN, 23.7)]
    [InlineData(37.9, double.PositiveInfinity)]
    public void TryGetSunriseSunset_ReturnsFalse_ForInvalidCoordinates(double latitude, double longitude)
    {
        var ok = SolarCalculator.TryGetSunriseSunset(
            new DateOnly(2026, 6, 21),
            latitude,
            longitude,
            TimeSpan.Zero,
            out _,
            out _);

        Assert.False(ok);
    }

    [Theory]
    [InlineData("37.98", -90.0, 90.0, true, 37.98)]
    [InlineData("37,98", -90.0, 90.0, true, 37.98)]
    [InlineData("  -74,01  ", -180.0, 180.0, true, -74.01)]
    [InlineData("95", -90.0, 90.0, false, 0.0)]
    [InlineData("", -90.0, 90.0, false, 0.0)]
    [InlineData("abc", -90.0, 90.0, false, 0.0)]
    public void TryParseCoordinate_SupportsDotAndCommaAndValidatesRange(
        string text,
        double min,
        double max,
        bool expectedOk,
        double expectedValue)
    {
        var ok = SolarCalculator.TryParseCoordinate(text, min, max, out var actual);

        Assert.Equal(expectedOk, ok);
        if (expectedOk)
            Assert.Equal(expectedValue, actual, precision: 4);
    }
}
