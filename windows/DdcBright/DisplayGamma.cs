using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace DdcBright;

[StructLayout(LayoutKind.Sequential)]
internal struct GammaRamp
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
    public ushort[] Red;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
    public ushort[] Green;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
    public ushort[] Blue;
}

/// <summary>
/// Software color-temperature control via Win32 GDI SetDeviceGammaRamp.
/// Works on virtually every external monitor and laptop panel without DDC/CI,
/// and retries with a Win32-safe max deviation from identity if the driver
/// rejects steeper warm curves.
/// </summary>
internal static class DisplayGamma
{
    internal const int MinColorTempKelvin = 2700;
    internal const int NeutralColorTempKelvin = 6500;
    internal const int Win32SafeMaxDeviation = 32000;

    private static readonly (double R, double G, double B) Ref6500 = ComputeRawKelvinRgb(NeutralColorTempKelvin);
    private static readonly object StateLock = new();
    private static readonly ConcurrentDictionary<string, GammaRamp> Baselines = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDCW(string lpszDriver, string lpszDevice, string? lpszOutput, IntPtr lpInitData);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool GetDeviceGammaRamp(IntPtr hdc, ref GammaRamp lpRamp);

    [DllImport("gdi32.dll")]
    private static extern bool SetDeviceGammaRamp(IntPtr hdc, ref GammaRamp lpRamp);

    internal static int KelvinToWarmthPercent(int kelvin)
    {
        var clamped = Math.Clamp(kelvin, MinColorTempKelvin, NeutralColorTempKelvin);
        return (int)Math.Round((NeutralColorTempKelvin - clamped) * 100.0 / (NeutralColorTempKelvin - MinColorTempKelvin));
    }

    internal static int WarmthPercentToKelvin(int warmthPercent)
    {
        var clamped = Math.Clamp(warmthPercent, 0, 100);
        return NeutralColorTempKelvin - (int)Math.Round(clamped / 100.0 * (NeutralColorTempKelvin - MinColorTempKelvin));
    }

    internal static (double R, double G, double B) KelvinToRgb(int kelvin)
    {
        var clamped = Math.Clamp(kelvin, MinColorTempKelvin, NeutralColorTempKelvin);
        if (clamped >= NeutralColorTempKelvin)
            return (1.0, 1.0, 1.0);

        var (r, g, b) = ComputeRawKelvinRgb(clamped);
        var nr = Ref6500.R > 0 ? Math.Clamp(r / Ref6500.R, 0.0, 1.0) : r;
        var ng = Ref6500.G > 0 ? Math.Clamp(g / Ref6500.G, 0.0, 1.0) : g;
        var nb = Ref6500.B > 0 ? Math.Clamp(b / Ref6500.B, 0.0, 1.0) : b;
        return (nr, ng, nb);
    }

    private static (double R, double G, double B) ComputeRawKelvinRgb(int kelvin)
    {
        // Tanner Helland approximation of the Planckian locus.
        var t = Math.Clamp(kelvin, 1000, 40000) / 100.0;
        var r = t <= 66.0
            ? 1.0
            : Math.Clamp((329.698727446 * Math.Pow(t - 60.0, -0.1332047592)) / 255.0, 0.0, 1.0);
        var g = t <= 66.0
            ? Math.Clamp((99.4708025861 * Math.Log(t) - 161.1195681661) / 255.0, 0.0, 1.0)
            : Math.Clamp((288.1221695283 * Math.Pow(t - 60.0, -0.0755148492)) / 255.0, 0.0, 1.0);
        var b = t >= 66.0
            ? 1.0
            : (t <= 19.0
                ? 0.0
                : Math.Clamp((138.5177312231 * Math.Log(t - 10.0) - 305.0447927307) / 255.0, 0.0, 1.0));
        return (r, g, b);
    }

    internal static GammaRamp BuildGammaRamp(
        GammaRamp? baseline,
        double rGain,
        double gGain,
        double bGain,
        bool clampForWin32Safety)
    {
        var ramp = new GammaRamp
        {
            Red = new ushort[256],
            Green = new ushort[256],
            Blue = new ushort[256],
        };

        for (var i = 0; i < 256; i++)
        {
            var identity = i * 257;
            var baseR = baseline?.Red is { Length: 256 } br ? br[i] : identity;
            var baseG = baseline?.Green is { Length: 256 } bg ? bg[i] : identity;
            var baseB = baseline?.Blue is { Length: 256 } bb ? bb[i] : identity;

            ramp.Red[i] = ScaleEntry(baseR, rGain, identity, clampForWin32Safety);
            ramp.Green[i] = ScaleEntry(baseG, gGain, identity, clampForWin32Safety);
            ramp.Blue[i] = ScaleEntry(baseB, bGain, identity, clampForWin32Safety);
        }

        return ramp;
    }

    internal static bool ExceedsWin32SafeEnvelope(GammaRamp ramp)
    {
        for (var i = 0; i < 256; i++)
        {
            var identity = i * 257;
            if (Math.Abs(ramp.Red[i] - identity) > Win32SafeMaxDeviation
                || Math.Abs(ramp.Green[i] - identity) > Win32SafeMaxDeviation
                || Math.Abs(ramp.Blue[i] - identity) > Win32SafeMaxDeviation)
            {
                return true;
            }
        }

        return false;
    }

    private static ushort ScaleEntry(int baseValue, double gain, int identity, bool clampForWin32Safety)
    {
        var scaled = (int)Math.Round(baseValue * gain);
        if (clampForWin32Safety)
            scaled = Math.Clamp(scaled, identity - Win32SafeMaxDeviation, identity + Win32SafeMaxDeviation);
        return (ushort)Math.Clamp(scaled, 0, ushort.MaxValue);
    }

    private static IntPtr OpenMonitorDc(string gdiDeviceName)
    {
        var hdc = CreateDCW("DISPLAY", gdiDeviceName, null, IntPtr.Zero);
        return hdc != IntPtr.Zero ? hdc : CreateDCW(gdiDeviceName, gdiDeviceName, null, IntPtr.Zero);
    }

    internal static bool ApplyColorTemp(string? gdiDeviceName, int kelvin)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName))
            return false;

        if (kelvin >= NeutralColorTempKelvin)
        {
            RestoreMonitor(gdiDeviceName);
            return true;
        }

        var (rGain, gGain, bGain) = KelvinToRgb(kelvin);

        lock (StateLock)
        {
            var hdc = OpenMonitorDc(gdiDeviceName);
            if (hdc == IntPtr.Zero)
                return false;

            try
            {
                if (!Baselines.TryGetValue(gdiDeviceName, out var baseline))
                {
                    var captured = new GammaRamp
                    {
                        Red = new ushort[256],
                        Green = new ushort[256],
                        Blue = new ushort[256],
                    };
                    baseline = GetDeviceGammaRamp(hdc, ref captured)
                        ? captured
                        : BuildGammaRamp(null, 1.0, 1.0, 1.0, clampForWin32Safety: false);
                    Baselines[gdiDeviceName] = baseline;
                }

                var ramp = BuildGammaRamp(baseline, rGain, gGain, bGain, clampForWin32Safety: false);
                if (!ExceedsWin32SafeEnvelope(ramp))
                {
                    if (SetDeviceGammaRamp(hdc, ref ramp))
                        return true;
                }
                else
                {
                    // SetDeviceGammaRamp can return true while silently ignoring ramps
                    // beyond the default GdiIcmGammaRange envelope, so read back to confirm.
                    if (SetDeviceGammaRamp(hdc, ref ramp))
                    {
                        var verifyRamp = new GammaRamp
                        {
                            Red = new ushort[256],
                            Green = new ushort[256],
                            Blue = new ushort[256],
                        };
                        if (GetDeviceGammaRamp(hdc, ref verifyRamp)
                            && Math.Abs(verifyRamp.Blue[255] - ramp.Blue[255]) <= 4096)
                        {
                            return true;
                        }
                    }
                }

                // Retry within Win32's heuristic envelope when GdiIcmGammaRange is not widened.
                var safeRamp = BuildGammaRamp(baseline, rGain, gGain, bGain, clampForWin32Safety: true);
                return SetDeviceGammaRamp(hdc, ref safeRamp);
            }
            finally
            {
                _ = DeleteDC(hdc);
            }
        }
    }

    internal static void RestoreMonitor(string? gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName))
            return;

        lock (StateLock)
        {
            if (!Baselines.TryRemove(gdiDeviceName, out var baseline))
                return;

            var hdc = OpenMonitorDc(gdiDeviceName);
            if (hdc == IntPtr.Zero)
                return;

            try
            {
                _ = SetDeviceGammaRamp(hdc, ref baseline);
            }
            finally
            {
                _ = DeleteDC(hdc);
            }
        }
    }

    internal static void RestoreAll()
    {
        List<string> devices;
        lock (StateLock)
            devices = [.. Baselines.Keys];

        foreach (var device in devices)
            RestoreMonitor(device);
    }
}
