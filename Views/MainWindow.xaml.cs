using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private GlossaryWindow? _glossaryWindow;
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
    private bool _blurCheckQueued;
    private bool _fromMenuDismiss;
    private long _menuItemInvokedAt;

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
        Deactivated += OnWindowDeactivated;
        MenuPopup.Closed += OnMenuPopupClosed;
        Closed += (_, _) =>
        {
            _hotkey.Dispose();
            _speech.Dispose();
        };

        UpdateLanguageLabels();
        UpdateEngineBar();
        UpdateDomainBar();
        UpdateGlossaryBar();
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
        HideTranslatorWindows();

        // 第一次藏起来时提醒一次，否则用户会以为程序已经退了
        if (_trayHintShown) return;

        _trayHintShown = true;
        App.Tray?.Notify("LocalLingo 还在后台运行", $"点任务栏托盘图标，或按 {_settings.Hotkey} 随时呼出");
    }

    /// <summary>真正退出前调用，允许窗口关闭。</summary>
    public void PrepareExit() => _exiting = true;

    // ================= 失焦隐藏 =================

    /// <summary>
    /// 主窗口 / 历史窗口失去激活后统一在这里判断：前台已经落到别的程序才收起。
    /// 排到 Dispatcher 后台再判断，等焦点切换稳定（主窗口与历史窗口之间来回点不会误隐藏）。
    /// </summary>
    private void OnWindowDeactivated(object? sender, EventArgs e) => QueueBlurCheck();

    private void QueueBlurCheck(bool fromMenuDismiss = false)
    {
        if (!_settings.HideOnBlur) return;

        if (fromMenuDismiss) _fromMenuDismiss = true;
        if (_blurCheckQueued) return;

        _blurCheckQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _blurCheckQueued = false;
            var menuDismissed = _fromMenuDismiss;
            _fromMenuDismiss = false;
            HideIfFocusLeftApp(menuDismissed);
        }));
    }

    private void HideIfFocusLeftApp(bool fromMenuDismiss)
    {
        if (!_settings.HideOnBlur) return;

        var mainVisible = IsVisible;
        var historyVisible = _historyWindow?.IsVisible == true;
        if (!mainVisible && !historyVisible) return;

        // 自己的下拉菜单开着不算失焦；菜单收起后会补一次判断（见 OnMenuPopupClosed）
        if (mainVisible && MenuPopup.IsOpen) return;

        // 设置窗口这种模态子窗口开着时不收：用户可能切到别处复制 API Key
        if (HasVisibleDialog()) return;

        if (IsForegroundInProcess())
        {
            // 菜单开着时点击窗口外，这一下会被 Popup 捕获、前台不会切走，
            // 只能看光标是否落在主窗口外来判断是不是点到了别处
            if (!fromMenuDismiss || IsCursorOverMainWindow()) return;
        }

        HideTranslatorWindows();
    }

    /// <summary>
    /// 菜单被外部点击关掉时，那一下点击被 Popup 吞掉了，主窗口收不到 Deactivated，
    /// 这里补一次失焦判断；刚点中过菜单项就直接忽略，交给条目自己的动作。
    /// </summary>
    private void OnMenuPopupClosed(object? sender, EventArgs e)
    {
        if (Environment.TickCount64 - _menuItemInvokedAt < 300) return;

        QueueBlurCheck(fromMenuDismiss: true);
    }

    /// <summary>收起主窗口和跟着它的历史窗口；输入、译文、候选都保留，下次呼出原样还在。</summary>
    private void HideTranslatorWindows()
    {
        if (MenuPopup.IsOpen) MenuPopup.IsOpen = false;
        if (IsVisible) Hide();
        if (_historyWindow?.IsVisible == true) _historyWindow.Hide();
        if (_glossaryWindow?.IsVisible == true) _glossaryWindow.Hide();
    }

    /// <summary>设置窗口等模态对话框（不含历史窗口）开着时，失焦不隐藏。</summary>
    private bool HasVisibleDialog()
    {
        foreach (Window window in Application.Current.Windows)
        {
            if (window == this || window == _historyWindow || window == _glossaryWindow) continue;
            if (window.IsVisible && window.Owner == this) return true;
        }

        return false;
    }

    private static bool IsForegroundInProcess()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;

        GetWindowThreadProcessId(foreground, out var processId);
        return processId == Environment.ProcessId;
    }

    private bool IsCursorOverMainWindow()
    {
        if (!IsVisible) return false;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return false;
        if (!GetCursorPos(out var cursor) || !GetWindowRect(hwnd, out var rect)) return false;

        return cursor.X >= rect.Left && cursor.X < rect.Right &&
               cursor.Y >= rect.Top && cursor.Y < rect.Bottom;
    }

    public void ShowAndFocus(bool selectAll = true)
    {
        if (!IsVisible)
        {
            PositionWindow();
            Show();
        }

        ApplyTopmost();

        // 抢前台：临时置顶 + 激活
        Topmost = true;
        Topmost = _settings.AlwaysOnTop;
        Activate();

        // 从别的程序按热键 / 点托盘时，Windows 可能拒绝普通的 Activate()，再强制切一次前台
        if (!IsActive) ForceForeground();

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

    /// <summary>用 Win32 把窗口强行带到前台：先和当前前台线程共享输入状态，再 SetForegroundWindow。</summary>
    private void ForceForeground()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var foreground = GetForegroundWindow();
        if (foreground == hwnd) return;

        var foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();

        var attached = foregroundThread != 0 && foregroundThread != currentThread &&
                       AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            Activate();
        }
        finally
        {
            if (attached) AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private void ToggleWindow()
    {
        if (_screenshotBusy) return;

        if (IsVisible && IsActive)
        {
            HideTranslatorWindows();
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
            HideTranslatorWindows();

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
                token,
                onRestart: () =>
                {
                    // 多候选提示词泄漏、服务层改用单条提示词重译时，清掉已经流出的指令文字
                    if (generation == _generation) RestartStreaming();
                });

            if (generation != _generation) return;

            FlushBuffer();
            ResultBox.Text = result.Text;
            ResultBox.Opacity = 1;
            _pendingClear = false;
            _lastResult = result.Text;

            var glossaryHits = result.GlossaryHits ?? Array.Empty<GlossaryMatch>();
            _lastResultHeader = $"译文 · {LanguageCatalog.Display(result.TargetLanguage)}{DomainSuffix()}{GlossarySuffix(result)}";
            ResultHeader.Text = _lastResultHeader;
            ResultHeader.ToolTip = glossaryHits.Count > 0 ? GlossaryTooltip(glossaryHits) : null;

            ShowCandidates(result.Candidates);

            if (result.FromGlossary)
            {
                // 整句命中术语库：译文直接来自预设，没有经过模型，不显示首字 / 速度
                ResultStats.Text = "术语库预设";
                ResultStats.ToolTip = GlossaryTooltip(glossaryHits);
                ResultStats.Visibility = Visibility.Visible;
            }
            else
            {
                ShowStats(result.Stats);
            }

            SetStatus(result.FromGlossary
                ? $"命中术语库预设：「{glossaryHits[0].Source}」→「{glossaryHits[0].Target}」"
                : glossaryHits.Count > 0
                    ? $"已按术语库固定 {glossaryHits.Count} 条术语的译法"
                    : null);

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

    /// <summary>
    /// 清空本轮已流出的文字，从头发送后续 token（多候选指令被模型当正文时，服务层会重译一次）。
    /// 服务层在后台线程回调，这里切回 UI 线程同步清空。
    /// </summary>
    private void RestartStreaming()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(RestartStreaming);
            return;
        }

        lock (_bufferLock) _buffer.Clear();
        _flushed = 0;
        _pendingClear = false;
        ResultBox.Text = string.Empty;
        ResultBox.Opacity = 1;
        ResultHeader.Text = "翻译中…";
        ResultHeader.ToolTip = null;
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
        ResultHeader.ToolTip = null;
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

    /// <summary>Esc 收起窗口；Ctrl+1…4 在多条候选之间切换（焦点在哪个控件上都生效）。</summary>
    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !MenuPopup.IsOpen)
        {
            e.Handled = true;
            HideTranslatorWindows();
            return;
        }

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

    // ================= 翻译领域 =================

    /// <summary>译文标题里的领域后缀：没写提示词的领域等于原行为，不占标题。</summary>
    private string DomainSuffix()
    {
        var domain = _settings.ActiveDomain;
        return domain.HasPrompt ? $" · {domain.Name}" : "";
    }

    /// <summary>顶栏领域按钮：显示当前领域名，太长就截断（完整名字在 ToolTip 里）。</summary>
    private void UpdateDomainBar()
    {
        var domain = _settings.ActiveDomain;
        var name = string.IsNullOrWhiteSpace(domain.Name) ? "通用" : domain.Name;
        var display = name.Length > 6 ? name[..6] + "…" : name;

        DomainButton.Content = new TextBlock
        {
            Text = display,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource(domain.HasPrompt ? "AccentBrush" : "TextMutedBrush")
        };

        var promptNote = domain.HasPrompt ? "有自定义提示词" : "没有额外提示词";
        DomainButton.ToolTip =
            $"翻译领域：{name} · {promptNote}{Environment.NewLine}点击切换领域，提示词在设置里改";
    }

    private void DomainButton_Click(object sender, RoutedEventArgs e)
    {
        var items = new List<MenuItem>();

        foreach (var domain in _settings.Domains)
        {
            var id = domain.Id;
            items.Add(new MenuItem(domain.Name, domain.Id == _settings.ActiveDomain.Id, () => SwitchDomain(id)));
        }

        if (items.Count == 0) items.Add(new MenuItem("（还没有领域）", false, () => { }));

        items.Add(new MenuItem("管理翻译领域…", false, () => SettingsButton_Click(sender, new RoutedEventArgs())));
        items.Add(new MenuItem("管理术语库…", false, OpenGlossary));
        ShowMenu(DomainButton, items);
    }

    /// <summary>切换领域：只换系统提示词里的那段领域指令，模型不重载，直接重译当前内容。</summary>
    private void SwitchDomain(string id)
    {
        var domain = _settings.FindDomain(id);
        if (domain == null || domain.Id == _settings.ActiveDomain.Id) return;

        _settings.ActiveDomainId = domain.Id;
        SettingsService.Save(_settings);
        UpdateDomainBar();
        UpdateGlossaryBar();

        // 顶栏胶囊已经换成新领域；重译时状态行会被清掉，不再单独弹提示
        _ = TranslateAsync(force: true);
    }

    // ================= 术语库 =================

    /// <summary>译文标题上的术语库标记：整句预设命中显示「术语库」，句中注入术语显示「术语×N」。</summary>
    private static string GlossarySuffix(TranslationResult result)
    {
        if (result.FromGlossary) return " · 术语库";
        var hits = result.GlossaryHits?.Count ?? 0;
        return hits > 0 ? $" · 术语×{hits}" : "";
    }

    private static string GlossaryTooltip(IReadOnlyList<GlossaryMatch> hits)
    {
        var sb = new StringBuilder("术语库命中：");
        foreach (var hit in hits.Take(12))
        {
            sb.AppendLine().Append(hit.Source).Append(" → ").Append(hit.Target);
        }

        if (hits.Count > 12) sb.AppendLine().Append($"… 共 {hits.Count} 条");
        return sb.ToString();
    }

    /// <summary>顶栏「术语」胶囊：显示当前领域已启用术语库的有效条数，没有命中能力时压暗。</summary>
    private void UpdateGlossaryBar()
    {
        var domain = _settings.ActiveDomain;
        var mine = App.Glossaries.Snapshot().Where(g => g.DomainId == domain.Id).ToList();
        var enabled = mine.Where(g => g.Enabled).ToList();
        var termCount = enabled.Sum(g => g.Terms.Count(t => t.IsUsable));
        var active = _settings.GlossaryEnabled && termCount > 0;

        GlossaryButton.Content = new TextBlock
        {
            Text = termCount > 0 ? $"术语 {termCount}" : "术语",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource(active ? "AccentBrush" : "TextMutedBrush")
        };

        var tip = new StringBuilder();
        tip.Append($"术语库 · {domain.Name}：{mine.Count} 个库，{enabled.Count} 个启用，{termCount} 条术语");
        if (!_settings.GlossaryEnabled) tip.Append("（设置里的术语库总开关已关闭）");
        tip.AppendLine().Append("点击切换当前领域的术语库，或打开管理窗口");
        GlossaryButton.ToolTip = tip.ToString();
    }

    private void GlossaryButton_Click(object sender, RoutedEventArgs e)
    {
        var domain = _settings.ActiveDomain;
        var mine = App.Glossaries.Snapshot().Where(g => g.DomainId == domain.Id).ToList();

        var items = new List<MenuItem>();
        foreach (var glossary in mine)
        {
            var id = glossary.Id;
            items.Add(new MenuItem($"{glossary.Name}（{glossary.Terms.Count(t => t.IsUsable)}）",
                glossary.Enabled, () => ToggleGlossary(id)));
        }

        if (mine.Count == 0) items.Add(new MenuItem("（当前领域还没有术语库）", false, () => { }));

        items.Add(new MenuItem("管理术语库…", false, OpenGlossary));
        ShowMenu(GlossaryButton, items);
    }

    /// <summary>顶栏菜单里点某个术语库：切换启用状态，立刻按新配置重译。</summary>
    private void ToggleGlossary(string id)
    {
        var all = App.Glossaries.Snapshot();
        var glossary = all.FirstOrDefault(g => g.Id == id);
        if (glossary == null) return;

        glossary.Enabled = !glossary.Enabled;
        App.Glossaries.ReplaceAll(all);
        UpdateGlossaryBar();
        SetStatus($"术语库「{glossary.Name}」已{(glossary.Enabled ? "启用" : "停用")}");

        if (InputBox.Text.Trim().Length > 0) _ = TranslateAsync(force: true);
    }

    /// <summary>打开术语库管理窗口（顶栏菜单、托盘、设置窗口共用；非模态，像历史窗口一样挂在主窗口旁边）。</summary>
    public void OpenGlossary()
    {
        if (_glossaryWindow != null)
        {
            if (_glossaryWindow.WindowState == WindowState.Minimized) _glossaryWindow.WindowState = WindowState.Normal;

            _glossaryWindow.Show();
            _glossaryWindow.Activate();
            return;
        }

        var window = new GlossaryWindow(_settings.Domains, _settings.ActiveDomainId);
        if (IsVisible) window.Owner = this;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Topmost = Topmost;

        // 关掉管理窗口后刷新顶栏计数；术语改过了，把当前输入按新术语重译一遍
        window.Closed += (_, _) =>
        {
            _glossaryWindow = null;
            UpdateGlossaryBar();
            if (InputBox.Text.Trim().Length > 0) _ = TranslateAsync(force: true);
        };

        _glossaryWindow = window;
        window.Show();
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
        else
        {
            // 术语库可能在设置窗口里被「管理术语库…」改过，取消设置也要刷新顶栏计数
            UpdateGlossaryBar();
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

        // 历史窗口单独激活时（比如从托盘只打开历史），切到别的程序也要跟着收起
        window.Deactivated += OnWindowDeactivated;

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
                // 标记「点中菜单项」：Closed 里据此跳过失焦检查，直接执行条目动作
                _menuItemInvokedAt = Environment.TickCount64;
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
        UpdateDomainBar();
        UpdateGlossaryBar();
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

    // ================= Win32 =================

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
