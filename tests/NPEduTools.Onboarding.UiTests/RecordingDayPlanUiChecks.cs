using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;

internal static partial class Program
{
    private static void RunRecordingDayPlanChecks(bool weekly = false)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.day-plan." + Guid.NewGuid().ToString("N");
        string preferences = StartupPreferencesStore.PathFor(pipe);
        string planPath = preferences.Replace(".startup.json", ".recording-plans.json", StringComparison.Ordinal);
        string previewPath = preferences.Replace(".startup.json", ".recording-preview.json", StringComparison.Ordinal);
        var date = new DateOnly(2031, 4, 7);
        var now = new DateTimeOffset(date.ToDateTime(new(9, 0)), TimeSpan.Zero);
        var source = new DaySchedule(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "示例班", date, "day-plan", now, true, true, "模拟学校时间",
            [new(2, Guid.NewGuid(), "数学", now, now.AddMinutes(40), true),
             new(3, Guid.NewGuid(), "物理", now.AddMinutes(70), now.AddMinutes(110), true),
             new(4, Guid.NewGuid(), "英语", now.AddMinutes(112), now.AddMinutes(152), true)]);
        var first = new DatedRecording(Guid.NewGuid(), "课后答疑", date, new(15, 0), new(15, 40));
        var second = first with { Id = Guid.NewGuid(), Start = new(17, 0), End = new(17, 40) };
        var weeklyRule = new RecurringRecordingRule(Guid.NewGuid(), "上午课程", true, new(1, 3, LessonNumbers: [2, 3]));
        var conflict = new RecurringRecordingRule(Guid.NewGuid(), "物理课", true, new(4, 6, LessonNumbers: [3]));
        var store = new RecordingPlanBookStore(planPath);
        store.Save(RecordingPlanBook.Create() with { Recurring = [weeklyRule, conflict], Dated = [first, second] });
        var type = typeof(AutoRecordingWindow);
        var clientType = type.Assembly.GetType("NPEduTools.App.RecordingClient")!;
        var client = Activator.CreateInstance(clientType, [Application.Current.Dispatcher, pipe])!;
        clientType.GetMethod("Detach")!.Invoke(client, null);
        var window = (AutoRecordingWindow)type.GetConstructors(flags).Single().Invoke([pipe, client, (Action)(() => { })]);
        void Set(string name, object value) => type.GetField(name, flags)!.SetValue(window, value);
        Set("_querying", true);
        try
        {
            Exercise(window, owner =>
            {
                ((DispatcherTimer)type.GetField("_timer", flags)!.GetValue(owner)!).Stop();
                owner.Width = 920; owner.Height = 680;
                Set("_today", date); Set("_source", source);
                void Refresh() => type.GetMethod("SetViewDate", flags)!.Invoke(window, [date, true]);
                Refresh();
                if (weekly)
                {
                    CheckWeeklyPlanEditor(window, planPath, source, day => { Set("_source", day); Refresh(); });
                    window.Shutdown();
                    return;
                }
                var grid = (DataGrid)owner.FindName("Plans");
                var sections = (TabControl)owner.FindName("AutoSections");
                var preview = (TextBlock)owner.FindName("DayPreview");
                var margins = (ComboBox)owner.FindName("DayMargins");
                var include = (RadioButton)owner.FindName("DayInclude");
                var inherit = (RadioButton)owner.FindName("DayInherit");
                var exclude = (RadioButton)owner.FindName("DayExclude");
                var apply = Button(owner, "ApplyDayMargin");
                void Choose(RadioButton option)
                {
                    Assert(option.IsEnabled && option.IsVisible, "day action was unavailable");
                    option.IsChecked = true;
                    option.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                }
                void Capture(FrameworkElement target, string file)
                {
                    owner.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    target.BringIntoView(); owner.UpdateLayout(); Reachable(owner, target);
                    Snapshot(owner, file);
                }

                var only = (CheckBox)owner.FindName("OnlyExplicit");
                void SetPolicy(bool value)
                {
                    only.IsChecked = value;
                    only.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                }
                using (new FileStream(planPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    SetPolicy(true);
                    Assert(only.IsChecked == false && store.Read().Days.Length == 0 &&
                        ((TextBlock)owner.FindName("DayPolicyFeedback")).Text.Contains("未应用修改"), "failed policy save did not roll back");
                }
                SetPolicy(true);
                Assert(store.Read().Days is [{ OnlyExplicit: true }] && store.Read().Dated.Length == 2,
                    "the day policy changed fixed slots or did not persist");
                SetPolicy(false);
                Assert(store.Read().Days is [{ OnlyExplicit: false }], "weekly policy was not restored");
                Checks.Add("Daily policy rolls back when locked and a retry changes only the chosen day");
                sections.SelectedIndex = 1;
                ((ComboBox)owner.FindName("LeadMinutes")).SelectedItem = 9;
                ((ComboBox)owner.FindName("TailMinutes")).SelectedItem = 8;
                sections.SelectedIndex = 0;
                grid.SelectedIndex = 0;
                owner.UpdateLayout();
                Assert(inherit.IsChecked == true && include.IsEnabled && !margins.IsVisible && preview.Text.Contains("08:59–09:43"), "preview read the weekly draft");
                Choose(include);
                var saved = store.Read();
                Assert(saved.Recurring[0].Filter is { BeforeMinutes: 1, AfterMinutes: 3 } &&
                    saved.Overrides is [{ Number: 2, BeforeMinutes: 1, AfterMinutes: 3 }], "daily include persisted an unsaved margin");
                Capture(include, "day-saved-margins.png");
                Checks.Add("Day include previews and persists 08:59–09:43 from saved 1/3, ignoring weekly draft 9/8");

                grid.SelectedIndex = 1;
                Assert(inherit.IsChecked == true && !margins.IsVisible, "choice leaked to the next lesson");
                Choose(include);
                Assert(include.IsChecked == true && store.Read().Overrides.Length == 1 && margins.IsVisible && !apply.IsEnabled && margins.Items.Count == 2 && margins.SelectedIndex == -1, "conflicting weekly margins were silently picked");
                Choose(exclude);
                Assert(exclude.IsChecked == true && !margins.IsVisible && margins.SelectedIndex == -1, "excluding a lesson silently chose a zero margin");
                Choose(include);
                margins.SelectedIndex = 1;
                Refresh();
                Assert(apply.IsEnabled && margins.SelectedIndex == 1 && preview.Text.Contains("10:06–10:52"), "refresh lost the choice or preview ignored the next lesson");
                Capture(apply, "day-conflict-choice.png");
                Click(owner, "ApplyDayMargin");
                grid.SelectedIndex = 0;
                grid.SelectedIndex = 1;
                Assert(include.IsChecked == true && margins.SelectedIndex == 1 && !apply.IsEnabled, "saved margin was not restored");
                Assert(store.Read().Overrides.Single(o => o.Number == 3) is { BeforeMinutes: 4, AfterMinutes: 6 }, "fitted tail persisted instead of requested margin");
                Choose(inherit);
                Assert(inherit.IsChecked == true && !margins.IsVisible && store.Read().Overrides.Length == 1, "inherit failed to restore the conflict");
                Choose(exclude);
                grid.SelectedIndex = 2;
                Choose(include);
                Assert(!apply.IsEnabled && margins.SelectedIndex == -1, "unmatched lesson reused the last choice");
                margins.SelectedIndex = 0;
                Assert(include.IsEnabled && preview.Text.Contains("10:52–11:32"), "formal-time option not applied");
                Click(owner, "ApplyDayMargin");
                Assert(store.Read().Overrides.Single(o => o.Number == 4) is { BeforeMinutes: 0, AfterMinutes: 0 }, "formal-time option did not persist");
                Checks.Add("Conflicts and unmatched lessons require a choice, survive refresh, fit the next lesson and restore inheritance");

                var start = (TextBox)owner.FindName("DatedStart");
                var end = (TextBox)owner.FindName("DatedEnd");
                var target = (TextBlock)owner.FindName("DatedTarget");
                grid.SelectedIndex = 0;
                Choose(exclude);
                Assert(exclude.IsChecked == true && !preview.Text.Contains("预计录制"), "excluded course looked scheduled");
                grid.SelectedIndex = 3;
                start.Text = "16:00"; end.Text = "16:40";
                grid.SelectedIndex = 4;
                Assert(start.Text == "17:00", "same-name slots shared a draft");
                start.Text = "17:05";
                grid.SelectedIndex = 3;
                grid.SelectedIndex = 1;
                var previousBytes = File.ReadAllBytes(planPath);
                Click(owner, "SaveDated");
                Click(owner, "DeleteDated");
                Click(owner, "ConfirmDatedDelete");
                Assert(!target.IsVisible && exclude.IsChecked == true && previousBytes.SequenceEqual(File.ReadAllBytes(planPath)),
                    "a hidden editor mutated a different row");
                grid.SelectedIndex = 3;
                Assert(target.Text.Contains("15:00") && start.Text == "16:00" && Equals(Button(owner, "SaveDated").Content, "保存修改"),
                    "browsing another course turned an edit into an insert");
                Capture(Button(owner, "SaveDated"), "day-edit-target.png");
                Click(owner, "SaveDated");
                var slots = store.Read().Dated;
                Assert(slots.Length == 2 && slots.Single(s => s.Id == first.Id) == first with { Start = new(16, 0), End = new(16, 40) } &&
                    slots.Contains(second), "saving after browsing duplicated the slot or changed its neighbour");
                grid.SelectedIndex = 4;
                Assert(start.Text == "17:05", "the other draft was lost");
                Click(owner, "AutoNewDated", true);
                Assert(!Button(owner, "DeleteDated").IsEnabled && start.Text == "10:00", "new slot inherited the last edit");
                grid.SelectedIndex = 4;
                Assert(start.Text == "17:05", "new slot discarded the previous draft");
                Click(owner, "DeleteDated");
                Click(owner, "KeepDated");
                Assert(start.Text == "17:05" && store.Read().Dated.Length == 2, "keep discarded the edit");
                Click(owner, "DeleteDated");
                Click(owner, "ConfirmDatedDelete");
                Assert(!Button(owner, "SaveDated").IsEnabled && start.Text.Length == 0, "delete left a default insert ready to submit");
                Click(owner, "SaveDated");
                Assert(store.Read().Dated.Single().Id == first.Id, "save after deletion recreated a slot");
                Click(owner, "NewDated");
                Assert(Button(owner, "SaveDated").IsEnabled && start.Text == "10:00", "explicit new did not return to the fresh draft");
                start.Text = "9:";
                Click(owner, "PickStart");
                Assert(!Button(owner, "ApplyDatedTime").IsEnabled, "invalid partial input defaulted to midnight");
                ((ComboBox)owner.FindName("DatedHour")).SelectedIndex = 8;
                ((ComboBox)owner.FindName("DatedMinute")).SelectedIndex = 7;
                Assert(!Button(owner, "SaveDated").IsEnabled, "unapplied time could be silently skipped");
                Click(owner, "ApplyDatedTime");
                Assert(start.Text == "08:07", "time picker did not pad the selected time");
                Click(owner, "PickEnd");
                Capture(Button(owner, "ApplyDatedTime"), "day-time-picker.png");
                Click(owner, "ApplyDatedTime");
                end.Text = "07:30";
                Click(owner, "SaveDated");
                Assert(((TextBlock)owner.FindName("DatedFeedback")).Text.Contains("结束时间") && store.Read().Dated.Length == 1,
                    "invalid end time mutated the plan");
                Click(owner, "CancelDated");
                Assert(!target.IsVisible && store.Read().Dated.Length == 1, "cancel saved a new slot");
                Checks.Add("Time picker, explicit cancel and inline deletion stay bound to a single visible target");
                Checks.Add("Same-name slots retain independent drafts and browsing physics updates only the original 15:00 slot to 16:00");
                window.Shutdown();
            });
        }
        finally
        {
            window.Shutdown(); clientType.GetMethod("Detach")!.Invoke(client, null);
            foreach (string path in new[] { planPath, previewPath, planPath + ".tmp", previewPath + ".tmp" })
                if (File.Exists(path)) File.Delete(path);
        }
    }
}
