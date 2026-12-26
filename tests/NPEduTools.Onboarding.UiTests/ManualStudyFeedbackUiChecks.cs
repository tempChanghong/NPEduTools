using System.Windows;
using NPEduTools.App;

internal static partial class Program
{
    private static void CheckManualDraftFeedback(NoiseWindow panel, Window owner, DateTime tomorrow)
    {
        var summary = panel.ManualDraftSummary;
        var verify = panel.ManualVerification;
        void CancelVerification()
        {
            Assert(panel.StartButton.IsEnabled, "valid draft was not ready to submit");
            Click(panel, "StartButton");
            PumpUntil(() => verify.IsVisible, "manual feedback check did not reach verification");
            Press(verify.CancelManagement);
            PumpUntil(() => !verify.IsVisible && panel.StartButton.IsEnabled && panel.MessageText.IsVisible,
                "no feedback after cancelling verification");
            Assert(panel.MessageText.Text.Contains("未提交") && !summary.IsVisible, "cancellation was hidden or duplicated");
        }
        void Preview(string time, string duration)
        {
            owner.UpdateLayout();
            Assert(summary.IsVisible && summary.Text.Contains(time) && summary.Text.Contains(duration) &&
                panel.StartButton.IsEnabled && !panel.MessageText.IsVisible,
                $"expected visible draft {time} / {duration}, got {summary.Text}, {panel.MessageText.Text}");
        }

        panel.ManualEndDate.SelectedDate = tomorrow;
        panel.ManualStartTime.Text = "19:00";
        panel.ManualEndTime.Text = "21:00";
        CancelVerification();
        panel.ManualPageScroll.ScrollToTop();
        Snapshot(owner, "manual-feedback-cancelled.png");
        panel.ManualStartTime.Text = "19:25";
        Preview("19:25", "95 分钟");
        Snapshot(owner, "manual-feedback-edited.png");
        CancelVerification();
        Click(panel, "EndLater");
        Preview("21:05", "100 分钟");
        Snapshot(owner, "manual-feedback-step.png");
        CancelVerification();
        Click(panel, "EndEarlier");
        Preview("21:00", "95 分钟");
        Checks.Add("Verification cancellation stays visible until editing. Typing and both five-minute steps restore 95/100/95 minute previews");

        CancelVerification();
        Click(panel, "PickStartTime");
        panel.ManualMinute.SelectedIndex = 30;
        Click(panel, "CancelManualTime");
        Assert(panel.MessageText.IsVisible && panel.ManualStartTime.Text == "19:25" && !summary.IsVisible,
            "discarding a time selection counted as a draft edit");
        Click(panel, "PickStartTime");
        panel.ManualMinute.SelectedIndex = 30;
        Click(panel, "ApplyManualTime");
        Preview("19:30", "90 分钟");
        CancelVerification();
        SelectManualTimeOptions(panel, true, false);
        Preview("19:30", "最晚 22:30");
        CancelVerification();
        panel.ManualStartDate.IsDropDownOpen = true;
        panel.ManualStartDate.SelectedDate = tomorrow.AddDays(1);
        panel.ManualStartDate.IsDropDownOpen = false;
        Assert(ManualDateEditor(panel.ManualStartDate).Focus(), "could not return focus to the confirmed date");
        Preview(tomorrow.AddDays(1).ToString("yyyy/M/d"), "19:30");
        Snapshot(owner, "manual-feedback-calendar.png");
        Checks.Add("Only a confirmed time selection, mode change or calendar edit dismisses cancellation feedback");

        SelectManualTimeOptions(panel, true, true);
        panel.ManualStartDate.SelectedDate = tomorrow;
        panel.ManualEndDate.SelectedDate = tomorrow.AddDays(1);
        panel.ManualStartTime.Text = "23:45";
        panel.ManualEndTime.Text = "00:10";
        CancelVerification();
        panel.ManualDeviceSettings.IsExpanded = true;
        panel.ManualDeviceSettings.UpdateLayout();
        panel.RefreshButton.BringIntoView();
        Click(panel, "RefreshButton");
        PumpUntil(() => panel.ManualDeviceFeedback.IsVisible && panel.StartButton.IsEnabled, "device list feedback missing");
        Assert(panel.ManualDeviceFeedback.Text.Contains("已更新") && panel.MessageText.Text.Contains("未提交"),
            "refresh replaced the cancellation even though the draft did not change");
        panel.ManualEndTime.Text = "00:15";
        Preview("次日 00:15", "30 分钟");
        panel.ManualDeviceSettings.BringIntoView();
        Snapshot(owner, "manual-feedback-microphone.png");
        Click(panel, "SaveDeviceButton");
        PumpUntil(() => panel.ManualDeviceFeedback.Text.Contains("已保存") && panel.StartButton.IsEnabled,
            "saving a microphone did not return to the current draft");
        Preview("次日 00:15", "30 分钟");
        panel.ManualDeviceSettings.IsExpanded = false;
        panel.ManualPageScroll.ScrollToTop();
        Snapshot(owner, "manual-feedback-overnight.png");
        Checks.Add("Device refresh and save stay with the microphone, leaving the corrected overnight draft visible");
    }
}
