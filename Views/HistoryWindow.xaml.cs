using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalLingo.Models;

namespace LocalLingo.Views;

public partial class HistoryWindow : Window
{
    public HistoryItem? SelectedItem { get; private set; }

    public HistoryWindow()
    {
        InitializeComponent();

        var items = App.History.Items.ToList();
        HistoryList.ItemsSource = items;
        EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        if (HistoryList.SelectedItem is not HistoryItem item) return;

        SelectedItem = item;
        DialogResult = true;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        App.History.Clear();
        HistoryList.ItemsSource = null;
        EmptyHint.Visibility = Visibility.Visible;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
