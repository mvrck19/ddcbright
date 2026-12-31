using System.Runtime.InteropServices;

namespace DdcBright;

internal sealed record DisplayTargetInfo(
    string GdiDeviceName,
    string FriendlyName,
    string DevicePath,
    bool IsInternal);

/// <summary>
/// Queries Windows' CCD (Connecting and Configuring Displays) API for EDID
/// friendly names, unique device paths, and internal-panel flags, since
/// dxva2.dll often returns "Generic PnP Monitor" for every display.
/// </summary>
internal static class DisplayConfig
{
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const uint DeviceInfoGetSourceName = 1;
    private const uint DeviceInfoGetTargetName = 2;

    private const uint OutputTechLvds = 6;
    private const uint OutputTechDisplayPortEmbedded = 11;
    private const uint OutputTechUdiEmbedded = 13;
    private const uint OutputTechInternal = 0x80000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    // 64 bytes, 8-byte aligned to match the native DISPLAYCONFIG_MODE_INFO union.
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public ulong P0;
        public ulong P1;
        public ulong P2;
        public ulong P3;
        public ulong P4;
        public ulong P5;
        public ulong P6;
        public ulong P7;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigTargetDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string MonitorFriendlyDeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string MonitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string SzDevice;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        uint flags,
        out uint numPathArrayElements,
        out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DisplayConfigPathInfo[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DisplayConfigModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceDeviceName requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigTargetDeviceName requestPacket);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    internal static Dictionary<string, List<DisplayTargetInfo>> QueryActiveTargets()
    {
        var result = new Dictionary<string, List<DisplayTargetInfo>>(StringComparer.OrdinalIgnoreCase);

        DisplayConfigPathInfo[] paths = [];
        uint pathCount = 0;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out pathCount, out var modeCount) != ErrorSuccess)
                return result;

            if (pathCount == 0)
                return result;

            paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfo[modeCount];
            var status = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (status == ErrorSuccess)
                break;

            if (status != ErrorInsufficientBuffer)
                return result;

            paths = [];
            pathCount = 0;
        }

        for (var i = 0; i < pathCount && i < paths.Length; i++)
        {
            var path = paths[i];

            var sourceName = new DisplayConfigSourceDeviceName
            {
                Header = new DisplayConfigDeviceInfoHeader
                {
                    Type = DeviceInfoGetSourceName,
                    Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                    AdapterId = path.SourceInfo.AdapterId,
                    Id = path.SourceInfo.Id,
                },
            };
            if (DisplayConfigGetDeviceInfo(ref sourceName) != ErrorSuccess || string.IsNullOrWhiteSpace(sourceName.ViewGdiDeviceName))
                continue;

            var targetName = new DisplayConfigTargetDeviceName
            {
                Header = new DisplayConfigDeviceInfoHeader
                {
                    Type = DeviceInfoGetTargetName,
                    Size = (uint)Marshal.SizeOf<DisplayConfigTargetDeviceName>(),
                    AdapterId = path.TargetInfo.AdapterId,
                    Id = path.TargetInfo.Id,
                },
            };
            if (DisplayConfigGetDeviceInfo(ref targetName) != ErrorSuccess)
                continue;

            var gdiName = sourceName.ViewGdiDeviceName.Trim();
            var info = new DisplayTargetInfo(
                gdiName,
                targetName.MonitorFriendlyDeviceName?.Trim() ?? string.Empty,
                targetName.MonitorDevicePath?.Trim() ?? string.Empty,
                IsInternalTechnology(targetName.OutputTechnology) || IsInternalTechnology(path.TargetInfo.OutputTechnology));

            if (!result.TryGetValue(gdiName, out var list))
            {
                list = [];
                result[gdiName] = list;
            }
            list.Add(info);
        }

        return result;
    }

    internal static string? GetGdiDeviceName(IntPtr hMonitor)
    {
        var info = new MonitorInfoEx
        {
            CbSize = (uint)Marshal.SizeOf<MonitorInfoEx>(),
        };
        return GetMonitorInfoW(hMonitor, ref info) && !string.IsNullOrWhiteSpace(info.SzDevice)
            ? info.SzDevice.Trim()
            : null;
    }

    internal static bool IsInternalTechnology(uint outputTechnology) =>
        outputTechnology is OutputTechLvds
            or OutputTechDisplayPortEmbedded
            or OutputTechUdiEmbedded
            or OutputTechInternal;

    internal static string? ExtractInstanceIdFromDevicePath(string? devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
            return null;

        var trimmed = devicePath.Trim();
        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) || trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
            trimmed = trimmed[4..];

        var guidStart = trimmed.IndexOf("#{", StringComparison.Ordinal);
        if (guidStart >= 0)
            trimmed = trimmed[..guidStart];

        var instanceId = trimmed.Replace('#', '\\').Trim();
        return string.IsNullOrEmpty(instanceId) ? null : instanceId;
    }
}
