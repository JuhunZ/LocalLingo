using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using LocalLingo.Models;
using LocalLingo.Services;
using LocalLingo.Services.Translation;

namespace LocalLingo.Views;

public partial class SettingsWindow : Window
{
    private const string DomainHintDefault =
        "提示词说明原文是什么材料、术语和语气怎么处理，模型会照着翻；可以用 {source} / {target} 指代源语言和目标语言。保存后可在翻译弹窗顶栏的领域按钮、浏览器扩展的「翻译领域」里随时切换。";

    private readonly AppSettings _settings;
    private EngineKind _engineKind;
    private int _candidateCount;

    /// <summary>
    /// 领域列表的工作副本：窗口里的增删改都先落在这里，点「保存」才写回设置。
    /// 直接改传入的 settings.Domains 会连正在用的配置一起改掉。
    /// </summary>
    private readonly List<TranslationDomain> _domains;
    private string _activeDomainId = TranslationDomain.GeneralId;

    /// <summary>载入某个领域的字段时临时屏蔽 TextChanged，避免把界面赋值当成用户编辑。</summary>
    private bool _domainLoading;

    public AppSettings? Result { get; private set; }

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();

        _settings = settings;
        _engineKind = settings.Engine;
        _candidateCount = TranslationService.NormalizeCandidateCount(settings.CandidateCount);

        _domains = settings.Domains.Select(d => d.Clone()).ToList();
        if (_domains.Count == 0) _domains = TranslationDomain.CreateDefaults();
        _activeDomainId = _domains.Any(d => d.Id == settings.ActiveDomainId)
            ? settings.ActiveDomainId
            : _domains[0].Id;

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

        ApiEnabledCheck.IsChecked = settings.ApiEnabled;
        ApiPortBox.Text = settings.ApiPort.ToString();
        ApiTokenBox.Text = settings.ApiToken;
        ApiEnabledCheck.Checked += (_, _) => UpdateApiHint();
        ApiEnabledCheck.Unchecked += (_, _) => UpdateApiHint();
        UpdateApiHint();

        GlossaryEnabledCheck.IsChecked = settings.GlossaryEnabled;

        UpdateEngineButtons();
        UpdateCandidateButtons();
        UpdateModelHint();
        RebuildDomainChips();
        LoadDomainFields();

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
        EngineHttpButton.Tag = _engineKind == EngineKind.OpenAiCompatible ? "on" : "off";
    }

    private void UpdateModelHint()
    {
        var path = ModelPathBox.Text.Trim();

        if (string.IsNullOrEmpty(path))
        {
            ModelHint.Text = "还没有选择模型文件。GGUF 模型可以从 HuggingFace / ModelScope 下载后放到任意目录。";
            ResetGpuHint();
            return;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            ModelHint.Text = "路径不存在，请重新选择。";
            ResetGpuHint();
            return;
        }

        var sizeText = $"{info.Length / 1024.0 / 1024.0 / 1024.0:F2} GB";
        var summary = GgufReader.TryRead(path);

        if (summary == null)
        {
            ModelHint.Text = $"已找到模型：{info.Name}（{sizeText}）· 读不到 GGUF 头部信息";
            ResetGpuHint();
            return;
        }

        var arch = string.IsNullOrWhiteSpace(summary.Architecture) || summary.Architecture == "unknown"
            ? ""
            : $" · {summary.Architecture}";

        ModelHint.Text = summary.BlockCount > 0
            ? $"已找到模型：{info.Name}（{sizeText}{arch}）· 共 {summary.BlockCount} 层"
            : $"已找到模型：{info.Name}（{sizeText}{arch}）";

        ApplyGpuHint(summary.BlockCount);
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
        GpuLayersHint.Visibility = Visibility.Visible;
    }

    private void EngineLocal_Click(object sender, RoutedEventArgs e)
    {
        _engineKind = EngineKind.Embedded;
        UpdateEngineButtons();
    }

    private void UpdateCandidateButtons()
    {
        Candidate1Button.Tag = _candidateCount == 1 ? "on" : "off";
        Candidate2Button.Tag = _candidateCount == 2 ? "on" : "off";
        Candidate3Button.Tag = _candidateCount == 3 ? "on" : "off";
        Candidate4Button.Tag = _candidateCount == 4 ? "on" : "off";
    }

    private void CandidateCount_Click(object sender, RoutedEventArgs e)
    {
        _candidateCount = sender switch
        {
            var button when button == Candidate1Button => 1,
            var button when button == Candidate2Button => 2,
            var button when button == Candidate3Button => 3,
            _ => 4
        };

        UpdateCandidateButtons();
    }

    private void EngineHttp_Click(object sender, RoutedEventArgs e)
    {
        _engineKind = EngineKind.OpenAiCompatible;
        UpdateEngineButtons();
    }

    // ================= 翻译领域 =================

    private TranslationDomain? EditingDomain =>
        _domains.FirstOrDefault(d => d.Id == _activeDomainId);

    /// <summary>重建领域按钮。选中的那个用 Tag="on" 点亮，和引擎 / 候选条一个做法。</summary>
    private void RebuildDomainChips()
    {
        DomainChips.Children.Clear();

        foreach (var domain in _domains)
        {
            var id = domain.Id;

            var chip = new Button
            {
                Content = domain.Name,
                Style = (Style)FindResource("SegmentButton"),
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(0, 0, 6, 6),
                Tag = id == _activeDomainId ? "on" : "off",
                ToolTip = string.IsNullOrWhiteSpace(domain.Prompt)
                    ? "没有额外提示词（沿用基础提示）"
                    : domain.Prompt
            };

            chip.Click += (_, _) => SelectDomain(id);
            DomainChips.Children.Add(chip);
        }
    }

    private void SelectDomain(string id)
    {
        _activeDomainId = id;
        RebuildDomainChips();
        LoadDomainFields();
        DomainHint.Text = DomainHintDefault;
    }

    /// <summary>把当前领域的名称 / 提示词填进编辑框。</summary>
    private void LoadDomainFields()
    {
        var domain = EditingDomain;
        if (domain == null) return;

        _domainLoading = true;
        DomainNameBox.Text = domain.Name;
        DomainPromptBox.Text = domain.Prompt;
        _domainLoading = false;

        UpdateDomainButtons();
        UpdateGlossarySummary();
    }

    private void UpdateDomainButtons()
    {
        // 至少留一个领域：删到空了就没得选了，提示词也没地方写
        var canDelete = _domains.Count > 1;
        DeleteDomainButton.IsEnabled = canDelete;
        DeleteDomainButton.Opacity = canDelete ? 1 : 0.4;
    }

    private void DomainNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_domainLoading) return;

        var domain = EditingDomain;
        if (domain == null) return;

        domain.Name = DomainNameBox.Text;
        RebuildDomainChips();
    }

    private void DomainPromptBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_domainLoading) return;

        var domain = EditingDomain;
        if (domain == null) return;

        domain.Prompt = DomainPromptBox.Text;
    }

    private void AddDomain_Click(object sender, RoutedEventArgs e)
    {
        var domain = new TranslationDomain
        {
            Id = SettingsService.NewDomainId(),
            Name = $"新领域 {_domains.Count + 1}",
            Prompt = ""
        };

        _domains.Add(domain);
        _activeDomainId = domain.Id;

        RebuildDomainChips();
        LoadDomainFields();

        DomainHint.Text = "新领域已添加，改个名字、写上提示词，保存后即可在翻译弹窗里切换。";

        DomainNameBox.Focus();
        DomainNameBox.SelectAll();
    }

    private void DeleteDomain_Click(object sender, RoutedEventArgs e)
    {
        if (_domains.Count <= 1)
        {
            DomainHint.Text = "至少要留一个领域。";
            return;
        }

        var domain = EditingDomain;
        if (domain == null) return;

        _domains.Remove(domain);

        // 删掉的正好是当前领域，就退到列表里的第一个
        if (_domains.All(d => d.Id != _activeDomainId)) _activeDomainId = _domains[0].Id;

        RebuildDomainChips();
        LoadDomainFields();

        DomainHint.Text = $"已删除「{domain.Name}」，保存后生效。";
    }

    // ================= 术语库 =================

    private void GlossaryEnabledCheck_Changed(object sender, RoutedEventArgs e) => UpdateGlossarySummary();

    private void UpdateGlossarySummary()
    {
        if (GlossarySummary == null) return;

        var all = App.Glossaries.Snapshot();
        var domain = _domains.FirstOrDefault(d => d.Id == _activeDomainId);
        var mine = all.Where(g => g.DomainId == _activeDomainId).ToList();
        var enabledCount = mine.Count(g => g.Enabled);
        var activeTerms = mine.Where(g => g.Enabled).Sum(g => g.Terms.Count(t => t.IsUsable));

        var text = $"当前领域「{domain?.Name ?? "通用"}」：{mine.Count} 个术语库（启用 {enabledCount} 个），{activeTerms} 条术语。";

        if (GlossaryEnabledCheck.IsChecked != true)
            text += "术语库总开关已关闭，翻译时不会使用任何术语库。";
        else if (activeTerms == 0)
            text += "这个领域还没有已启用的术语，点「管理术语库…」新建或导入。";

        text += $"全部领域共 {all.Count} 个术语库。";
        GlossarySummary.Text = text;
    }

    private void ManageGlossary_Click(object sender, RoutedEventArgs e)
    {
        var window = new GlossaryWindow(_domains, _activeDomainId) { Owner = this };
        window.ShowDialog();
        UpdateGlossarySummary();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {        var dialog = new OpenFileDialog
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

    // ================= 浏览器接口 =================

    private void ApiField_Changed(object sender, TextChangedEventArgs e) => UpdateApiHint();

    private void UpdateApiHint()
    {
        if (ApiHint == null) return;

        var port = ParseInt(ApiPortBox.Text, 5180, 1024, 65535);
        var address = $"http://127.0.0.1:{port}";

        ApiHint.Text = ApiEnabledCheck.IsChecked == true
            ? $"监听 {address}（只绑回环，局域网访问不到）。扩展首次安装时把这个地址和上面的令牌填进去；健康检查：{address}/v1/health 。改端口后保存会立即重启监听，扩展那边的地址也要跟着改。"
            : "接口已关闭，扩展会一直连不上。勾选后保存即开始监听。";
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        var token = ApiTokenBox.Text.Trim();
        if (token.Length == 0) return;

        if (ClipboardService.TrySetText(token))
        {
            ApiHint.Text = "令牌已复制到剪贴板。";
        }
        else
        {
            ApiHint.Text = $"复制失败：{ClipboardService.LastError}";
        }
    }

    private void RotateToken_Click(object sender, RoutedEventArgs e)
    {
        ApiTokenBox.Text = SettingsService.NewApiToken();
        ApiHint.Text = "已生成新令牌，保存后生效（旧令牌立刻失效，扩展里要重新粘贴）。";
    }

    private void Save_Click(object sender, RoutedEventArgs e)    {
        _settings.Engine = _engineKind;
        _settings.ModelPath = ModelPathBox.Text.Trim();
        _settings.GpuLayerCount = ParseInt(GpuLayersBox.Text, 0, 0, 999);
        _settings.ContextSize = ParseInt(ContextSizeBox.Text, 4096, 512, 131072);
        _settings.Threads = ParseInt(ThreadsBox.Text, 0, 0, 128);
        _settings.MaxTokens = ParseInt(MaxTokensBox.Text, 512, 32, 8192);
        _settings.Temperature = ParseDouble(TemperatureBox.Text, 0.2, 0.05, 2.0);
        _settings.CandidateCount = TranslationService.NormalizeCandidateCount(_candidateCount);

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

        _settings.ApiEnabled = ApiEnabledCheck.IsChecked == true;
        _settings.ApiPort = ParseInt(ApiPortBox.Text, 5180, 1024, 65535);
        _settings.ApiToken = ApiTokenBox.Text.Trim();
        _settings.GlossaryEnabled = GlossaryEnabledCheck.IsChecked == true;

        // 领域以窗口里的工作副本为准（空名字由 SettingsService.Normalize 兜底）
        _settings.Domains = _domains.Select(d => d.Clone()).ToList();
        _settings.ActiveDomainId = _activeDomainId;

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
