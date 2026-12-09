using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LocalLingo.Services;

/// <summary>
/// 把进程工作集里可回收的页交还给系统。
/// llama.cpp 用 mmap 读模型文件，权重拷进显存后，那些文件页还赖在工作集里（几百 MB，
/// 实测 1.8B Q8 全 GPU offload 后是 392 MB）。它们只是 page cache，甚至不是私有内存，
/// trim 一下就还回去了，下次真要读盘再取即可。
/// </summary>
internal static class MemoryTrimmer
{
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr min, IntPtr max);

    public static void Trim()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(process.Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch
        {
            // 失败也无所谓，只是没把内存还回去
        }
    }
}
