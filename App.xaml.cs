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
    public static MainWindow? Shell { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, @"Local\LocalLingo.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show("LocalLingo 已经在运行了，用快捷键呼出即可。", "LocalLingo", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        Settings = SettingsService.Load();
        History = new HistoryService();
        Translator = new TranslationService(Settings);

        Shell = new MainWindow();

        var silent = e.Args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
        if (!silent)
        {
            Shell.ShowAndFocus();
        }

        base.OnStartup(e);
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
        Translator?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
