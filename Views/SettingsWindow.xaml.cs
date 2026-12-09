using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using LocalLingo.Models;
using LocalLingo.Services;
using LocalLingo.Services.Translation;

namespace LocalLingo.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private EngineKind _engineKind;
    private string _computeBackend;

    public AppSettings? Result { get; private set; }

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();

        _settings = settings;
        _engineKind = settings.Engine;
        _computeBackend = settings.ComputeBackend is "cpu" or "vulkan" ? settings.ComputeBackend : "auto";

        ModelPathBox.Text = settings.ModelPath;

        var pathDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        pathDebounce.Tick += (_, _) =>
        {
            pathDebounce.Stop();
            UpdateModelHint();
        };
        ModelPathBox.TextChanged += (_, _) =>
        {
            pathDebounce.Stop();
            pathDebounce.Start();
        };
        GpuLayersBox.Text = settings.GpuLayerCount.ToString();
        ContextSizeBox.Text = settings.ContextSize.ToString();
        ThreadsBox.Text = settings.Threads.ToString();

        // 两个引擎面板各放了一个线程数输入框，绑在一起省得同步
        ThreadsBox2.SetBinding(TextBox.TextProperty, new Binding(nameof(TextBox.Text))
        {
            Source = ThreadsBox,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });

        MaxTokensBox.Text = settings.MaxTokens.ToString();
        TemperatureBox.Text = settings.Temperature.ToString("0.0#");

        ServerUrlBox.Text = settings.ServerUrl;
        ServerModelBox.Text = settings.ServerModel;
        ApiKeyBox.Text = settings.ApiKey;

        HotkeyBox.Text = settings.Hotkey;
        ScreenshotHotkeyBox.Text = settings.ScreenshotHotkey;
        SelectionHotkeyBox.Text = settings.SelectionHotkey;

        TopmostCheck.IsChecked = settings.AlwaysOnTop;
        HideOnBlurCheck.IsChecked = settings.HideOnBlur;
        AutoCopyCheck.IsChecked = settings.AutoCopyResult;
        OcrFastCheck.IsChecked = settings.OcrFastMode;
        AutoStartCheck.IsChecked = settings.AutoStart;

        UpdateEngineButtons();
        UpdateModelHint();

        // 焦点落到第一个按钮时 ScrollViewer 会把它 BringIntoView 到顶部，导致标题被裁掉
        SettingsScroll.AddHandler(FrameworkElement.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler(OnRequestBringIntoView), true);

        // 布局完成后再把滚动位置拉回顶部（焦点触发的 BringIntoView 在类处理器里已经执行过）
        var resetScroll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        resetScroll.Tick += (_, _) =>
        {
            resetScroll.Stop();
            _suppressBringIntoView = false;
            SettingsScroll.ScrollToTop();
        };
        resetScroll.Start();
    }

    private bool _suppressBringIntoView = true;

    private void OnRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (_suppressBringIntoView) e.Handled = true;
    }

    private void UpdateEngineButtons()
    {
        EngineLocalButton.Tag = _engineKind == EngineKind.Embedded ? "on" : "off";
        EngineHunyuanButton.Tag = _engineKind == EngineKind.Hunyuan ? "on" : "off";
        EngineHttpButton.Tag = _engineKind == EngineKind.OpenAiCompatible ? "on" : "off";

        // 两套本地引擎的调参项不一样：llama.cpp 有层数 / 上下文，混元只有后端
        var hunyuan = _engineKind == EngineKind.Hunyuan;
        LlamaTuningPanel.Visibility = hunyuan ? Visibility.Collapsed : Visibility.Visible;
        HunyuanTuningPanel.Visibility = hunyuan ? Visibility.Visible : Visibility.Collapsed;

        HunyuanAutoButton.Tag = _computeBackend == "auto" ? "on" : "off";
        HunyuanCpuButton.Tag = _computeBackend == "cpu" ? "on" : "off";
    }

    private void HunyuanAuto_Click(object sender, RoutedEventArgs e)
    {
        _computeBackend = "auto";
        UpdateEngineButtons();
        UpdateModelHint();
    }

    private void HunyuanCpu_Click(object sender, RoutedEventArgs e)
    {
        _computeBackend = "cpu";
        UpdateEngineButtons();
        UpdateModelHint();
    }

    private void UpdateModelHint()
    {
        var path = ModelPathBox.Text.Trim();

        if (string.IsNullOrEmpty(path))
        {
            ModelHint.Text = _engineKind == EngineKind.Hunyuan
                ? "还没有选择模型文件。混元引擎只认 Hy-MT2 / Hy-MT3 的 GGUF（hunyuan-dense 架构）。"
                : "还没有选择模型文件。GGUF 模型可以从 HuggingFace / ModelScope 下载后放到任意目录。";
            ResetGpuHint();
            ResetHunyuanHint();
            return;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            ModelHint.Text = "路径不存在，请重新选择。";
            ResetGpuHint();
            ResetHunyuanHint();
            return;
        }

        var sizeText = $"{info.Length / 1024.0 / 1024.0 / 1024.0:F2} GB";
        var summary = GgufReader.TryRead(path);

        if (summary == null)
        {
            ModelHint.Text = $"已找到模型：{info.Name}（{sizeText}）· 读不到 GGUF 头部信息";
            ResetGpuHint();
            ResetHunyuanHint();
            return;
        }

        var arch = string.IsNullOrWhiteSpace(summary.Architecture) || summary.Architecture == "unknown"
            ? ""
            : $" · {summary.Architecture}";

        ModelHint.Text = summary.BlockCount > 0
            ? $"已找到模型：{info.Name}（{sizeText}{arch}）· 共 {summary.BlockCount} 层"
            : $"已找到模型：{info.Name}（{sizeText}{arch}）";

        ApplyGpuHint(summary.BlockCount);
        ApplyHunyuanHint(summary.Architecture);
    }

    private void ResetGpuHint()
    {
        GpuLayersLabel.Text = "GPU 层数（0 = 纯 CPU）";
        GpuLayersHint.Text = string.Empty;
        GpuLayersHint.Visibility = Visibility.Collapsed;
    }

    private void ApplyGpuHint(int maxLayers)
    {
        if (maxLayers <= 0)
        {
            GpuLayersLabel.Text = "GPU 层数（0 = 纯 CPU）";
            GpuLayersHint.Text = "没读到这个模型的层数，GPU 层数交给 llama.cpp 自己判断。";
            GpuLayersHint.Visibility = Visibility.Visible;
            return;
        }

        GpuLayersLabel.Text = "GPU 层数（0 = 纯 CPU）";

        var core = $"该模型共 {maxLayers} 层：0 = 纯 CPU，填 {maxLayers}（或 99 等更大值）表示全部卸载到 GPU，显存吃紧就填一半左右。保存后需重启程序生效。";

        GpuLayersHint.Text = NativeBackend.HasGpuBackend()
            ? core
            : core + "\n当前只装了 CPU 后端，改这里不会变快——想上 GPU 请改用接口模式接本机服务，或给项目加 LLamaSharp.Backend.Cuda12 后端包。";

        GpuLayersBox.ToolTip = GpuLayersHint.Text;
        // 两套引擎的提示只显示当前这套
        GpuLayersHint.Visibility = _engineKind == EngineKind.Hunyuan ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ResetHunyuanHint()
    {
        HunyuanHint.Text = string.Empty;
        HunyuanHint.Visibility = Visibility.Collapsed;
    }

    private void ApplyHunyuanHint(string architecture)
    {
        var isHunyuan = string.Equals(architecture, "hunyuan-dense", StringComparison.OrdinalIgnoreCase);

        var lines = new List<string>
        {
            isHunyuan
                ? "hunyuan-dense 架构，混元引擎能直接跑。"
                : $"不是 hunyuan-dense 架构（读到 {architecture}），混元引擎加载会失败——这个模型请用「内置 GGUF」（llama.cpp）。"
        };

        if (!HunyuanDenseEngine.IsGpuAvailable)
        {
            lines.Add("没探测到可用的 Vulkan 设备，只能跑 CPU（自带 AVX2 / AVX-512 内核，1.8B 也够快）。");
        }
        else if (isHunyuan)
        {
            lines.Add("「自动」会把整个模型放进显存（没有按层卸载这回事），显存不够就退回「仅 CPU」。");
        }

        lines.Add("线程数 0 = 按 CPU 拓扑自动绑物理核（不占 SMT 和能效核）。");

        HunyuanHint.Text = string.Join("\n", lines);
        HunyuanHint.Visibility = _engineKind == EngineKind.Hunyuan ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EngineLocal_Click(object sender, RoutedEventArgs e)
    {
        _engineKind = EngineKind.Embedded;
        UpdateEngineButtons();
        UpdateModelHint();
    }

    private void EngineHunyuan_Click(object sender, RoutedEventArgs e)
    {
        _engineKind = EngineKind.Hunyuan;
        UpdateEngineButtons();
        UpdateModelHint();
    }

    private void EngineHttp_Click(object sender, RoutedEventArgs e)
    {
        _engineKind = EngineKind.OpenAiCompatible;
        UpdateEngineButtons();
        UpdateModelHint();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 GGUF 模型",
            Filter = "GGUF 模型 (*.gguf)|*.gguf|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            ModelPathBox.Text = dialog.FileName;
            UpdateModelHint();
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        try
        {
            DragMove();
        }
        catch
        {
            // ignored
        }
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        CaptureHotkey(HotkeyBox, HotkeyHint, e, "呼出或收起翻译窗口");

    private void ScreenshotHotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        CaptureHotkey(ScreenshotHotkeyBox, ScreenshotHotkeyHint, e, "进入截图识别");

    private void SelectionHotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        CaptureHotkey(SelectionHotkeyBox, SelectionHotkeyHint, e, "抓取选中的文字并翻译");

    private static void CaptureHotkey(TextBox box, TextBlock hint, KeyEventArgs e, string action)
    {
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            or Key.None or Key.ImeProcessed)
        {
            return;
        }

        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.None)
        {
            hint.Text = "快捷键至少要带一个修饰键（Alt / Ctrl / Shift / Win）。";
            return;
        }

        var builder = new StringBuilder();
        if (modifiers.HasFlag(ModifierKeys.Control)) builder.Append("Ctrl+");
        if (modifiers.HasFlag(ModifierKeys.Alt)) builder.Append("Alt+");
        if (modifiers.HasFlag(ModifierKeys.Shift)) builder.Append("Shift+");
        if (modifiers.HasFlag(ModifierKeys.Windows)) builder.Append("Win+");
        builder.Append(KeyName(key));

        box.Text = builder.ToString();
        hint.Text = $"按 {builder} {action}。";
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "NumPad" + ((int)key - (int)Key.NumPad0),
        _ => key.ToString()
    };

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _settings.Engine = _engineKind;
        _settings.ModelPath = ModelPathBox.Text.Trim();
        _settings.GpuLayerCount = ParseInt(GpuLayersBox.Text, 0, 0, 999);
        _settings.ContextSize = ParseInt(ContextSizeBox.Text, 4096, 512, 131072);
        _settings.Threads = ParseInt(ThreadsBox.Text, 0, 0, 128);
        _settings.ComputeBackend = _computeBackend;
        _settings.MaxTokens = ParseInt(MaxTokensBox.Text, 512, 32, 8192);
        _settings.Temperature = ParseDouble(TemperatureBox.Text, 0.2, 0.05, 2.0);

        _settings.ServerUrl = ServerUrlBox.Text.Trim();
        _settings.ServerModel = ServerModelBox.Text.Trim();
        _settings.ApiKey = ApiKeyBox.Text.Trim();

        if (HotkeyService.TryParse(HotkeyBox.Text.Trim(), out _, out _))
        {
            _settings.Hotkey = HotkeyBox.Text.Trim();
        }

        if (HotkeyService.TryParse(ScreenshotHotkeyBox.Text.Trim(), out _, out _))
        {
            _settings.ScreenshotHotkey = ScreenshotHotkeyBox.Text.Trim();
        }

        if (HotkeyService.TryParse(SelectionHotkeyBox.Text.Trim(), out _, out _))
        {
            _settings.SelectionHotkey = SelectionHotkeyBox.Text.Trim();
        }


        _settings.AlwaysOnTop = TopmostCheck.IsChecked == true;
        _settings.HideOnBlur = HideOnBlurCheck.IsChecked == true;
        _settings.AutoCopyResult = AutoCopyCheck.IsChecked == true;
        _settings.OcrFastMode = OcrFastCheck.IsChecked == true;
        _settings.AutoStart = AutoStartCheck.IsChecked == true;

        try
        {
            AutoStart.Set(_settings.AutoStart);
        }
        catch
        {
            // 写注册表失败不影响其它设置
        }

        SettingsService.Save(_settings);
        Result = _settings;
        DialogResult = true;
    }

    private static int ParseInt(string text, int fallback, int min, int max)
    {
        return int.TryParse(text.Trim(), out var value) ? Math.Clamp(value, min, max) : fallback;
    }

    private static double ParseDouble(string text, double fallback, double min, double max)
    {
        return double.TryParse(text.Trim(), out var value) ? Math.Clamp(value, min, max) : fallback;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Exit_Click(object sender, RoutedEventArgs e) => App.Quit();
}
