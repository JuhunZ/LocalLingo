using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace LocalLingo.Services;

/// <summary>全局热键（RegisterHotKey），窗口隐藏时依然有效。支持同时注册多组。</summary>
public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;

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

    /// <summary>一组热键绑定。</summary>
    public sealed class Slot
    {
        internal Slot(int id, string gesture, Action handler)
        {
            Id = id;
            Gesture = gesture;
            Handler = handler;
        }

        public int Id { get; }

        public string Gesture { get; internal set; }

        public Action Handler { get; }

        public bool Registered { get; internal set; }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly List<Slot> _slots = new();
    private HwndSource? _source;
    private IntPtr _handle;
    private int _nextId = 0x4D54; // 'MT'

    /// <summary>注册热键，返回绑定对象；<see cref="Slot.Registered"/> 为 false 表示被其它程序占用或写法不合法。</summary>
    public Slot Register(IntPtr hwnd, string gesture, Action onPressed)
    {
        var slot = new Slot(_nextId++, gesture, onPressed);

        if (!TryParse(gesture, out var mods, out var key))
        {
            _slots.Add(slot);
            return slot;
        }

        _handle = hwnd;
        _source ??= HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);

        slot.Registered = RegisterHotKey(hwnd, slot.Id, (uint)(mods | Modifiers.NoRepeat), (uint)KeyInterop.VirtualKeyFromKey(key));
        _slots.Add(slot);
        return slot;
    }

    public void Unregister(Slot slot)
    {
        if (slot.Registered && _handle != IntPtr.Zero)
        {
            UnregisterHotKey(_handle, slot.Id);
        }

        slot.Registered = false;
        _slots.Remove(slot);
    }

    public void UnregisterAll()
    {
        foreach (var slot in _slots)
        {
            if (slot.Registered && _handle != IntPtr.Zero)
            {
                UnregisterHotKey(_handle, slot.Id);
            }

            slot.Registered = false;
        }

        _slots.Clear();

        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }

        _handle = IntPtr.Zero;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey) return IntPtr.Zero;

        var id = wParam.ToInt32();

        foreach (var slot in _slots)
        {
            if (slot.Id != id) continue;

            handled = true;
            slot.Handler();
            break;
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

    public void Dispose() => UnregisterAll();
}
