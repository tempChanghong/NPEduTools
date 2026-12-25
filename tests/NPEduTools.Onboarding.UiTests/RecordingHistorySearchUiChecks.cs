using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void CheckHistorySearchAndOpen(MainWindow main, AutoRecordingWindow plan,
        Func<int, ListBoxItem> row, Action<RecordingExecution[], RecordingState?> apply)
    {
        var start = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
        var math = new RecordingExecution("1", Guid.NewGuid(), DateOnly.FromDateTime(start.Date), false, start,
            start.AddMinutes(25), "八年级数学", Guid.NewGuid(), "Recorded", "录制完成", @"D:\课堂录像\函数.mp4");
        var parts = math with { Key = "2", SessionId = Guid.NewGuid(), Subject = "信息技术", Phase = "Unconfirmed",
            Start = start.AddMinutes(30), End = start.AddMinutes(55), Reason = "结果未确认",
            OutputFile = @"D:\课堂录像\未核实.mp4", RecoveryDirectory = @"D:\课堂录像\实验课片段\" };
        var other = math with { Key = "3", SessionId = Guid.NewGuid(), Start = start.AddHours(1), End = start.AddMinutes(85) };
        RecordingExecution[] lessons = [math, parts, other];
        var list = plan.RealEvents;
        var search = plan.RecordSearch;
        void Match(string query, int expected)
        {
            search.Text = query;
            main.UpdateLayout();
            Assert(list.Items.Count == expected, $"search {query} returned {list.Items.Count}, expected {expected}");
        }
        void Press(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            main.UpdateLayout();
        }
        void Open(int index, string name) =>
            Press(FlowElements<Button>(row(index)).Single(b => b.IsVisible && Equals(b.Content, name)));
        string Error(int index) => FlowElements<TextBlock>(row(index))
            .Single(b => AutomationProperties.GetAutomationId(b) == "HistoryOpenError").Text;

        apply([math with { RecoveryDirectory = @"D:\隐藏的目录" }, parts, other], null);
        Match("隐藏的目录", 0);
        Match("2026-12-04", 3);
        Match("已保存", 2);
        Match(" 函数.MP4 ", 2);
        Match("课堂录像", 0);
        Match("未核实.mp4", 0);
        plan.RecordFilter.SelectedIndex = 1;
        Match("函数.mp4", 0);
        Match("09:00", 0);
        foreach (string term in new[] { "09:30", "结果待核对", "实验课片段", "未确认", "信息技术" })
        {
            Match(term, 1);
            Assert(list.Items[0].ToString()!.Contains("信息技术"), "search and filter returned the wrong lesson");
        }
        Press(plan.ClearRecordSearch);
        Assert(list.Items.Count == 1 && plan.RecordFilter.SelectedIndex == 1, "clear search reset the status filter");
        Checks.Add("Time, visible status, reason, video and final parts folder match in memory. Hidden paths are excluded and filters intersect.");

        var launch = plan.OpenRecordingPath;
        try
        {
            plan.OpenRecordingPath = _ => throw new FileNotFoundException();
            Open(0, "检查保留片段");
            Assert(Error(0).Contains("保留片段"), "missing row-level parts error");
            plan.RecordFilter.SelectedIndex = 0;
            Open(0, "打开原视频");
            Assert(Error(0).Contains("八年级数学 09:00") && Error(2) == "", "same name or path inherited another lesson's failure");
            Match("10:00", 1);
            Assert(Error(0) == "", "filtered lesson inherited hidden warning");
            Click(main, "RecordingPlanTab");
            Click(main, "RecordingRecordsTab");
            Match("", 3);
            apply([math with { Reason = "保存完成" }, parts, other], new("Saved", "保存完成", OutputFile: math.OutputFile));
            Press(plan.OpenLatestVideo);
            Assert(plan.LatestOpenError.Text.Contains("原视频") && Error(0).Contains("09:00") && Error(1).Contains("片段"),
                "refresh, tab change or current result displaced a lesson error");
            plan.OpenRecordingPath = _ => { };
            Open(0, "打开原视频文件夹");
            Assert(Error(0).Contains("原视频"), "folder success removed a video failure");
            Open(0, "打开原视频");
            Assert(Error(0) == "" && plan.LatestOpenError.Text != "", "file retry cleared another result");
            plan.OpenRecordingPath = _ => throw new IOException();
            Open(0, "打开原视频");
            apply([math with { OutputFile = @"D:\课堂录像\新文件.mp4" }, parts, other], null);
            Assert(Error(0) == "" && !plan.LatestOpenError.IsVisible, "path or latest state change retained stale errors");
            apply([math, other], null);
            apply(lessons, null);
            Assert(Error(0) == "" && Error(1) == "", "retired errors returned with the old path or lesson");
            apply([math, math], null);
            Open(0, "打开原视频");
            Assert(Error(0).Contains("原视频") && Error(1) == "", "ambiguous ID was ignored or updated both lessons");
            apply(lessons, null);
            Assert(Error(0) == "", "ambiguous ID carried an error into a new snapshot");
            Checks.Add("Same-name lessons, original, parts and latest errors stay separate across filtering, navigation, retries, changed paths and removals.");
        }
        finally { plan.OpenRecordingPath = launch; }
    }
}
