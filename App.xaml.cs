using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using LocalLingo.Models;
using LocalLingo.Services;
using LocalLingo.Services.Api;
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
    public static LocalApiServer? Api { get; private set; }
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
        SettingsService.EnsureApiToken(Settings);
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

        if (e.Args.Any(a => a.Equals("--candidates", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunCandidateProbeAsync();
            return;
        }

        Shell = new MainWindow();

        if (e.Args.Any(a => a.Equals("--uitest", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunUiTestAsync();
            return;
        }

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

        // 浏览器扩展用的本地接口。--silent（开机自启）也要起来，否则扩展永远连不上。
        // 端口占用 / 权限问题都在 StartAsync 内部记日志，不影响主流程。
        Api = new LocalApiServer(() => Settings, Translator);
        Api.Start();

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
            Write(log, "2b. 实际库: " + NativeBackend.LibraryPath);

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
    /// 后端压测：走和正式翻译完全相同的路径（NativeBackend → LlamaSharpEngine → 流式出词），
    /// 跑同一段固定文本三次，把后端、加载耗时、首字延迟、生成速度写到 bench.log。
    /// 换后端对比：设置环境变量 LOCALLINGO_BACKEND=vulkan / cuda13 / cpu 再跑一次。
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
            var engine = new LlamaSharpEngine(settings);
            var prompt = PromptBuilder.UserPrompt(LanguageCatalog.PromptName(settings.TargetLanguage), sample);

            var loadWatch = System.Diagnostics.Stopwatch.StartNew();
            await engine.EnsureReadyAsync(null, CancellationToken.None);
            loadWatch.Stop();

            Write(log, $"后端      : {(string.IsNullOrEmpty(NativeBackend.Label) ? "未知" : NativeBackend.Label)}");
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

            engine.Dispose();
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

    /// <summary>多候选自检：跑几段真实文本，把原始输出、拆出的候选、流式显示写进 candidates.log。</summary>
    private static async Task RunCandidateProbeAsync()
    {
        var log = Path.Combine(SettingsService.DataDirectory, "candidates.log");
        Directory.CreateDirectory(SettingsService.DataDirectory);
        File.WriteAllText(log, "");

        static void Write(string path, string line) =>
            File.AppendAllText(path, line + Environment.NewLine);

        static string Preview(string s, int max = 300) =>
            (s.Length > max ? s[..max] + "…" : s).Replace("\n", "⏎");

        var samples = new[]
        {
            "The quick brown fox jumps over the lazy dog.",
            "Please review the attached invoice before Friday.",
            "你好，很高兴认识你。",
            // 多段落长文本：回归「模型把 N 条候选理解成 N 段」——曾经 3 个候选各装一段原文
            @"TexSnippets integrates with the Command Palette to turn LaTeX math formulas into easily accessible PNG snippets and Unicode equivalents.

Type a snippet and every keystroke is parsed and rendered to a Unicode approximation, so \frac{-b \pm \sqrt{b^2 - 4ac}}{2a} becomes (-b ± √(b² - 4ac))/(2a) as you go. Malformed input shows the syntax error instead of a preview.

FEATURES

- Live Unicode preview: a small purpose-built parser checks braces, math delimiters, \left / \right pairs and environments, then maps known control sequences to their Unicode equivalents. No LaTeX installation needed.

- Three ways to copy: the Unicode preview, the raw LaTeX source, or a properly typeset PNG placed on the clipboard in two formats at once - PNG with transparency for browsers, Slack, Word and Notion, and a white-flattened bitmap for older image editors.

- Search-box suggestions: type LaTeX straight into the Command Palette search box and ""LaTeX preview"" and ""LaTeX as PNG"" appear without opening the extension first.

REQUIREMENTS

Windows 10 version 2004 (build 19041) or later, x64 or ARM64, with PowerToys Command Palette.

The Unicode preview works on its own. Copying as PNG additionally needs a LaTeX installation providing latex and dvipng - TeX Live and MiKTeX both work, and are found automatically on PATH or in their usual install locations.

Open source under the MIT licence."
        };

        try
        {
            Write(log, $"后端 : {NativeBackend.Label}");
            Write(log, $"候选 : {Settings.CandidateCount}");

            foreach (var sample in samples)
            {
                var streamed = new System.Text.StringBuilder();
                var watch = System.Diagnostics.Stopwatch.StartNew();

                var result = await Translator.TranslateAsync(
                    sample, "auto", Settings.TargetLanguage,
                    piece => streamed.Append(piece), null, CancellationToken.None);

                watch.Stop();

                Write(log, "");
                Write(log, $"原文 : {Preview(sample)}");
                Write(log, $"耗时 : {watch.ElapsedMilliseconds} ms · {result.Stats.Detail}");
                Write(log, $"候选 : {result.Candidates.Count} · 分段合并 : {(result.Segmented ? "是" : "否")}");
                for (var i = 0; i < result.Candidates.Count; i++)
                {
                    Write(log, $"  [{i + 1}] {Preview(result.Candidates[i])}");
                }

                Write(log, $"流式 : {Preview(streamed.ToString())}");
            }

            Write(log, "");
            Write(log, "RESULT: PASS");
        }
        catch (Exception ex)
        {
            Write(log, "RESULT: FAIL " + ex);
        }

        Current.Dispatcher.Invoke(() => Current.Shutdown());
    }

    /// <summary>UI 自检：真跑一次翻译，把窗口截图落到 uitest.png，用来核对候选切换行的排版。</summary>
    private static async Task RunUiTestAsync()
    {
        var log = Path.Combine(SettingsService.DataDirectory, "uitest.log");
        Directory.CreateDirectory(SettingsService.DataDirectory);
        File.WriteAllText(log, "");

        static void Write(string line) =>
            File.AppendAllText(Path.Combine(SettingsService.DataDirectory, "uitest.log"), line + Environment.NewLine);

        try
        {
            var shell = Shell!;
            shell.ShowAndFocus();
            await Task.Delay(400);

            shell.InputBox.Text = "Please review the attached invoice before Friday.";
            await shell.TranslateNowAsync();
            await Task.Delay(800);
            shell.UpdateLayout();
            await Task.Delay(200);

            Write($"候选数: {shell.CandidateCount}");
            Write($"结果: {shell.ResultBox.Text}");

            Capture((FrameworkElement)shell.Content, "uitest.png");

            // 设置窗口也截一张：新增的「译文候选」卡片排版
            var settings = new SettingsWindow(Settings.Clone());
            settings.Show();
            await Task.Delay(500);
            (settings.FindName("Candidate3Button") as FrameworkElement)?.BringIntoView();
            await Task.Delay(300);
            Capture((FrameworkElement)settings.Content, "uitest-settings.png");
            settings.Close();

            Write("RESULT: PASS");
        }
        catch (Exception ex)
        {
            Write("RESULT: FAIL " + ex);
        }

        Current.Dispatcher.Invoke(() => Current.Shutdown());
    }

    private static void Capture(FrameworkElement element, string fileName)
    {
        element.UpdateLayout();

        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight),
            96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(element);

        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));

        using var stream = File.Create(Path.Combine(SettingsService.DataDirectory, fileName));
        encoder.Save(stream);
    }

    private static void TrimWorkingSet() => MemoryTrimmer.Trim();

    public static void LogError(string title, Exception ex)    {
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
        Api?.Stop();
        Tray?.Dispose();
        Translator?.Dispose();
        Ocr?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
