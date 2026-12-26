using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;

internal static partial class Program
{
    private static void CheckWeeklyPlanEditor(AutoRecordingWindow window, string planPath, DaySchedule source,
        Action<DaySchedule> replaceSchedule)
    {
        var store = new RecordingPlanBookStore(planPath);
        T Field<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Tap(string name)
        {
            var button = Button(window, name);
            Assert(button.IsEnabled, name + " unexpectedly disabled");
            Click(window, name);
            window.UpdateLayout();
        }
        void Capture(string id, string file)
        {
            var control = Field<FrameworkElement>(id);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            control.BringIntoView(); window.UpdateLayout(); Reachable(window, control);
            Snapshot(window, file);
        }
        var tabs = Field<TabControl>("AutoSections");
        var rules = Field<ComboBox>("RuleList");
        var name = Field<TextBox>("RuleName");
        var lead = Field<ComboBox>("LeadMinutes");
        var numbers = Field<TextBox>("Numbers");
        var subjects = Field<ListBox>("Subjects");
        var monday = (CheckBox)Field<WrapPanel>("Weekdays").Children[0];
        var enabled = Field<CheckBox>("RuleEnabled");
        var restore = Button(window, "RestoreRule");
        var feedback = Field<TextBlock>("ErrorText");
        var confirm = Field<Border>("RuleDeletePanel");
        var first = store.Read().Recurring[0];
        tabs.SelectedIndex = 1;
        window.Width = 840; window.Height = 600;
        window.UpdateLayout();
        name.Text = "上午课程（改）";
        numbers.Text = "2,待定";
        lead.SelectedItem = 9;
        monday.IsChecked = false;
        Field<CheckBox>("AllSubjects").IsChecked = false;
        subjects.SelectedIndex = 0;
        Assert(restore.IsVisible, "editing did not mark the selected rule");
        rules.SelectedIndex = 1;
        Assert(name.Text == "物理课" && subjects.SelectedItems.Count == 0 && !restore.IsVisible, "draft leaked into a second rule");
        name.Text = "物理实验";
        rules.SelectedIndex = 0;
        Assert(name.Text == "上午课程（改）" && numbers.Text == "2,待定" && (int)lead.SelectedItem == 9 &&
            monday.IsChecked == false && subjects.SelectedIndex == 0, "switching lost incomplete draft fields");
        Tap("ApplyRules");
        Assert(restore.IsVisible && window.NumbersError.IsVisible && numbers.IsKeyboardFocused &&
            window.NumbersError.Foreground == window.FindResource("TeacherErrorBrush"), "invalid draft was saved or lost its error state");
        Field<Expander>("RecordingMarginsDetails").IsExpanded = true;
        Tap("SaveMargins");
        var partial = store.Read().Recurring[0];
        Assert(partial.Name == first.Name && partial.Filter.BeforeMinutes == 9 && partial.Filter.Weekdays == first.Filter.Weekdays &&
            partial.Filter.AllSubjects && restore.IsVisible && feedback.Foreground == window.FindResource("TeacherAccentBrush"),
            "margin-only save wrote other fields, lost draft or reported success in error colour");
        Capture("RestoreRule", "weekly-draft.png");
        Tap("RestoreRule");
        Assert(name.Text == first.Name && numbers.Text == "2,3" && (int)lead.SelectedItem == 9 &&
            monday.IsChecked == true && !restore.IsVisible, "restore used the baseline from before the margin save");
        Field<CheckBox>("AllSubjects").IsChecked = false;
        subjects.SelectedIndex = 1;
        Capture("Subjects", "weekly-subject-filter.png");
        var previous = File.ReadAllBytes(planPath);
        replaceSchedule(source with { ProfileId = Guid.NewGuid() });
        Tap("ApplyRules");
        Assert(feedback.Text.Contains("原档案") && File.ReadAllBytes(planPath).SequenceEqual(previous),
            "a draft with subject IDs silently moved into another profile");
        replaceSchedule(source);
        Tap("RestoreRule");
        Tap("NewRule");
        Assert(rules.Items.Count == 3 && enabled.IsChecked == false, "new rule should be disabled");
        Tap("DeleteRule");
        rules.SelectedIndex = 1;
        Assert(name.Text == "物理实验", "creating or deleting a different rule discarded a parked draft");
        name.Text = "物理课";
        Assert(!restore.IsVisible, "returning to saved values did not clear the draft marker");
        Checks.Add("Weekly drafts survive switching, new rules and invalid input. Margin-only save advances the restore baseline without committing other fields");

        enabled.IsChecked = false;
        Tap("DeleteRule");
        Assert(confirm.IsVisible && store.Read().Recurring.Length == 2, "draft toggle bypassed confirmation for an enabled rule");
        Capture("ConfirmRuleDelete", "weekly-confirm-delete.png");
        rules.SelectedIndex = 0;
        Click(window, "ConfirmRuleDelete");
        Assert(!confirm.IsVisible && store.Read().Recurring.Length == 2, "stale confirmation deleted another rule");
        Tap("DeleteRule"); Tap("CancelRuleDelete");
        Assert(!confirm.IsVisible, "cancel left delete confirmation active");
        Tap("DeleteRule");
        using (new FileStream(planPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Tap("ConfirmRuleDelete");
            Assert(confirm.IsVisible && store.Read().Recurring.Length == 2 && name.Text == first.Name, "locked delete discarded the rule");
        }
        Tap("ConfirmRuleDelete");
        Assert(rules.Items.Count == 1 && enabled.IsChecked == false && restore.IsVisible, "delete did not restore the remaining draft");
        Tap("DeleteRule"); Tap("ConfirmRuleDelete");
        Assert(store.Read().Recurring.Length == 0 && name.Text.Length == 0 && !name.IsEnabled &&
            !Button(window, "ApplyRules").IsEnabled && !Button(window, "SaveMargins").IsEnabled &&
            !Button(window, "DeleteRule").IsEnabled && Field<TextBlock>("RuleEmpty").IsVisible, "empty list left a stale editor");
        Capture("NewRule", "weekly-empty.png");
        Tap("NewRule");
        Assert(name.IsEnabled && !restore.IsVisible && Button(window, "ApplyRules").IsEnabled, "creating from empty inherited a draft");
        name.Text = "下午课程";
        Tap("ApplyRules");
        Assert(store.Read().Recurring.Single().Name == "下午课程" && !restore.IsVisible, "full save did not clear the draft");
        Checks.Add("Deletion is scoped to the saved rule, supports cancel and file-lock retry, and leaves a usable empty state");

        var grid = Field<DataGrid>("Plans");
        var subject = Field<TextBlock>("SubjectTarget");
        var policy = Field<TextBlock>("SubjectPolicy");
        var result = Field<TextBlock>("SubjectFeedback");
        tabs.SelectedIndex = 2; window.UpdateLayout();
        Assert(!Button(window, "ExcludeSubject").IsEnabled, "subject actions enabled without a course");
        Capture("ChooseSubject", "subject-empty.png");
        Tap("ChooseSubject");
        Assert(tabs.SelectedIndex == 0, "course picker did not return to the schedule");
        grid.SelectedIndex = 1;
        tabs.SelectedIndex = 2; window.UpdateLayout();
        Assert(subject.Text.Contains("示例班") && subject.Text.Contains("物理") &&
            policy.Text.Contains(source.ProfileId.ToString("N")[..8]), "selected subject and profile are not shown");
        using (new FileStream(planPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Tap("ExcludeSubject");
            Assert(result.Text.StartsWith("未应用修改") && result.Foreground == window.FindResource("TeacherErrorBrush"),
                "failed subject write lacks an inline error");
        }
        Tap("ExcludeSubject");
        var saved = store.Read().Subjects.Single(s => s.Explicit);
        Assert(!saved.Allow && saved.ProfileId == source.ProfileId && saved.SubjectId == source.Lessons[1].SubjectId &&
            policy.Text.Contains("总是排除") && result.Text.Contains("物理") && result.Foreground == window.FindResource("TeacherAccentBrush"),
            "subject exclusion target, policy or receipt incorrect");
        Capture("SubjectFeedback", "subject-excluded.png");
        Tap("AllowSubject"); Assert(store.Read().Subjects.Single(s => s.Explicit).Allow, "allow failed");
        Tap("ResetSubject"); Assert(!store.Read().Subjects.Any(s => s.Explicit) && !Button(window, "ResetSubject").IsEnabled, "reset failed");
        grid.SelectedIndex = -1;
        Assert(!result.IsVisible && !Button(window, "AllowSubject").IsEnabled, "old receipt followed an empty selection");
        grid.SelectedIndex = 3;
        Assert(!Button(window, "ExcludeSubject").IsEnabled, "fixed time exposed a subject preference");
        grid.SelectedIndex = 1;
        Tap("AllowSubject");
        byte[] before = File.ReadAllBytes(planPath);
        replaceSchedule(source with { ProfileId = Guid.NewGuid() });
        Click(window, "ExcludeSubject");
        Assert(!result.IsVisible && !Button(window, "AllowSubject").IsEnabled && File.ReadAllBytes(planPath).SequenceEqual(before),
            "a changed profile accepted a stale action or retained the target");
        Checks.Add("Subject settings name the course and profile, retry failed writes, and invalidate receipts and actions on selection and profile changes");
    }
}
