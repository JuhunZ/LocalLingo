using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using LocalLingo.Services;

namespace LocalLingo.Views;

/// <summary>托盘菜单的一项。分隔线用 <see cref="Separator"/> 造。</summary>
internal sealed record TrayMenuEntry(string Label, Action? Action, bool IsChecked, bool IsDefault, bool IsSeparator)
{
    public static TrayMenuEntry Item(string label, Action action, bool isChecked = false, bool isDefault = false)
        => new(label, action, isChecked, isDefault, false);

    public static TrayMenuEntry Separator() => new(string.Empty, null, false, false, true);
}

/// <summary>
/// 托盘右键菜单。没有用 Win32 的 TrackPopupMenu：那是浅色的系统菜单，和深色主界面不搭；
/// 这里用一个无边框透明窗口自绘，Deactivated 即关闭，点外面自动收起。
/// </summary>
internal sealed class TrayMenuWindow : Window
{
    private bool _activated;
    private bool _closing;
    private readonly FrameworkElement _root;

    public TrayMenuWindow(IReadOnlyList<TrayMenuEntry> entries)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Topmost = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = (FontFamily)FindResource("UiFont");
        FontSize = 13;

        _root = Build(entries);
        Content = _root;

        Activated += (_, _) => _activated = true;

        // 只有真正激活过才认 Deactivated，避免激活失败时窗口一出来就被自己关掉
        Deactivated += (_, _) =>
        {
            if (_activated) Dismiss();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Dismiss();
        };
    }

    /// <summary>贴着鼠标弹出（托盘在屏幕右下角，菜单默认开在光标左上方）。</summary>
    public void ShowAtCursor()
    {
        if (GetCursorPos(out var cursor))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;

            // 先量一遍内容，拿到尺寸再定位，避免先闪在 (0,0) 再跳过去
            _root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = _root.DesiredSize;

            var work = ScreenHelper.GetCursorWorkArea(this);
            var cursorX = cursor.X / scaleX;
            var cursorY = cursor.Y / scaleY;

            const double gap = 4;
            const double edge = 4;

            var left = cursorX - size.Width + 26;
            left = Math.Min(left, work.Right - size.Width - edge);
            left = Math.Max(left, work.Left + edge);

            // 优先开在光标上方；上方放不下（比如任务栏在顶部）就翻到下方
            var top = cursorY - size.Height - gap;
            if (top < work.Top + edge) top = cursorY + gap;
            top = Math.Min(top, work.Bottom - size.Height - edge);
            top = Math.Max(top, work.Top + edge);

            Left = Math.Round(left);
            Top = Math.Round(top);
        }

        Show();
        Activate();
    }

    private void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }

    private FrameworkElement Build(IReadOnlyList<TrayMenuEntry> entries)
    {
        var panel = new StackPanel { MinWidth = 172, Margin = new Thickness(6) };

        foreach (var entry in entries)
        {
            panel.Children.Add(entry.IsSeparator ? CreateSeparator() : CreateItem(entry));
        }

        return new Border
        {
            Margin = new Thickness(10), // 给阴影留出绘制空间
            Background = (Brush)FindResource("GlassBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = panel,
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.55,
                Color = Colors.Black
            }
        };
    }

    private UIElement CreateSeparator() => new Border
    {
        Height = 1,
        Margin = new Thickness(10, 5, 10, 5),
        Background = (Brush)FindResource("LineBrush")
    };

    private UIElement CreateItem(TrayMenuEntry entry)
    {
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new TextBlock
        {
            Text = entry.IsChecked ? "\u2713" : string.Empty,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("AccentBrush")
        };
        Grid.SetColumn(check, 0);

        var label = new TextBlock
        {
            Text = entry.Label,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = entry.IsDefault ? FontWeights.SemiBold : FontWeights.Normal
        };
        Grid.SetColumn(label, 1);

        content.Children.Add(check);
        content.Children.Add(label);

        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("MenuButton"),
            Padding = new Thickness(10, 7, 16, 7),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        button.Click += (_, _) =>
        {
            var action = entry.Action;

            // 先收菜单再执行动作：设置 / 历史这类窗口要抢焦点，
            // 菜单还开着的话会立刻被 Deactivated 关掉，抢焦点会打架
            Dismiss();

            if (action != null)
            {
                Dispatcher.BeginInvoke(new Action(action), System.Windows.Threading.DispatcherPriority.Background);
            }
        };

        return button;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
}
