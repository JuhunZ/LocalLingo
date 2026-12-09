using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace LocalLingo.Views;

/// <summary>
/// 全屏截图选区。构造时先把整个虚拟屏幕抓成位图当背景，
/// 用户拖出矩形后从这张位图上裁下来，避免把自己这层遮罩也截进去。
/// </summary>
public partial class ScreenshotWindow : Window
{
    private readonly Drawing.Bitmap _screen;
    private System.Windows.Point _origin;
    private bool _dragging;
    private Rect _selection = Rect.Empty;

    /// <summary>选区截图；取消时为 null。</summary>
    public Drawing.Bitmap? Result { get; private set; }

    public ScreenshotWindow()
    {
        InitializeComponent();

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        _screen = Capture(GetDpiScale());
        Backdrop.Source = ToBitmapSource(_screen);

        Loaded += (_, _) => UpdateMask(Rect.Empty);

        PreviewKeyDown += OnPreviewKeyDown;
        Root.MouseLeftButtonDown += OnMouseDown;
        Root.MouseMove += OnMouseMove;
        Root.MouseLeftButtonUp += OnMouseUp;
        Root.MouseRightButtonUp += (_, _) => Cancel();
        Closed += (_, _) => _screen.Dispose();
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private static double GetDpiScale()
    {
        var main = Application.Current?.MainWindow;
        var source = main == null ? null : PresentationSource.FromVisual(main);
        var matrix = source?.CompositionTarget?.TransformToDevice;
        var scale = matrix?.M11 ?? 1;

        return scale <= 0 ? 1 : scale;
    }

    private static Drawing.Bitmap Capture(double scale)
    {
        var left = (int)Math.Round(SystemParameters.VirtualScreenLeft * scale);
        var top = (int)Math.Round(SystemParameters.VirtualScreenTop * scale);
        var width = Math.Max(1, (int)Math.Round(SystemParameters.VirtualScreenWidth * scale));
        var height = Math.Max(1, (int)Math.Round(SystemParameters.VirtualScreenHeight * scale));

        var bitmap = new Drawing.Bitmap(width, height, Drawing.Imaging.PixelFormat.Format32bppRgb);

        using var graphics = Drawing.Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(left, top, 0, 0, new Drawing.Size(width, height), Drawing.CopyPixelOperation.SourceCopy);

        return bitmap;
    }

    private static BitmapSource ToBitmapSource(Drawing.Bitmap bitmap)
    {
        var handle = bitmap.GetHbitmap();

        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            DeleteObject(handle);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        e.Handled = true;
        Cancel();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        _origin = e.GetPosition(Root);
        _dragging = true;
        _selection = Rect.Empty;

        Root.CaptureMouse();
        UpdateMask(new Rect(_origin, _origin));
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;

        _selection = new Rect(_origin, e.GetPosition(Root));
        UpdateMask(_selection);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging || e.ChangedButton != MouseButton.Left) return;

        _dragging = false;
        Root.ReleaseMouseCapture();

        // 点一下（没拖出区域）当取消
        if (_selection.Width < 8 || _selection.Height < 8)
        {
            Cancel();
            return;
        }

        Result = Crop(_selection);
        DialogResult = true;
    }

    private void Cancel()
    {
        if (_dragging)
        {
            _dragging = false;
            Root.ReleaseMouseCapture();
        }

        DialogResult = false;
    }

    private Drawing.Bitmap? Crop(Rect rect)
    {
        if (Root.ActualWidth <= 0 || Root.ActualHeight <= 0) return null;

        // 窗口坐标（DIP）按比例换算到位图像素，避免依赖单一 DPI 假设
        var scaleX = _screen.Width / Root.ActualWidth;
        var scaleY = _screen.Height / Root.ActualHeight;

        var x = (int)Math.Round(rect.X * scaleX);
        var y = (int)Math.Round(rect.Y * scaleY);
        var width = (int)Math.Round(rect.Width * scaleX);
        var height = (int)Math.Round(rect.Height * scaleY);

        x = Math.Clamp(x, 0, Math.Max(0, _screen.Width - 1));
        y = Math.Clamp(y, 0, Math.Max(0, _screen.Height - 1));
        width = Math.Clamp(width, 1, _screen.Width - x);
        height = Math.Clamp(height, 1, _screen.Height - y);

        return _screen.Clone(new Drawing.Rectangle(x, y, width, height), _screen.PixelFormat);
    }

    private void UpdateMask(Rect rect)
    {
        var width = Root.ActualWidth;
        var height = Root.ActualHeight;

        if (rect.IsEmpty || rect.Width < 1 || rect.Height < 1)
        {
            SetBounds(MaskTop, 0, 0, width, height);
            SetBounds(MaskBottom, 0, 0, 0, 0);
            SetBounds(MaskLeft, 0, 0, 0, 0);
            SetBounds(MaskRight, 0, 0, 0, 0);

            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            HintBar.Visibility = Visibility.Visible;
            return;
        }

        rect = Rect.Intersect(rect, new Rect(0, 0, width, height));

        SetBounds(MaskTop, 0, 0, width, rect.Top);
        SetBounds(MaskBottom, 0, rect.Bottom, width, height - rect.Bottom);
        SetBounds(MaskLeft, 0, rect.Top, rect.Left, rect.Height);
        SetBounds(MaskRight, rect.Right, rect.Top, width - rect.Right, rect.Height);

        SetBounds(SelectionBorder, rect.Left, rect.Top, rect.Width, rect.Height);
        SelectionBorder.Visibility = Visibility.Visible;
        HintBar.Visibility = Visibility.Collapsed;

        SizeText.Text = $"{Math.Round(rect.Width)} × {Math.Round(rect.Height)}";
        SizeBadge.Visibility = Visibility.Visible;
        SizeBadge.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));

        var badgeWidth = SizeBadge.DesiredSize.Width;
        var badgeHeight = SizeBadge.DesiredSize.Height;
        var badgeTop = rect.Bottom + 6;

        if (badgeTop + badgeHeight > height) badgeTop = rect.Top - badgeHeight - 6;

        SetBounds(SizeBadge, rect.Right - badgeWidth, Math.Max(0, badgeTop), badgeWidth, badgeHeight);
    }

    private static void SetBounds(FrameworkElement element, double left, double top, double width, double height)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        element.Width = Math.Max(0, width);
        element.Height = Math.Max(0, height);
    }
}
