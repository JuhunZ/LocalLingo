using System.Text;
using System.Text.RegularExpressions;
using LLama.Native;

namespace LocalLingo.Services.Translation;

/// <summary>
/// 抓 llama.cpp 在模型加载期间打的日志。
/// 目的只有一个：确认 GPU 层真的上了显存。llama.cpp 加载完会报一行
/// 「load_tensors: offloaded 32/32 layers to GPU」，读它比猜后端有没有生效可靠。
/// 日志量很大（分词器会刷几万行 control token），所以只留含 offload / cuda / vulkan 的行；
/// 抓完立刻把日志还给默认输出，不干扰后续推理。
/// </summary>
internal static partial class NativeLog
{
    private static readonly object Gate = new();
    private static readonly StringBuilder Pending = new();
    private static readonly StringBuilder Kept = new();
    private static bool _capturing;

    /// <summary>开始抓日志（进程内只挂一次回调，重复调用只是清空缓冲）。</summary>
    public static void Capture()
    {
        lock (Gate)
        {
            Pending.Clear();
            Kept.Clear();

            if (_capturing) return;

            try
            {
                NativeLogConfig.llama_log_set((level, message) =>
                {
                    lock (Gate)
                    {
                        Pending.Append(message);
                        FlushLines();
                    }
                });
                _capturing = true;
            }
            catch
            {
                // 抓不到就算了，只是少一层校验
            }
        }
    }

    /// <summary>
    /// 解析实际 offload 的层数并校准 NativeBackend 的标签，然后把日志恢复成默认输出。
    /// 日志里没有这一行（纯 CPU、或 llama.cpp 改了措辞）时不动标签。
    /// </summary>
    public static void Settle(int requestedGpuLayers)
    {
        string log;
        lock (Gate)
        {
            FlushLines();
            log = Kept.ToString();
            Pending.Clear();
            Kept.Clear();
        }

        try
        {
            NativeLogConfig.llama_log_set((NativeLogConfig.LLamaLogCallback?)null);
        }
        catch
        {
            // ignored
        }

        lock (Gate)
        {
            _capturing = false;
        }

        if (requestedGpuLayers <= 0) return;

        var match = OffloadPattern().Match(log);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var offloaded))
        {
            NativeBackend.ConfirmOffload(offloaded);
        }
    }

    /// <summary>把 Pending 里完整的行挑出关心的部分放进 Kept。调用方持有 Gate。</summary>
    private static void FlushLines()
    {
        var text = Pending.ToString();
        var start = 0;
        int newline;

        while ((newline = text.IndexOf('\n', start)) >= 0)
        {
            Keep(text.AsSpan(start, newline - start));
            start = newline + 1;
        }

        Pending.Clear();
        if (start < text.Length) Pending.Append(text, start, text.Length - start);

        // 半行迟迟不来换行就丢掉，别让它无限长
        if (Pending.Length > 4096) Pending.Clear();
        if (Kept.Length > 32 * 1024) Kept.Clear();
    }

    private static void Keep(ReadOnlySpan<char> line)
    {
        if (line.Contains("offload", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("cuda", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("vulkan", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("ggml_backend", StringComparison.OrdinalIgnoreCase))
        {
            Kept.Append(line).Append('\n');
        }
    }

    [GeneratedRegex(@"offloaded (\d+)/(\d+) layers to GPU")]
    private static partial Regex OffloadPattern();
}
