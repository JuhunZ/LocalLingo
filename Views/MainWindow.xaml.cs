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
    private HistoryWindow? _historyWindow;
    private HotkeyService.Slot? _translateSlot;
    private HotkeyService.Slot? _screenshotSlot;
    private HotkeyService.Slot? _selectionSlot;
    private bool _screenshotBusy;
    private bool _selectionBusy;

    private CancellationTokenSource? _cts;
    private int _generation;
    private int _flushed;
    private bool _pendingClear;
    private string _lastResultHeader = "";
    private string _lastRequestText = "";
    private string _lastResult = "";
    private IReadOnlyList<string> _candidates = Array.Empty<string>();
    private readonly List<Button> _candidateChips = new();
    private int _candidateIndex;
    private bool _exiting;
    private bool _trayHintShown;

    public MainWindow()
    {
        InitializeComponent();

        // --silent 启动（开机自启）时窗口一次都不显示，但快捷键得先注册上，
        // 否则后台状态下按快捷键没反应，只能靠托盘图标把窗口叫出来。
        new WindowInteropHelper(this).EnsureHandle();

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

        SetupClipboardCommands();

        // Ctrl+1…4 在候选之间切换（输入框聚焦时也生效）
        PreviewKeyDown += OnWindowPreviewKeyDown;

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

        // 句柄已经建好，先把快捷键注册上（OnLoaded 里还会再刷一次）
        ReloadHotkey();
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

        // 关闭按钮（Alt+F4）只是隐藏，真正退出走托盘菜单或设置里的「退出程序」
        e.Cancel = true;
        Hide();

        // 第一次藏起来时提醒一次，否则用户会以为程序已经退了
        if (_trayHintShown) return;

        _trayHintShown = true;
        App.Tray?.Notify("LocalLingo 还在后台运行", $"点任务栏托盘图标，或按 {_settings.Hotkey} 随时呼出");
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
        if (_screenshotBusy) return;

        if (IsVisible && IsActive)
        {
            Hide();
            _historyWindow?.Hide();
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

    private void ApplyTopmost()
    {
        Topmost = _settings.AlwaysOnTop;

        if (_historyWindow != null) _historyWindow.Topmost = Topmost;
    }

    private void ReloadHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (_translateSlot != null) _hotkey.Unregister(_translateSlot);
        if (_screenshotSlot != null) _hotkey.Unregister(_screenshotSlot);
        if (_selectionSlot != null) _hotkey.Unregister(_selectionSlot);

        _translateSlot = _hotkey.Register(hwnd, _settings.Hotkey, ToggleWindow);
        _screenshotSlot = _hotkey.Register(hwnd, _settings.ScreenshotHotkey, StartScreenshotTranslate);
        _selectionSlot = _hotkey.Register(hwnd, _settings.SelectionHotkey, StartSelectionTranslate);

        var failed = new List<string>();

        if (!_translateSlot.Registered) failed.Add($"呼出 {_settings.Hotkey}");
        if (!_screenshotSlot.Registered) failed.Add($"截图 {_settings.ScreenshotHotkey}");
        if (!_selectionSlot.Registered) failed.Add($"划词 {_settings.SelectionHotkey}");

        SetStatus(failed.Count == 0
            ? null
            : $"快捷键 {string.Join("、", failed)} 注册失败，可能被其它程序占用了，去设置里换一个吧。", isError: true);
    }

    // ================= 截图翻译 =================

    /// <summary>Alt+W：隐藏自己 → 全屏选区 → PaddleOCR → 填到输入框并翻译。</summary>
    private async void StartScreenshotTranslate()
    {
        if (_screenshotBusy) return;

        _screenshotBusy = true;

        try
        {
            Hide();
            _historyWindow?.Hide();

            // 等窗口真正从屏幕上消失，否则会把自己截进去
            await Task.Delay(180);

            // 用户框选的这几秒顺手把 OCR 模型加载好，省掉第一次识别那 3 秒等待
            _ = App.Ocr.WarmUpAsync();

            var window = new ScreenshotWindow();
            var confirmed = window.ShowDialog() == true;
            var image = window.Result;

            ShowAndFocus(selectAll: false);

            if (!confirmed || image == null) return;

            SetStatus("正在识别截图文字…");

            using (image)
            {
                var text = await App.Ocr.RecognizeAsync(image);

                if (string.IsNullOrWhiteSpace(text))
                {
                    SetStatus("没识别到文字，换个区域再试一次", isError: true);
                    return;
                }

                InputBox.Text = text.Trim();
                InputBox.CaretIndex = InputBox.Text.Length;
            }

            SetStatus("截图已识别");
            _ = TranslateAsync(force: true);
        }
        catch (Exception ex)
        {
            SetStatus("截图识别失败：" + ex.Message, isError: true);
        }
        finally
        {
            _screenshotBusy = false;
        }
    }

    // ================= 划词翻译 =================

    /// <summary>Alt+E：模拟 Ctrl+C 抓前台窗口的选中文字，读完还原剪贴板，再填进主窗口翻译。</summary>
    private async void StartSelectionTranslate()
    {
        if (_selectionBusy || _screenshotBusy) return;

        _selectionBusy = true;

        try
        {
            var attempt = await SelectionService.CaptureAsync(TimeSpan.FromMilliseconds(700));

            ShowAndFocus(selectAll: false);

            if (!attempt.Succeeded)
            {
                if (attempt.ForegroundElevated)
                {
                    var title = attempt.ForegroundTitle.Length > 26
                        ? attempt.ForegroundTitle[..26] + "…"
                        : attempt.ForegroundTitle;

                    SetStatus($"「{title}」以管理员权限运行，Windows 不允许普通权限程序向它发送按键。用管理员身份重启 LocalLingo 才能取词（顶部「译」图标 → 以管理员身份重启）。", isError: true);
                }
                else
                {
                    SetStatus("没抓到选中的文字：先在别的窗口里选中要翻的内容，再按快捷键", isError: true);
                }

                return;
            }

            InputBox.Text = attempt.Text!;
            InputBox.CaretIndex = InputBox.Text.Length;
            _ = TranslateAsync(force: true);
        }
        catch (Exception ex)
        {
            SetStatus("划词取词失败：" + ex.Message, isError: true);
        }
        finally
        {
            _selectionBusy = false;
        }
    }

    // ================= 输入 / 触发翻译 =================

    /// <summary>
    /// WPF 文本框的剪切/复制默认走 OLE（System.Windows.Clipboard），
    /// 本程序曾因 OleFlushClipboard 失败把剪贴板开在自己进程里，之后复制剪切全部失效。
    /// 这里把 Cut / Copy 命令换成 ClipboardService 的 Win32 写入，
    /// Ctrl+X、Shift+Delete、右键菜单「剪切」三个入口一起生效。
    /// </summary>
    private void SetupClipboardCommands()
    {
        CommandManager.AddPreviewExecutedHandler(InputBox, OnTextEditorCommand);
        CommandManager.AddPreviewExecutedHandler(ResultBox, OnTextEditorCommand);
    }

    private void OnTextEditorCommand(object sender, ExecutedRoutedEventArgs e)
    {
        var isCut = e.Command == ApplicationCommands.Cut;
        if (!isCut && e.Command != ApplicationCommands.Copy) return;
        if (sender is not TextBox box) return;

        // 无论成功与否都拦下，避免回落到会出问题的 OLE 实现
        e.Handled = true;

        if (box.SelectionLength == 0) return;
        if (isCut && box.IsReadOnly) return;

        if (!ClipboardService.TrySetText(box.SelectedText))
        {
            SetStatus($"{(isCut ? "剪切" : "复制")}失败：剪贴板正被其它程序占用（{ClipboardService.DescribeOwner()}），稍后再试",
                isError: true);
            return;
        }

        if (isCut) box.SelectedText = "";
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();

        var text = InputBox.Text.Trim();

        if (text.Length == 0)
        {
            ClearResult();
            return;
        }

        // 输入内容变了：上次的译文先留着，等新结果开始返回再替换
        if (text != _lastRequestText)
        {
            MarkStaleResult();
        }
        else if (_lastResultHeader.Length > 0 && ResultCard.Visibility == Visibility.Visible)
        {
            // 改回原文时标题也跟着恢复
            ResultHeader.Text = _lastResultHeader;
        }
    }

    /// <summary>输入已改动、但还没拿到新译文：只改标题，不隐藏、不清空上一次的结果。</summary>
    private void MarkStaleResult()
    {
        if (ResultCard.Visibility != Visibility.Visible) return;

        ResultHeader.Text = "上一次的译文";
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

        // 候选属于上一段文字，新请求一开始就收掉，等结果回来再按实际条数重建
        ClearCandidates();

        // 上一次的译文继续摆在下面，等新结果第一个 token 到达时才替换（见 FlushBuffer）
        _pendingClear = ResultBox.Text.Length > 0;
        ResultBox.Opacity = _pendingClear ? 0.55 : 1;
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
            ResultBox.Opacity = 1;
            _pendingClear = false;
            _lastResult = result.Text;
            _lastResultHeader = $"译文 · {LanguageCatalog.Display(result.TargetLanguage)}";
            ResultHeader.Text = _lastResultHeader;
            ShowCandidates(result.Candidates);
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

            // 失败时同样不清空：还没开始出字就还是上次的译文，已经出到一半就标中断
            ResultBox.Opacity = 1;
            ResultHeader.Text = _pendingClear
                ? "翻译失败 · 下方为上一次的译文"
                : "翻译失败 · 输出已中断";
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

        // 新结果真的来了，这一刻才把上一次的译文换掉，避免中间闪白
        if (_pendingClear)
        {
            ResultBox.Text = string.Empty;
            ResultBox.Opacity = 1;
            _pendingClear = false;
        }

        ResultBox.AppendText(full[_flushed..]);
        _flushed = full.Length;
    }

    private void ClearResult()
    {
        _lastRequestText = "";
        _lastResult = "";
        _lastResultHeader = "";
        _pendingClear = false;
        ResultBox.Text = string.Empty;
        ResultBox.Opacity = 1;
        ResultStats.Text = string.Empty;
        ResultStats.Visibility = Visibility.Collapsed;
        ResultCard.Visibility = Visibility.Collapsed;
        ClearCandidates();
        SetStatus(null);
    }

    // ================= 候选译文 =================

    /// <summary>
    /// 展示候选切换。只有一条候选（模型没给多条）时整行不出现，保持原来的单结果界面。
    /// </summary>
    private void ShowCandidates(IReadOnlyList<string> candidates)
    {
        _candidates = candidates;
        _candidateIndex = 0;
        _candidateChips.Clear();
        CandidatePanel.Children.Clear();

        if (candidates.Count < 2)
        {
            CandidatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        CandidatePanel.Children.Add(new TextBlock
        {
            Text = "候选",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
            Foreground = (Brush)FindResource("TextMutedBrush")
        });

        for (var i = 0; i < candidates.Count; i++)
        {
            var index = i;
            var chip = new Button
            {
                Content = (i + 1).ToString(),
                Style = (Style)FindResource("CandidateChip"),
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = $"候选 {i + 1}：{Preview(candidates[i])}"
            };

            chip.Click += (_, _) => SelectCandidate(index);
            CandidatePanel.Children.Add(chip);
            _candidateChips.Add(chip);
        }

        UpdateCandidateSelection();
        CandidatePanel.Visibility = Visibility.Visible;
    }

    private void SelectCandidate(int index)
    {
        if (index < 0 || index >= _candidates.Count) return;

        _candidateIndex = index;
        ResultBox.Text = _candidates[index];
        ResultBox.Opacity = 1;
        _pendingClear = false;
        _lastResult = _candidates[index];
        UpdateCandidateSelection();
        SetStatus($"候选 {index + 1} / {_candidates.Count}");
    }

    private void UpdateCandidateSelection()
    {
        for (var i = 0; i < _candidateChips.Count; i++)
        {
            _candidateChips[i].Tag = i == _candidateIndex ? "on" : "off";
        }
    }

    private void ClearCandidates()
    {
        _candidates = Array.Empty<string>();
        _candidateChips.Clear();
        _candidateIndex = 0;
        CandidatePanel.Children.Clear();
        CandidatePanel.Visibility = Visibility.Collapsed;
    }

    private static string Preview(string text)
    {
        var flat = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return flat.Length <= 80 ? flat : flat[..80] + "…";
    }

    /// <summary>Ctrl+1…4：在多条候选之间切换。</summary>
    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_candidates.Count < 2) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != ModifierKeys.Control) return;

        var index = e.Key switch
        {
            >= Key.D1 and <= Key.D9 => (int)e.Key - (int)Key.D1,
            >= Key.NumPad1 and <= Key.NumPad9 => (int)e.Key - (int)Key.NumPad1,
            _ => -1
        };

        if (index < 0 || index >= _candidates.Count) return;

        e.Handled = true;
        SelectCandidate(index);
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

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>打开设置窗口（顶栏齿轮和托盘菜单共用）。</summary>
    public void OpenSettings()
    {
        var window = new SettingsWindow(_settings.Clone());

        // 主窗口藏着的时候不设 Owner，否则对话框会被隐藏的窗口拖住
        if (IsVisible) window.Owner = this;

        if (window.ShowDialog() == true && window.Result != null)
        {
            ApplySettings(window.Result);
        }
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e) => OpenHistory();

    /// <summary>打开翻译历史（顶栏菜单和托盘菜单共用）。</summary>
    public void OpenHistory()
    {
        // 已经开着就前置，不重复创建
        if (_historyWindow != null)
        {
            if (_historyWindow.WindowState == WindowState.Minimized) _historyWindow.WindowState = WindowState.Normal;

            _historyWindow.Show();
            _historyWindow.Activate();
            return;
        }

        // 非模态：历史窗口开着的时候，主窗口照样能输入、粘贴、翻译
        var window = new HistoryWindow { Owner = this, Topmost = Topmost };

        window.ItemActivated += item =>
        {
            InputBox.Text = item.Source;

            _settings.SourceLanguage = item.SourceLanguage;
            _settings.TargetLanguage = item.TargetLanguage;
            UpdateLanguageLabels();

            ShowAndFocus();
            _ = TranslateAsync(force: true);
        };
        window.Closed += (_, _) => _historyWindow = null;

        // 托盘打开时主窗口可能一次都没显示过（--silent 启动），先给它算个位置，历史窗口才贴得住
        if (double.IsNaN(Left) || double.IsNaN(Top)) PositionWindow();

        PositionHistoryWindow(window);
        _historyWindow = window;
        window.Show();
    }

    /// <summary>把历史窗口摆在主窗口旁边，避免盖住输入框和译文。</summary>
    private void PositionHistoryWindow(Window window)
    {
        var work = ScreenHelper.GetCursorWorkArea(this);
        const double gap = 10;

        // 优先贴右侧
        var left = Left + Width + gap;

        // 右边放不下翻到左侧
        if (left + window.Width > work.Right - gap) left = Left - window.Width - gap;

        // 左右都摆不下（窄屏 / 主窗口很宽）就与主窗口居中对齐
        if (left < work.Left + gap) left = Math.Max(work.Left + gap, Left + (Width - window.Width) / 2);

        var maxTop = Math.Max(work.Top + gap, work.Top + work.Height - window.Height - gap);
        var top = Math.Min(Math.Max(Top, work.Top + gap), maxTop);

        window.Left = left;
        window.Top = top;
    }

    private void EngineButton_Click(object sender, RoutedEventArgs e)
    {
        ShowMenu(EngineButton, new List<MenuItem>
        {
            new("设置模型…", false, () => SettingsButton_Click(sender, new RoutedEventArgs())),
            new("重新加载模型", false, () =>
            {
                App.Translator.UnloadModel();
                SetStatus("已卸载模型，下次翻译会重新加载");
                _ = TranslateAsync(force: true);
            }),
            new("翻译历史", false, () => HistoryButton_Click(sender, new RoutedEventArgs())),
            new("以管理员身份重启", false, RestartAsAdministrator),
            new("退出 LocalLingo", false, ExitApplication)
        });
    }

    /// <summary>以管理员身份重启：划词取词需要能向高权限窗口注入按键。</summary>
    private void RestartAsAdministrator()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrEmpty(path))
            {
                SetStatus("找不到程序路径，无法自动重启", isError: true);
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                UseShellExecute = true,
                Verb = "runas"
            });

            App.Quit();
        }
        catch (Exception ex)
        {
            SetStatus("提权重启失败（可能取消了 UAC 授权）：" + ex.Message, isError: true);
        }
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
        App.Ocr.ApplyMode(settings.OcrFastMode);
        App.Api?.Reconfigure();

        if (settings.Engine == EngineKind.OpenAiCompatible)
        {
            App.Translator.UnloadModel();
        }

        UpdateLanguageLabels();
        UpdateEngineBar();
        UpdatePinState();
        ApplyTopmost();
        ReloadHotkey();

        // 托盘悬停提示里带着呼出快捷键，改完跟着更新
        App.Tray?.UpdateTip(App.TrayTip());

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

        var source = _settings.Engine == EngineKind.Embedded
            ? string.IsNullOrWhiteSpace(_settings.ModelPath) ? "尚未选择 GGUF 模型" : _settings.ModelPath
            : _settings.ServerUrl;

        // 引擎条已经收进顶栏的小图标里，完整信息放到 ToolTip
        EngineButton.ToolTip = $"引擎：{prefix} · {detail}{Environment.NewLine}{source}{Environment.NewLine}点击可切换模型 / 重新加载";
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

    // ---- UI 自检钩子（--uitest） ----
    public Task TranslateNowAsync() => TranslateAsync(force: true);
    public int CandidateCount => _candidates.Count;
}
