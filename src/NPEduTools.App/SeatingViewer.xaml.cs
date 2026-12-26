using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace NPEduTools.App;

public partial class SeatingViewer : UserControl
{
    private static readonly double[] Steps = [1, 1.5, 2, 3, 4];
    private double _scale = 1;
    private readonly Dictionary<int, Point> _touches = new();
    private Point _start, _offset, _pinchAnchor;
    private double _startScale, _distance;
    private bool _canTap;
    private (Point Point, int Time)? _lastTap;
    private (Button Button, Key Key)? _zoomPress;
    private Point Centre => new(Scroll.ActualWidth / 2, Scroll.ActualHeight / 2);

    public SeatingViewer()
    {
        InitializeComponent();
        IsEnabledChanged += (_, _) => { if (!IsEnabled) CancelGesture(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) CancelGesture(); };
        LostKeyboardFocus += (_, _) => _zoomPress = null;
        PreviewKeyUp += (_, e) => { if (_zoomPress?.Key == e.Key) _zoomPress = null; };
    }

    internal void ShowImage(BitmapSource? source)
    {
        CancelGesture();
        Map.Source = source;
        SetZoom(1);
    }

    internal readonly record struct ViewPosition(double Scale, Point Centre);
    internal ViewPosition CapturePosition() => new(_scale, ImagePoint(Centre));

    internal void RestorePosition(ViewPosition position)
    {
        UpdateLayout();
        SetZoom(position.Scale, position.Centre, Centre);
    }

    private void ResizeImage(object sender, SizeChangedEventArgs e)
    {
        CancelGesture();
        var oldCentre = new Point(e.PreviousSize.Width / 2, e.PreviousSize.Height / 2);
        Frame.MinWidth = e.NewSize.Width;
        Frame.MinHeight = e.NewSize.Height;
        SetZoom(_scale, ImagePoint(oldCentre), Centre);
    }

    private void ZoomClicked(object sender, RoutedEventArgs e) =>
        SetZoom(sender == Fit ? 1 : NextScale(sender == Larger));

    private double NextScale(bool larger) => larger
        ? Steps.FirstOrDefault(s => s > _scale + .001, 4)
        : Steps.LastOrDefault(s => s < _scale - .001, 1);

    // Keep an image-relative anchor across the entire pinch. ScrollViewer applies offsets
    // asynchronously, so the next touch move cannot assume that the last one was committed.
    private Point ImagePoint(Point origin)
    {
        static double Anchor(double offset, double point, double viewport, double size) =>
            size > 0 ? Math.Clamp((offset + point - Math.Max(0, (viewport - size) / 2)) / size, 0, 1) : .5;
        return new Point(Anchor(Scroll.HorizontalOffset, origin.X, Frame.ActualWidth, Map.ActualWidth),
            Anchor(Scroll.VerticalOffset, origin.Y, Frame.ActualHeight, Map.ActualHeight));
    }

    private void SetZoom(double scale, Point? anchor = null, Point? to = null)
    {
        _scale = Math.Round(Math.Clamp(scale, 1, 4), 2);
        if (Map.Source is not BitmapSource source || Scroll.ActualWidth <= 0 || Scroll.ActualHeight <= 0) return;
        Point imagePoint = anchor ?? ImagePoint(Centre), target = to ?? Centre;
        double fit = Math.Min((Scroll.ActualWidth - 1) / source.PixelWidth,
            (Scroll.ActualHeight - 1) / source.PixelHeight);
        Map.Width = Math.Max(1, Math.Floor(source.PixelWidth * fit * _scale));
        Map.Height = Math.Max(1, Math.Floor(source.PixelHeight * fit * _scale));
        GestureHint.Visibility = Scroll.ActualWidth >= 760 ? Visibility.Visible : Visibility.Collapsed;
        GestureHint.Text = _scale > 1 ? "拖动或按方向键移动" : "双击或双指缩放";
        ScaleLabel.Text = $"{_scale * 100:0}%";
        bool focusLarger = _scale == 1 && (Smaller.IsKeyboardFocused || Fit.IsKeyboardFocused);
        bool focusSmaller = _scale == 4 && Larger.IsKeyboardFocused;
        Smaller.IsEnabled = Fit.IsEnabled = _scale > 1;
        Larger.IsEnabled = _scale < 4;
        if (focusLarger) Larger.Focus();
        if (focusSmaller) Smaller.Focus();
        if (_scale == 1) Scroll.ScrollToHome();
        else
        {
            Scroll.UpdateLayout();
            Scroll.ScrollToHorizontalOffset(imagePoint.X * Map.Width - target.X);
            Scroll.ScrollToVerticalOffset(imagePoint.Y * Map.Height - target.Y);
        }
    }

    private void ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        static double Thumb(Border thumb, double viewport, double extent, double offset, out double size)
        {
            thumb.Visibility = extent > viewport && viewport > 0 ? Visibility.Visible : Visibility.Collapsed;
            double track = Math.Max(0, viewport - 24);
            size = extent > 0 ? Math.Min(track, Math.Max(32, track * viewport / extent)) : 0;
            return 12 + (extent > viewport ? (track - size) * offset / (extent - viewport) : 0);
        }
        Canvas.SetLeft(HorizontalThumb, Thumb(HorizontalThumb, e.ViewportWidth, e.ExtentWidth, e.HorizontalOffset, out double width));
        HorizontalThumb.Width = width;
        Canvas.SetTop(HorizontalThumb, Math.Max(0, e.ViewportHeight - 8));
        Canvas.SetTop(VerticalThumb, Thumb(VerticalThumb, e.ViewportHeight, e.ExtentHeight, e.VerticalOffset, out double height));
        VerticalThumb.Height = height;
        Canvas.SetLeft(VerticalThumb, Math.Max(0, e.ViewportWidth - 9));
    }

    private void CancelGesture()
    {
        _zoomPress = null;
        _touches.Clear();
        _lastTap = null;
        _canTap = false;
        Scroll.ReleaseAllTouchCaptures();
        if (Scroll.IsMouseCaptured) Scroll.ReleaseMouseCapture();
    }

    private void BeginPan(Point point)
    {
        _start = point;
        _offset = new Point(Scroll.HorizontalOffset, Scroll.VerticalOffset);
    }

    private void Pan(Point point)
    {
        var delta = point - _start;
        if (_canTap && delta.Length < 8) return;
        _canTap = false;
        Scroll.ScrollToHorizontalOffset(_offset.X - delta.X);
        Scroll.ScrollToVerticalOffset(_offset.Y - delta.Y);
    }

    private void MouseStarted(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice?.TabletDevice.Type == TabletDeviceType.Touch || _touches.Count != 0) return;
        e.Handled = true;
        Scroll.Focus();
        if (e.ClickCount == 2) DoubleTap(e.GetPosition(Scroll));
        else if (_scale > 1 && Scroll.CaptureMouse()) BeginPan(e.GetPosition(Scroll));
    }

    private void MouseMoved(object sender, MouseEventArgs e)
    {
        if (Scroll.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) Pan(e.GetPosition(Scroll));
    }

    private void MouseEnded(object sender, MouseButtonEventArgs e)
    {
        if (Scroll.IsMouseCaptured) Scroll.ReleaseMouseCapture();
    }

    private void TouchStarted(object sender, TouchEventArgs e)
    {
        e.Handled = true;
        if (_touches.Count >= 2 || !e.TouchDevice.Capture(Scroll)) return;
        ContactDown(e.TouchDevice.Id, e.GetTouchPoint(Scroll).Position);
    }

    private void TouchMoved(object sender, TouchEventArgs e)
    {
        e.Handled = true;
        ContactMove(e.TouchDevice.Id, e.GetTouchPoint(Scroll).Position);
    }

    private void TouchEnded(object sender, TouchEventArgs e)
    {
        e.Handled = true;
        ContactUp(e.TouchDevice.Id, e.GetTouchPoint(Scroll).Position, e.Timestamp);
        if (e.TouchDevice.Captured == Scroll) e.TouchDevice.Capture(null);
    }

    private void CaptureLost(object sender, TouchEventArgs e)
    {
        if (_touches.ContainsKey(e.TouchDevice.Id)) CancelGesture();
    }

    private void ContactDown(int id, Point point)
    {
        if (!IsEnabled || !IsVisible || Map.Source is null || _touches.Count >= 2) return;
        _touches[id] = point;
        _canTap = _touches.Count == 1;
        if (_canTap) BeginPan(point);
        else
        {
            _lastTap = null;
            Point other = _touches.First(pair => pair.Key != id).Value;
            _distance = Math.Max(1, (other - point).Length);
            _pinchAnchor = ImagePoint(other + (point - other) / 2);
            _startScale = _scale;
        }
    }

    private void ContactMove(int id, Point point)
    {
        if (!_touches.ContainsKey(id)) return;
        _touches[id] = point;
        if (_touches.Count == 1) { Pan(point); return; }
        var other = _touches.First(pair => pair.Key != id).Value;
        double scale = _startScale * (point - other).Length / _distance;
        SetZoom(scale, _pinchAnchor, other + (point - other) / 2);
    }

    private void ContactUp(int id, Point point, int time)
    {
        if (!_touches.Remove(id)) return;
        if (_touches.Count > 0) { BeginPan(_touches.Values.First()); return; }
        if (!_canTap || (point - _start).Length >= 8) { _lastTap = null; return; }
        if (_lastTap is { } tap && unchecked((uint)(time - tap.Time)) <= 400 && (point - tap.Point).Length <= 28)
        {
            _lastTap = null;
            DoubleTap(point);
        }
        else _lastTap = (point, time);
    }

    private void DoubleTap(Point point) => SetZoom(_scale > 1 ? 1 : 2, ImagePoint(point), point);

    private void ViewerKeys(object sender, KeyEventArgs e)
    {
        // At a zoom limit focus moves to the opposite button. Only the button
        // that received the initial press may act on repeats from that press.
        if (e.Key is Key.Enter or Key.Space && e.OriginalSource is Button button &&
            (button == Larger || button == Smaller || button == Fit))
        {
            if (!e.IsRepeat) _zoomPress = (button, e.Key);
            else if (_zoomPress != (button, e.Key)) e.Handled = true;
            return;
        }
        HandleKey(e);
    }

    internal void HandleKey(KeyEventArgs e)
    {
        if (e.Handled || !IsVisible || !IsEnabled || Map.Source is null ||
            Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift or ModifierKeys.Control)) return;
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add: SetZoom(NextScale(true)); break;
            case Key.OemMinus or Key.Subtract: SetZoom(NextScale(false)); break;
            case Key.D0 or Key.NumPad0: SetZoom(1); break;
            case Key.Left when _scale > 1: Scroll.ScrollToHorizontalOffset(Scroll.HorizontalOffset - 80); break;
            case Key.Right when _scale > 1: Scroll.ScrollToHorizontalOffset(Scroll.HorizontalOffset + 80); break;
            case Key.Up when _scale > 1: Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset - 80); break;
            case Key.Down when _scale > 1: Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + 80); break;
            default: return;
        }
        e.Handled = true;
    }
}
