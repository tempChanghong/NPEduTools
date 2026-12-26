using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void SnapshotReportViewport(Window window, Size size, string file)
    {
        // Native window bounds are constrained by the runner's virtual desktop.
        // Lay out the actual report tree at an exact viewport independent of it.
        var content = (FrameworkElement)window.Content;
        double width = content.Width, height = content.Height;
        var host = new Grid { Width = size.Width, Height = size.Height, Background = window.Background };
        host.SetValue(TextElement.ForegroundProperty, window.Foreground);
        host.SetValue(TextElement.FontFamilyProperty, window.FontFamily);
        host.SetValue(TextElement.FontSizeProperty, window.FontSize);
        host.SetValue(TextElement.FontWeightProperty, window.FontWeight);
        host.SetValue(TextElement.FontStyleProperty, window.FontStyle);
        host.FlowDirection = window.FlowDirection;
        host.Language = window.Language;
        window.Content = null;
        window.UpdateLayout();
        try
        {
            Assert(VisualTreeHelper.GetParent(content) is null, "report content still attached to native window");
            content.Width = size.Width; content.Height = size.Height;
            host.Children.Add(content);
            host.Measure(size);
            host.Arrange(new Rect(new Point(), size));
            host.UpdateLayout();
            Assert(Math.Abs(content.ActualWidth - size.Width) < .01 &&
                Math.Abs(content.ActualHeight - size.Height) < .01,
                $"report content viewport mismatch: {content.ActualWidth}x{content.ActualHeight}, requested {size.Width}x{size.Height}");
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(host);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(_output, file));
            encoder.Save(stream);
        }
        finally { host.Children.Clear(); content.Width = width; content.Height = height; window.Content = content; window.UpdateLayout(); }
    }

    private static IEnumerable<DependencyObject> ReportVisuals(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in ReportVisuals(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static void RunStudyReportChecks()
    {
        var window = new StudyReportWindow { WindowState = WindowState.Normal, Width = 1920, Height = 1080,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = 5000, Top = 5000, Topmost = false, ShowActivated = false };
        var range = new SchoolNoiseWindow(new(2026, 10, 12, 19, 0, 0, TimeSpan.Zero), new(2026, 10, 12, 21, 30, 0, TimeSpan.Zero));
        var raw = new StudyReportChannel("dBFS", 8640, -35, -18, 8640, 390, 60,
            Enumerable.Range(0, 150).Where(i => i is < 70 or > 76).Select(i => new StudyReportPoint(i * 60, 60, -43 + Math.Sin(i / 8d) * 10, -18)).ToArray(), 8640);
        var estimated = new StudyReportChannel("estimated-dB(A)", 7800, 57, 78, 7800, 390, 60,
            Enumerable.Range(0, 130).Select(i => new StudyReportPoint(i * 60, 60, 54 + Math.Sin(i / 8d) * 10, 78)).ToArray(), 7800);
        var notes = new[] { "参考已失效或不可用；估算数据仅包含有效参考期间。", "中线以上时长包含高线以上时长。按采样时的阈值统计，未判定时段不计入达标时间。" };
        var data = new StudyReportData(range, 9000, 8640, .96, .03, 86400, 4, raw, estimated, true, notes);
        var state = new StudyReportState(Guid.NewGuid(), "fixture-version", true, "Report", 300, data);
        try
        {
            window.Apply(state, TimeSpan.Zero); window.UpdateLayout();
            Assert(window.IsVisible, "fresh report did not show");
            var overview = ReportVisuals(window).OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Assert(overview.Contains("提醒触发次数") && !overview.Any(t => t.Contains("已播放") || t.Contains("上传") || t.Contains("评分")),
                "report summary should show the trigger metric without playback, upload or scoring captions");
            Assert(window.Completion.Text == "本机报告 · 统计完成", "missing completion label");
            Assert(((TextBlock)window.FindName("Coverage")).Text == "96%", "coverage missing");
            Assert(((TextBlock)window.FindName("ReminderCount")).Text == "4", "discipline count missing");
            Assert(((TextBlock)window.FindName("RawValues")).Text == "-35.0 / -18.0", "raw mean/peak changed");
            Assert(((TextBlock)window.FindName("EstimatedValues")).Text == "57.0 / 78.0", "estimated mean/maximum changed");
            Assert(window.Trend.TrendTitle.Text.Contains("估算 dB(A)"), "trend unit missing");
            ContrastCycle(window, "report", (paper, ink) =>
            {
                Assert(InkColor(window.Background) == paper && InkColor(window.Trend.TrendTitle.Foreground) == ink &&
                    InkColor(window.SessionTime.Foreground) == ink && InkColor(window.OverviewTitle.Foreground) == ink,
                    $"Report palette mismatch: {window.Background}, {window.Trend.TrendTitle.Foreground}, {window.SessionTime.Foreground}, {window.OverviewTitle.Foreground}");
            });
            Assert(InkColor(window.OverviewTitle.Foreground) == Color.FromRgb(144, 229, 191), "Report projection palette not restored");
            Assert(((TextBlock)window.FindName("OverviewTitle")).Text.Contains("估算 dB(A)") &&
                ((TextBlock)window.FindName("PrimaryMean")).Text == "57.0" &&
                ((TextBlock)window.FindName("PrimaryMaximum")).Text == "78.0" &&
                ((TextBlock)window.FindName("MaximumCaption")).Text == "采样最大值", "primary statistics lose their acoustic estimate identity");
            var visuals = ReportVisuals(window).ToArray();
            var panel = (Border)window.FindName("StatisticsPanel");
            var statistics = (StackPanel)window.FindName("StatisticsContent");
            SnapshotReportViewport(window, new Size(1920, 1080), "study-report-detailed.png");
            Assert(!window.Details.IsVisible && window.ReportWarning.IsVisible && window.ReportWarning.Text.Contains("参考已失效") &&
                window.UnitCoverage.Text.Contains("86.67%") && window.HighMinutes.Text == "1" && window.HighSeconds.Text == "0",
                "primary screen missed estimated coverage, warning or high-threshold duration");
            var glowing = visuals.OfType<UIElement>().Where(v => v.Effect is not null).ToArray();
            Assert(glowing.Length == 2 && glowing.All(v => v == window.FindName("PrimaryMean") || v == window.FindName("PrimaryMaximum")), "report blurs surfaces outside the two clock-style numbers");
            Assert(!visuals.OfType<TextBlock>().Any(b => b.Text.Contains("摄像头画面") || b.Text.Contains("验证失败")), "private camera/verification data leaked into classroom report");
            SnapshotReportViewport(window, new Size(1280, 720), "study-report-1280.png");
            var trend = window.Trend;
            static string Threshold(ItemsControl list, string label) =>
                list.Items.Cast<StudyReportWindow.ThresholdRow>().Single(r => r.Label == label).Value;
            void ReportKey(UIElement element, Key key)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, key)
                    { RoutedEvent = key == Key.Escape ? Keyboard.PreviewKeyDownEvent : Keyboard.KeyDownEvent };
                element.RaiseEvent(args);
                Assert(args.Handled, $"report ignored {key}");
            }
            SizeFixtureWindow(window, new Size(1280, 720));
            CheckButtonCenters(window, window.CloseReport, trend.Next, trend.Previous);
            Assert(trend.Switch.IsVisible && trend.Estimate.IsChecked == true && window.EstimatedActive.Visibility == Visibility.Visible &&
                window.RawActive.Visibility == Visibility.Collapsed, "valid reference was not selectable");
            Assert(window.Body.ScrollableHeight < 1, $"standard 720p report hid notes by {window.Body.ScrollableHeight} DIP");
            Assert(trend.TimeTicks.Children.OfType<TextBlock>().Select(t => t.Text).SequenceEqual(["19:30", "20:00", "20:30", "21:00"]) &&
                new FrameworkElement[] { trend.Raw, trend.Estimate, trend.Next, trend.Previous, trend.Reset, window.DetailsToggle }
                .All(b => b.ActualHeight >= 48 && b.ActualWidth >= 48), "timeline labels or touch targets too small");
            var switchTop = trend.Switch.TranslatePoint(new(), window);
            ReportKey(trend.Plot, Key.Home);
            CheckButtonCenters(window, trend.Reset);
            Assert(trend.Readout.Text.StartsWith("19:00:00") && trend.Detail.Text.Contains("54.0") && trend.SelectedPoint.IsVisible, "wrong first minute");
            for (int i = 0; i < 70; i++) ReportKey(trend.Plot, Key.Right);
            Assert(trend.Readout.Text.Contains("20:10:00") && trend.Marker.IsVisible, "keyboard did not reach minute 70");
            trend.Raw.IsChecked = true;
            window.UpdateLayout();
            Assert(window.UnitCoverage.Visibility == Visibility.Collapsed && window.ReportWarning.IsVisible && window.PrimaryMean.Text == "-35.0" && window.MaximumCaption.Text == "数字信号峰值" &&
                trend.Readout.Text.Contains("20:10:00") && trend.Detail.Text.Contains("可切到估算 dB(A)") &&
                System.Windows.Automation.AutomationProperties.GetName(trend.Readout) == $"{trend.MinuteHeading.Text}，{trend.Detail.Text}" && !trend.SelectedPoint.IsVisible &&
                trend.TrendTitle.Text.EndsWith("dBFS"), "changing units filled a gap, moved the minute or kept estimated statistics");
            Snapshot(window, "study-report-gap.png");
            double chartHeight = trend.Chart.ActualHeight;
            Press(window.DetailsToggle);
            window.UpdateLayout();
            Assert(window.RawActive.IsVisible && !window.EstimatedActive.IsVisible && window.Details.IsVisible &&
                window.Notes.IsVisible && trend.Chart.ActualHeight == chartHeight, "details dropped the unit, notes or chart height");
            Assert(statistics.DesiredSize.Height <= panel.ActualHeight - 2, $"statistics overflow right panel: desired {statistics.DesiredSize.Height:0.0}, actual {statistics.ActualHeight:0.0}, available {panel.ActualHeight - 2:0.0}");
            Snapshot(window, "study-report-expanded.png");
            Assert(window.Body.VerticalOffset > 0 && switchTop == trend.Switch.TranslatePoint(new(), window),
                "unit switch scrolled away with the chart");
            trend.Estimate.IsChecked = true;
            window.UpdateLayout();
            Assert(window.EstimatedActive.IsVisible && !window.RawActive.IsVisible && trend.SelectedPoint.IsVisible &&
                trend.Readout.Text.Contains("20:10:00") && window.Details.IsVisible, "details changed the selected minute or lost its unit");
            trend.Raw.IsChecked = true;
            window.UpdateLayout();
            Checks.Add("Pinned unit switch, aligned time labels and 48 DIP targets, no point on a missing minute");
            ReportKey(window.DetailsToggle, Key.Escape);
            window.UpdateLayout();
            Assert(!window.Details.IsVisible && window.IsVisible && trend.Marker.IsVisible && trend.Readout.Text.Contains("20:10:00"),
                "Esc lost the selected report minute on leaving details");
            ReportKey(trend.Plot, Key.End);
            Assert(trend.Readout.Text.Contains("21:29:00") && trend.Detail.Text.Contains("峰值 -18.0"), "last raw minute missing");
            Press(trend.Previous);
            Assert(trend.Readout.Text.Contains("21:28:00"), "previous minute button ignored");
            window.Apply(state with { Data = data with { DisciplineReminders = 5 } }, TimeSpan.Zero);
            Assert(trend.Raw.IsChecked == true && trend.Readout.Text.Contains("21:28:00") && window.ReminderCount.Text == "5",
                "same-session correction lost the channel or minute selection");
            SizeFixtureWindow(window, new Size(1280, 680));
            Assert(window.Body.ScrollableHeight < 1, $"short report scrolls by {window.Body.ScrollableHeight} DIP");
            Snapshot(window, "study-report-short.png");
            SizeFixtureWindow(window, new Size(540, 840));

            CheckButtonCenters(window, window.CloseReport, trend.Previous, trend.Next);
            var headerTop = window.CloseReport.TranslatePoint(new(), window);
            Assert(trend.TimeTicks.Children.Count <= 1 && trend.Switch.TranslatePoint(new Point(), window).Y >=
                window.SessionTime.TranslatePoint(new Point(0, window.SessionTime.ActualHeight), window).Y,
                "compact time ticks crowded the axis or unit switch overlaps session time");
            Snapshot(window, "study-report-compact.png");
            Press(window.DetailsToggle);
            window.UpdateLayout();
            Assert(Grid.GetRow(window.EstimatePanel) == 1 && window.Body.ScrollableHeight > 0, "narrow report did not reflow");
            window.Body.ScrollToEnd();
            window.UpdateLayout();
            Assert(headerTop == window.CloseReport.TranslatePoint(new(), window) && window.Body.VerticalOffset > 0,
                "scrolling hid the close button or countdown");
            Snapshot(window, "study-report-compact-end.png");
            Press(window.DetailsToggle);
            ReportKey(trend.Plot, Key.Escape);
            Assert(window.IsVisible && !trend.Marker.IsVisible, "Esc closed the window before clearing minute selection");
            Press(trend.Next);
            Press(window.DetailsToggle);
            window.Apply(state with { Version = "fresh-display" }, TimeSpan.Zero);
            window.UpdateLayout();
            Assert(!window.Details.IsVisible && !trend.Marker.IsVisible && trend.Estimate.IsChecked == true && window.Body.VerticalOffset == 0,
                "new report inherited a selection or scroll offset");
            SizeFixtureWindow(window, new Size(1280, 720));
            window.Apply(state, TimeSpan.Zero);
            CheckReportMinuteGaps(window, state);
            CheckReportSampling(window, state);
            window.Apply(state, TimeSpan.Zero);
            Checks.Add("Shared minute chart: raw gaps, estimates, Home/End, step controls, same-session updates, reset and 540 DIP stacked scrolling under fixed close/countdown");
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var chart = window.Trend.Chart; var first = chart.Children[^1];
            for (int i = 0; i < 200; i++) window.Apply(state with { RemainingSeconds = 299 }, TimeSpan.Zero);
            Assert(ReferenceEquals(first, chart.Children[^1]), "unchanged report rebuilds chart every poll");
            var corrected = data with { Mode = "Manual", ClockSource = "Windows", Raw = raw with { EnergyMean = -30, HighSeconds = 90 },
                Estimated = estimated with { EnergyMean = 60, Maximum = 80, Trend = [new(0, 60, 60, 80)] } };
            window.Apply(state with { Data = corrected }, TimeSpan.Zero);
            Assert(((TextBlock)window.FindName("PrimaryMean")).Text == "60.0" &&
                ((TextBlock)window.FindName("PrimaryMaximum")).Text == "80.0" &&
                ((TextBlock)window.FindName("RawValues")).Text.StartsWith("-30.0") &&
                Threshold(window.RawThresholds, "高线以上") == "1 分 30 秒" &&
                ((TextBlock)window.FindName("SessionTime")).Text.Contains("手动自习"), "report correction with unchanged frame/sample counters did not refresh actual content");
            Assert(!ReferenceEquals(first, chart.Children[^1]), "changed trend retained the old graph");
            var correctedChart = chart.Children[^1];
            var equivalent = corrected with { Raw = corrected.Raw with { Trend = corrected.Raw.Trend.ToArray() },
                Estimated = corrected.Estimated! with { Trend = corrected.Estimated!.Trend.ToArray() }, Notes = corrected.Notes.ToArray() };
            window.Apply(state with { Data = equivalent }, TimeSpan.Zero);
            Assert(ReferenceEquals(correctedChart, chart.Children[^1]), "equivalent deserialized report rebuilt its chart");
            window.Apply(state, TimeSpan.Zero);
            Checks.Add("Actual report correction: mean/peak, trend, thresholds and session metadata refresh despite identical frame/sample counts; equivalent new collections do not redraw");
            var fractional = data with { SampledSeconds = 239.8, Coverage = 239.8 / data.ExpectedSeconds,
                Raw = raw with { SampledSeconds = 239.8, ThresholdSampledSeconds = 239.8, MediumThresholdSampledSeconds = 239.8,
                    MediumSeconds = 179.8, HighSeconds = 119.8, Trend = [] },
                Estimated = estimated with { SampledSeconds = 239.8, ThresholdSampledSeconds = 239.8, MediumThresholdSampledSeconds = 239.8,
                    MediumSeconds = 179.8, HighSeconds = 119.8, Trend = [] } };
            window.Apply(state with { Data = fractional }, TimeSpan.Zero);
            Assert(window.Sampled.Text == "3 分 59.8 秒", "sampled time lost its fractional second");
            foreach (var list in new[] { window.RawThresholds, window.EstimatedThresholds })
            {
                Assert(Threshold(list, "高线以上") == "2 分 0 秒" && Threshold(list, "中线以上") == "3 分 0 秒" &&
                    Threshold(list, "阈值有效采样") == "4 分 0 秒",
                    "threshold durations rounded seconds independently of their minute component");
            }
            window.Apply(state, TimeSpan.Zero);
            Checks.Add("Report duration carry: fractional sampled time and both raw/estimated threshold durations render whole-minute boundaries without a 60-second component; report data is unchanged");
            // UI monotonic deadline also closes if the pipe disconnects just before expiry.
            typeof(StudyReportWindow).GetField("_received", flags)!.SetValue(window, Stopwatch.GetTimestamp() - 301L * Stopwatch.Frequency);
            typeof(StudyReportWindow).GetMethod("Countdown", flags)!.Invoke(window, null);
            Assert(!window.IsVisible, "expired report did not close locally");
            state = state with { InstanceId = Guid.NewGuid(), Data = data with { Estimated = null } };
            window.Apply(state, TimeSpan.Zero); Assert(window.Trend.TrendTitle.Text.EndsWith("dBFS"), "raw fallback is mislabeled acoustic");
            Assert(((TextBlock)window.FindName("OverviewTitle")).Text.EndsWith("dBFS") &&
                ((TextBlock)window.FindName("PrimaryMean")).Text == "-35.0" &&
                ((TextBlock)window.FindName("MaximumCaption")).Text == "数字信号峰值", "primary raw fallback is mislabeled acoustic");
            window.UpdateLayout(); SnapshotReportViewport(window, new Size(1920, 1080), "study-report-dbfs.png");
            var close = ReportVisuals(window).OfType<Button>().Single(b => Equals(b.Content, "关闭报告")); close.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(!window.IsVisible, "manual close failed"); window.Apply(state, TimeSpan.Zero); Assert(!window.IsVisible, "polling reopened dismissed report");
            var nextManual = state with { Version = "next-manual-session", Data = state.Data! with { Mode = "Manual", ClockSource = "Windows" } };
            window.Apply(nextManual, TimeSpan.Zero);
            Assert(window.IsVisible, "closing a report suppressed another manual session from the same Host instance");
            close.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            window.Apply(nextManual, TimeSpan.Zero);
            Assert(!window.IsVisible, "fresh polling reopened the dismissed next session");
            Checks.Add("Report dismissal is session-specific: the same Host instance can present a new manual version, while polling never reopens that session after closing");
            state = state with { InstanceId = Guid.NewGuid(), Data = data with { Complete = false, SampledSeconds = 0, Coverage = 0,
                Frames = 0, ClippedPercent = 0, DisciplineReminders = 0, Estimated = null,
                Notes = ["未取得有效采样；没有数据不代表安静。", "采集覆盖不足；空白时段未记作安静。"],
                Raw = raw with { SampledSeconds = 0, EnergyMean = null, Maximum = null,
                    ThresholdSampledSeconds = 0, MediumThresholdSampledSeconds = 0, MediumSeconds = 0, HighSeconds = 0, Trend = [] } } };
            window.Apply(state, TimeSpan.Zero); Assert(((TextBlock)window.FindName("RawValues")).Text == "— / —", "no data displayed fake zero");
            Assert(window.Notes.Text == "" && window.ReportWarning.Text == "未取得有效采样" &&
                window.RawQuality.Visibility == Visibility.Collapsed && window.EstimatedQuality.Visibility == Visibility.Collapsed,
                "legacy empty report repeated the missing sample warning or showed quality figures");
            Assert(window.Completion.Text == "本机报告 · 统计未完成", "incomplete statistics appeared final or promised an update");
            Assert(((TextBlock)window.FindName("PrimaryMean")).Text == "—", "primary no-data value displayed fake zero");
            Assert(window.HighCaption.Text == "高线未判定" && window.Coverage.Text == "—" && window.Sampled.Text == "—" && window.ReminderCount.Text == "0" &&
                !trend.Inspector.IsVisible && !trend.Switch.IsVisible && trend.Empty.IsVisible, "empty report showed zero samples or stale controls");
            SnapshotReportViewport(window, new Size(1920, 1080), "study-report-no-data.png");
            window.Apply(state with { Available = false }, TimeSpan.Zero); Assert(!window.IsVisible, "withdrawn report remains visible");
            var lateStart = range.Start.AddHours(4).AddMinutes(59).AddSeconds(15);
            var shortSession = state with
            {
                Version = "short-manual",
                Data = data with
                {
                    Window = new(lateStart, lateStart.AddSeconds(75)), Mode = "Manual", ClockSource = "Windows",
                    ExpectedSeconds = 75, SampledSeconds = 75, Coverage = 1, Estimated = null,
                    Raw = raw with { SampledSeconds = 75, MediumThresholdSampledSeconds = 1, ThresholdSampledSeconds = 75,
                        MediumSeconds = 0, HighSeconds = 0, Trend = [new(0, 60, -42, -30), new(60, 15, -38, -23)] }
                }
            };
            window.Apply(shortSession, TimeSpan.Zero);
            window.UpdateLayout();
            Assert(trend.Start.Text == "23:59:15" && trend.End.Text == "次日 00:00:30" && !trend.Switch.IsVisible && Threshold(window.RawThresholds, "中线以上").Contains("判定采样 1 秒") &&
                Threshold(window.RawThresholds, "高线以上").Contains("判定采样 1 分 15 秒"), $"overnight or distinct threshold coverage was lost: {trend.End.Text}");
            Assert(window.HighSeconds.Text == "0" && window.HighCaption.Text == "高线以上时长",
                "zero high threshold duration was mislabeled as unclassified");
            trend.InspectAt(trend.Chart.ActualWidth * .72);
            Assert(trend.Readout.Text.StartsWith("23:59:15–次日 00:00:15") && trend.Detail.Text.Contains("-42.0"),
                "short final minute was stretched to half of the time axis");
            trend.InspectAt(trend.Chart.ActualWidth);
            Assert(trend.Readout.Text.StartsWith("次日 00:00:15–00:00:30") && trend.Detail.Text.Contains("15 秒"),
                "last partial minute used a full minute or crossed the end");
            ReportKey(window.CloseReport, Key.Escape);
            Assert(window.IsVisible && !trend.Marker.IsVisible, "changing focus lost two-step Escape");
            ReportKey(window.CloseReport, Key.Escape);
            Assert(!window.IsVisible, "Escape did not dismiss report");
            Checks.Add("Overnight manual report: exact final partial minute, independent threshold sample lengths, two-step Esc after focus change");
            Checks.Add("Detailed report: clock-style overview, independent raw/estimated statistics, complete-period trend, unit labels and primary-channel fallback, no private data, panel fit and exact offscreen 1920x1080/1280x720 content viewports, bounded redraw, local monotonic expiry, close and no-data behavior; no sensors/audio/Host startup");
        }
        finally { window.Shutdown(); }
        RunStudyReportRecoveryCheck(data);
    }
    private static void CheckReportMinuteGaps(StudyReportWindow window, StudyReportState state)
    {
        var trend = window.Trend;
        var start = state.Data!.Window.Start;
        var raw = new StudyReportChannel("dBFS", 120, -42, -30, 0, 0, 0,
            [new(0, 60, -42, -30), new(60, 30, -43, -32), new(180, 30, null, null)]);
        var estimate = new StudyReportChannel("estimated-dB(A)", 60, 55, 68, 0, 0, 0, [new(0, 60, 55, 68)]);
        var data = state.Data with { Window = new(start, start.AddMinutes(4)), Raw = raw, Estimated = estimate,
            ExpectedSeconds = 240, SampledSeconds = 120, Coverage = .5, Notes = [] };
        void Show(StudyReportData report)
        {
            window.Apply(state with { Version = "minute-gaps", Data = report }, TimeSpan.Zero);
            window.UpdateLayout();
        }
        void CheckGap(string expected)
        {
            window.UpdateLayout();
            Assert(trend.Marker.IsVisible && !trend.SelectedPoint.IsVisible && trend.Detail.Text == expected &&
                System.Windows.Automation.AutomationProperties.GetName(trend.Readout) == $"{trend.MinuteHeading.Text}，{expected}",
                $"missing or misleading report gap: {trend.Readout.Text} / {trend.Detail.Text}");
        }
        Show(data);
        Press(trend.Next);
        Press(trend.Next);
        CheckGap("本分钟没有估算值，可切到 dBFS 查看原始电平");
        Assert(window.UnitCoverage.Text.Contains("1 分钟"), "projected estimated duration lost");
        Snapshot(window, "study-report-estimate-gap.png");
        trend.Raw.IsChecked = true;
        Assert(trend.Readout.Text.StartsWith("19:01:00") && trend.Detail.Text.Contains("采样 30 秒"), "lost alternate minute");
        trend.Estimate.IsChecked = true;
        Press(trend.Next);
        CheckGap("本分钟没有采样数据");
        Press(trend.Next);
        CheckGap("本分钟没有估算值");
        trend.Raw.IsChecked = true;
        CheckGap("已采样 30 秒 / 60 秒，暂无均值");
        Show(data with { Estimated = estimate with { Trend = [] } });
        trend.Estimate.IsChecked = true;
        window.UpdateLayout();
        Assert(trend.Empty.IsVisible && trend.Empty.Text == "暂无分钟数据" && !trend.Inspector.IsVisible && !trend.Plot.Focusable &&
            System.Windows.Automation.AutomationProperties.GetName(trend.Empty).Contains(trend.Empty.Text), "missing trend treated as a sampled gap");
        trend.Raw.IsChecked = true;
        CheckGap("已采样 30 秒 / 60 秒，暂无均值");
        Press(trend.Previous);
        CheckGap("本分钟没有原始电平");
        Show(data with { Estimated = null, Raw = raw with { Trend = [new(0, 60, null, -32), new(60, 60, null, null)], EnergyMean = null } });
        CheckGap("本分钟没有采样数据");
        Press(trend.Previous);
        CheckGap("已采样 60 秒 / 60 秒，暂无均值");
        Press(trend.Previous);
        CheckGap("已采样 60 秒 / 60 秒，暂无均值　峰值 -32.0");
        Assert(!window.ReportWarning.IsVisible && !trend.Switch.IsVisible && trend.Plot.Focusable &&
            trend.Plot.ActualHeight >= 48 && trend.Chart.Children.Count == 0,
            "unplottable minutes lost inspection or drew a false mean");
        SnapshotReportViewport(window, new Size(540, 840), "study-report-no-means-compact.png");
        Show(data with { Raw = raw with { Trend = [] }, Estimated = estimate with { Trend = [] } });
        Assert(trend.Empty.IsVisible && !trend.Inspector.IsVisible && trend.Detail.Text == "" && !trend.Marker.IsVisible &&
            !trend.Previous.IsEnabled && !trend.Next.IsEnabled && !trend.Reset.IsEnabled && !trend.SparseLegend.IsVisible,
            "summary-only correction retained a minute");
        Checks.Add("Projected report: gaps, missing detail, no mean, peak-only minutes and accessible readout across unit changes");
    }

    private static void RunStudyReportRecoveryCheck(StudyReportData data)
    {
        var clock = new StudyUiClock(); var source = StudyFixture();
        var statistics = new StudySessionReport(source.Execution!.SessionId!.Value, true, data.ExpectedSeconds, 0,
            data.Frames, data.DisciplineReminders, data.Raw, data.Estimated, null);
        var service = new NPEduTools.Host.StudyReportService(() => ("isolated-report", true, source), () => statistics, clock, false);
        var window = new StudyReportWindow { WindowState = WindowState.Normal, Width = 1280, Height = 720,
            Left = 5000, Top = 5000, Topmost = false };
        try
        {
            service.Snapshot();
            source = source with { Phase = "Outside", Window = null, SchoolNow = source.Window!.End, Execution = null };
            service.Snapshot(); clock.Ms = 30000;
            var report = service.Snapshot(); window.Apply(report, TimeSpan.Zero);
            Assert(window.IsVisible && report.Available, "actual Host report fixture did not present");
            var ended = source;
            void LoseClock()
            {
                source = ended with { Phase = "Blocked", ClockReady = false, SchoolNow = null, Reason = "SCHOOL_CLOCK_UNAVAILABLE" };
                var unavailable = service.Snapshot(); window.Apply(unavailable, TimeSpan.Zero);
                Assert(!window.IsVisible && unavailable.Data is null, "unknown clock kept a report visible");
            }
            window.WindowState = WindowState.Minimized;
            LoseClock(); clock.Ms = 50000; source = ended;
            var resumed = service.Snapshot(); window.Apply(resumed, TimeSpan.Zero);
            Assert(window.IsVisible && window.WindowState == WindowState.Maximized && resumed.InstanceId == report.InstanceId && resumed.RemainingSeconds == 255 &&
                ((TextBlock)window.FindName("RawValues")).Text == "-35.0 / -18.0", "temporary clock loss erased the report or renewed its deadline");
            var close = ReportVisuals(window).OfType<Button>().Single(b => Equals(b.Content, "关闭报告"));
            close.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            LoseClock(); clock.Ms = 60000; source = ended; window.Apply(service.Snapshot(), TimeSpan.Zero);
            Assert(!window.IsVisible, "recovery reopened a report the user had dismissed");
            LoseClock(); clock.Ms = 305000; source = ended;
            var expired = service.Snapshot(); window.Apply(expired, TimeSpan.Zero);
            Assert(!window.IsVisible && expired.State == "Expired" && expired.Data is null, "outage extended the original report deadline");
            Checks.Add("Actual Host/report WPF: transient school-clock loss hides without erasing the finished report; same-identity recovery preserves values and remaining deadline, user dismissal and expiry remain authoritative; no sensors");
        }
        finally { window.Shutdown(); service.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }
}
