using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using PaddleOCRSharp;

namespace LocalLingo.Services;

/// <summary>
/// PaddleOCR 离线文字识别（PaddleOCRSharp 封装的 PaddleOCR.dll，模型随包自带）。
/// 引擎在第一次识别时才加载，之后常驻复用；调用串行化，避免多张截图同时抢 CPU。
/// 默认用 PP-OCRv6 tiny 模型：实测比 small 快约 3 倍（1280×720 图 168 ms vs 473 ms），
/// 识别字数只差个位，截图场景够用；需要更准时可在设置里切回 small。
/// </summary>
public sealed class OcrService : IDisposable
{
    /// <summary>识别完闲置这么久就把引擎放掉，把 160 MB 左右的内存还给系统。</summary>
    private static readonly TimeSpan IdleReleaseAfter = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private PaddleOCREngine? _engine;
    private Timer? _idleTimer;
    private bool _disposed;

    /// <summary>true 用 PP-OCRv6 tiny（快），false 用 small（准）。</summary>
    public bool FastMode { get; private set; } = true;

    public bool IsReady => _engine != null;

    /// <summary>切换模型档位，旧引擎会在下一次识别时重建。</summary>
    public void ApplyMode(bool fastMode)
    {
        if (FastMode == fastMode) return;

        FastMode = fastMode;
        ResetEngine();
    }

    private void ResetEngine()
    {
        _gate.Wait();

        try
        {
            _engine?.Dispose();
            _engine = null;
            MemoryTrimmer.Trim();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>识别完之后排一个闲置计时，到点把引擎放掉（下次用会重新加载，避免一直占着 160 MB）。</summary>
    private void ScheduleIdleRelease()
    {
        if (_disposed) return;

        _idleTimer?.Dispose();
        _idleTimer = new Timer(_ => ReleaseIdleEngine(), null, IdleReleaseAfter, Timeout.InfiniteTimeSpan);
    }

    private void ReleaseIdleEngine()
    {
        if (_disposed || _engine == null) return;

        // 正在识别就跳过，等下一次识别完再排
        if (!_gate.Wait(0)) return;

        try
        {
            if (_engine == null) return;

            _engine.Dispose();
            _engine = null;

            // Paddle 的推理库 + mkldnn 内存池大约 160 MB，连同识别时读过的页一起还回去
            MemoryTrimmer.Trim();
        }
        catch
        {
            // ignored
        }
        finally
        {
            _gate.Release();
        }
    }

    private PaddleOCREngine CreateEngine()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "inference");
        var prefix = FastMode ? "tiny" : "small";

        var config = new OCRModelConfig
        {
            det_infer = Path.Combine(root, $"PP-OCRv6_{prefix}_det_infer"),
            rec_infer = Path.Combine(root, $"PP-OCRv6_{prefix}_rec_infer"),
            keys = Path.Combine(root, "ppocr_keys.txt")
        };

        // 模型目录被裁剪过就退回库里内置的默认模型
        if (!Directory.Exists(config.det_infer) || !Directory.Exists(config.rec_infer) ||
            !File.Exists(config.keys))
        {
            return LoadEngine(() => new PaddleOCREngine());
        }

        var parameter = new OCRParameter
        {
            // 截图文字量不大，线程开太多只是空转
            cpu_math_library_num_threads = Math.Clamp(Environment.ProcessorCount, 2, 16),
            // 最长边 736 比默认 960 快 15% 左右，短文本识别率没明显差别
            max_side_len = FastMode ? 736 : 960,
            // 多行文本一次喂一批，比默认 6 张快
            rec_batch_num = 16,
            det = true,
            rec = true,
            cls = false
        };

        return LoadEngine(() => new PaddleOCREngine(config, parameter));
    }

    /// <summary>
    /// Paddle 的原生库被构建脚本挪到了 ocr\ 子目录，避免它的旧版 VC 运行时（14.28）
    /// 顶掉 llama.dll / ggml.dll 需要的系统版本（14.5x），后者会 0xC0000005 崩掉。
    /// 加载完立刻恢复搜索路径，PaddleOCR.dll 的静态导入在首次 LoadLibrary 时就解析完了。
    /// </summary>
    /// <summary>
    /// Paddle 自带一套 VS2019 时期的 VC 运行时（msvcp140 14.28 等），而 llama.dll / ggml.dll
    /// 是更新的工具链编的，需要系统里的 14.5x。Windows 的模块名全进程唯一，谁先加载谁占位，
    /// 所以必须在 Paddle 之前把系统版本钉进进程。否则「先截图识别、再翻译」会稳定崩在
    /// llama_backend_init（0xC0000005）—— 不是概率问题，是必现。
    /// </summary>
    private static void PinSystemRuntimes()
    {
        if (_runtimesPinned) return;
        _runtimesPinned = true;

        var baseDir = AppContext.BaseDirectory;
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

        foreach (var name in SystemRuntimes)
        {
            // 优先钉随包发的那份（构建时铺在 exe 目录）。目标机的 System32 里可能还是
            // 14.2x 的老版本，把它钉进进程会让 llama.dll 在 llama_backend_init 里直接崩。
            // 包里的版本是 14.52，Paddle 用同一份也兼容（CRT 向前兼容）。
            var local = Path.Combine(baseDir, name);
            LoadLibrary(File.Exists(local) ? local : Path.Combine(system32, name));
        }
    }

    private static readonly string[] SystemRuntimes =
    {
        "vcomp140.dll", "concrt140.dll", "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll",
        "vcruntime140.dll", "vcruntime140_1.dll"
    };

    private static bool _runtimesPinned;

    private static PaddleOCREngine LoadEngine(Func<PaddleOCREngine> factory)
    {
        PinSystemRuntimes();

        var nativeDir = Path.Combine(AppContext.BaseDirectory, "ocr");

        if (!Directory.Exists(nativeDir)) return factory();

        // NativeBackend 加载 llama 时也会 SetDllDirectory，结束后必须还原它设的值
        var previous = GetCurrentDllDirectory();

        SetDllDirectory(nativeDir);

        try
        {
            return factory();
        }
        finally
        {
            SetDllDirectory(string.IsNullOrEmpty(previous) ? null : previous);
        }
    }

    private static string GetCurrentDllDirectory()
    {
        var length = GetDllDirectory(0, null!);
        if (length == 0) return "";

        var builder = new StringBuilder((int)length);
        return GetDllDirectory(length, builder) > 0 ? builder.ToString() : "";
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string? lpPathName);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetDllDirectory(uint nBufferLength, StringBuilder? lpBuffer);

    /// <summary>
    /// 提前把模型加载进内存。第一次识别要等几秒，截图选区那几秒正好可以拿来预热。
    /// 预热失败不抛异常，真正识别时会重新加载并把错误暴露给用户。
    /// </summary>
    public Task WarmUpAsync() => Task.Run(() =>
    {
        if (_disposed || _engine != null) return;

        _gate.Wait();

        try
        {
            _engine ??= CreateEngine();
        }
        catch
        {
            // ignored
        }
        finally
        {
            _gate.Release();
        }
    });

    public async Task<string> RecognizeAsync(Bitmap image, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);

        try
        {
            var text = await Task.Run(() => Recognize(image), token).ConfigureAwait(false);
            ScheduleIdleRelease();
            return text;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string Recognize(Bitmap image)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _engine ??= CreateEngine();

        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Png);

        var result = _engine.DetectText(stream.ToArray());
        if (result == null) return "";

        return BuildText(result);
    }

    /// <summary>
    /// 把识别到的文本块按行、按 X 坐标重排成带换行的文本。
    /// 直接用 OCRResult.Text 会把所有块不含换行地拼在一起，交给翻译模型效果会差。
    /// </summary>
    private static string BuildText(OCRResult result)
    {
        if (result.TextBlocks is not { Count: > 0 }) return result.Text ?? "";

        var blocks = new List<(double X, double Y, double Height, string Text)>();

        foreach (var block in result.TextBlocks)
        {
            if (string.IsNullOrWhiteSpace(block.Text)) continue;
            if (block.BoxPoints is not { Count: > 0 }) continue;

            var minY = block.BoxPoints.Min(p => p.Y);
            var maxY = block.BoxPoints.Max(p => p.Y);
            var minX = block.BoxPoints.Min(p => p.X);

            blocks.Add((minX, (minY + maxY) / 2.0, Math.Max(1, maxY - minY), block.Text.Trim()));
        }

        if (blocks.Count == 0) return "";

        blocks.Sort((a, b) => a.Y.CompareTo(b.Y));

        var builder = new StringBuilder();
        var line = new List<(double X, string Text)>();
        var lineY = double.NaN;
        var lineHeight = 1.0;

        void Flush()
        {
            if (line.Count == 0) return;

            line.Sort((a, b) => a.X.CompareTo(b.X));

            if (builder.Length > 0) builder.Append('\n');
            builder.Append(JoinLine(line));

            line.Clear();
        }

        foreach (var block in blocks)
        {
            // 中心 Y 偏差超过半个行高，就当成新的一行
            if (double.IsNaN(lineY) || Math.Abs(block.Y - lineY) > Math.Max(8, lineHeight * 0.5))
            {
                Flush();
                lineY = block.Y;
                lineHeight = block.Height;
            }

            line.Add((block.X, block.Text));
        }

        Flush();
        return builder.ToString();
    }

    private static string JoinLine(List<(double X, string Text)> items)
    {
        var builder = new StringBuilder();

        foreach (var (_, text) in items)
        {
            if (text.Length == 0) continue;

            // 只有两侧都是英文/数字时才补空格，中文块之间直接相连
            if (builder.Length > 0 && char.IsAsciiLetterOrDigit(builder[^1]) && char.IsAsciiLetterOrDigit(text[0]))
            {
                builder.Append(' ');
            }

            builder.Append(text);
        }

        return builder.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _idleTimer?.Dispose();
        _idleTimer = null;
        _engine?.Dispose();
        _engine = null;
        _gate.Dispose();
    }
}
