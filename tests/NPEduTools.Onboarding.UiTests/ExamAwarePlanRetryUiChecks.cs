using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void CheckExamPlanRetry(Window main, ExamAwareWindow exam, string input, ExamAwareStatus prior, Func<int> writes)
    {
        string file = Path.Combine(input, "期末考试.json");
        var retry = Button(exam, "RetryPlanButton");
        var choose = Button(exam, "PreparePlanButton");
        var present = Button(exam, "PresentPlanButton");
        var text = (TextBlock)exam.FindName("PlanOperationText");
        var name = (TextBlock)exam.FindName("PlanFileText");
        var summary = (TextBlock)exam.FindName("PlanSummaryText");
        var open = typeof(ExamAwareWindow).GetField("_openPlanFile", ExamPlanPrivate)!;
        var originalOpen = open.GetValue(exam);

        void ExpectFailure(string expected)
        {
            var read = exam.PrepareSelectedPlanAsync(file);
            PumpUntil(() => read.IsCompleted, "failed plan read did not settle");
            read.GetAwaiter().GetResult();
            main.UpdateLayout();
            Assert(text.Text.Contains(expected) && name.Text.Contains(Path.GetFileName(file)) &&
                retry.IsVisible && retry.IsEnabled && choose.IsEnabled && !present.IsEnabled && writes() == 4,
                "wrong recovery action, feedback or unexpected submission: " + text.Text);
            Assert(text.Text.Contains("24 KiB") == (expected == "超过 24 KiB") &&
                text.Text.Contains("UTF-8") == (expected == "UTF-8"), "unrelated encoding or size advice");
        }

        Assert(present.IsEnabled, "retry fixture needs an existing prepared plan");
        File.WriteAllBytes(file, ExamPlanBytes("修改前的方案"));
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ExpectFailure("正在使用");
            retry.BringIntoView();
            main.UpdateLayout();
            CheckButtonCenters(main, retry, choose);
            Assert(AutomationProperties.GetName(retry).Contains("期末考试.json"), "retry omitted selected file for screen readers");
            Snapshot(main, "exam-plan-locked-840-600.png");
        }
        ShowExamAware(exam, prior with { BridgeState = "Disconnected", CanPresent = false, PreparedPlan = null });
        Assert(!retry.IsEnabled && !text.Text.Contains("正在使用") && !present.IsEnabled, "disconnect retained a stale file error");
        ShowExamAware(exam, prior);
        Assert(retry.IsEnabled && !present.IsEnabled && !text.Text.Contains("正在使用"), "reconnect restored old plan or obsolete error");
        ShowExamAware(exam, prior with { Revision = prior.Revision + 1 });
        Assert(!present.IsEnabled && text.Text.Contains("配置已变化"), "changed revision retained previous advice");
        ShowExamAware(exam, prior);
        File.Move(file, Path.Combine(input, "已移动.json"));
        ExpectFailure("找不到文件");
        File.WriteAllBytes(file, []);
        ExpectFailure("空的");
        File.WriteAllBytes(file, [0xff, 0xfe, 0x61]);
        ExpectFailure("UTF-8");
        File.WriteAllText(file, "{");
        ExpectFailure("JSON");
        File.WriteAllText(file, "[]");
        ExpectFailure("JSON");
        File.WriteAllText(file, "{\"message\":\"" + new string('\uFFFE', 6000) + "\"}", new UTF8Encoding(false));
        ExpectFailure("传输限制");
        try
        {
            open.SetValue(exam, (Func<string, Stream>)(_ => throw new UnauthorizedAccessException()));
            ExpectFailure("读取权限");
            open.SetValue(exam, (Func<string, Stream>)(_ => throw new IOException("fixture")));
            ExpectFailure("无法读取文件");
        }
        finally { open.SetValue(exam, originalOpen); }
        Checks.Add("Real exclusive open, moved file, empty data, UTF-8, JSON, frame bound, access and generic read failures stay actionable in the embedded page without reusing the prior plan.");

        var slots = (SemaphoreSlim)typeof(ExamAwareWindow).GetField("_planReadSlots", ExamPlanPrivate)!.GetValue(exam)!;
        foreach (string scenario in new[] { "disconnect", "revision", "timeout" })
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var timeout = exam.PlanReadTimeout;
            open.SetValue(exam, (Func<string, Stream>)(_ =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new IOException("fixture stalled");
                return new MemoryStream(ExamPlanBytes("迟到的文件"));
            }));
            try
            {
                if (scenario == "timeout") exam.PlanReadTimeout = TimeSpan.FromMilliseconds(180);
                var operation = exam.PrepareSelectedPlanAsync(file);
                PumpUntil(() => entered.IsSet, "held read never started");
                if (scenario == "disconnect")
                {
                    ShowExamAware(exam, null);
                    ShowExamAware(exam, prior);
                }
                else if (scenario == "revision")
                {
                    ShowExamAware(exam, prior with { Revision = prior.Revision + 1 });
                    ShowExamAware(exam, prior);
                }
                PumpUntil(() => operation.IsCompleted && retry.IsEnabled, "UI remained blocked during " + scenario);
                operation.GetAwaiter().GetResult();
                Assert(!present.IsEnabled && slots.CurrentCount == 1 &&
                    (scenario != "timeout" || text.Text.Contains("读取超时")), "abandoned read released its slot too early or lost timeout");
            }
            finally
            {
                exam.PlanReadTimeout = timeout;
                release.Set();
                open.SetValue(exam, originalOpen);
                PumpUntil(() => slots.CurrentCount == 2, "read slot leaked");
            }
            Assert(!present.IsEnabled && writes() == 4 && !summary.Text.Contains("迟到"), "late bytes crossed " + scenario);
        }
        Checks.Add("Blocked opens retire immediately after disconnect, revision change or deadline, keeping the bounded slot until actual I/O completes. No late upload.");

        File.WriteAllBytes(file, ExamPlanBytes("重试后校验的期末考试"));
        Click(exam, "RetryPlanButton");
        Click(exam, "RetryPlanButton");
        PumpUntil(() => present.IsEnabled && summary.Text.Contains("重试后校验的期末考试"), "retry did not read updated bytes", 8);
        Assert(!retry.IsVisible && writes() == 5 && !text.Text.Contains("超时"), "retry replayed a write or kept an old error");
        present.BringIntoView();
        main.UpdateLayout();
        Snapshot(main, "exam-plan-retried-840-600.png");
        Click(exam, "PresentPlanButton");
        Assert(((TextBlock)exam.FindName("ReviewTarget")).Text == "重试后校验的期末考试" &&
            Button(exam, "ConfirmReviewButton").IsVisible && writes() == 5, "confirmation targeted stale bytes or launched automatically");
        var checkedState = (ExamAwareStatus)typeof(ExamAwareWindow).GetField("_state", ExamPlanPrivate)!.GetValue(exam)!;
        ShowExamAware(exam, prior);
        ShowExamAware(exam, checkedState);
        Assert(!Button(exam, "ConfirmReviewButton").IsVisible && !present.IsEnabled && writes() == 5,
            "stale preparation kept the review actionable");
        Checks.Add("Retry rereads changed content once, enters inline confirmation only for the exact validated bytes, and retires the review on stale evidence.");
    }
}
