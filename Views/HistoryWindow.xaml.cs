using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LocalLingo.Models;
using LocalLingo.Services;

namespace LocalLingo.Views;

public partial class HistoryWindow : Window
{
    private const string DefaultHint = "双击可重新翻译 · 悬停条目可复制或删除";

    private readonly DispatcherTimer _hintTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>双击某条记录：交给主窗口填充并翻译，本窗口随后关闭。</summary>
    public event Action<HistoryItem>? ItemActivated;

    public HistoryWindow()
    {
        InitializeComponent();

        HistoryList.ItemsSource = App.History.Items;
        HistoryCollection().CollectionChanged += OnHistoryChanged;
        UpdateEmptyHint();

        _hintTimer.Tick += (_, _) =>
        {
            _hintTimer.Stop();
            FooterHint.Text = DefaultHint;
        };

        Closed += (_, _) =>
        {
            HistoryCollection().CollectionChanged -= OnHistoryChanged;
            _hintTimer.Stop();
        };
    }

    /// <summary>ReadOnlyObservableCollection 的 CollectionChanged 是显式接口实现，这里转出来订阅。</summary>
    private INotifyCollectionChanged HistoryCollection() => App.History.Items;

    private void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyHint();

    private void UpdateEmptyHint()
    {
        EmptyHint.Visibility = App.History.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 单击不关闭，等双击确认
    }

    private void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 双击右侧按钮时不触发重新翻译
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;

        if (HistoryList.SelectedItem is not HistoryItem item) return;

        ItemActivated?.Invoke(item);
        Close();
    }

    private void CopyItem_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (sender is not FrameworkElement { DataContext: HistoryItem item }) return;
        if (string.IsNullOrEmpty(item.Target)) return;

        ShowHint(ClipboardService.TrySetText(item.Target)
            ? "已复制译文"
            : "剪贴板被其它程序占用，稍后再试");
    }

    private void ShowHint(string message)
    {
        FooterHint.Text = message;
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    private void DeleteItem_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (sender is FrameworkElement { DataContext: HistoryItem item })
        {
            App.History.Remove(item);
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (App.History.Count == 0) return;

        var answer = MessageBox.Show(this, $"确定清空全部 {App.History.Count} 条翻译记录吗？此操作不可撤销。",
            "清空翻译历史", MessageBoxButton.OKCancel, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.OK) return;

        App.History.Clear();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static bool IsInsideButton(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is Button) return true;

            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return false;
    }
}
