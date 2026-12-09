using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace LocalLingo.Services;

/// <summary>一次划词尝试的结果，附带现场信息，方便给用户准确的失败原因。</summary>
public sealed class SelectionAttempt
{
    public string? Text { get; init; }

    /// <summary>取词时前台窗口的标题。</summary>
    public string ForegroundTitle { get; init; } = "";

    /// <summary>前台程序是否以管理员权限运行 —— 是的话 UIPI 会拦掉我们注入的按键。</summary>
    public bool ForegroundElevated { get; init; }

    public long ElapsedMs { get; init; }

    public bool Succeeded => !string.IsNullOrWhiteSpace(Text);
}

/// <summary>
/// 划词取词：模拟 Ctrl+C 让前台程序把选中的文字送进剪贴板，读完立刻还原原来的剪贴板内容。
/// 这是各类划词工具的标准做法 —— 比 UI Automation 通用得多，浏览器、Word、PDF 阅读器、IDE 都吃这一套。
/// </summary>
internal static class SelectionService
{
    private const int VkMenu = 0x12;      // Alt
    private const int VkControl = 0x11;   // Ctrl
    private const int VkC = 0x43;
    private const uint KeyUp = 0x0002;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int infoLength, out int returnLength);

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;

    /// <summary>
    /// 抓当前前台窗口的选中文字。抓不到时 Text 为 null（比如应用不支持复制、没选中东西，或者对面是高权限进程）。
    /// 调用方必须在 STA 线程（UI 线程），内部会 await 让出消息循环，让目标程序处理复制。
    /// </summary>
    public static async Task<SelectionAttempt> CaptureAsync(TimeSpan timeout)
    {
        var started = Environment.TickCount64;

        // 前台信息要在动手之前取，取完之后前台可能就变成我们自己的窗口了
        var foreground = CaptureForeground();

        // 热键触发的那一刻用户手还按在 Alt 上。不等它松开，注入的 Ctrl+C 会变成 Ctrl+Alt+C，
        // 记事本这类程序直接不认 —— 这是划词取不到字最常见的原因。
        await WaitForAltReleaseAsync(300);

        // 只备份文本。IDataObject 那种备份看着优雅，实际是延迟渲染的引用，
        // 剪贴板一被覆盖原数据源就失效了，还原回去是空的（实测）。
        string? backup = null;

        try
        {
            if (Clipboard.ContainsText()) backup = Clipboard.GetText();
        }
        catch
        {
            // 剪贴板正被别的程序锁着，尽力而为
        }

        try
        {
            // 先清空：这样"有内容了"才能说明是这次 Ctrl+C 写进来的，而不是残留的旧内容
            Clipboard.Clear();
        }
        catch
        {
            // ignored
        }

        var before = GetClipboardSequenceNumber();

        await SendCopyAsync();

        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;

        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);

            if (GetClipboardSequenceNumber() != before) break;

            // 有些程序复制时序列号不变，直接看内容更稳
            try
            {
                if (Clipboard.ContainsText()) break;
            }
            catch
            {
                // ignored
            }
        }

        string? text = null;

        try
        {
            if (Clipboard.ContainsText()) text = Clipboard.GetText();
        }
        catch
        {
            // ignored
        }

        Restore(backup);

        var attempt = new SelectionAttempt
        {
            Text = string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
            ForegroundTitle = foreground.Title,
            ForegroundElevated = foreground.Elevated,
            ElapsedMs = Environment.TickCount64 - started
        };

        if (!attempt.Succeeded) LogFailure(attempt);

        return attempt;
    }

    /// <summary>取前台窗口的标题和提权状态（UIPI 会拦掉普通进程发给它的按键）。</summary>
    private static (string Title, bool Elevated) CaptureForeground()
    {
        try
        {
            var handle = GetForegroundWindow();
            if (handle == IntPtr.Zero) return ("", false);

            var builder = new System.Text.StringBuilder(256);
            GetWindowText(handle, builder, builder.Capacity);

            var title = builder.ToString();

            GetWindowThreadProcessId(handle, out var pid);

            // 高权限窗口的标题会被系统加上「(管理员)」后缀，和 token 检测互相印证
            var marked = title.Contains("(管理员)") || title.Contains("(Administrator)", StringComparison.OrdinalIgnoreCase);

            return (title, marked || (pid != 0 && IsProcessElevated(pid)));
        }
        catch
        {
            return ("", false);
        }
    }

    private static bool IsProcessElevated(uint pid)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);

        // 普通权限的进程打不开高权限进程的句柄/token，失败本身就是"对方权限更高"的信号
        if (process == IntPtr.Zero) return true;

        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token)) return true;

            try
            {
                return !GetTokenInformation(token, TokenElevation, out var elevated, sizeof(int), out _) || elevated != 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>等用户松开 Alt（通常 100~200 ms）。超时也继续，后面 SendCopy 会再补一次 keyup。</summary>
    private static async Task WaitForAltReleaseAsync(int maxWaitMs)
    {
        var deadline = Environment.TickCount64 + maxWaitMs;

        while (Environment.TickCount64 < deadline)
        {
            if ((GetAsyncKeyState(VkMenu) & 0x8000) == 0) return;
            await Task.Delay(10);
        }
    }

    /// <summary>失败时记一条日志，方便定位是前台窗口不对、还是目标程序不响应模拟复制。</summary>
    private static void LogFailure(SelectionAttempt attempt)
    {
        try
        {
            var alt = (GetAsyncKeyState(VkMenu) & 0x8000) != 0 ? "按下" : "松开";
            var elevated = attempt.ForegroundElevated ? "是（UIPI 会拦按键）" : "否";

            File.AppendAllText(
                Path.Combine(SettingsService.DataDirectory, "selection.log"),
                $"[{DateTime.Now:HH:mm:ss}] 取词失败：剪贴板没有新内容｜前台窗口「{attempt.ForegroundTitle}」" +
                $"｜管理员 {elevated}｜Alt {alt}｜耗时 {attempt.ElapsedMs} ms{Environment.NewLine}");
        }
        catch
        {
            // ignored
        }
    }

    private static void Restore(string? backup)
    {
        try
        {
            if (!string.IsNullOrEmpty(backup))
            {
                Clipboard.SetText(backup);
                Clipboard.Flush();
            }
            else if (Clipboard.ContainsText())
            {
                // 原本剪贴板里没有文本，别把选区内容留在那儿
                Clipboard.Clear();
            }
        }
        catch
        {
            // 还原失败不影响取词结果
        }
    }

    /// <summary>按键之间留点间隔，连发 0 间隔的 keybd_event 有些程序会漏掉其中一个。</summary>
    private static async Task SendCopyAsync()
    {
        // 再补一次 Alt keyup，防用户按得太久超时后还没松手
        keybd_event(VkMenu, 0, KeyUp, UIntPtr.Zero);
        await Task.Delay(15);

        keybd_event(VkControl, 0, 0, UIntPtr.Zero);
        await Task.Delay(15);

        keybd_event(VkC, 0, 0, UIntPtr.Zero);
        await Task.Delay(20);

        keybd_event(VkC, 0, KeyUp, UIntPtr.Zero);
        await Task.Delay(10);

        keybd_event(VkControl, 0, KeyUp, UIntPtr.Zero);
    }
}
