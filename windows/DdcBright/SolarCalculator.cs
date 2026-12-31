using System.Globalization;
using System.Runtime.InteropServices;
using Windows.Devices.Geolocation;

namespace DdcBright;

internal sealed record LocationDetectionResult(bool Success, double? Latitude, double? Longitude, string Message);

/// <summary>
/// Offline USNO/NOAA sunrise and sunset calculator (zenith 90.8333 degrees),
/// plus an optional on-demand Windows geolocation lookup so Schedule mode
/// can follow natural daylight without any external service.
/// </summary>
internal static class SolarCalculator
{
    private const double ZenithDegrees = 90.8333;
    private static readonly TimeSpan LocationTimeout = TimeSpan.FromSeconds(8);

    internal static bool TryGetSunriseSunset(
        DateOnly date,
        double latitude,
        double longitude,
        TimeSpan utcOffset,
        out TimeOnly sunrise,
        out TimeOnly sunset)
    {
        sunrise = default;
        sunset = default;

        if (!double.IsFinite(latitude) || latitude is < -90.0 or > 90.0
            || !double.IsFinite(longitude) || longitude is < -180.0 or > 180.0)
        {
            return false;
        }

        if (!TryComputeEvent(date, latitude, longitude, utcOffset, isRise: true, out sunrise))
            return false;

        if (!TryComputeEvent(date, latitude, longitude, utcOffset, isRise: false, out sunset))
            return false;

        return true;
    }

    internal static bool TryParseCoordinate(string? text, double min, double max, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var normalized = text.Trim().Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return false;

        if (!double.IsFinite(parsed) || parsed < min || parsed > max)
            return false;

        value = parsed;
        return true;
    }

    internal static async Task<LocationDetectionResult> TryDetectLocationAsync()
    {
        try
        {
            var accessTask = Geolocator.RequestAccessAsync().AsTask();
            var accessWinner = await Task.WhenAny(accessTask, Task.Delay(LocationTimeout));
            if (accessWinner != accessTask)
            {
                _ = accessTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return new LocationDetectionResult(false, null, null, "Location request timed out.");
            }

            var access = await accessTask;
            if (access != GeolocationAccessStatus.Allowed)
            {
                return new LocationDetectionResult(
                    false,
                    null,
                    null,
                    "Location access is turned off in Windows Settings > Privacy > Location.");
            }

            var geolocator = new Geolocator { DesiredAccuracyInMeters = 5000 };
            var positionTask = geolocator.GetGeopositionAsync(TimeSpan.FromMinutes(30), LocationTimeout).AsTask();
            var positionWinner = await Task.WhenAny(positionTask, Task.Delay(LocationTimeout));
            if (positionWinner != positionTask)
            {
                _ = positionTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return new LocationDetectionResult(false, null, null, "Location lookup timed out.");
            }

            var position = await positionTask;
            var coords = position.Coordinate.Point.Position;
            var lat = Math.Round(coords.Latitude, 2);
            var lon = Math.Round(coords.Longitude, 2);
            return new LocationDetectionResult(
                true,
                lat,
                lon,
                $"Detected {lat.ToString("0.00", CultureInfo.InvariantCulture)}, {lon.ToString("0.00", CultureInfo.InvariantCulture)}.");
        }
        catch (UnauthorizedAccessException)
        {
            return new LocationDetectionResult(
                false,
                null,
                null,
                "Location access is turned off in Windows Settings > Privacy > Location.");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or TaskCanceledException)
        {
            return new LocationDetectionResult(false, null, null, $"Couldn't detect location: {ex.Message}");
        }
    }

    private static bool TryComputeEvent(
        DateOnly date,
        double latitude,
        double longitude,
        TimeSpan utcOffset,
        bool isRise,
        out TimeOnly time)
    {
        time = default;

        var n = date.DayOfYear;
        var lngHour = longitude / 15.0;
        var t = n + ((isRise ? 6.0 : 18.0) - lngHour) / 24.0;
        var m = 0.9856 * t - 3.289;
        var l = Normalize(m + 1.916 * Math.Sin(ToRad(m)) + 0.020 * Math.Sin(ToRad(2.0 * m)) + 282.634, 360.0);
        var lRad = ToRad(l);
        var ra = Normalize(ToDeg(Math.Atan2(0.91764 * Math.Sin(lRad), Math.Cos(lRad))), 360.0) / 15.0;

        var sinDec = 0.39782 * Math.Sin(lRad);
        var cosDec = Math.Cos(Math.Asin(sinDec));
        var latRad = ToRad(latitude);
        var denom = cosDec * Math.Cos(latRad);
        if (Math.Abs(denom) < 1e-10)
            return false;

        var cosH = (Math.Cos(ToRad(ZenithDegrees)) - sinDec * Math.Sin(latRad)) / denom;
        if (cosH is > 1.0 or < -1.0)
            return false;

        var hDeg = isRise ? 360.0 - ToDeg(Math.Acos(cosH)) : ToDeg(Math.Acos(cosH));
        var h = hDeg / 15.0;
        var localMeanTime = h + ra - 0.06571 * t - 6.622;
        var ut = Normalize(localMeanTime - lngHour, 24.0);
        var localHours = Normalize(ut + utcOffset.TotalHours, 24.0);
        var totalMinutes = ((int)Math.Round(localHours * 60.0) % 1440 + 1440) % 1440;
        time = new TimeOnly(totalMinutes / 60, totalMinutes % 60);
        return true;
    }

    private static double ToRad(double degrees) => degrees * (Math.PI / 180.0);

    private static double ToDeg(double radians) => radians * (180.0 / Math.PI);

    private static double Normalize(double value, double modulus) => ((value % modulus) + modulus) % modulus;
}
