using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace DdcBright;

public enum HotkeyAction
{
    BrightnessUp = 1,
    BrightnessDown = 2,
    ToggleAutoMode = 3,
}

internal readonly record struct HotkeyGesture(uint Modifiers, uint VirtualKey)
{
    internal const uint ModAlt = 0x0001u;
    internal const uint ModControl = 0x0002u;
    internal const uint ModShift = 0x0004u;
    internal const uint ModWin = 0x0008u;
    internal const uint ModNoRepeat = 0x4000u;

    private static readonly Dictionary<string, uint> NameToVk = BuildNameToVk();
    private static readonly Dictionary<uint, string> VkToName = BuildVkToName();

    internal static bool TryParse(string? text, out HotkeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return false;

        uint modifiers = 0;
        uint virtualKey = 0;
        var hasKey = false;

        foreach (var rawPart in parts)
        {
            switch (rawPart.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModControl;
                    break;
                case "ALT":
                    modifiers |= ModAlt;
                    break;
                case "SHIFT":
                    modifiers |= ModShift;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModWin;
                    break;
                default:
                    if (hasKey || !NameToVk.TryGetValue(rawPart, out var vk))
                        return false;
                    virtualKey = vk;
                    hasKey = true;
                    break;
            }
        }

        if (modifiers == 0 || !hasKey)
            return false;

        gesture = new HotkeyGesture(modifiers, virtualKey);
        return true;
    }

    internal static bool TryFromWpfKey(Key key, Key systemKey, ModifierKeys modifiers, out HotkeyGesture gesture)
    {
        gesture = default;
        var actualKey = key == Key.System ? systemKey : key;
        if (actualKey is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None)
        {
            return false;
        }

        uint winModifiers = 0;
        if (modifiers.HasFlag(ModifierKeys.Control)) winModifiers |= ModControl;
        if (modifiers.HasFlag(ModifierKeys.Alt)) winModifiers |= ModAlt;
        if (modifiers.HasFlag(ModifierKeys.Shift)) winModifiers |= ModShift;
        if (modifiers.HasFlag(ModifierKeys.Windows)) winModifiers |= ModWin;
        if (winModifiers == 0)
            return false;

        var vk = (uint)KeyInterop.VirtualKeyFromKey(actualKey);
        if (!VkToName.ContainsKey(vk))
            return false;

        gesture = new HotkeyGesture(winModifiers, vk);
        return true;
    }

    internal string Format()
    {
        var parts = new List<string>(5);
        if ((Modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((Modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((Modifiers & ModShift) != 0) parts.Add("Shift");
        if ((Modifiers & ModWin) != 0) parts.Add("Win");
        if (VkToName.TryGetValue(VirtualKey, out var name))
            parts.Add(name);
        else
            parts.Add($"0x{VirtualKey:X2}");
        return string.Join('+', parts);
    }

    private static Dictionary<string, uint> BuildNameToVk()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        for (var c = 'A'; c <= 'Z'; c++)
            map[c.ToString()] = c;
        for (var c = '0'; c <= '9'; c++)
            map[c.ToString()] = c;
        for (var i = 1; i <= 24; i++)
            map[$"F{i}"] = (uint)(0x6F + i);
        for (var i = 0; i <= 9; i++)
            map[$"NumPad{i}"] = (uint)(0x60 + i);

        map["Up"] = 0x26;
        map["Down"] = 0x28;
        map["Left"] = 0x25;
        map["Right"] = 0x27;
        map["PageUp"] = 0x21;
        map["PageDown"] = 0x22;
        map["Home"] = 0x24;
        map["End"] = 0x23;
        map["Insert"] = 0x2D;
        map["Delete"] = 0x2E;
        map["Space"] = 0x20;
        map["Plus"] = 0xBB;
        map["Minus"] = 0xBD;
        map["NumAdd"] = 0x6B;
        map["NumSubtract"] = 0x6D;
        return map;
    }

    private static Dictionary<uint, string> BuildVkToName()
    {
        var map = new Dictionary<uint, string>(NameToVk.Count);
        foreach (var (name, vk) in NameToVk)
            map[vk] = name;
        return map;
    }
}

/// <summary>
/// Registers system-wide keyboard shortcuts using Win32 RegisterHotKey on a
/// hidden HWND_MESSAGE window owned by the WPF UI thread.
/// </summary>
internal sealed class GlobalHotkeyManager : IDisposable
{
    private const int WmHotKey = 0x0312;
    private static readonly IntPtr HwndMessage = new(-3);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly Action<HotkeyAction> _onHotkey;
    private readonly HwndSource _source;
    private readonly Dictionary<HotkeyAction, bool> _registrationStatus = [];
    private readonly HashSet<int> _registeredIds = [];
    private bool _disposed;

    public GlobalHotkeyManager(Action<HotkeyAction> onHotkey)
    {
        _onHotkey = onHotkey;
        var parameters = new HwndSourceParameters("DdcBrightHotkeys")
        {
            ParentWindow = HwndMessage,
            WindowStyle = 0,
            Width = 0,
            Height = 0,
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
    }

    public IReadOnlyDictionary<HotkeyAction, bool> RegistrationStatus => _registrationStatus;

    public IReadOnlyDictionary<HotkeyAction, bool> RegisterAll(Settings settings)
    {
        UnregisterAll();
        if (_disposed || !settings.HotkeysEnabled)
            return _registrationStatus;

        TryRegister(HotkeyAction.BrightnessUp, settings.BrightnessUpHotkey, allowRepeat: true);
        TryRegister(HotkeyAction.BrightnessDown, settings.BrightnessDownHotkey, allowRepeat: true);
        TryRegister(HotkeyAction.ToggleAutoMode, settings.ToggleAutoModeHotkey, allowRepeat: false);
        return _registrationStatus;
    }

    public void UnregisterAll()
    {
        if (!_disposed)
        {
            foreach (var id in _registeredIds)
                _ = UnregisterHotKey(_source.Handle, id);
        }

        _registeredIds.Clear();
        _registrationStatus.Clear();
    }

    private void TryRegister(HotkeyAction action, string? binding, bool allowRepeat)
    {
        if (string.IsNullOrWhiteSpace(binding))
            return;

        if (!HotkeyGesture.TryParse(binding, out var gesture))
        {
            _registrationStatus[action] = false;
            return;
        }

        var flags = allowRepeat ? gesture.Modifiers : gesture.Modifiers | HotkeyGesture.ModNoRepeat;
        var id = (int)action;
        var ok = RegisterHotKey(_source.Handle, id, flags, gesture.VirtualKey);
        _registrationStatus[action] = ok;
        if (ok)
            _registeredIds.Add(id);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            var id = wParam.ToInt32();
            if (Enum.IsDefined(typeof(HotkeyAction), id))
            {
                handled = true;
                _onHotkey((HotkeyAction)id);
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        UnregisterAll();
        _disposed = true;
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
