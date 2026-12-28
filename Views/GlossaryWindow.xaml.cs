using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using LocalLingo.Models;
using LocalLingo.Services;

namespace LocalLingo.Views;

/// <summary>
/// 术语库管理：左边列出全部术语库（按归属领域分组显示），右边维护当前库的术语表。
/// 浏览、手动增删改、上传（CSV / TSV / TXT / JSON）都在这一扇窗里；每次改动即时写盘，
/// 不依赖设置窗口的「保存」，关掉窗口后主窗口刷新顶栏并重译当前内容。
/// </summary>
public partial class GlossaryWindow : Window
{
    private readonly List<TranslationDomain> _domains;
    private readonly List<Glossary> _glossaries;

    /// <summary>当前术语库的术语，与 SelectedGlossary.Terms 共享同一批对象；表格筛选视图挂在它上面。</summary>
    private readonly ObservableCollection<GlossaryTerm> _terms = new();
    private readonly ICollectionView _termsView;

    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _hintTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    private string? _selectedId;
    private string _currentDomainId;
    private bool _loadingEditor;
    private bool _suppressListSelection;
    private bool _isEditingCell;

    public GlossaryWindow(IReadOnlyList<TranslationDomain> domains, string? preferredDomainId = null,
        string? selectGlossaryId = null)
    {
        InitializeComponent();

        _domains = domains.Count > 0 ? domains.ToList() : TranslationDomain.CreateDefaults();
        _currentDomainId = !string.IsNullOrWhiteSpace(preferredDomainId)
            ? preferredDomainId!
            : App.Settings.ActiveDomainId;

        _glossaries = App.Glossaries.Snapshot();

        _termsView = CollectionViewSource.GetDefaultView(_terms);
        _termsView.Filter = FilterTerm;
        TermsGrid.ItemsSource = _termsView;

        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            PersistNow();
        };

        _hintTimer.Tick += (_, _) =>
        {
            _hintTimer.Stop();
            FooterHint.Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
            FooterHint.Text = SummaryText();
        };

        // 优先选指定术语库，否则选当前领域下的第一个，再否则第一个
        var initial = _glossaries.FirstOrDefault(g => g.Id == selectGlossaryId)
                      ?? _glossaries.FirstOrDefault(g => g.DomainId == _currentDomainId)
                      ?? _glossaries.FirstOrDefault();

        _selectedId = initial?.Id;
        RefreshGlossaryList();
        LoadGlossaryIntoEditor();

        Closed += (_, _) =>
        {
            _saveTimer.Stop();
            _hintTimer.Stop();
        };
    }

    private Glossary? SelectedGlossary =>
        _selectedId == null ? null : _glossaries.FirstOrDefault(g => g.Id == _selectedId);

    private string DomainName(string? id) =>
        _domains.FirstOrDefault(d => d.Id == id)?.Name ?? "未归属领域";

    // ================= 左侧列表 =================

    private sealed class GlossaryItem
    {
        public Glossary Glossary { get; }
        private readonly string _domainName;

        public GlossaryItem(Glossary glossary, string domainName)
        {
            Glossary = glossary;
            _domainName = domainName;
        }

        public string Title => string.IsNullOrWhiteSpace(Glossary.Name) ? "未命名术语库" : Glossary.Name;

        public string Subtitle
        {
            get
            {
                var text = $"{_domainName} · {Glossary.Terms.Count(t => t.IsUsable)} 条";
                return Glossary.Enabled ? text : text + " · 已停用";
            }
        }
    }

    private void RefreshGlossaryList()
    {
        _suppressListSelection = true;

        var items = _glossaries
            .Select(g => new GlossaryItem(g, DomainName(g.DomainId)))
            .ToList();

        GlossaryList.ItemsSource = items;
        GlossaryList.SelectedItem = items.FirstOrDefault(i => i.Glossary.Id == _selectedId);
        EmptyListHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _suppressListSelection = false;
    }

    private void GlossaryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressListSelection) return;
        if (GlossaryList.SelectedItem is not GlossaryItem item) return;
        if (item.Glossary.Id == _selectedId) return;

        CommitCellEdit();
        _saveTimer.Stop();

        // 先把选中 Id 换掉再落盘：PersistNow 里重建列表时会按 _selectedId 恢复高亮
        _selectedId = item.Glossary.Id;
        PersistNow();
        LoadGlossaryIntoEditor();
    }

    private void NewGlossary_Click(object sender, RoutedEventArgs e)
    {
        CommitCellEdit();
        _saveTimer.Stop();
        PersistNow();

        // 新术语库默认归属当前选中的领域；领域被删过就退到当前领域设置
        var domainId = SelectedGlossary?.DomainId;
        if (string.IsNullOrWhiteSpace(domainId) || _domains.All(d => d.Id != domainId))
            domainId = _domains.Any(d => d.Id == _currentDomainId) ? _currentDomainId : _domains[0].Id;

        var glossary = new Glossary
        {
            Id = GlossaryService.NewId(),
            Name = $"新术语库 {_glossaries.Count + 1}",
            DomainId = domainId,
            Enabled = true
        };

        _glossaries.Add(glossary);
        _selectedId = glossary.Id;

        RefreshGlossaryList();
        LoadGlossaryIntoEditor();
        PersistNow($"已新建「{glossary.Name}」，归属领域：{DomainName(domainId)}");

        GlossaryNameBox.Focus();
        GlossaryNameBox.SelectAll();
    }

    private void DeleteGlossary_Click(object sender, RoutedEventArgs e)
    {
        var glossary = SelectedGlossary;
        if (glossary == null) return;

        var answer = MessageBox.Show(this,
            $"确定删除术语库「{glossary.Name}」吗？里面的 {glossary.Terms.Count(t => t.IsUsable)} 条术语会一起删除，此操作不可撤销。",
            "删除术语库", MessageBoxButton.OKCancel, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.OK) return;

        CommitCellEdit();
        _saveTimer.Stop();

        var index = _glossaries.IndexOf(glossary);
        _glossaries.Remove(glossary);
        _selectedId = _glossaries.Count == 0
            ? null
            : _glossaries[Math.Min(index, _glossaries.Count - 1)].Id;

        RefreshGlossaryList();
        LoadGlossaryIntoEditor();
        PersistNow($"已删除术语库「{glossary.Name}」");
    }

    // ================= 编辑区 =================

    private void LoadGlossaryIntoEditor()
    {
        var glossary = SelectedGlossary;

        _loadingEditor = true;

        GlossaryNameBox.Text = glossary?.Name ?? "";
        GlossaryEnabledCheck.IsChecked = glossary?.Enabled ?? false;

        if (glossary != null && !string.IsNullOrWhiteSpace(glossary.DomainId))
            _currentDomainId = glossary.DomainId;

        // 加载时清掉搜索词，免得上一本的筛选条件把新库的术语藏起来
        SearchBox.Text = "";
        UpdateSearchPlaceholder();

        _terms.Clear();
        if (glossary != null)
        {
            foreach (var term in glossary.Terms) _terms.Add(term);
        }

        RebuildDomainChips(glossary?.DomainId);
        _loadingEditor = false;

        _termsView.Refresh();
        UpdateEditorState();
        UpdateTermsEmptyHint();
        UpdateSearchPlaceholder();

        _hintTimer.Stop();
        FooterHint.Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
        FooterHint.Text = SummaryText();
    }

    private void UpdateEditorState()
    {
        var has = SelectedGlossary != null;

        GlossaryNameBox.IsEnabled = has;
        GlossaryEnabledCheck.IsEnabled = has;
        SearchBox.IsEnabled = has;
        AddTermButton.IsEnabled = has;
        DeleteTermsButton.IsEnabled = has;
        ImportButton.IsEnabled = has;
        ExportButton.IsEnabled = has;
        DeleteGlossaryButton.IsEnabled = has;

        DeleteGlossaryButton.Opacity = has ? 1 : 0.4;
        AddTermButton.Opacity = has ? 1 : 0.4;
        DeleteTermsButton.Opacity = has ? 1 : 0.4;
        ImportButton.Opacity = has ? 1 : 0.4;
        ExportButton.Opacity = has ? 1 : 0.4;
    }

    private string SummaryText()
    {
        var glossary = SelectedGlossary;
        if (glossary == null) return "还没有术语库，点左上角「＋ 新建术语库」开始";

        var usable = glossary.Terms.Count(t => t.IsUsable);
        var total = glossary.Terms.Count;
        var countText = usable == total ? $"{usable} 条术语" : $"{usable} 条有效术语（共 {total} 行）";
        return $"{DomainName(glossary.DomainId)} · {countText} · 改动自动保存到 glossaries.json";
    }

    private void ShowHint(string message, bool isError = false)
    {
        FooterHint.Text = message;
        FooterHint.Foreground = (System.Windows.Media.Brush)FindResource(isError ? "DangerBrush" : "TextMutedBrush");
        _hintTimer.Stop();

        if (!isError)
        {
            _hintTimer.Start();
        }
    }

    /// <summary>写回共享存储并刷新列表计数 / 底部摘要。名称输入是防抖调用的，其余操作即时调用。</summary>
    private void PersistNow(string? hint = null, bool isError = false)
    {
        _saveTimer.Stop();
        App.Glossaries.ReplaceAll(_glossaries);

        RefreshGlossaryList();
        UpdateTermsEmptyHint();

        if (!string.IsNullOrEmpty(hint)) ShowHint(hint, isError);
        else if (!_hintTimer.IsEnabled)
        {
            FooterHint.Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
            FooterHint.Text = SummaryText();
        }
    }

    // ---- 名称 / 启用 / 领域 ----

    private void GlossaryNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor) return;

        var glossary = SelectedGlossary;
        if (glossary == null) return;

        glossary.Name = GlossaryNameBox.Text;
        RefreshGlossaryList();

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void GlossaryEnabledCheck_Click(object sender, RoutedEventArgs e)
    {
        var glossary = SelectedGlossary;
        if (glossary == null) return;

        glossary.Enabled = GlossaryEnabledCheck.IsChecked == true;
        PersistNow(glossary.Enabled ? "已启用：翻译时会使用这个术语库" : "已停用：翻译时跳过这个术语库");
    }

    private void RebuildDomainChips(string? selectedDomainId)
    {
        DomainChips.Children.Clear();
        var known = false;

        foreach (var domain in _domains)
        {
            var id = domain.Id;
            if (id == selectedDomainId) known = true;

            var chip = new Button
            {
                Content = domain.Name,
                Style = (Style)FindResource("SegmentButton"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 12,
                Tag = id == selectedDomainId ? "on" : "off"
            };

            chip.Click += (_, _) => AssignDomain(id);
            DomainChips.Children.Add(chip);
        }

        // 归属领域在设置里被删掉了：标出来，让用户重新选一个
        if (!string.IsNullOrWhiteSpace(selectedDomainId) && !known)
        {
            DomainChips.Children.Add(new Button
            {
                Content = "原领域已删除",
                Style = (Style)FindResource("SegmentButton"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 12,
                Tag = "on",
                IsEnabled = false
            });
        }
    }

    private void AssignDomain(string domainId)
    {
        var glossary = SelectedGlossary;
        if (glossary == null || glossary.DomainId == domainId) return;

        glossary.DomainId = domainId;
        _currentDomainId = domainId;
        RebuildDomainChips(domainId);
        PersistNow($"「{glossary.Name}」已归属到「{DomainName(domainId)}」");
    }

    // ---- 搜索 ----

    private bool FilterTerm(object item)
    {
        if (item is not GlossaryTerm term) return false;

        var query = SearchBox.Text.Trim();
        if (query.Length == 0) return true;

        return term.Source.Contains(query, StringComparison.OrdinalIgnoreCase)
               || term.Target.Contains(query, StringComparison.OrdinalIgnoreCase)
               || term.Note.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchPlaceholder();
        _termsView?.Refresh();
        UpdateTermsEmptyHint();
    }

    private void UpdateSearchPlaceholder() =>
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateTermsEmptyHint()
    {
        if (TermsEmptyHint == null) return;

        var glossary = SelectedGlossary;

        if (glossary == null)
        {
            TermsEmptyHint.Text = "先新建或选择一个术语库";
            TermsEmptyHint.Visibility = Visibility.Visible;
        }
        else if (_terms.Count == 0)
        {
            TermsEmptyHint.Text = "还没有术语：点「＋ 添加」手动录入，或点「导入…」上传 CSV / TSV / JSON 术语表";
            TermsEmptyHint.Visibility = Visibility.Visible;
        }
        else if (SearchBox.Text.Trim().Length > 0 && _termsView is { IsEmpty: true })
        {
            // 有术语但被搜索筛没了，给个明确提示，而不是让表格空着
            TermsEmptyHint.Text = "没有匹配的术语，换个关键词试试";
            TermsEmptyHint.Visibility = Visibility.Visible;
        }
        else
        {
            TermsEmptyHint.Visibility = Visibility.Collapsed;
        }
    }

    // ---- 术语增删改 ----

    private void CommitCellEdit()
    {
        if (TermsGrid == null || !_isEditingCell) return;

        TermsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        TermsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        _isEditingCell = false;
    }

    private void TermsGrid_BeginningEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        _isEditingCell = true;
    }

    private void AddTerm_Click(object sender, RoutedEventArgs e)
    {
        var glossary = SelectedGlossary;
        if (glossary == null) return;

        CommitCellEdit();

        if (SearchBox.Text.Length > 0)
        {
            SearchBox.Text = "";
            UpdateSearchPlaceholder();
            _termsView.Refresh();
        }

        var term = new GlossaryTerm();
        glossary.Terms.Add(term);
        _terms.Add(term);
        _termsView.Refresh();
        UpdateTermsEmptyHint();

        TermsGrid.SelectedItem = term;
        TermsGrid.ScrollIntoView(term);
        TermsGrid.CurrentCell = new DataGridCellInfo(term, TermsGrid.Columns[0]);
        TermsGrid.Focus();
        TermsGrid.BeginEdit();
    }

    private void DeleteTerms_Click(object sender, RoutedEventArgs e)
    {
        var glossary = SelectedGlossary;
        if (glossary == null) return;

        CommitCellEdit();

        var selected = TermsGrid.SelectedItems.OfType<GlossaryTerm>().ToList();
        if (selected.Count == 0)
        {
            ShowHint("先在表格里选中要删除的行（按住 Ctrl / Shift 可多选）");
            return;
        }

        foreach (var term in selected)
        {
            glossary.Terms.Remove(term);
            _terms.Remove(term);
        }

        _termsView.Refresh();
        PersistNow($"已删除 {selected.Count} 条术语");
    }

    private void TermsGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        _isEditingCell = false;

        // 单元格的值要等这一轮编辑事件跑完才写回对象，排到后台再落盘
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var glossary = SelectedGlossary;
            if (glossary == null) return;

            // 点了「添加」又没填就离开（或按 Esc 取消）的空行直接收掉，不留在表格里占位
            if (!_isEditingCell)
            {
                var empties = glossary.Terms
                    .Where(t => t.Source.Length == 0 && t.Target.Length == 0 && t.Note.Length == 0)
                    .ToList();

                if (empties.Count > 0)
                {
                    foreach (var empty in empties)
                    {
                        glossary.Terms.Remove(empty);
                        _terms.Remove(empty);
                    }

                    _termsView.Refresh();
                }
            }

            if (e.EditAction == DataGridEditAction.Commit) PersistNow();
            else UpdateTermsEmptyHint();
        }), DispatcherPriority.Background);
    }

    // ---- 导入 / 导出 ----

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var glossary = SelectedGlossary;
        if (glossary == null) return;

        CommitCellEdit();
        _saveTimer.Stop();

        var dialog = new OpenFileDialog
        {
            Title = "导入术语表",
            Filter = "术语表 (*.csv;*.tsv;*.txt;*.json)|*.csv;*.tsv;*.txt;*.json|CSV (*.csv)|*.csv|JSON (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true) return;

        var imported = GlossaryFile.Import(dialog.FileName, out var error);
        if (imported == null)
        {
            ShowHint("导入失败：" + error, isError: true);
            return;
        }

        var bySource = new Dictionary<string, GlossaryTerm>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in glossary.Terms)
        {
            if (term.IsUsable) bySource[term.Source.Trim()] = term;
        }

        var added = 0;
        var updated = 0;

        foreach (var incoming in imported)
        {
            var source = (incoming.Source ?? "").Trim();
            var target = (incoming.Target ?? "").Trim();
            var note = (incoming.Note ?? "").Trim();
            if (source.Length == 0 || target.Length == 0) continue;

            if (bySource.TryGetValue(source, out var existing))
            {
                var changed = existing.Target != target || (note.Length > 0 && existing.Note != note);
                if (!changed) continue;

                existing.Target = target;
                if (note.Length > 0) existing.Note = note;
                updated++;
            }
            else
            {
                var addedTerm = new GlossaryTerm { Source = source, Target = target, Note = note };
                glossary.Terms.Add(addedTerm);
                _terms.Add(addedTerm);
                bySource[source] = addedTerm;
                added++;
            }
        }

        _termsView.Refresh();
        var unchanged = imported.Count - added - updated;
        PersistNow($"已导入 {Path.GetFileName(dialog.FileName)}：新增 {added} 条，更新 {updated} 条" +
                   (unchanged > 0 ? $"，{unchanged} 条与现有内容相同" : ""));
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var glossary = SelectedGlossary;
        if (glossary == null) return;

        CommitCellEdit();
        _saveTimer.Stop();
        PersistNow();

        var count = glossary.Terms.Count(t => t.IsUsable);
        if (count == 0)
        {
            ShowHint("当前术语库没有可导出的术语");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出术语表",
            Filter = "CSV 文件 (*.csv)|*.csv",
            FileName = SafeFileName(glossary.Name) + ".csv",
            DefaultExt = ".csv",
            AddExtension = true
        };

        if (dialog.ShowDialog(this) != true) return;

        try
        {
            GlossaryFile.ExportCsv(dialog.FileName, glossary);
            ShowHint($"已导出 {count} 条术语到 {Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex)
        {
            ShowHint("导出失败：" + ex.Message, isError: true);
        }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "glossary" : cleaned;
    }

    // ================= 窗口 =================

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

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (_isEditingCell) return; // 编辑单元格时 Esc 交给表格取消编辑

        e.Handled = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        CommitCellEdit();
        _saveTimer.Stop();

        // 名称输入还在防抖里没落盘、或者最后一次编辑没提交，关窗前统一写一次
        App.Glossaries.ReplaceAll(_glossaries);

        base.OnClosing(e);
    }
}
