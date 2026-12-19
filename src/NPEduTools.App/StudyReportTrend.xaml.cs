using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class StudyReportTrend : UserControl
{
    private const double LeftInset = 44;
    private int? _minute;
    private int _count;
    private bool _setting;
    private bool _estimated;
    private double PlotWidth => Math.Max(1, Chart.ActualWidth - LeftInset - 6);
    internal event Action<StudyReportChannel, bool>? ChannelChanged;

    public static readonly DependencyProperty ReportProperty = DependencyProperty.Register(
        nameof(Report), typeof(StudyReportData), typeof(StudyReportTrend),
        new PropertyMetadata(null, (sender, _) => ((StudyReportTrend)sender).SetReport()));

    public StudyReportData? Report
    {
        get => (StudyReportData?)GetValue(ReportProperty);
        set => SetValue(ReportProperty, value);
    }

    public StudyReportTrend() => InitializeComponent();

    internal void Present(StudyReportData data, bool newSession)
    {
        // Only a correction to the same projected report may keep the teacher's selection.
        int? previous = newSession ? null : _minute;
        bool? estimated = newSession ? null : _estimated;
        _setting = true;
        try { Report = data; }
        finally { _setting = false; }
        SetReport(previous, estimated);
    }

    private void SetReport(int? minute = null, bool? estimated = null)
    {
        if (_setting) return;
        if (Report is not { } data)
        {
            _minute = null;
            Chart.Children.Clear();
            Visibility = Visibility.Collapsed;
            return;
        }
        Visibility = Visibility.Visible;
        _count = data.ExpectedSeconds is > 0 and <= 10801 ? Math.Min(180, (int)Math.Ceiling(data.ExpectedSeconds / 60)) : 0;
        _minute = minute < _count ? minute : null;
        bool available = data.Estimated is { SampledSeconds: > 0 };
        Switch.Visibility = available && data.Raw.SampledSeconds > 0 ? Visibility.Visible : Visibility.Collapsed;
        _estimated = available && (estimated != false || data.Raw.SampledSeconds <= 0);
        _setting = true;
        try { (_estimated ? Estimate : Raw).IsChecked = true; }
        finally { _setting = false; }
        string format = data.Window.Start.Second == 0 && data.Window.End.Second == 0 ? "HH:mm" : "HH:mm:ss";
        Start.Text = data.Window.Start.ToString(format);
        End.Text = (data.Window.Start.Date == data.Window.End.Date ? "" : "次日 ") + data.Window.End.ToString(format);
        RenderChannel();
    }

    private StudyReportChannel Channel => _estimated ? Report!.Estimated! : Report!.Raw;
    private string Unit => _estimated ? "估算 dB(A)" : "dBFS";

    private void UnitChanged(object sender, RoutedEventArgs e)
    {
        if (_setting || Report is null) return;
        _estimated = sender == Estimate;
        RenderChannel();
    }

    private void RenderChannel()
    {
        TrendTitle.Text = "分钟趋势 · " + Unit;
        ChannelChanged?.Invoke(Channel, _estimated);
        Draw();
    }

    private void ChartResized(object sender, SizeChangedEventArgs e) => Draw();

    private void Draw()
    {
        Chart.Children.Clear();
        if (Report is not { } data) return;
        var points = (Channel.Trend ?? []).Where(p => p is { SampledSeconds: > 0, Seconds: >= 0, Mean: { } mean }
            && double.IsFinite(mean) && p.Seconds < data.ExpectedSeconds).ToArray();
        bool hasTrend = _count > 0 && Channel.SampledSeconds > 0 && points.Length > 0;
        Plot.Focusable = Plot.IsHitTestVisible = hasTrend;
        Empty.Visibility = hasTrend ? Visibility.Collapsed : Visibility.Visible;
        Inspector.Visibility = hasTrend ? Visibility.Visible : Visibility.Collapsed;
        if (!hasTrend)
        {
            Marker.Visibility = Visibility.Collapsed;
            _minute = null;
            return;
        }
        ShowMinute(_minute);
        if (Chart.ActualWidth <= LeftInset || Chart.ActualHeight <= 32) return;
        double low = Math.Floor((points.Min(p => p.Mean!.Value) - 2) / 5) * 5;
        double high = Math.Ceiling((points.Max(p => p.Mean!.Value) + 2) / 5) * 5;
        if (!_estimated) high = Math.Min(0, high);
        double step = Math.Max(5, Math.Ceiling((high - low) / 20) * 5);
        low = high - step * 4;
        double h = Chart.ActualHeight - 30;
        for (int i = 0; i <= 4; i++)
        {
            double y = 15 + h * i / 4;
            var line = new Line { X1 = LeftInset, X2 = LeftInset + PlotWidth, Y1 = y, Y2 = y };
            line.SetResourceReference(Shape.StrokeProperty, "TeacherLineBrush");
            Chart.Children.Add(line);
            var label = new TextBlock { Text = (high - step * i).ToString("0"), FontSize = Math.Min(16, FontSize) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TeacherMutedBrush");
            Canvas.SetTop(label, y - label.FontSize * .7);
            Chart.Children.Add(label);
        }
        // Draw each aggregate at its actual time. Never interpolate across an empty bucket.
        foreach (var p in points)
        {
            double y = 15 + h * Math.Clamp((high - p.Mean!.Value) / (high - low), 0, 1);
            var line = new Line { X1 = X(p.Seconds), X2 = X(p.Seconds + 60), Y1 = y, Y2 = y, StrokeThickness = 4 };
            line.SetResourceReference(Shape.StrokeProperty, "TeacherAccentBrush");
            Chart.Children.Add(line);
        }
    }

    private double X(double seconds) => LeftInset + PlotWidth * Math.Clamp(seconds / Report!.ExpectedSeconds, 0, 1);

    private void ShowMinute(int? minute)
    {
        if (Report is not { } data || _count == 0) return;
        if (minute is null)
        {
            _minute = null;
            Marker.Visibility = Visibility.Collapsed;
            Readout.Text = "每分钟能量均值 · 缺失时段留空";
            Detail.Text = "点按图表或用左右方向键逐分钟查看";
            return;
        }
        int index = Math.Clamp(minute.Value, 0, _count - 1);
        _minute = index;
        double start = index * 60, end = Math.Min(start + 60, data.ExpectedSeconds);
        var p = Channel.Trend.FirstOrDefault(item => item is not null && item.Seconds == start);
        Marker.Visibility = Visibility.Visible;
        Canvas.SetLeft(Marker, X((start + end) / 2) - 1);
        string time = $"{data.Window.Start.AddSeconds(start):HH:mm:ss}–{data.Window.Start.AddSeconds(end):HH:mm:ss}";
        Readout.Text = time + " · " + Unit;
        static string Number(double? n) => n is { } v && double.IsFinite(v) ? $"{v:0.0}" : "—";
        Detail.Text = p is { SampledSeconds: > 0 }
            ? $"均值 {Number(p.Mean)}　{(_estimated ? "最大" : "峰值")} {Number(p.Maximum)}　采样 {(p.SampledSeconds < .01 ? "不足 0.01" : p.SampledSeconds.ToString("0.##"))} 秒"
            : "本分钟无有效采样";
    }

    internal bool ClearSelection()
    {
        if (_minute is null) return false;
        ShowMinute(null);
        return true;
    }

    private void SelectMinute(object sender, MouseButtonEventArgs e)
    {
        if (!Plot.Focusable) return;
        double x = e.GetPosition(Chart).X;
        Plot.Focus();
        InspectAt(x);
        e.Handled = true;
    }

    internal void InspectAt(double x)
    {
        if (Report is null || !Plot.Focusable) return;
        double fraction = Math.Clamp((x - LeftInset) / PlotWidth, 0, 1);
        ShowMinute((int)(fraction * Report.ExpectedSeconds / 60));
    }

    private void StepClicked(object sender, RoutedEventArgs e)
    {
        if (sender == Reset) ShowMinute(null);
        else Step(sender == Next ? 1 : -1);
    }

    private void Step(int direction) => ShowMinute(_minute is { } current ? current + direction : direction > 0 ? 0 : _count - 1);

    private void TrendKeys(object sender, KeyEventArgs e)
    {
        if (e.Handled || !Plot.Focusable || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = ClearSelection();
            return;
        }
        if (Switch.IsKeyboardFocusWithin) return;
        if (e.Key == Key.Left) Step(-1);
        else if (e.Key == Key.Right) Step(1);
        else if (e.Key == Key.Home) ShowMinute(0);
        else if (e.Key == Key.End) ShowMinute(_count - 1);
        else return;
        e.Handled = true;
    }
}
