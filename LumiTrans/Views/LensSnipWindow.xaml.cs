using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using LumiTrans.Services;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace LumiTrans.Views;

public partial class LensSnipWindow : Window
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoActivate = 0x0010;

    private readonly Rectangle _monitorPhysicalBounds;
    private readonly double _dpiScale;
    private readonly Action<Int32Rect, double> _onCompleted;
    private readonly Action _onCancelled;

    private bool _isSelecting;
    private WpfPoint _startDip;
    private WpfRect _currentDipRect;

    public LensSnipWindow(
        Rectangle monitorPhysicalBounds,
        Bitmap monitorBitmap,
        Action<Int32Rect, double> onCompleted,
        Action onCancelled)
    {
        InitializeComponent();
        _monitorPhysicalBounds = monitorPhysicalBounds;
        _dpiScale = NativeMethods.GetDpiScaleAtPoint(
            monitorPhysicalBounds.Left + monitorPhysicalBounds.Width / 2,
            monitorPhysicalBounds.Top + monitorPhysicalBounds.Height / 2);
        _onCompleted = onCompleted;
        _onCancelled = onCancelled;

        ScreenImage.Source = ScreenCaptureService.ToBitmapSource(monitorBitmap);
        Loaded += LensSnipWindow_Loaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        SetWindowPos(
            hwnd,
            HwndTopMost,
            _monitorPhysicalBounds.Left,
            _monitorPhysicalBounds.Top,
            _monitorPhysicalBounds.Width,
            _monitorPhysicalBounds.Height,
            0);
    }

    private void LensSnipWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateDimGeometry(WpfRect.Empty);
        double dipWidth = _monitorPhysicalBounds.Width / _dpiScale;
        HintPill.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(HintPill, Math.Max(16, (dipWidth - HintPill.DesiredSize.Width) / 2));
        Activate();
        Focus();
    }

    private void UpdateDimGeometry(WpfRect selectionDip)
    {
        double w = ActualWidth > 0 ? ActualWidth : _monitorPhysicalBounds.Width / _dpiScale;
        double h = ActualHeight > 0 ? ActualHeight : _monitorPhysicalBounds.Height / _dpiScale;

        var full = new RectangleGeometry(new WpfRect(0, 0, w, h));
        if (selectionDip.Width > 0 && selectionDip.Height > 0)
        {
            var hole = new RectangleGeometry(selectionDip);
            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            group.Children.Add(full);
            group.Children.Add(hole);
            DimOverlayPath.Data = group;
        }
        else
        {
            DimOverlayPath.Data = full;
        }
    }

    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isSelecting = true;
        _startDip = e.GetPosition(SelectionCanvas);
        _currentDipRect = new WpfRect(_startDip, new System.Windows.Size(0, 0));
        SelectionBorder.Visibility = Visibility.Visible;
        SizeBadge.Visibility = Visibility.Visible;
        HintPill.Visibility = Visibility.Collapsed;
        SelectionCanvas.CaptureMouse();
    }

    private void Canvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isSelecting) return;

        var pos = e.GetPosition(SelectionCanvas);
        double x = Math.Min(_startDip.X, pos.X);
        double y = Math.Min(_startDip.Y, pos.Y);
        double w = Math.Abs(pos.X - _startDip.X);
        double h = Math.Abs(pos.Y - _startDip.Y);

        _currentDipRect = new WpfRect(x, y, w, h);

        Canvas.SetLeft(SelectionBorder, x);
        Canvas.SetTop(SelectionBorder, y);
        SelectionBorder.Width = w;
        SelectionBorder.Height = h;

        int pxW = (int)Math.Round(w * _dpiScale);
        int pxH = (int)Math.Round(h * _dpiScale);
        SizeBadgeText.Text = $"{pxW} × {pxH}";

        double badgeY = y >= 30 ? y - 28 : y + h + 6;
        Canvas.SetLeft(SizeBadge, x);
        Canvas.SetTop(SizeBadge, badgeY);

        UpdateDimGeometry(_currentDipRect);
    }

    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSelecting) return;
        _isSelecting = false;
        SelectionCanvas.ReleaseMouseCapture();

        int pxX = _monitorPhysicalBounds.Left + (int)Math.Round(_currentDipRect.X * _dpiScale);
        int pxY = _monitorPhysicalBounds.Top + (int)Math.Round(_currentDipRect.Y * _dpiScale);
        int pxW = (int)Math.Round(_currentDipRect.Width * _dpiScale);
        int pxH = (int)Math.Round(_currentDipRect.Height * _dpiScale);

        if (pxW < 12 || pxH < 12)
        {
            _onCancelled();
            return;
        }

        _onCompleted(new Int32Rect(pxX, pxY, pxW, pxH), _dpiScale);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _onCancelled();
            e.Handled = true;
        }
    }

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        _onCancelled();
        e.Handled = true;
    }
}
