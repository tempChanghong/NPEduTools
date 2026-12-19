using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace NPEduTools.App;

public partial class SeatingViewer : UserControl
{
    private static readonly double[] Steps = [1, 1.5, 2, 3, 4];
    private int _step;

    public SeatingViewer() => InitializeComponent();

    internal void ShowImage(BitmapSource? source)
    {
        Map.Source = source;
        SetZoom(0);
    }

    private void ResizeImage(object sender, SizeChangedEventArgs e) => SetZoom(_step);

    private void ZoomClicked(object sender, RoutedEventArgs e) =>
        SetZoom(sender == Fit ? 0 : _step + (sender == Larger ? 1 : -1));

    private void SetZoom(int step)
    {
        _step = Math.Clamp(step, 0, Steps.Length - 1);
        if (Map.Source is not BitmapSource source || Scroll.ActualWidth <= 0 || Scroll.ActualHeight <= 0) return;
        // Preserve the point at the centre of the viewport, including when only one axis scrolls.
        static double Anchor(double offset, double viewport, double extent) =>
            extent > viewport ? (offset + viewport / 2) / extent : 0.5;
        double x = Anchor(Scroll.HorizontalOffset, Scroll.ViewportWidth, Scroll.ExtentWidth);
        double y = Anchor(Scroll.VerticalOffset, Scroll.ViewportHeight, Scroll.ExtentHeight);
        double scale = Steps[_step];
        double fit = Math.Min((Scroll.ActualWidth - 1) / source.PixelWidth, (Scroll.ActualHeight - 1) / source.PixelHeight);
        Map.Width = Math.Max(1, Math.Floor(source.PixelWidth * fit * scale));
        Map.Height = Math.Max(1, Math.Floor(source.PixelHeight * fit * scale));
        ScaleLabel.Text = $"{scale * 100:0}%";
        Hint.Text = _step == 0 ? "放大查看座位细节" : "触摸拖动或按方向键移动";
        bool focusLarger = _step == 0 && (Smaller.IsKeyboardFocused || Fit.IsKeyboardFocused);
        bool focusSmaller = _step == Steps.Length - 1 && Larger.IsKeyboardFocused;
        Smaller.IsEnabled = Fit.IsEnabled = _step > 0;
        Larger.IsEnabled = _step < Steps.Length - 1;
        if (focusLarger) Larger.Focus();
        if (focusSmaller) Smaller.Focus();
        if (_step == 0) Scroll.ScrollToHome();
        else
        {
            Scroll.UpdateLayout();
            Scroll.ScrollToHorizontalOffset(x * Scroll.ExtentWidth - Scroll.ViewportWidth / 2);
            Scroll.ScrollToVerticalOffset(y * Scroll.ExtentHeight - Scroll.ViewportHeight / 2);
        }
    }

    private void ViewerKeys(object sender, KeyEventArgs e) => HandleKey(e);

    internal void HandleKey(KeyEventArgs e)
    {
        if (e.Handled || !IsVisible || !IsEnabled || Map.Source is null ||
            Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift or ModifierKeys.Control)) return;
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add: SetZoom(_step + 1); break;
            case Key.OemMinus or Key.Subtract: SetZoom(_step - 1); break;
            case Key.D0 or Key.NumPad0: SetZoom(0); break;
            case Key.Left when _step > 0: Scroll.ScrollToHorizontalOffset(Scroll.HorizontalOffset - 80); break;
            case Key.Right when _step > 0: Scroll.ScrollToHorizontalOffset(Scroll.HorizontalOffset + 80); break;
            case Key.Up when _step > 0: Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset - 80); break;
            case Key.Down when _step > 0: Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + 80); break;
            default: return;
        }
        e.Handled = true;
    }
}
