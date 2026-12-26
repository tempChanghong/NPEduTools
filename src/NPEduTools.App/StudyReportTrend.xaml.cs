using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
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
    private double _axisHigh, _axisStep;
    private bool _setting;
    private bool _estimated;
    private bool _hasMeans;
    private double PlotWidth => Math.Max(1, Chart.ActualWidth - LeftInset - 6);
    internal event Action<StudyReportChannel, bool>? ChannelChanged;

    internal readonly record struct Reading(int? Minute, bool Estimated);
    internal Reading CurrentReading => new(_minute, _estimated);

    // The workspace owns the Report binding. Only restore the selection on the new data.
    internal void RestoreReading(Reading reading)
    {
        if (Report is not { } data) return;
        var channel = reading.Estimated ? data.Estimated : data.Raw;
        SetReport(HasMinutes(channel, data.ExpectedSeconds) ? reading.Minute : null, reading.Estimated);
    }

    public static readonly DependencyProperty ReportProperty = DependencyProperty.Register(
        nameof(Report), typeof(StudyReportData), typeof(StudyReportTrend),
        new PropertyMetadata(null, (sender, _) => ((StudyReportTrend)sender).SetReport()));

    public StudyReportData? Report
    {
        get => (StudyReportData?)GetValue(ReportProperty);
        set => SetValue(ReportProperty, value);
    }

    public StudyReportTrend() => InitializeComponent();

    // The classroom report keeps its channel selector in the fixed header.
    // The embedded workspace chart retains the same controls beside its title.
    internal void DockSwitch(ContentControl host)
    {
        TrendHeader.Children.Remove(Switch);
        host.Content = Switch;
        // The projected report already shows durations beside the overview metrics.
        UnitSummary.Visibility = Visibility.Collapsed;
    }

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
        bool available = HasSamples(data.Estimated);
        Switch.Visibility = available && HasSamples(data.Raw) ? Visibility.Visible : Visibility.Collapsed;
        _estimated = available && (estimated != false || !HasSamples(data.Raw));
        _setting = true;
        try { (_estimated ? Estimate : Raw).IsChecked = true; }
        finally { _setting = false; }
        string format = StudyWorkspaceReport.TimeFormat(data.Window);
        Start.Text = data.Window.Start.ToString(format);
        End.Text = StudyWorkspaceReport.AxisEnd(data.Window);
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
        double sampled = Channel.SampledSeconds;
        UnitSummary.Text = HasSamples(Channel) && Report is { ExpectedSeconds: > 0 } data
            ? $"有效采样 {StudyWorkspaceReport.SamplingTime(sampled, data.ExpectedSeconds)}（{StudyWorkspaceReport.Percent(100 * sampled / data.ExpectedSeconds)}）"
            : "";
        ChannelChanged?.Invoke(Channel, _estimated);
        Draw();
    }

    private void ChartResized(object sender, SizeChangedEventArgs e) => Draw();

    private void Draw()
    {
        Chart.Children.Clear();
        if (Report is not { } data) return;
        // A sampled minute can have a duration and peak but no logarithmic mean.
        bool inspectable = _count > 0 && HasMinutes(Channel, data.ExpectedSeconds);
        Plot.Focusable = Plot.IsHitTestVisible = inspectable;
        Plot.Visibility = TimeAxis.Visibility = Inspector.Visibility = inspectable ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = inspectable ? Visibility.Collapsed : Visibility.Visible;
        if (!inspectable)
        {
            SparseLegend.Visibility = Visibility.Collapsed;
            // A summary-only channel may still have a selectable counterpart.
            if (!HasMinutes(_estimated ? data.Raw : data.Estimated, data.ExpectedSeconds)) _minute = null;
            UpdateNavigation();
            Marker.Visibility = SelectedPoint.Visibility = Visibility.Collapsed;
            TimeTicks.Children.Clear();
            MinuteHeading.Text = Detail.Text = "";
            AutomationProperties.SetName(Readout, "");
            Announce(Empty, $"{Unit}，{Empty.Text}");
            return;
        }
        AutomationProperties.SetName(Empty, "");
        DrawTimeTicks(data);
        var samples = Channel.Trend.Where(p => IsSample(p, data.ExpectedSeconds)).ToArray();
        var points = samples.Where(p => double.IsFinite(p.Mean ?? double.NaN)).ToArray();
        _hasMeans = points.Length > 0;
        // Without a vertical scale, keep just a touch-sized time axis.
        Chart.MaxHeight = _hasMeans ? double.PositiveInfinity : 48;
        if (_hasMeans) Plot.ClearValue(Border.BackgroundProperty);
        else Plot.SetResourceReference(Border.BackgroundProperty, "TeacherPageBrush");
        DrawSamplingMarks(samples, data.ExpectedSeconds);
        if (!_hasMeans)
        {
            ShowMinute(_minute);
            return;
        }
        double low = Math.Floor((points.Min(p => p.Mean!.Value) - 2) / 5) * 5;
        double high = Math.Ceiling((points.Max(p => p.Mean!.Value) + 2) / 5) * 5;
        if (!_estimated) high = Math.Min(0, high);
        double step = Math.Max(5, Math.Ceiling((high - low) / 20) * 5);
        _axisHigh = high;
        _axisStep = step;
        ShowMinute(_minute);
        if (Chart.ActualWidth <= LeftInset || Chart.ActualHeight <= 32) return;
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
            double y = Y(p.Mean!.Value);
            var line = new Line { X1 = X(p.Seconds), X2 = X(Math.Min(p.Seconds + 60, data.ExpectedSeconds)), Y1 = y, Y2 = y, StrokeThickness = 4 };
            line.SetResourceReference(Shape.StrokeProperty, "TeacherAccentBrush");
            Chart.Children.Add(line);
        }
    }

    private void DrawSamplingMarks(StudyReportPoint[] samples, double duration)
    {
        // The aggregate says how much was sampled, never where within the minute.
        bool marked = false, hatched = false;
        var hatch = (System.Windows.Media.Brush)FindResource("SparseHatch");
        foreach (var sample in samples)
        {
            double end = Math.Min(duration, sample.Seconds + 60);
            if (sample.SampledSeconds >= (end - sample.Seconds) / 2) continue;
            marked = true;
            double left = X(sample.Seconds);
            var mark = new Rectangle { Width = X(end) - left, Height = 8 };
            mark.SetResourceReference(Shape.FillProperty, "TeacherTextBrush");
            // Keep dense minutes visible even when one hatch repeat cannot fit.
            if (mark.Width >= 8)
            {
                mark.OpacityMask = hatch;
                hatched = true;
            }
            Canvas.SetLeft(mark, left);
            Canvas.SetBottom(mark, 0);
            Chart.Children.Add(mark);
        }
        SparseKey.Width = hatched ? 24 : 4;
        SparseKey.OpacityMask = hatched ? hatch : null;
        SparseLegend.Visibility = marked ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrawTimeTicks(StudyReportData data)
    {
        TimeTicks.Children.Clear();
        if (_count == 0 || PlotWidth < 340) return;

        // Align labels with the classroom clock, leaving room for both exact endpoints.
        double intervals = Math.Clamp(Math.Floor(PlotWidth / 150), 2, 5);
        double minutes = data.ExpectedSeconds / 60;
        int step = new[] { 1, 2, 5, 10, 15, 30, 45, 60, 90 }.FirstOrDefault(m => m * intervals >= minutes, 90);
        double start = data.Window.Start.TimeOfDay.TotalMinutes;
        string format = StudyWorkspaceReport.TimeFormat(data.Window);
        for (double tick = Math.Floor(start / step) * step + step; tick < start + minutes; tick += step)
        {
            double x = PlotWidth * (tick - start) / minutes;
            if (x < 120 || PlotWidth - x < (End.Text.Length > 8 ? 190 : 120)) continue;
            var label = new TextBlock { Text = data.Window.Start.Date.AddMinutes(tick).ToString(format),
                Width = 100, TextAlignment = TextAlignment.Center };
            Canvas.SetLeft(label, x - label.Width / 2);
            TimeTicks.Children.Add(label);
        }
    }

    private double Y(double mean) => 15 + (Chart.ActualHeight - 30) * Math.Clamp((_axisHigh - mean) / (4 * _axisStep), 0, 1);

    private double X(double seconds) => LeftInset + PlotWidth * Math.Clamp(seconds / Report!.ExpectedSeconds, 0, 1);

    private static bool HasSamples([NotNullWhen(true)] StudyReportChannel? channel) =>
        channel is { SampledSeconds: > 0 } && double.IsFinite(channel.SampledSeconds);

    private static bool IsSample(StudyReportPoint? point, double duration) =>
        point is { SampledSeconds: > 0, Seconds: >= 0 } && double.IsFinite(point.SampledSeconds) && point.Seconds < duration;

    private static bool HasMinutes(StudyReportChannel? channel, double duration) =>
        HasSamples(channel) && channel.Trend?.Any(p => IsSample(p, duration)) == true;

    private static StudyReportPoint? SampleAt(StudyReportChannel? channel, double start, double end) =>
        HasSamples(channel)
            ? channel.Trend?.FirstOrDefault(p => IsSample(p, end) && p.Seconds >= start)
            : null;

    private void ShowMinute(int? minute)
    {
        if (Report is not { } data || _count == 0) return;
        if (minute is null)
        {
            _minute = null;
            UpdateNavigation();
            Marker.Visibility = SelectedPoint.Visibility = Visibility.Collapsed;
            MinuteHeading.Text = _hasMeans ? "每分钟能量均值" : "已采样，暂无可显示的分钟均值";
            Detail.Text = "点按时间轴或用左右方向键逐分钟查看";
            UpdateAccessibleReadout();
            return;
        }
        int index = Math.Clamp(minute.Value, 0, _count - 1);
        _minute = index;
        UpdateNavigation();
        double start = index * 60, end = Math.Min(start + 60, data.ExpectedSeconds);
        var p = SampleAt(Channel, start, end);
        Marker.Visibility = Visibility.Visible;
        double x = X((start + end) / 2);
        Canvas.SetLeft(Marker, x - Marker.Width / 2);
        SelectedPoint.Visibility = Visibility.Collapsed;
        if (p is { SampledSeconds: > 0, Mean: { } mean } && double.IsFinite(mean))
        {
            Canvas.SetLeft(SelectedPoint, x - SelectedPoint.Width / 2);
            Canvas.SetTop(SelectedPoint, Y(mean) - SelectedPoint.Height / 2);
            SelectedPoint.Visibility = Visibility.Visible;
        }
        var from = data.Window.Start.AddSeconds(start);
        var to = data.Window.Start.AddSeconds(end);
        string firstDay = from.Date == data.Window.Start.Date ? "" : "次日 ";
        string lastDay = from.Date == to.Date ? "" : "次日 ";
        string time = $"{firstDay}{from:HH:mm:ss}–{lastDay}{to:HH:mm:ss}";
        MinuteHeading.Text = time + " · " + Unit;
        Detail.Text = MinuteDetail(p, data, start, end);
        UpdateAccessibleReadout();
    }

    private string MinuteDetail(StudyReportPoint? point, StudyReportData data, double start, double end)
    {
        if (point is null)
        {
            var other = _estimated ? data.Raw : data.Estimated;
            var alternate = SampleAt(other, start, end);
            string missing = _estimated ? "本分钟没有估算值" : "本分钟没有原始电平";
            if (alternate is not null && (double.IsFinite(alternate.Mean ?? double.NaN) || double.IsFinite(alternate.Maximum ?? double.NaN)))
                return missing + (_estimated ? "，可切到 dBFS 查看原始电平" : "，可切到估算 dB(A) 查看");
            // Missing detail in the other channel cannot establish a gap in both.
            return alternate is not null || HasSamples(other) && !HasMinutes(other, data.ExpectedSeconds)
                ? missing : "本分钟没有采样数据";
        }

        string duration = $"{StudyWorkspaceReport.SamplingTime(point.SampledSeconds, end - start, secondsOnly: true)} / {StudyWorkspaceReport.Seconds(end - start)}";
        string peak = point.Maximum is { } max && double.IsFinite(max) ? $"　{(_estimated ? "最大" : "峰值")} {max:0.0}" : "";
        return point.Mean is { } mean && double.IsFinite(mean)
            ? $"均值 {mean:0.0}{peak}　采样 {duration}"
            : $"已采样 {duration}，暂无均值{peak}";
    }

    private void UpdateAccessibleReadout()
    {
        Announce(Readout, $"{MinuteHeading.Text}，{Detail.Text}");
    }

    private void UpdateNavigation()
    {
        bool previous = Plot.Focusable && (_minute is null or > 0);
        bool next = Plot.Focusable && (_minute is null || _minute < _count - 1);
        bool reset = Plot.Focusable && _minute is not null;
        // Move focus before disabling the pressed button, so arrow keys keep working.
        if (!previous && Previous.IsKeyboardFocusWithin || !next && Next.IsKeyboardFocusWithin || !reset && Reset.IsKeyboardFocusWithin)
            Plot.Focus();
        Previous.IsEnabled = previous;
        Next.IsEnabled = next;
        Reset.IsEnabled = reset;
    }

    private static void Announce(TextBlock target, string name)
    {
        if (AutomationProperties.GetName(target) == name) return;
        AutomationProperties.SetName(target, name);
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(target)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    internal bool ClearSelection()
    {
        if (_minute is null || !Plot.Focusable) return false;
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
