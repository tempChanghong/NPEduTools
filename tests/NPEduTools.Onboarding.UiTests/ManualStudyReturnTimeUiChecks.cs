using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using NPEduTools.App;

internal static partial class Program
{
    private static void CheckManualReturnTime(NoiseWindow panel, Window main, Action<FrameworkElement> inViewport)
    {
        var settings = panel.ManualReturnSettings;
        var minutes = panel.ManualHideMinutes;
        var edit = panel.EditReturnTime;
        var problem = panel.ManualReturnProblem;
        var scroll = panel.ManualPageScroll;
        var original = minutes.Text;
        var summary = panel.ManualDraftSummary.Text;
        Assert(summary.Contains("次日 00:15") && summary.Contains("30 分钟"), "expected an overnight draft");
        void CheckInvalid()
        {
            main.UpdateLayout();
            Assert(!panel.StartButton.IsEnabled && !panel.ManualDraftSummary.IsVisible &&
                !panel.ManualDraftProblem.IsVisible && panel.ManualReturnWarning.IsVisible == !settings.IsExpanded &&
                AutomationProperties.GetName(settings).Contains("请检查返回时间") &&
                problem.Text.Contains("1–180") && problem.Text.Contains("不自动返回") && edit.IsVisible,
                $"missing or duplicated return-time prompt for '{minutes.Text}'");
            Press(panel.StartButton);
        }
        void CheckValid()
        {
            main.UpdateLayout();
            Assert(!panel.ManualReturnWarning.IsVisible && !edit.IsVisible && !problem.IsVisible &&
                !AutomationProperties.GetName(settings).Contains("请检查") && AutomationProperties.GetHelpText(minutes) == "" &&
                panel.StartButton.IsEnabled && panel.ManualDraftSummary.IsVisible && panel.ManualDraftSummary.Text == summary,
                $"return-time correction did not restore the original draft for '{minutes.Text}'");
        }
        void CheckLocated()
        {
            PumpUntil(() => settings.IsExpanded && minutes.IsKeyboardFocused && problem.IsVisible,
                "return action did not expand and focus the minutes field");
            main.UpdateLayout();
            Assert(minutes.SelectedText == minutes.Text && AutomationProperties.GetHelpText(minutes) == problem.Text,
                "return time was not selected or its help text was inaccessible");
            if (RelativeBounds(settings, scroll).Top < -1) Snapshot(main, "manual-return-clipped.png");
            inViewport(settings);
            inViewport(minutes);
            inViewport(problem);
            inViewport(panel.NoManualReturn);
            Reachable(main, edit);
        }

        settings.IsExpanded = true;
        foreach (var text in new[] { "", "181", "abc", "0" })
        {
            minutes.Text = text;
            CheckInvalid();
            Assert(problem.IsVisible && minutes.Text == text, "invalid input was replaced or its prompt was hidden");
        }
        settings.IsExpanded = false;
        settings.BringIntoView();
        panel.RefreshManualLead();
        panel.RefreshManualLead();
        CheckInvalid();
        Assert(!settings.IsExpanded && !problem.IsVisible, "refresh reopened the settings");
        inViewport(panel.ManualReturnWarning);
        CheckClassroomHits(main, edit);
        Snapshot(main, "manual-return-collapsed-760-520.png");
        panel.Microphone.SelectedIndex = -1;
        main.UpdateLayout();
        Assert(panel.ManualActionHint.Text.Contains("麦克风") && !panel.StartButton.IsEnabled,
            "return action hid the missing microphone");
        CheckClassroomHits(main, edit);
        CheckClassroomHits(main, panel.ManualChooseDevice);
        Reachable(main, panel.ManualActionHint);
        Reachable(main, panel.StartButton);
        Snapshot(main, "manual-return-microphone-760-520.png");
        panel.Microphone.SelectedIndex = 0;
        CheckInvalid();
        Checks.Add("Return-time correction and missing microphone actions stay accessible together on a narrow screen");
        scroll.ScrollToEnd();
        main.UpdateLayout();
        Assert(edit.Focus(), "return-time action cannot receive keyboard focus");
        KeyPress(edit, Key.Enter);
        CheckLocated();
        Snapshot(main, "manual-return-keyboard-760-520.png");
        Checks.Add("Manual return rejects empty, 181, text and zero. Collapsing survives refresh and Enter restores field, selection and help at 760x520");

        panel.NoManualReturn.IsChecked = true;
        CheckValid();
        Assert(!minutes.IsEnabled && minutes.Text == "0", "opting out overwrote invalid minutes");
        settings.IsExpanded = false;
        panel.NoManualReturn.IsChecked = false;
        CheckInvalid();
        Assert(minutes.IsEnabled && minutes.Text == "0" && !settings.IsExpanded, "re-enabling lost the original value");
        scroll.ScrollToTop();
        main.UpdateLayout();
        CheckClassroomHits(main, edit);
        var finger = new FixtureTouch(261, main, new Point(edit.ActualWidth / 2, edit.ActualHeight / 2));
        try
        {
            edit.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = UIElement.PreviewTouchDownEvent });
            Assert(edit.IsPressed && !settings.IsExpanded, "touch missed or acted before release");
            edit.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = UIElement.PreviewTouchUpEvent });
            CheckLocated();
            Snapshot(main, "manual-return-touch-760-520.png");
        }
        finally { finger.Stop(); }
        foreach (var text in new[] { "1", "180", original })
        {
            minutes.Text = text;
            CheckValid();
        }
        settings.IsExpanded = false;
        scroll.ScrollToTop();
        main.UpdateLayout();
        Checks.Add("Simulated touch locates invalid minutes. Opt-out retains text, re-enabling revalidates, 1 and 180 restore the same overnight reservation");
    }
}
