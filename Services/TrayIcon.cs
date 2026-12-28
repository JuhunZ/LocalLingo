using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LocalLingo.Views;
using DrawingIcon = System.Drawing.Icon;

namespace LocalLingo.Services;

/// <summary>
/// 任务栏托盘图标。LocalLingo 关掉窗口只是隐藏（见 MainWindow.OnClosing），
/// 所以托盘是常驻入口：左键 / 双击呼出主界面，右键弹出菜单。
///
/// 实现上只用了 Shell_NotifyIcon + 一个隐藏窗口收回调消息，
/// 不引 WinForms、也不加第三方托盘库；菜单是自绘的 WPF 窗口（见 TrayMenuWindow），
/// 这样能跟主界面共用 Dark.xaml 的配色。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAY = WM_APP + 1;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x0000;
    private const uint NIM_MODIFY = 0x0001;
    private const uint NIM_DELETE = 0x0002;

    private const uint NIF_MESSAGE = 0x0001;
    private const uint NIF_ICON = 0x0002;
    private const uint NIF_TIP = 0x0004;
    private const uint NIF_INFO = 0x0010;

    private const uint NIIF_INFO = 0x00000001;

    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;

    private readonly HwndSource _source;
    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreatedMessage;
    private readonly DrawingIcon _icon;
    private string _tip = "LocalLingo";
    private TrayMenuWindow? _menu;
    private bool _added;
    private bool _disposed;

    /// <summary>左键点击 / 双击托盘图标。</summary>
    public event Action? OpenRequested;

    /// <summary>菜单里的「翻译历史」。</summary>
    public event Action? HistoryRequested;

    /// <summary>菜单里的「术语库」。</summary>
    public event Action? GlossaryRequested;

    /// <summary>菜单里的「设置…」。</summary>
    public event Action? SettingsRequested;

    /// <summary>菜单里的「退出 LocalLingo」。</summary>
    public event Action? ExitRequested;

    /// <summary>菜单里的「开机自启」被切换，参数是新状态。</summary>
    public event Action<bool>? AutoStartChanged;

    /// <summary>读开机自启的当前状态（直接查注册表，避免和设置文件里的值不同步）。</summary>
    public Func<bool>? AutoStartProvider { get; set; }

    public TrayIcon()
    {
        // 收托盘消息需要一个真实存在的窗口。这里建一个 1x1 的隐藏顶层窗口：
        // 全程不显示，只负责接 Shell_NotifyIcon 的回调消息。
        var parameters = new HwndSourceParameters("LocalLingo.TrayIcon")
        {
            WindowStyle = 0,            // 不带 WS_VISIBLE，创建后一直隐藏
            ExtendedWindowStyle = 0x00000080, // WS_EX_TOOLWINDOW，不进 Alt+Tab
            Width = 1,
            Height = 1,
            PositionX = -32000,
            PositionY = -32000
        };

        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
        _hwnd = _source.Handle;

        // explorer.exe 重启后托盘会被清空，Windows 会广播这条注册消息，收到就重新添加
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        _icon = LoadIcon();
        AddIcon();
    }

    /// <summary>更新悬停提示，顺手带上当前呼出快捷键。</summary>
    public void UpdateTip(string tip)
    {
        _tip = tip;
        if (_disposed || !_added) return;

        var data = CreateData(NIF_TIP);
        data.szTip = Truncate(_tip, 127);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>气泡提示（例如第一次缩到托盘时告诉用户程序还在跑）。</summary>
    public void Notify(string title, string text)
    {
        if (_disposed || !_added) return;

        var data = CreateData(NIF_INFO);
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = NIIF_INFO;
        data.uTimeout = 8000; // 与 uVersion 共用同一字段，老版本语义是显示毫秒数

        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void AddIcon()
    {
        var data = CreateData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.uCallbackMessage = WM_TRAY;
        data.hIcon = _icon.Handle;
        data.szTip = Truncate(_tip, 127);

        _added = Shell_NotifyIcon(NIM_ADD, ref data);
        if (!_added)
        {
            // 上一次异常退出可能留下同名图标，先删掉再补一次
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = Shell_NotifyIcon(NIM_ADD, ref data);
        }
    }

    private NOTIFYICONDATA CreateData(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreatedMessage)
        {
            _added = false;
            AddIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != WM_TRAY) return IntPtr.Zero;

        // 老式（version 0）回调：lParam 低 16 位是鼠标消息
        switch ((int)(lParam.ToInt64() & 0xFFFF))
        {
            case WM_LBUTTONUP:
            case WM_LBUTTONDBLCLK:
                OpenRequested?.Invoke();
                handled = true;
                break;

            case WM_RBUTTONUP:
            case WM_CONTEXTMENU:
                ShowMenu();
                handled = true;
                break;
        }

        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        // 连点右键时只留一个菜单，旧的直接收掉
        _menu?.Close();

        var autoStart = AutoStartProvider?.Invoke() ?? false;

        var entries = new List<TrayMenuEntry>
        {
            TrayMenuEntry.Item("打开主界面", () => OpenRequested?.Invoke(), isDefault: true),
            TrayMenuEntry.Item("翻译历史", () => HistoryRequested?.Invoke()),
            TrayMenuEntry.Item("术语库", () => GlossaryRequested?.Invoke()),
            TrayMenuEntry.Item("设置…", () => SettingsRequested?.Invoke()),
            TrayMenuEntry.Separator(),
            TrayMenuEntry.Item("开机自启", ToggleAutoStart, isChecked: autoStart),
            TrayMenuEntry.Separator(),
            TrayMenuEntry.Item("退出 LocalLingo", () => ExitRequested?.Invoke())
        };

        var menu = new TrayMenuWindow(entries);
        _menu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menu, menu)) _menu = null;
        };

        menu.ShowAtCursor();
    }

    private void ToggleAutoStart()
    {
        var next = !(AutoStartProvider?.Invoke() ?? false);
        AutoStartChanged?.Invoke(next);
    }

    private static DrawingIcon LoadIcon()
    {
        try
        {
            var width = GetSystemMetrics(SM_CXSMICON);
            var height = GetSystemMetrics(SM_CYSMICON);
            if (width <= 0) width = 16;
            if (height <= 0) height = width;

            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/LocalLingo.ico"));
            if (resource != null)
            {
                using var stream = resource.Stream;
                // 从多尺寸 ico 里挑最接近任务栏要求的那一档（100% 是 16，150% 是 24）
                return new DrawingIcon(stream, width, height);
            }
        }
        catch
        {
            // 图标读不出来也不该影响启动，退回系统默认图标
        }

        return SystemIcons.Application;
    }

    private static string Truncate(string text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text ?? string.Empty : text[..max];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _menu?.Close();

        var data = CreateData(0);
        Shell_NotifyIcon(NIM_DELETE, ref data);

        _source.RemoveHook(WndProc);
        _source.Dispose();
        _icon.Dispose();
    }

    // ================= Win32 =================

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        /// <summary>老版本是 uTimeout，新版本是 uVersion。</summary>
        public uint uTimeout;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
