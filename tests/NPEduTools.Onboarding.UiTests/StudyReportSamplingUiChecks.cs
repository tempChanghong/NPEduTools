using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void CheckReportSampling(StudyReportWindow window, StudyReportState original)
    {
        var trend = window.Trend;
        var start = original.Data!.Window.Start;
        StudyWorkspaceReport Show(DateTimeOffset from, double seconds, params StudyReportPoint[] points)
        {
            double sampled = points.Sum(p => p.SampledSeconds);
            var raw = new StudyReportChannel("dBFS", sampled, -45, -27, 0, 0, 0, points);
            var data = new StudyReportData(new(from, from.AddSeconds(seconds)), seconds, sampled, sampled / seconds,
                0, 100, 0, raw, null, true, [], "Manual", "Windows");
            var state = original with { Version = Guid.NewGuid().ToString(), Data = data };
            window.Apply(state, TimeSpan.Zero);
            window.UpdateLayout();
            return StudyWorkspaceReport.FromResponse("手动自习", new HostResponse(1, Guid.NewGuid(), "Succeeded", null, "", StudyReport: state));
        }
        Rectangle[] Marks() => trend.Chart.Children.OfType<Rectangle>().ToArray();
        void Save(string name) => SnapshotReportViewport(window, new Size(1280, 720), name + ".png");

        Show(start, 200, new(0, 60, -45, -27), new(60, .5, -45, -27), new(180, 20, -45, -27));
        var mark = Marks().Single();
        var lines = trend.Chart.Children.OfType<Line>().Where(l => l.StrokeThickness == 4).ToArray();
        Assert(trend.SparseLegend.IsVisible && mark.OpacityMask != null && trend.SparseKey.OpacityMask == mark.OpacityMask && lines.Length == 3 &&
            Math.Abs(Canvas.GetLeft(mark) - lines[1].X1) < .01 &&
            Math.Abs(mark.Width - (lines[0].X2 - lines[0].X1)) < .01 &&
            Math.Abs(lines[1].X2 - lines[1].X1 - mark.Width) < .01 &&
            Math.Abs(lines[2].X2 - lines[2].X1 - mark.Width / 3) < .01,
            "sparse mark moved, shrank the time range, filled a missing minute or mislabeled the full tail");
        Assert(!trend.Reset.IsEnabled && trend.Next.IsEnabled && trend.Previous.IsEnabled, "invalid overview controls");
        Save("report-sampling-overview");
        Press(trend.Next);
        Press(trend.Next);
        Assert(trend.Detail.Text.Contains("采样 0.5 秒 / 60 秒") && AutomationProperties.GetName(trend.Readout).Contains(trend.Detail.Text),
            "sparse sample lost its denominator or accessible text");
        Save("report-sampling-selected");
        Press(trend.Next);
        Assert(!trend.SelectedPoint.IsVisible && trend.Detail.Text == "本分钟没有采样数据", "missing minute treated as partial");
        Press(trend.Next);
        Assert(trend.Detail.Text.Contains("采样 20 秒 / 20 秒") && !trend.Next.IsEnabled && trend.Previous.IsEnabled,
            "short tail used a full minute or retained a dead step");
        Save("report-sampling-tail");
        Press(trend.Reset);
        Press(trend.Previous);
        Assert(trend.Detail.Text.Contains("20 秒 / 20 秒"), "reverse entry missed the tail");
        Checks.Add("Sparse samples keep full time width, missing minutes stay blank, and the tail uses its own duration.");

        var shortReport = Show(start.AddSeconds(57), 6, new StudyReportPoint(0, 6, -45, -27));
        Assert(shortReport.TimeRange == "19:00:57 – 19:01:03" && shortReport.WindowText.Contains("19:00:57–19:01:03") &&
            window.SessionTime.Text.Contains("19:00:57–19:01:03") && trend.Start.Text == "19:00:57" && trend.End.Text == "19:01:03" &&
            trend.TimeTicks.Children.OfType<TextBlock>().Single().Text == "19:01:00",
            "six-second session spanning a minute lost its exact endpoints");
        foreach (var button in new[] { trend.Previous, trend.Next })
        {
            Assert(button.IsEnabled, "single interval has no entry");
            Press(button);
            Assert(!trend.Previous.IsEnabled && !trend.Next.IsEnabled && trend.Reset.IsEnabled &&
                trend.Detail.Text.Contains("采样 6 秒 / 6 秒"), "single interval has a dead step or no return");
            Save("report-sampling-six-seconds");
            Press(trend.Reset);
        }
        var overnight = Show(start.AddHours(5).AddSeconds(-3), 6, new StudyReportPoint(0, 6, -45, -27));
        Assert(overnight.TimeRange == "23:59:57 – 次日 00:00:03" && trend.End.Text == "次日 00:00:03" &&
            window.SessionTime.Text.Contains("23:59:57–2026-10-13 00:00:03"), "overnight report lost seconds or the next day");
        var near = Show(start, 120, new(0, 60, -45, -27), new(60, 59.98, -45, -27));
        Assert(near.Coverage == "99.98%" && window.Coverage.Text == near.Coverage && window.Sampled.Text == near.SampledTime &&
            !trend.SparseLegend.IsVisible && Marks().Length == 0, "near-full sampling displayed as complete or sparse");
        Save("report-sampling-near-full");
        var minute = Show(start, 60, new StudyReportPoint(0, 59.999, -45, -27));
        Assert(minute.SampledTime == "不足 1 分钟" && window.Sampled.Text == minute.SampledTime,
            "near-full minute rounded to a full 60 seconds");
        var rounded = Show(start, 120, new(0, 60, -45, -27), new(60, 59.999, -45, -27));
        Press(trend.Previous);
        Assert(rounded.Coverage == "超过 99.99%" && window.Sampled.Text == "不足 2 分钟" &&
            rounded.SampledTime == window.Sampled.Text && trend.Detail.Text.Contains("采样 不足 60 秒 / 60 秒"),
            "a small gap disappeared after rounding sampling times");
        Show(start, 80, new(0, 30, -45, -27), new(60, 9, -45, -27));
        Assert(Marks().Length == 1 && Canvas.GetLeft(Marks()[0]) > trend.Chart.ActualWidth / 2, "half threshold or short sparse tail misclassified");
        Checks.Add("Exact report seconds across minute and date boundaries, near-full coverage, one-interval navigation and sparse tail.");

        try
        {
            foreach (int count in new[] { 150, 180 })
            {
                Show(start, count * 60, Enumerable.Range(0, count).Select(i =>
                    new StudyReportPoint(i * 60, i is 3 or 75 ? .5 : 60, -45 + 6 * Math.Sin(i / 12d), -27)).ToArray());
                SizeFixtureWindow(window, new Size(540, 840));
                var marks = Marks();
                Assert(marks.Length == 2 && marks.All(m => m.Width is > 1 and < 8 && m.OpacityMask is null &&
                    m.ActualHeight >= 6 && m.Fill is SolidColorBrush { Color.A: 255 } && m.Fill == trend.SparseKey.Fill) &&
                    trend.SparseKey.OpacityMask is null && trend.SparseKey.Width < 8 &&
                    trend.SparseLegend.IsVisible && trend.SparseLegend.ActualWidth <= trend.ActualWidth,
                    $"narrow {count}-minute report lost its independent markers or matching legend");
                SnapshotReportViewport(window, new Size(540, 840), $"report-sampling-dense-{count}.png");
            }
        }
        finally
        {
            SizeFixtureWindow(window, new Size(1280, 720));
        }
        Checks.Add("150 and 180 minutes at 540 DIP: separate sparse marks with matching legend in projection colors.");
    }
}
