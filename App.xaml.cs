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

    protected override void OnStartup(StartupEventArgs e)
    {
        var silent = e.Args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));

        _mutex = new Mutex(true, @"Local\LocalLingo.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            // 开机自启（--silent）时别弹窗，直接退出
            if (!silent)
            {
                MessageBox.Show("LocalLingo 已经在运行了，用快捷键呼出即可。", "LocalLingo", MessageBoxButton.OK, MessageBoxImage.Information);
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

        Shell = new MainWindow();

        if (!silent)
        {
            Shell.ShowAndFocus();
        }

        base.OnStartup(e);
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

    private static void TrimWorkingSet() => MemoryTrimmer.Trim();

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
        Translator?.Dispose();
        Ocr?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
