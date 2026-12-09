using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace LocalLingo.Services;

/// <summary>全局热键（RegisterHotKey），窗口隐藏时依然有效。</summary>
public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0x4D54; // 'MT'

    [Flags]
    public enum Modifiers : uint
    {
        None = 0,
        Alt = 1,
        Control = 2,
        Shift = 4,
        Win = 8,
        NoRepeat = 0x4000
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _source;
    private IntPtr _handle;
    private bool _registered;

    public event Action? Pressed;

    public bool IsRegistered => _registered;

    public string CurrentGesture { get; private set; } = "";

    /// <summary>注册热键，返回是否成功（可能被其它程序占用）。</summary>
    public bool Register(IntPtr hwnd, string gesture)
    {
        Unregister();

        if (!TryParse(gesture, out var mods, out var key))
        {
            return false;
        }

        _handle = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);

        _registered = RegisterHotKey(hwnd, HotkeyId, (uint)(mods | Modifiers.NoRepeat), (uint)KeyInterop.VirtualKeyFromKey(key));
        CurrentGesture = gesture;
        return _registered;
    }

    public void Unregister()
    {
        if (_registered && _handle != IntPtr.Zero)
        {
            UnregisterHotKey(_handle, HotkeyId);
        }

        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }

        _registered = false;
        _handle = IntPtr.Zero;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            Pressed?.Invoke();
            handled = true;
        }

        return IntPtr.Zero;
    }

    public static bool TryParse(string gesture, out Modifiers modifiers, out Key key)
    {
        modifiers = Modifiers.None;
        key = Key.None;

        if (string.IsNullOrWhiteSpace(gesture)) return false;

        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "alt": modifiers |= Modifiers.Alt; break;
                case "ctrl":
                case "control": modifiers |= Modifiers.Control; break;
                case "shift": modifiers |= Modifiers.Shift; break;
                case "win": modifiers |= Modifiers.Win; break;
                default: return false;
            }
        }

        var keyName = parts[^1];
        if (keyName.Length == 1 && char.IsLetterOrDigit(keyName[0]))
        {
            key = keyName.ToUpperInvariant()[0] is >= '0' and <= '9'
                ? Enum.Parse<Key>("D" + keyName)
                : Enum.Parse<Key>(keyName.ToUpperInvariant());
        }
        else if (!Enum.TryParse(keyName, true, out key))
        {
            return false;
        }

        return modifiers != Modifiers.None;
    }

    public static string Describe(Key key)
    {
        return key is >= Key.D0 and <= Key.D9 ? ((int)key - (int)Key.D0).ToString() : key.ToString();
    }

    public void Dispose() => Unregister();
}
