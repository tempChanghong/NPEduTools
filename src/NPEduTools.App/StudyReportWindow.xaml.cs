using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Threading;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class StudyReportWindow : Window
{
    private (Guid InstanceId, string? Version, SchoolNoiseWindow? Window)? _current, _dismissed;
    private StudyReportData? _data;
    private long _received;
    private double _remaining;
    private bool _shutdown;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    public StudyReportWindow()
    {
        InitializeComponent();
        Trend.DockSwitch(UnitSlot);
        Trend.Switch.Background = (System.Windows.Media.Brush)ReportRoot.FindResource("TeacherHoverBrush");
        Trend.ChannelChanged += ShowOverview;
        Closing += (_, e) => { if (_shutdown) return; e.Cancel = true; _dismissed = _current; HideDisplay(); };
        _timer.Tick += (_, _) => Countdown();
    }
    public void Apply(StudyReportState state, TimeSpan roundTrip)
    {
        // Manual reports reuse the Host instance; the version identifies each session.
        var previous = _current;
        _current = (state.InstanceId, state.Version, state.Data?.Window);
        bool newSession = _current != previous;
        _received = Stopwatch.GetTimestamp();
        _remaining = Math.Max(0, state.RemainingSeconds - Math.Max(0, roundTrip.TotalSeconds));
        if (state.Data is not { } d) { HideDisplay(); return; }
        Completion.Text = d.Complete ? "本机报告 · 统计完成" : "本机报告 · 统计未完成";
        if (newSession || _data is null || !SameData(_data, d))
        {
            _data = d;
            if (newSession)
            {
                SetDetails(false);
                Body.ScrollToTop();
            }
            string mode = d.Mode switch { "Manual" => "手动自习", "Exam" => "考试模式", _ => "学校定时自习" };
            SessionTime.Text = $"{mode} · {StudyWorkspaceReport.ReportPeriod(d.Window)} · {d.ClockSource} 时间";
            Coverage.Text = d.SampledSeconds > 0 ? StudyWorkspaceReport.Percent(d.Coverage * 100) : "—";
            Sampled.Text = d.SampledSeconds > 0 ? StudyWorkspaceReport.SamplingTime(d.SampledSeconds, d.ExpectedSeconds) : "—";
            ReminderCount.Text = d.DisciplineReminders.ToString(CultureInfo.InvariantCulture);
            RawValues.Text = Values(d.Raw);
            RawThresholds.ItemsSource = Thresholds(d.Raw);
            RawQuality.Visibility = d.SampledSeconds > 0 ? Visibility.Visible : Visibility.Collapsed;
            RawQuality.Text = d.SampledSeconds > 0 ? $"削波时间占比 {d.ClippedPercent:0.00}% · {d.Frames:N0} 帧统计" : "";
            EstimatedValues.Text = d.Estimated is { SampledSeconds: > 0 } a ? Values(a) : "— / —";
            EstimatedThresholds.ItemsSource = d.Estimated is { SampledSeconds: > 0 } estimated
                ? Thresholds(estimated) : [new ThresholdRow("判定数据", "没有有效外部参考数据")];
            EstimatedQuality.Text = d.Estimated is { SampledSeconds: > 0 } ea && d.ExpectedSeconds > 0
                ? $"有效估算覆盖 {StudyWorkspaceReport.Percent(100 * ea.SampledSeconds / d.ExpectedSeconds)}" : "";
            EstimatedQuality.Visibility = EstimatedQuality.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Notes.Text = StudyWorkspaceReport.DetailNotes(d);
            Notes.Visibility = Notes.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            // Keep important Host notices visible even with the technical breakdown folded.
            var warnings = new List<string>();
            if (d.SampledSeconds <= 0) warnings.Add("未取得有效采样");
            else if (d.Raw.EnergyMean is <= -100) warnings.Add("输入接近静音，请检查麦克风");
            if (d.Notes.Any(n => n.Contains("参考已失效"))) warnings.Add("参考已失效或不可用");
            if (d.SampledSeconds > 0 && d.Notes.Any(n => n.Contains("采集覆盖不足"))) warnings.Add("采集覆盖不足");
            ReportWarning.Text = string.Join(" · ", warnings);
            ReportWarning.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Trend.Present(d, newSession);
        }
        Countdown();
        if (state.Available && _remaining > 0 && _dismissed != _current)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Maximized;
            if (!IsVisible) Show();
            _timer.Start();
        }
        else HideDisplay();
    }
    private static bool SameData(StudyReportData a, StudyReportData b) =>
        a.Window == b.Window && a.ExpectedSeconds == b.ExpectedSeconds && a.SampledSeconds == b.SampledSeconds &&
        a.Coverage == b.Coverage && a.ClippedPercent == b.ClippedPercent && a.Frames == b.Frames &&
        a.DisciplineReminders == b.DisciplineReminders && a.Complete == b.Complete && a.Mode == b.Mode &&
        a.ClockSource == b.ClockSource && a.Notes.SequenceEqual(b.Notes) && SameChannel(a.Raw, b.Raw) && SameChannel(a.Estimated, b.Estimated);
    private static bool SameChannel(StudyReportChannel? a, StudyReportChannel? b) => ReferenceEquals(a, b) ||
        a is not null && b is not null && a.Unit == b.Unit && a.SampledSeconds == b.SampledSeconds &&
        a.EnergyMean == b.EnergyMean && a.Maximum == b.Maximum && a.ThresholdSampledSeconds == b.ThresholdSampledSeconds &&
        a.MediumThresholdSampledSeconds == b.MediumThresholdSampledSeconds && a.MediumSeconds == b.MediumSeconds &&
        a.HighSeconds == b.HighSeconds && (a.Trend ?? []).SequenceEqual(b.Trend ?? []);
    private static string Number(double? value) => value is { } v && double.IsFinite(v) ? v.ToString("0.0", CultureInfo.InvariantCulture) : "—";
    private static string Values(StudyReportChannel c) => c.SampledSeconds <= 0 ? "— / —" : $"{Number(c.EnergyMean)} / {Number(c.Maximum)}";
    private static string Duration(double seconds)
    {
        if (seconds is > 0 and < .1) return "不足 0.1 秒";
        if (seconds < 59.95) return $"{seconds:0.#} 秒";
        long wholeSeconds = (long)Math.Round(seconds);
        return $"{wholeSeconds / 60} 分 {wholeSeconds % 60} 秒";
    }
    internal sealed record ThresholdRow(string Label, string Value);

    private static ThresholdRow[] Thresholds(StudyReportChannel c)
    {
        if (c.SampledSeconds <= 0 || c.ThresholdSampledSeconds <= 0 && c.MediumThresholdSampledSeconds <= 0)
            return [new("判定数据", "本单位没有有效阈值判定数据")];

        bool separate = c.MediumThresholdSampledSeconds > 0 && c.MediumThresholdSampledSeconds != c.ThresholdSampledSeconds;
        string Value(double seconds, double sampled) => sampled <= 0 ? "未判定"
            : separate ? $"{Duration(seconds)}（判定采样 {Duration(sampled)}）" : Duration(seconds);
        ThresholdRow high = new("高线以上", Value(c.HighSeconds, c.ThresholdSampledSeconds));
        ThresholdRow medium = new("中线以上", Value(c.MediumSeconds, c.MediumThresholdSampledSeconds));
        return separate ? [high, medium] : [high, medium, new("阈值有效采样", Duration(c.ThresholdSampledSeconds))];
    }
    private void Countdown()
    {
        double seconds = Math.Max(0, _remaining - Stopwatch.GetElapsedTime(_received).TotalSeconds);
        Remaining.Text = $"{(int)Math.Ceiling(seconds) / 60:00}:{(int)Math.Ceiling(seconds) % 60:00}";
        if (seconds <= 0) HideDisplay();
    }
    private void ShowOverview(StudyReportChannel channel, bool estimated)
    {
        RawActive.Visibility = !estimated && channel.SampledSeconds > 0 ? Visibility.Visible : Visibility.Collapsed;
        EstimatedActive.Visibility = estimated ? Visibility.Visible : Visibility.Collapsed;
        StatisticsPanel.SetResourceReference(Border.BorderBrushProperty, RawActive.Visibility == Visibility.Visible ? "TeacherAccentBrush" : "TeacherLineBrush");
        EstimatePanel.SetResourceReference(Border.BorderBrushProperty, estimated ? "TeacherAccentBrush" : "TeacherLineBrush");
        UnitCoverage.Text = estimated && _data is { ExpectedSeconds: > 0 } d
            ? $"有效估算覆盖 {StudyWorkspaceReport.Percent(100 * channel.SampledSeconds / d.ExpectedSeconds)}（{StudyWorkspaceReport.SamplingTime(channel.SampledSeconds, d.ExpectedSeconds)}）" : "";
        UnitCoverage.Visibility = UnitCoverage.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        bool classified = channel.SampledSeconds > 0 && channel.ThresholdSampledSeconds > 0;
        HighCaption.Text = classified ? "高线以上时长" : "高线未判定";
        var duration = classified ? Duration(channel.HighSeconds) : "无有效判定数据";
        System.Windows.Automation.AutomationProperties.SetName(HighDuration, $"高线以上时长，{duration}");
        bool minutes = classified && channel.HighSeconds >= 59.95;
        long whole = minutes ? (long)Math.Round(channel.HighSeconds) : 0;
        HighMinutes.Text = minutes ? (whole / 60).ToString() : "";
        MinutesUnit.Text = minutes ? " 分 " : "";
        HighSeconds.Text = !classified ? "—" : minutes ? (whole % 60).ToString() :
            channel.HighSeconds is > 0 and < .1 ? "<0.1" : channel.HighSeconds.ToString("0.#");
        SecondsUnit.Text = classified ? " 秒" : "";
        OverviewTitle.Text = estimated ? "噪音概况 · 估算 dB(A)" : "噪音概况 · dBFS";
        PrimaryMean.Text = channel.SampledSeconds > 0 ? Number(channel.EnergyMean) : "—";
        PrimaryMaximum.Text = channel.SampledSeconds > 0 ? Number(channel.Maximum) : "—";
        MaximumCaption.Text = estimated ? "采样最大值" : "数字信号峰值";
    }

    private void ReportResized(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width, height = e.NewSize.Height;
        bool stack = width < 1020, small = width < 720;
        double scale = Math.Clamp(Math.Min(width / 1280, height / 720), .92, 1.4);
        Page.Margin = small ? new Thickness(14, 10, 14, 10) : new Thickness(28, 16, 28, 16);
        TextElement.SetFontSize(ReportRoot, Math.Round(16 * scale));
        Heading.FontSize = small ? 23 : 32 * scale;
        Remaining.FontSize = small ? 22 : 30 * scale;
        Grid.SetRowSpan(Commands, small ? 1 : 2);
        Grid.SetColumnSpan(SessionTime, small ? 3 : 1);
        bool separateSwitch = width < 970;
        Grid.SetRow(UnitSlot, separateSwitch ? 2 : 0);
        Grid.SetRowSpan(UnitSlot, separateSwitch ? 1 : 2);
        Grid.SetColumn(UnitSlot, separateSwitch ? 0 : 1);
        Grid.SetColumnSpan(UnitSlot, separateSwitch ? 3 : 1);
        UnitSlot.Margin = separateSwitch ? new Thickness(0, 6, 0, 0) : new Thickness(10, 0, 32, 0);
        Completion.FontSize = small ? 13 : Math.Round(15 * scale);
        Grid.SetColumn(EstimatePanel, stack ? 0 : 1);
        Grid.SetRow(EstimatePanel, stack ? 1 : 0);
        Grid.SetColumnSpan(EstimatePanel, stack ? 2 : 1);
        Grid.SetColumnSpan(StatisticsPanel, stack ? 2 : 1);
        EstimatePanel.Margin = stack ? new Thickness(0, 12, 0, 0) : new Thickness(12, 0, 0, 0);
        double number = Math.Min(80 * scale, width * .078);
        PrimaryMean.FontSize = PrimaryMaximum.FontSize = HighDuration.FontSize = number;
        SecondsUnit.FontSize = MinutesUnit.FontSize = Math.Max(16, number * .34);
        TextElement.SetFontSize(HeroMetrics, 18 * scale);
        RawValues.FontSize = EstimatedValues.FontSize = 36 * scale;
        RawTitle.FontSize = EstimatedTitle.FontSize = OverviewTitle.FontSize = Trend.TrendTitle.FontSize = 20 * scale;
        Coverage.FontSize = Sampled.FontSize = ReminderCount.FontSize = 19 * scale;
        Trend.Chart.Height = Math.Clamp(height - (490 * scale + 70), 118, 400);
    }

    private void ToggleDetails(object sender, RoutedEventArgs e) => SetDetails(!Details.IsVisible);

    private void SetDetails(bool open)
    {
        Details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DetailsToggle.Content = open ? "收起统计  ︿" : "详细统计  ﹀";
        System.Windows.Automation.AutomationProperties.SetName(DetailsToggle, open ? "收起详细统计" : "展开详细统计");
        if (!IsVisible) return;
        Body.UpdateLayout();
        if (open)
        {
            double y = DetailsToggle.TranslatePoint(new Point(), Body).Y;
            Body.ScrollToVerticalOffset(Body.VerticalOffset + y);
        }
        else Body.ScrollToTop();
    }

    private void ReportKeys(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (Details.IsVisible) { SetDetails(false); DetailsToggle.Focus(); }
        else if (!Trend.ClearSelection()) CloseReportClicked(sender, e);
    }

    private void CloseReportClicked(object sender, RoutedEventArgs e) { _dismissed = _current; HideDisplay(); }
    public void HideDisplay() { _timer.Stop(); Hide(); }
    public void Shutdown() { _shutdown = true; _timer.Stop(); Close(); }
}
