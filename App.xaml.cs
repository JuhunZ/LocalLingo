using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using LocalLingo.Models;
using LocalLingo.Services;
using LocalLingo.Services.Translation;
using LocalLingo.Views;

namespace LocalLingo;

public partial class App : Application
{
    private Mutex? _mutex;

    public static AppSettings Settings { get; set; } = new();
    public static HistoryService History { get; private set; } = null!;
    public static TranslationService Translator { get; private set; } = null!;
    public static OcrService Ocr { get; private set; } = null!;
    public static MainWindow? Shell { get; private set; }
    public static TrayIcon? Tray { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        var silent = e.Args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));

        _mutex = new Mutex(true, @"Local\LocalLingo.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            // 开机自启（--silent）时别弹窗，直接退出
            if (!silent)
            {
                // MessageBox.Show("LocalLingo 已经在后台运行了 —— 点任务栏托盘图标就能把窗口叫出来。", "LocalLingo", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        Settings = SettingsService.Load();
        History = new HistoryService();
        Translator = new TranslationService(Settings);
        Ocr = new OcrService();
        Ocr.ApplyMode(Settings.OcrFastMode);

        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunSelfTestAsync();
            return;
        }

        if (e.Args.Any(a => a.Equals("--bench", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunBenchAsync();
            return;
        }

        Shell = new MainWindow();

        // 托盘图标：窗口关掉只是隐藏，托盘才是常驻入口。
        // 建不出来（比如资源管理器还没起来）也不影响主流程，只是少了个入口。
        try
        {
            Tray = new TrayIcon { AutoStartProvider = AutoStart.IsEnabled };
            Tray.OpenRequested += () => Shell?.ShowAndFocus();
            Tray.HistoryRequested += () => Shell?.OpenHistory();
            Tray.SettingsRequested += () => Shell?.OpenSettings();
            Tray.ExitRequested += Quit;
            Tray.AutoStartChanged += OnTrayAutoStartChanged;
            Tray.UpdateTip(TrayTip());
        }
        catch (Exception ex)
        {
            Tray = null;
            LogError("托盘图标初始化失败", ex);
        }

        if (!silent)
        {
            Shell.ShowAndFocus();
        }

        base.OnStartup(e);
    }

    /// <summary>托盘悬停提示，带当前呼出快捷键。</summary>
    public static string TrayTip() => $"LocalLingo";

    private static void OnTrayAutoStartChanged(bool enabled)
    {
        try
        {
            AutoStart.Set(enabled);
        }
        catch (Exception ex)
        {
            LogError("写入开机自启失败", ex);
        }

        Settings.AutoStart = enabled;
        SettingsService.Save(Settings);
    }

    /// <summary>临时自检：先 OCR 再加载 llama，并记录各阶段内存占用。</summary>
    private static async Task RunSelfTestAsync()
    {
        var log = Path.Combine(SettingsService.DataDirectory, "selftest.log");
        Directory.CreateDirectory(SettingsService.DataDirectory);
        File.WriteAllText(log, "");

        static void Write(string path, string line) =>
            File.AppendAllText(path, line + Environment.NewLine);

        static string Mem() => $"{Environment.WorkingSet / 1024 / 1024} MB";

        Write(log, "0. 启动基线: " + Mem());

        try
        {
            using var bitmap = new System.Drawing.Bitmap(640, 160);
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                graphics.Clear(System.Drawing.Color.White);
                using var font = new System.Drawing.Font("Microsoft YaHei", 28);
                graphics.DrawString("截图翻译测试", font, System.Drawing.Brushes.Black, 14, 16);
                graphics.DrawString("Hello PaddleOCR", font, System.Drawing.Brushes.Black, 14, 80);
            }

            var text = await Ocr.RecognizeAsync(bitmap);
            Write(log, "1. OCR 之后: " + Mem() + " 结果=" + text.Replace("\n", " / "));

            NativeBackend.Prepare(Settings.GpuLayerCount);
            Write(log, "2. llama 后端: " + NativeBackend.Label + " (" + Mem() + ")");

            var modelParams = new LLama.Common.ModelParams(Settings.ModelPath)
            {
                GpuLayerCount = Settings.GpuLayerCount
            };

            Write(log, "3. 开始加载模型 " + Settings.ModelPath);

            using (var weights = LLama.LLamaWeights.LoadFromFile(modelParams))
            {
                Write(log, "4. 模型加载完成: " + Mem());

                TrimWorkingSet();
                Write(log, "5. TrimWorkingSet 之后: " + Mem());
            }

            Write(log, "6. 释放模型之后: " + Mem());

            Write(log, "RESULT: PASS");
        }
        catch (Exception ex)
        {
            Write(log, "RESULT: FAIL " + ex);
        }

        Current.Dispatcher.Invoke(() => Current.Shutdown());
    }

    /// <summary>
    /// 后端压测：走和正式翻译完全相同的路径（本地引擎 → 流式出词），
    /// 跑同一段固定文本三次，把后端、加载耗时、首字延迟、生成速度写到 bench.log。
    /// 换引擎 / 后端对比：改设置里的「翻译引擎」和「计算后端」再跑一次。
    /// </summary>
    private static async Task RunBenchAsync()
    {
        var log = Path.Combine(SettingsService.DataDirectory, "bench.log");
        Directory.CreateDirectory(SettingsService.DataDirectory);
        File.WriteAllText(log, "");

        static void Write(string path, string line) =>
            File.AppendAllText(path, line + Environment.NewLine);

        const string sample =
            "The quick brown fox jumps over the lazy dog, but the real test of a translation engine is " +
            "whether it keeps the tone, the line breaks and the terminology of a technical document intact " +
            "while still sounding natural to a native speaker.";

        try
        {
            var settings = Settings;
            var hunyuan = settings.Engine == EngineKind.Hunyuan;
            ITranslationEngine engine = hunyuan
                ? new HunyuanDenseEngine(settings)
                : new LlamaSharpEngine(settings);

            var prompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(settings.TargetLanguage), sample);

            var loadWatch = System.Diagnostics.Stopwatch.StartNew();
            await engine.EnsureReadyAsync(null, CancellationToken.None);
            loadWatch.Stop();

            var backend = hunyuan
                ? ((HunyuanDenseEngine)engine).BackendLabel
                : string.IsNullOrEmpty(NativeBackend.Label) ? "未知" : NativeBackend.Label;

            Write(log, $"引擎      : {(hunyuan ? "混元 MT（Sdcb.HyMT2Sharp）" : "llama.cpp（LLamaSharp）")}");
            Write(log, $"后端      : {backend}");
            Write(log, $"模型      : {Path.GetFileName(settings.ModelPath)} · GPU 层数 {settings.GpuLayerCount}");
            Write(log, $"加载耗时  : {loadWatch.ElapsedMilliseconds} ms");
            Write(log, "");

            for (var round = 1; round <= 3; round++)
            {
                await BenchOnceAsync(engine, prompt, $"短句 {round}");
            }

            // 长文（约 300 token）：prefill 的差距在这一档才看得出来
            var longText = string.Join(" ", Enumerable.Repeat(sample, 6));
            var longPrompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(settings.TargetLanguage), longText);
            for (var round = 1; round <= 2; round++)
            {
                await BenchOnceAsync(engine, longPrompt, $"长文 {round}");
            }

            (engine as IDisposable)?.Dispose();
            Write(log, "");
            Write(log, "RESULT: PASS");
        }
        catch (Exception ex)
        {
            Write(log, "RESULT: FAIL " + ex);
        }

        Current.Dispatcher.Invoke(() => Current.Shutdown());

        async Task BenchOnceAsync(ITranslationEngine target, string input, string label)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var tokens = 0;
            long firstTokenMs = 0;

            await target.TranslateAsync(input, _ =>
            {
                if (tokens++ == 0) firstTokenMs = watch.ElapsedMilliseconds;
            }, CancellationToken.None);

            watch.Stop();
            var total = watch.ElapsedMilliseconds;
            var span = Math.Max(0.05, (total - firstTokenMs) / 1000.0);
            var speed = tokens > 0 ? tokens / span : 0;

            Write(log, $"{label}   : 首字 {firstTokenMs} ms · {tokens} tokens · 总耗时 {total} ms · {speed:0.0} tok/s");
        }
    }

    private static void TrimWorkingSet() => MemoryTrimmer.Trim();

    private static void LogError(string title, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);
            File.AppendAllText(
                Path.Combine(SettingsService.DataDirectory, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {title}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // 写日志失败就算了
        }
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.DataDirectory);
            File.AppendAllText(
                Path.Combine(SettingsService.DataDirectory, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // ignored
        }

        MessageBox.Show($"出错了：{e.Exception.Message}", "LocalLingo", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    /// <summary>统一退出入口（设置窗口 / 主窗口菜单都用它）。</summary>
    public static void Quit()
    {
        Shell?.PrepareExit();
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Tray?.Dispose();
        Translator?.Dispose();
        Ocr?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
