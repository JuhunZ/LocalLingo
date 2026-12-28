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
    public static GlossaryService Glossaries { get; private set; } = null!;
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
        Glossaries = new GlossaryService();
        Translator = new TranslationService(Settings, Glossaries);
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

        if (e.Args.Any(a => a.Equals("--glossarytest", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunGlossaryTestAsync();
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
            Tray.GlossaryRequested += () => Shell?.OpenGlossary();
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

    /// <summary>
    /// 术语库自检：不加载模型，只验匹配（整句 / 句中 / 反向 / 词边界 / 领域隔离）、提示词拼接、
    /// 各格式导入导出，并把术语库管理窗口截一张到 glossarytest.png。结果写到 glossarytest.log。
    /// </summary>
    private static async Task RunGlossaryTestAsync()
    {
        var log = Path.Combine(SettingsService.DataDirectory, "glossarytest.log");
        Directory.CreateDirectory(SettingsService.DataDirectory);
        File.WriteAllText(log, "");

        void Write(string line) => File.AppendAllText(log, line + Environment.NewLine);

        var failed = 0;
        void Check(string name, bool ok)
        {
            if (!ok) failed++;
            Write($"{(ok ? "PASS" : "FAIL")}  {name}");
        }

        try
        {
            var domains = Settings.Domains;
            var techDomain = domains.Any(d => d.Id == "tech") ? "tech" : domains[0].Id;

            // ---- 匹配 ----
            var glossaries = new List<Glossary>
            {
                new()
                {
                    Id = "g1", Name = "测试库", DomainId = techDomain, Enabled = true,
                    Terms = new()
                    {
                        new GlossaryTerm { Source = "prompt", Target = "提示词" },
                        new GlossaryTerm { Source = "token", Target = "词元" },
                        new GlossaryTerm { Source = "API", Target = "接口" },
                        new GlossaryTerm { Source = "pull request", Target = "拉取请求" }
                    }
                },
                new()
                {
                    Id = "g2", Name = "停用的库", DomainId = techDomain, Enabled = false,
                    Terms = new() { new GlossaryTerm { Source = "prompt", Target = "停用译文" } }
                },
                new()
                {
                    Id = "g3", Name = "别的领域", DomainId = "dom-other", Enabled = true,
                    Terms = new() { new GlossaryTerm { Source = "prompt", Target = "别领域译文" } }
                }
            };

            Check("整句命中（忽略大小写与空白）", GlossaryMatcher.Exact(glossaries, techDomain, "  Prompt ")?.Target == "提示词");
            Check("整句反向命中（译文→原文）", GlossaryMatcher.Exact(glossaries, techDomain, "提示词")?.Target == "prompt");
            Check("整句不完整时不命中", GlossaryMatcher.Exact(glossaries, techDomain, "prompt please") == null);
            Check("停用的库不参与", GlossaryMatcher.Exact(glossaries, techDomain, "prompt")?.Target == "提示词");
            Check("别的领域不参与", GlossaryMatcher.Exact(glossaries, "dom-other", "prompt")?.Target == "别领域译文");
            Check("未知领域不命中", GlossaryMatcher.Exact(glossaries, "no-such-domain", "prompt") == null);

            var matches = GlossaryMatcher.Matches(glossaries, techDomain,
                "Please keep the prompt and the token stable; a pull request follows.");
            var pairs = matches.ToDictionary(m => m.Source, m => m.Target);
            Check("句中命中 prompt→提示词", pairs.GetValueOrDefault("prompt") == "提示词");
            Check("句中命中 token→词元", pairs.GetValueOrDefault("token") == "词元");
            Check("长词组排在最前", matches.Count > 0 && matches[0].Source == "pull request");
            Check("API 不命中 rapid（词边界）", GlossaryMatcher.Matches(glossaries, techDomain, "rapid growth").Count == 0);
            Check("API 命中 the API", GlossaryMatcher.Matches(glossaries, techDomain, "the API works")
                .Any(m => m.Source == "API" && m.Target == "接口"));
            Check("反向句中命中（词元→token）", GlossaryMatcher.Matches(glossaries, techDomain, "请检查这个词元的翻译")
                .Any(m => m.Source == "词元" && m.Target == "token"));

            // ---- 提示词 ----
            var domain = domains.First(d => d.Id == techDomain);
            var system = PromptBuilder.SystemPromptFor(domain, "English", "Chinese", matches);
            Check("系统提示包含术语段落", system.Contains("Terminology") && system.Contains("prompt => 提示词"));
            Check("没有命中时系统提示不含术语段落",
                !PromptBuilder.SystemPromptFor(domain, "English", "Chinese", Array.Empty<GlossaryMatch>()).Contains("Terminology"));

            // ---- 翻译服务：整句命中真的不碰模型（没配模型也能翻出来）----
            var memoryStore = new GlossaryService(glossaries, inMemory: true);
            var testSettings = new AppSettings
            {
                Engine = EngineKind.Embedded,
                ModelPath = "",
                GlossaryEnabled = true,
                Domains = domains.Select(d => d.Clone()).ToList(),
                ActiveDomainId = techDomain,
                CandidateCount = 3
            };
            testSettings.Domains.Add(new TranslationDomain { Id = "dom-other", Name = "其他领域", Prompt = "" });

            using (var service = new TranslationService(testSettings, memoryStore))
            {
                var quick = await service.TranslateAsync("  Prompt ", "auto", "zh", null, null, CancellationToken.None);
                Check("整句命中直接返回预设译文（不调用模型）",
                    quick.FromGlossary && quick.Text == "提示词" && quick.GlossaryHitCount == 1 && quick.Stats.Tokens == 0);
                Check("整句命中只给一条候选", quick.Candidates.Count == 1);

                var quickReverse = await service.TranslateAsync("提示词", "auto", "en", null, null, CancellationToken.None);
                Check("整句反向命中预设译文", quickReverse.FromGlossary && quickReverse.Text == "prompt" && quickReverse.TargetLanguage == "en");

                var batch = await service.TranslateBatchAsync(
                    new[] { "prompt", "Pull  Request", "提示词" }, "auto", "zh", null, CancellationToken.None, techDomain);
                Check("批量翻译整批命中术语库时不调用模型",
                    !batch.Degraded && batch.GlossaryHits == 3 &&
                    batch.Translations.SequenceEqual(new[] { "提示词", "拉取请求", "prompt" }));

                // 非整句命中会去走模型，这里没配模型，必然以「还没有指定 GGUF 模型文件」结束
                var attemptedModel = false;
                try
                {
                    await service.TranslateAsync("prompt please", "auto", "zh", null, null, CancellationToken.None);
                }
                catch (TranslationException)
                {
                    attemptedModel = true;
                }

                Check("非整句命中交给模型（句中术语走提示词）", attemptedModel);

                // 换领域：只能命中那个领域自己的术语库
                var otherDomain = await service.TranslateAsync("prompt", "auto", "zh", null, null, CancellationToken.None,
                    domainId: "dom-other");
                Check("指定领域时只命中该领域的术语库", otherDomain.FromGlossary && otherDomain.Text == "别领域译文");

                // 总开关关掉：整句命中不再生效，请求落到模型路径
                testSettings.GlossaryEnabled = false;
                service.ApplySettings(testSettings);
                var offAttemptedModel = false;
                try
                {
                    await service.TranslateAsync("prompt", "auto", "zh", null, null, CancellationToken.None);
                }
                catch (TranslationException)
                {
                    offAttemptedModel = true;
                }

                Check("术语库总开关关闭后不再命中", offAttemptedModel);
            }

            // ---- 导入导出 ----
            var temp = Path.Combine(Path.GetTempPath(), "locallingo-glossarytest-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(temp);
            try
            {
                var csv = Path.Combine(temp, "a.csv");
                File.WriteAllText(csv, "\uFEFF原文,译文,备注\r\nprompt,提示词,模型语境\r\n\"pull request\",\"拉取请求\",\"含,逗号\"\r\n", System.Text.Encoding.UTF8);
                var fromCsv = GlossaryFile.Import(csv, out _);
                Check("CSV 导入（表头 / 引号 / 字段内逗号）",
                    fromCsv is { Count: 2 } && fromCsv[0].Note == "模型语境" && fromCsv[1].Target == "拉取请求" && fromCsv[1].Note == "含,逗号");

                var tsv = Path.Combine(temp, "b.tsv");
                File.WriteAllText(tsv, "source\ttarget\nrepository\t仓库\n", System.Text.Encoding.UTF8);
                Check("TSV 导入（跳过表头）", GlossaryFile.Import(tsv, out _) is { Count: 1 } t1 && t1[0].Target == "仓库");

                var txt = Path.Combine(temp, "c.txt");
                File.WriteAllText(txt, "# 注释\nprompt = 提示词\ntoken → 词元\ncommit -> 提交\n", System.Text.Encoding.UTF8);
                var fromTxt = GlossaryFile.Import(txt, out _);
                Check("TXT 多种分隔符（= → ->）", fromTxt is { Count: 3 } && fromTxt[2].Source == "commit" && fromTxt[2].Target == "提交");

                var json = Path.Combine(temp, "d.json");
                File.WriteAllText(json, "[{\"source\":\"prompt\",\"target\":\"提示词\",\"note\":\"n\"},[\"token\",\"词元\"]]", System.Text.Encoding.UTF8);
                Check("JSON 数组导入", GlossaryFile.Import(json, out _) is { Count: 2 } j1 && j1[0].Note == "n" && j1[1].Target == "词元");

                var map = Path.Combine(temp, "e.json");
                File.WriteAllText(map, "{\"prompt\":\"提示词\",\"token\":\"词元\"}", System.Text.Encoding.UTF8);
                Check("JSON 映射表导入", GlossaryFile.Import(map, out _) is { Count: 2 });

                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                var gbk = Path.Combine(temp, "f.csv");
                File.WriteAllBytes(gbk, System.Text.Encoding.GetEncoding(936).GetBytes("原文,译文\r\nprompt,提示词\r\n"));
                Check("GBK 编码 CSV 导入", GlossaryFile.Import(gbk, out _) is { Count: 1 } g1 && g1[0].Target == "提示词");

                var bad = Path.Combine(temp, "g.csv");
                File.WriteAllText(bad, "只有一列\n还是只有一列\n", System.Text.Encoding.UTF8);
                Check("无有效术语时给出错误提示", GlossaryFile.Import(bad, out var badError) == null && badError.Length > 0);

                var exported = Path.Combine(temp, "out.csv");
                GlossaryFile.ExportCsv(exported, glossaries[0]);
                var roundtrip = GlossaryFile.Import(exported, out _);
                Check("导出 CSV 可原样导入", roundtrip is { Count: 4 } && roundtrip.Any(t => t.Source == "pull request" && t.Target == "拉取请求"));
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
            }

            // ---- 管理窗口截图 ----
            var window = new GlossaryWindow(domains, Settings.ActiveDomainId);
            window.Show();
            await Task.Delay(700);
            window.UpdateLayout();
            await Task.Delay(250);
            Capture((FrameworkElement)window.Content, "glossarytest.png");
            window.Close();
            await Task.Delay(200);

            // ---- 设置窗口的术语库卡片 ----
            var settingsWindow = new SettingsWindow(Settings.Clone());
            settingsWindow.Show();
            await Task.Delay(600);
            (settingsWindow.FindName("GlossarySummary") as FrameworkElement)?.BringIntoView();
            await Task.Delay(300);
            Capture((FrameworkElement)settingsWindow.Content, "glossarytest-settings.png");
            settingsWindow.Close();
            await Task.Delay(200);

            // ---- 主窗口顶栏（领域胶囊 + 术语胶囊）----
            var shell = new MainWindow();
            shell.ShowAndFocus();
            await Task.Delay(500);
            shell.UpdateLayout();
            await Task.Delay(200);
            Capture((FrameworkElement)shell.Content, "glossarytest-main.png");
            shell.PrepareExit();
            shell.Close();
            await Task.Delay(200);

            Write(failed == 0 ? "RESULT: PASS" : $"RESULT: FAIL ({failed})");
        }
        catch (Exception ex)
        {
            Write("RESULT: FAIL " + ex);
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
