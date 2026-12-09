using System.Runtime.InteropServices;
using System.Text;

namespace LocalLingo.Services;

/// <summary>
/// 写文本到剪贴板。
/// 不走 WPF 的 <c>Clipboard.SetDataObject</c>：它依赖 OLE，某些情况下（OleFlushClipboard 失败）
/// 会把剪贴板开在自己进程里没关上，之后所有复制都报 CLIPBRD_E_CANT_OPEN / Win32 错误 5。
/// 这里直接用 Win32 Open/Empty/SetData/Close，任何分支都保证 Close，并带短重试。
/// </summary>
public static class ClipboardService
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const int Attempts = 12;
    private const int RetryDelayMs = 40;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>最近一次失败原因，便于排查。</summary>
    public static string LastError { get; private set; } = "";

    /// <summary>尝试写入文本，失败会自动重试约 0.5 秒。</summary>
    public static bool TrySetText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        LastError = "";

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            if (TryOnce(text)) return true;
            Thread.Sleep(RetryDelayMs);
        }

        return false;
    }

    private static bool TryOnce(string text)
    {
        var opened = false;

        try
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                LastError = $"OpenClipboard err={Marshal.GetLastWin32Error()}";
                return false;
            }

            opened = true;

            if (!EmptyClipboard())
            {
                LastError = $"EmptyClipboard err={Marshal.GetLastWin32Error()}";
                return false;
            }

            var bytes = (text.Length + 1) * sizeof(char);
            var handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
            if (handle == IntPtr.Zero)
            {
                LastError = $"GlobalAlloc err={Marshal.GetLastWin32Error()}";
                return false;
            }

            var target = GlobalLock(handle);
            if (target == IntPtr.Zero)
            {
                LastError = $"GlobalLock err={Marshal.GetLastWin32Error()}";
                GlobalFree(handle);
                return false;
            }

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                Marshal.WriteInt16(target, text.Length * sizeof(char), 0); // 结尾 \0
            }
            finally
            {
                GlobalUnlock(handle);
            }

            if (SetClipboardData(CfUnicodeText, handle) == IntPtr.Zero)
            {
                LastError = $"SetClipboardData err={Marshal.GetLastWin32Error()}";
                GlobalFree(handle); // 没交出去，自己释放
                return false;
            }

            // 成功后内存归系统所有，不能再 GlobalFree
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (opened) CloseClipboard();
        }
    }

    /// <summary>当前剪贴板持有者，出问题时便于定位是哪个程序占用。</summary>
    public static string DescribeOwner()
    {
        try
        {
            var owner = GetClipboardOwner();
            if (owner == IntPtr.Zero) return "owner=(none)";

            GetWindowThreadProcessId(owner, out var pid);

            var name = "";
            try
            {
                name = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
            }
            catch
            {
                // ignored
            }

            var title = new StringBuilder(200);
            GetWindowText(owner, title, 200);

            return $"owner pid={pid} proc={name} title='{title}'";
        }
        catch (Exception ex)
        {
            return "owner=? " + ex.Message;
        }
    }
}
