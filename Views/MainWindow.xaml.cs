using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LocalLingo.Models;
using LocalLingo.Services;
using LocalLingo.Services.Translation;

namespace LocalLingo.Views;

public partial class MainWindow : Window
{
    private AppSettings _settings = App.Settings;
    private readonly DispatcherTimer _flushTimer;
    private readonly DispatcherTimer _statusTimer;
    private readonly StringBuilder _buffer = new();
    private readonly object _bufferLock = new();
    private readonly HotkeyService _hotkey = new();
    private readonly SpeechService _speech = new();

    private CancellationTokenSource? _cts;
    private int _generation;
    private int _flushed;
    private string _lastRequestText = "";
    private string _lastResult = "";
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();

        // 粘贴后立即翻译（打字不再自动翻译，回车触发）
        DataObject.AddPastingHandler(InputBox, OnInputPasting);

        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        _flushTimer.Tick += (_, _) => FlushBuffer();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            SetStatus(null);
        };

        _hotkey.Pressed += ToggleWindow;

        Loaded += OnLoaded;
        Closing += OnClosing;
        Deactivated += OnDeactivated;
        Closed += (_, _) =>
        {
            _hotkey.Dispose();
            _speech.Dispose();
        };

        UpdateLanguageLabels();
        UpdateEngineBar();
        UpdatePinState();
        UpdatePlaceholder();
    }

    // ================= 窗口生命周期 =================

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ReloadHotkey();

        if (_settings.Engine == EngineKind.Embedded && string.IsNullOrWhiteSpace(_settings.ModelPath))
        {
            SetStatus("还没选模型：点右上角齿轮 →「本地模型」里选择 GGUF 文件。");
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;

        // 关闭按钮（Alt+F4）只是隐藏，真正退出走设置里的「退出程序」
        e.Cancel = true;
        Hide();
    }

    /// <summary>真正退出前调用，允许窗口关闭。</summary>
    public void PrepareExit() => _exiting = true;

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_settings.HideOnBlur || MenuPopup.IsOpen) return;

        // 打开二级窗口时不隐藏
        if (Application.Current.Windows.OfType<Window>().Any(w => w != this && w.IsVisible && w.Owner == this)) return;

        Dispatcher.BeginInvoke(new Action(Hide), DispatcherPriority.Background);
    }

    public void ShowAndFocus(bool selectAll = true)
    {
        if (!IsVisible)
        {
            PositionWindow();
            Show();
        }

        ApplyTopmost();
        Activate();

        // 抢前台：临时置顶 + 激活
        Topmost = true;
        Topmost = _settings.AlwaysOnTop;
        Activate();

        InputBox.Focus();
        Keyboard.Focus(InputBox);

        if (selectAll && InputBox.Text.Length > 0)
        {
            InputBox.SelectAll();
        }
        else
        {
            InputBox.CaretIndex = InputBox.Text.Length;
        }
    }

    private void ToggleWindow()
    {
        if (IsVisible && IsActive)
        {
            Hide();
            return;
        }

        ShowAndFocus();
    }

    private void PositionWindow()
    {
        var work = ScreenHelper.GetCursorWorkArea(this);
        Left = work.Left + Math.Max(0, (work.Width - Width) / 2);
        Top = work.Top + Math.Max(40, work.Height * 0.2);
    }

    private void ApplyTopmost() => Topmost = _settings.AlwaysOnTop;

    private void ReloadHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (_hotkey.Register(hwnd, _settings.Hotkey))
        {
            SetStatus(null);
        }
        else
        {
            SetStatus($"快捷键 {_settings.Hotkey} 注册失败，可能被其它程序占用了，去设置里换一个吧。", isError: true);
        }
    }

    // ================= 输入 / 触发翻译 =================

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();

        var text = InputBox.Text.Trim();

        if (text.Length == 0)
        {
            ClearResult();
            return;
        }

        // 输入内容变了，旧的译文就不再对应，先收起，等回车/粘贴再翻译
        if (text != _lastRequestText) HideStaleResult();
    }

    private void HideStaleResult()
    {
        if (ResultCard.Visibility != Visibility.Visible) return;

        ResultCard.Visibility = Visibility.Collapsed;
        ResultStats.Visibility = Visibility.Collapsed;
        _lastResult = "";
    }

    /// <summary>检测到粘贴（含右键粘贴、拖放文本）就翻译。</summary>
    private void OnInputPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText)) return;

        // Pasting 事件先于文本真正写入，等这一轮布局跑完再读内容
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (InputBox.Text.Trim().Length > 0) _ = TranslateAsync(force: true);
        }), DispatcherPriority.Background);
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
            return;
        }

        if (e.Key != Key.Enter) return;

        // Shift+Enter 换行，其余情况回车直接翻译
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;

        e.Handled = true;
        _ = TranslateAsync(force: true);
    }

    private async Task TranslateAsync(bool force = false)
    {
        var text = InputBox.Text.Trim();

        if (text.Length == 0)
        {
            ClearResult();
            return;
        }

        if (!force && text == _lastRequestText && _lastResult.Length > 0) return;

        var generation = ++_generation;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _lastRequestText = text;

        ResultCard.Visibility = Visibility.Visible;
        ResultHeader.Text = "翻译中…";
        ResultStats.Text = string.Empty;
        ResultStats.Visibility = Visibility.Collapsed;
        ResultBox.Text = string.Empty;
        _flushed = 0;
        lock (_bufferLock) _buffer.Clear();
        SetStatus(null);
        _flushTimer.Start();

        var progress = new Progress<string>(message =>
        {
            if (generation == _generation) SetStatus(message);
        });

        try
        {
            var result = await App.Translator.TranslateAsync(
                text,
                _settings.SourceLanguage,
                _settings.TargetLanguage,
                piece =>
                {
                    // 已被新请求取代时丢掉旧请求的残留 token
                    if (generation == _generation) AppendDelta(piece);
                },
                progress,
                token);

            if (generation != _generation) return;

            FlushBuffer();
            ResultBox.Text = result.Text;
            _lastResult = result.Text;
            ResultHeader.Text = $"译文 · {LanguageCatalog.Display(result.TargetLanguage)}";
            ShowStats(result.Stats);
            SetStatus(null);

            App.History.Add(new HistoryItem
            {
                Source = text,
                Target = result.Text,
                SourceLanguage = result.SourceLanguage,
                TargetLanguage = result.TargetLanguage
            });

            if (_settings.AutoCopyResult && result.Text.Length > 0) CopyText(result.Text, silent: true);
        }
        catch (OperationCanceledException)
        {
            // 被下一次输入打断，正常流程
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;

            ResultHeader.Text = "翻译失败";
            ResultBox.Text = string.Empty;
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            if (generation == _generation)
            {
                FlushBuffer();
                _flushTimer.Stop();
            }
        }
    }

    private void ShowStats(TranslationStats stats)
    {
        ResultStats.Text = stats.Summary;
        ResultStats.ToolTip = stats.Detail;
        ResultStats.Visibility = Visibility.Visible;
    }

    private void AppendDelta(string piece)
    {
        lock (_bufferLock) _buffer.Append(piece);
    }

    private void FlushBuffer()
    {
        string full;
        lock (_bufferLock) full = _buffer.ToString();

        if (full.Length <= _flushed) return;

        ResultBox.AppendText(full[_flushed..]);
        _flushed = full.Length;
    }

    private void ClearResult()
    {
        _lastRequestText = "";
        _lastResult = "";
        ResultBox.Text = string.Empty;
        ResultStats.Text = string.Empty;
        ResultStats.Visibility = Visibility.Collapsed;
        ResultCard.Visibility = Visibility.Collapsed;
        SetStatus(null);
    }

    // ================= 语言 =================

    private void SourceLangButton_Click(object sender, RoutedEventArgs e) => ShowLanguageMenu(SourceLangButton, true);

    private void TargetLangButton_Click(object sender, RoutedEventArgs e) => ShowLanguageMenu(TargetLangButton, false);

    private void ShowLanguageMenu(FrameworkElement anchor, bool isSource)
    {
        var items = new List<MenuItem>();

        foreach (var language in LanguageCatalog.All)
        {
            if (!isSource && language.Code == "auto") continue;

            var code = language.Code;
            var selected = isSource
                ? _settings.SourceLanguage == code
                : _settings.TargetLanguage == code;

            items.Add(new MenuItem(language.Display, selected, () =>
            {
                if (isSource) _settings.SourceLanguage = code;
                else _settings.TargetLanguage = code;

                SettingsService.Save(_settings);
                UpdateLanguageLabels();
                _ = TranslateAsync(force: true);
            }));
        }

        ShowMenu(anchor, items);
    }

    private void UpdateLanguageLabels()
    {
        SourceLangText.Text = LanguageCatalog.Display(_settings.SourceLanguage);
        TargetLangText.Text = LanguageCatalog.Display(_settings.TargetLanguage);
    }

    private void SwapButton_Click(object sender, RoutedEventArgs e)
    {
        var (source, target) = TranslationService.ResolveLanguages(
            InputBox.Text, _settings.SourceLanguage, _settings.TargetLanguage);

        _settings.SourceLanguage = target;
        _settings.TargetLanguage = source;
        SettingsService.Save(_settings);

        if (ResultBox.Text.Length > 0)
        {
            InputBox.Text = ResultBox.Text;
        }

        UpdateLanguageLabels();
        _ = TranslateAsync(force: true);
    }

    // ================= 朗读 / 复制 =================

    private void SpeakSourceButton_Click(object sender, RoutedEventArgs e)
    {
        var (source, _) = TranslationService.ResolveLanguages(
            InputBox.Text, _settings.SourceLanguage, _settings.TargetLanguage);
        _speech.Speak(InputBox.Text, source);
    }

    private void SpeakResultButton_Click(object sender, RoutedEventArgs e) => _speech.Speak(ResultBox.Text, _settings.TargetLanguage);

    private void CopySourceButton_Click(object sender, RoutedEventArgs e) => CopyText(InputBox.Text);

    private void CopyResultButton_Click(object sender, RoutedEventArgs e) => CopyText(ResultBox.Text);

    private void CopyText(string text, bool silent = false)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (ClipboardService.TrySetText(text))
        {
            if (!silent) SetStatus("已复制");
            return;
        }

        // 自动复制失败不打扰用户，手动点的才提示
        if (!silent) SetStatus("剪贴板正被其它程序占用，重试后仍失败，稍后再点一次复制", isError: true);
    }

    // ================= 顶栏 / 菜单 =================

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        try
        {
            DragMove();
        }
        catch
        {
            // 拖动过程中可能抛异常，忽略
        }
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.AlwaysOnTop = !_settings.AlwaysOnTop;
        SettingsService.Save(_settings);
        UpdatePinState();
        ApplyTopmost();
    }

    private void UpdatePinState()
    {
        PinButton.Tag = _settings.AlwaysOnTop ? "on" : "off";
        PinButton.ToolTip = _settings.AlwaysOnTop ? "已置顶（点击取消）" : "窗口置顶";
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_settings.Clone()) { Owner = this };
        if (window.ShowDialog() == true && window.Result != null)
        {
            ApplySettings(window.Result);
        }
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new HistoryWindow { Owner = this };
        if (window.ShowDialog() == true && !string.IsNullOrEmpty(window.SelectedItem?.Source))
        {
            InputBox.Text = window.SelectedItem!.Source;

            _settings.SourceLanguage = window.SelectedItem.SourceLanguage;
            _settings.TargetLanguage = window.SelectedItem.TargetLanguage;
            UpdateLanguageLabels();

            _ = TranslateAsync(force: true);
        }
    }

    private void EngineBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowMenu(EngineBar, new List<MenuItem>
        {
            new("设置模型…", false, () => SettingsButton_Click(sender, new RoutedEventArgs())),
            new("重新加载模型", false, () =>
            {
                App.Translator.UnloadModel();
                SetStatus("已卸载模型，下次翻译会重新加载");
                _ = TranslateAsync(force: true);
            }),
            new("翻译历史", false, () => HistoryButton_Click(sender, new RoutedEventArgs())),
            new("退出 LocalLingo", false, ExitApplication)
        });
    }

    private void ExitApplication() => App.Quit();

    private sealed record MenuItem(string Label, bool Selected, Action Act);

    private void ShowMenu(FrameworkElement anchor, IEnumerable<MenuItem> items)
    {
        MenuPanel.Children.Clear();

        foreach (var item in items)
        {
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var check = new TextBlock
            {
                Text = item.Selected ? "\u2713" : string.Empty,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("AccentBrush")
            };
            Grid.SetColumn(check, 0);

            var label = new TextBlock
            {
                Text = item.Label,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13
            };
            Grid.SetColumn(label, 1);

            content.Children.Add(check);
            content.Children.Add(label);

            var button = new Button
            {
                Content = content,
                Style = (Style)FindResource("MenuButton"),
                HorizontalContentAlignment = HorizontalAlignment.Left
            };

            button.Click += (_, _) =>
            {
                MenuPopup.IsOpen = false;
                item.Act();
            };

            MenuPanel.Children.Add(button);
        }

        MenuPopup.PlacementTarget = anchor;
        MenuPopup.HorizontalOffset = 0;
        MenuPopup.IsOpen = true;
    }

    // ================= 设置变更 / 状态 =================

    public void ApplySettings(AppSettings settings)
    {
        // 一个进程只能固定一种原生后端（CPU / GPU），切换必须重启
        var backendSwitchNeeded = settings.Engine == EngineKind.Embedded
                                  && NativeBackend.IsPrepared
                                  && NativeBackend.IsGpu != (settings.GpuLayerCount > 0);

        _settings = settings;
        App.Settings = settings;
        App.Translator.ApplySettings(settings);

        if (settings.Engine == EngineKind.OpenAiCompatible)
        {
            App.Translator.UnloadModel();
        }

        UpdateLanguageLabels();
        UpdateEngineBar();
        UpdatePinState();
        ApplyTopmost();
        ReloadHotkey();

        if (backendSwitchNeeded)
        {
            var answer = MessageBox.Show(
                "GPU 层数已改。CPU / GPU 后端不能在同一个进程里切换，需要重启 LocalLingo。\n\n现在重启吗？（选「否」会沿用当前后端，下次启动再生效）",
                "LocalLingo", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (answer == MessageBoxResult.Yes)
            {
                RestartApplication();
                return;
            }

            SetStatus("GPU 设置已保存，重启 LocalLingo 后生效");
            return;
        }

        if (InputBox.Text.Trim().Length > 0) _ = TranslateAsync(force: true);
    }

    private void RestartApplication()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            }
        }
        catch
        {
            // 启动失败就只退出，用户手动开
        }

        App.Quit();
    }

    public void UpdateEngineBar()
    {
        var prefix = _settings.Engine == EngineKind.Embedded ? "本地模型" : "接口";
        var detail = _settings.Engine == EngineKind.Embedded
            ? _settings.ModelDisplayName
            : $"{_settings.ServerModel} · {ShortenUrl(_settings.ServerUrl)}";

        EngineText.Text = $"{prefix} · {detail}";
        EngineText.ToolTip = _settings.Engine == EngineKind.Embedded
            ? string.IsNullOrWhiteSpace(_settings.ModelPath) ? "尚未选择 GGUF 模型" : _settings.ModelPath
            : _settings.ServerUrl;
    }

    private static string ShortenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "未配置";

        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Host}:{uri.Port}"
            : url;
    }

    private void SetStatus(string? message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            StatusText.Text = string.Empty;
            StatusText.Visibility = Visibility.Collapsed;
            _statusTimer.Stop();
            return;
        }

        StatusText.Text = message;
        StatusText.Foreground = (Brush)FindResource(isError ? "DangerBrush" : "TextMutedBrush");
        StatusText.Visibility = Visibility.Visible;

        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void UpdatePlaceholder()
    {
        PlaceholderText.Visibility = InputBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        CharCountText.Text = InputBox.Text.Length > 0 ? InputBox.Text.Length.ToString() : string.Empty;
    }
}
