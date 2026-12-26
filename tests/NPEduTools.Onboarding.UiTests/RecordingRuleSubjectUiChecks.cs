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
    private static void RunRecordingRuleSubjectChecks()
    {
        string pipe = "NPEduTools.Test.rule-subjects." + Guid.NewGuid().ToString("N");
        string preferences = StartupPreferencesStore.PathFor(pipe);
        string path = preferences.Replace(".startup.json", ".recording-plans.json", StringComparison.Ordinal);
        string preview = preferences.Replace(".startup.json", ".recording-preview.json", StringComparison.Ordinal);
        var store = new RecordingPlanBookStore(path);
        var client = new RecordingClient(Application.Current.Dispatcher, pipe);
        client.Detach();
        var at = new DateTimeOffset(2031, 4, 7, 9, 0, 0, TimeSpan.Zero);
        var date = DateOnly.FromDateTime(at.Date);
        DaySchedule Schedule(string name) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), name, date, name,
            at, true, true, "模拟学校时间", [new(2, Guid.NewGuid(), "数学", at, at.AddMinutes(40), true),
                new(3, Guid.NewGuid(), "物理", at.AddHours(1), at.AddMinutes(100), true)]);
        var a = Schedule("A");
        var b = Schedule("B");
        var idA = a.Lessons[0].SubjectId;
        var idB = b.Lessons[0].SubjectId;
        var rule = new RecurringRecordingRule(Guid.NewGuid(), "数学周练", true,
            new(AllSubjects: false, SubjectIds: [idA]), a.ProfileId);
        var other = new RecurringRecordingRule(Guid.NewGuid(), "另一条规则", false, new());
        var book = RecordingPlanBook.Create() with { Recurring = [rule, other] };
        RecurringRecordingRule Saved() => store.Read().Recurring[0];
        bool Matches(DaySchedule day) => CalendarRecordingPlanner.Build(store.Read(), date, day)
            .Single(p => p.Lesson.Number == 2).Selected;
        void Visit(DaySchedule initial, Action<AutoRecordingWindow, Action<DaySchedule?>> check)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var window = new AutoRecordingWindow(pipe, client, () => { });
            var type = typeof(AutoRecordingWindow);
            void Set(string name, object? value) => type.GetField(name, flags)!.SetValue(window, value);
            Set("_querying", true);
            Set("_today", date);
            void Change(DaySchedule? schedule)
            {
                Set("_source", schedule);
                type.GetMethod("SetViewDate", flags)!.Invoke(window, [date, true]);
                window.UpdateLayout();
            }
            try
            {
                Exercise(window, _ =>
                {
                    ((DispatcherTimer)type.GetField("_timer", flags)!.GetValue(window)!).Stop();
                    window.Width = 840;
                    window.Height = 600;
                    window.AutoSections.SelectedIndex = 1;
                    Change(initial);
                    check(window, Change);
                    window.Shutdown();
                });
            }
            finally { if (window.IsVisible) window.Shutdown(); }
        }
        void Tap(Button button)
        {
            Assert(button.IsVisible && button.IsEnabled, $"unavailable {button.Name}");
            Press(button);
            button.UpdateLayout();
        }
        try
        {
            store.Save(book);
            Visit(a, (window, change) =>
            {
                Assert(Matches(a) && !Matches(b), "unexpected original weekly plan");
                var before = File.ReadAllBytes(path);
                window.RuleList.SelectedIndex = 1;
                window.AllSubjects.IsChecked = false;
                window.Subjects.SelectedIndex = 0;
                window.Subjects.UnselectAll();
                window.AllSubjects.IsChecked = true;
                Assert(window.RestoreRule.Visibility == Visibility.Collapsed, "clearing an unsaved selection left a profile behind");
                window.RuleList.SelectedIndex = 0;
                change(b);
                Tap(window.ReselectSubjects);
                window.Subjects.SelectedIndex = 0;
                change(a);
                Tap(window.ReselectSubjects);
                window.Subjects.SelectedIndex = 0;
                Assert(window.RestoreRule.Visibility == Visibility.Collapsed && window.SaveMargins.IsEnabled,
                    "returning to the saved subject left a pending reselection");
                Checks.Add("Weekly profiles: selecting then clearing and reselecting the original subject leave no pending edit");
                change(b);
                window.RuleName.Text = "数学周练（改）";
                Tap(window.ApplyRules);
                Assert(window.SubjectReview.IsVisible && !window.RuleSubjectChoices.IsVisible &&
                    before.SequenceEqual(File.ReadAllBytes(path)), "direct switch rebound a saved filter");
                change(a with { Lessons = [a.Lessons[1]] });
                Assert(!window.SubjectReview.IsVisible && window.Subjects.SelectedItems.Count == 1,
                    "same profile with no math today lost the saved selection");
                Tap(window.ApplyRules);
                Assert(Matches(a) && Saved().Name == "数学周练（改）", "missing subject blocked a valid rename");
                change(null);
                window.RuleName.Text = "数学周练";
                Tap(window.ApplyRules);
                Assert(Saved().Name == "数学周练" && Matches(a) && !Matches(b), "offline rename lost the original profile");
                window.RuleEnabled.IsChecked = false;
                Tap(window.ApplyRules);
                Assert(!Saved().Enabled && Saved().ProfileId == a.ProfileId &&
                    Saved().Filter.SubjectIds is [var retained] && retained == idA && !Matches(a),
                    "disabling offline lost the original subject or left the rule active");
                window.RuleEnabled.IsChecked = true;
                Tap(window.ApplyRules);
                Assert(Matches(a) && !Matches(b), "re-enabling offline changed the subject filter");
                Checks.Add("Weekly profiles: offline disable and re-enable preserve the original subject and plan");
                change(a);
                window.RuleKind.SelectedIndex = 1;
                window.RuleStart.Text = "12:00";
                window.RuleEnd.Text = "12:40";
                Tap(window.ApplyRules);
                Tap(window.ApplyRules);
                Assert(Saved() is { IsFixed: true, ProfileId: null } && Saved().DormantSubjectProfileId == a.ProfileId &&
                    Saved().Filter.SubjectIds is [var id] && id == idA &&
                    CalendarRecordingPlanner.Build(store.Read(), date, null).Single() is { Selected: true, Fixed: true },
                    "fixed schedule depended on a timetable or discarded the original filter");
            });
            Checks.Add("Weekly profiles: direct switch blocked, missing-day subject and offline rename preserved, fixed plan works without a timetable");

            var fixedRule = Saved();
            Visit(b, (window, change) =>
            {
                window.RuleKind.SelectedIndex = 0;
                window.UpdateLayout();
                var before = File.ReadAllBytes(path);
                Tap(window.ApplyRules);
                Assert(window.ReselectSubjects.IsKeyboardFocused && before.SequenceEqual(File.ReadAllBytes(path)),
                    "reopening in another profile did not require an explicit choice");
                Snapshot(window, "weekly-profile-review.png");
                change(null);
                Tap(window.ApplyRules);
                Assert(window.SubjectReview.IsVisible && !window.ReselectSubjects.IsVisible &&
                    before.SequenceEqual(File.ReadAllBytes(path)), "a fixed rule was rebound offline");
                change(a);
                Assert(window.Subjects.SelectedIndex == 0 && !window.SubjectReview.IsVisible,
                    "returning to the original profile lost its filter");
                change(b with { Lessons = a.Lessons });
                Assert(window.SubjectReview.IsVisible, "identical IDs bypassed a profile mismatch");
                change(b);
                Tap(window.ReselectSubjects);
                Assert(window.Subjects.SelectedItems.Count == 0 && window.AllSubjects.IsChecked == false,
                    "reselection guessed a subject by name");
                Tap(window.ApplyRules);
                Assert(before.SequenceEqual(File.ReadAllBytes(path)), "unfinished reselection overwrote a fixed rule");
                window.Subjects.SelectedIndex = 0;
                window.RuleList.SelectedIndex = 1;
                window.RuleList.SelectedIndex = 0;
                change(a);
                Tap(window.ApplyRules);
                Assert(before.SequenceEqual(File.ReadAllBytes(path)) && window.SubjectReview.IsVisible,
                    "a parked draft took on the latest timetable identity");
                change(b);
                Assert(window.Subjects.SelectedIndex == 0 && window.Subjects.SelectedItems.Count == 1, "B draft lost its selection");
                window.RuleSubjectPanel.BringIntoView();
                window.UpdateLayout();
                Snapshot(window, "weekly-profile-reselected.png");
                Tap(window.ApplyRules);
                var saved = Saved();
                Assert(saved.ProfileId == b.ProfileId && saved.DormantSubjectProfileId is null &&
                    saved.Filter.SubjectIds is [var id] && id == idB && Matches(b) && !Matches(a),
                    "reselecting B did not produce a B-only math plan");
            });
            Checks.Add("Weekly profiles: reopen, return, equal names and IDs, unfinished and parked reselection, verified B-only plan");

            store.Save(book with { Recurring = [fixedRule with { DormantSubjectProfileId = null }] });
            Visit(a, (window, change) =>
            {
                window.RuleKind.SelectedIndex = 0;
                window.UpdateLayout();
                Tap(window.ApplyRules);
                Assert(Saved().IsFixed && window.SubjectReviewText.Text.Contains("无法确认"),
                    "a legacy filter with matching IDs was silently adopted");
                Tap(window.ReselectSubjects);
                window.Subjects.SelectedIndex = 0;
                window.AllSubjects.IsChecked = true;
                Tap(window.ApplyRules);
                Assert(Saved().Filter is { AllSubjects: true, SubjectIds.Length: 0 } && Matches(a),
                    "explicit all-subject choice retained unknown subject IDs");
                window.RuleKind.SelectedIndex = 1;
                Tap(window.ApplyRules);
                change(b);
                window.RuleKind.SelectedIndex = 0;
                Tap(window.ApplyRules);
                Assert(Saved().Filter.AllSubjects && Matches(b), "all-subject rule with no IDs required unnecessary reselection");
            });
            Checks.Add("Weekly profiles: legacy filter needs review even with matching IDs, all subjects remains usable");

            store.Save(book with { Recurring = [fixedRule] });
            Visit(b, (window, change) =>
            {
                window.RuleKind.SelectedIndex = 0;
                window.UpdateLayout();
                Tap(window.ReselectSubjects);
                window.RuleEnabled.IsChecked = false;
                Tap(window.ApplyRules);
                Assert(Saved() is { Enabled: false, IsFixed: false, Filter: { AllSubjects: false, SubjectIds.Length: 0 } }
                    && Saved().ProfileId == b.ProfileId && !Matches(b), "disabled reselection retained A subjects or was blocked");
                window.RuleEnabled.IsChecked = true;
                change(null);
                Tap(window.ApplyRules);
                Assert(!Saved().Enabled && window.RuleSubjectsError.Text.Contains("加载课表") &&
                    window.AllSubjects.IsKeyboardFocused, "offline empty filter was enabled or lacked a usable alternative");
            });
            Checks.Add("Weekly profiles: disabled reselection may remain empty, offline activation still requires a choice");

            var prior = Enumerable.Range(0, 64).Select(_ => Guid.NewGuid()).ToArray();
            store.Save(book with { Recurring = [rule with { Filter = new(AllSubjects: true, SubjectIds: prior) }] });
            Visit(a, (window, _) =>
            {
                window.AllSubjects.IsChecked = false;
                window.Subjects.SelectedItems.Add(window.Subjects.Items[0]);
                var before = File.ReadAllBytes(path);
                Tap(window.ApplyRules);
                Assert(window.RuleSubjectsError.Text.Contains("64") && before.SequenceEqual(File.ReadAllBytes(path)),
                    "a 65th subject did not point to the filter");
                window.AllSubjects.IsChecked = true;
                window.RuleName.Text = "全部课程";
                Tap(window.ApplyRules);
                Assert(Saved().Name == "全部课程" && Saved().Filter.SubjectIds!.SequenceEqual(prior) && Matches(a),
                    "inactive draft subjects blocked the all-subject plan or changed its saved selection");
            });
            Checks.Add("Weekly profiles: reject excess subjects at the field and ignore hidden edits in an all-subject plan");
        }
        finally
        {
            client.Detach();
            foreach (string file in new[] { path, preview, path + ".tmp", preview + ".tmp" })
                if (File.Exists(file)) File.Delete(file);
        }
    }
}
