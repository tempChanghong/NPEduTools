using System.IO;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private static string DayPlanDescription(PlannedRecording plan)
    {
        // Preserve conflict details, retimed lessons and names supplied by the teacher.
        string prefix = plan.Conflict ? "待调整冲突 · " : plan.OverlapNotice.Length > 0 ? "重叠已处理 · " : "";
        string source = plan.Sources.Length == 0 ? "" : plan.Sources + " · ";
        return prefix + (plan.Reason switch
        {
            "单日明确录制（覆盖周期及默认排除）" => "当天录制",
            "单日明确不录" => "当天不录",
            "未匹配周期规则" => "没有匹配的每周安排",
            "周期规则已纳入" => source + "按每周安排录制",
            "按学校时间执行，不使用科目排除或课前课后余量" when plan.Fixed =>
                plan.Sources == "指定日期固定时段" ? "单次录课" : "每周固定时段",
            "本日仅执行明确安排" => "当天只录手动安排",
            _ => source + plan.Reason
        });
    }

    private sealed record DayMargin(int Before, int After)
    {
        public override string ToString() => Before == 0 && After == 0 ? "按上课时间录制" : $"课前 {Before} 分钟 · 课后 {After} 分钟";
    }

    private (Guid Profile, string Key, LessonSlot Lesson)? _dayTarget;
    private bool _settingDayMargins, _choosingMargin;

    private void DayMarginsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingDayMargins || !_ready) return;
        DayFeedback(DayOverrideFeedback, "");
        RefreshDayOverride();
    }

    private void RefreshDayOverride()
    {
        var row = Plans.SelectedItem as PlanRow;
        CourseEditor.Visibility = Visibility.Collapsed;
        DayOverrideActions.IsEnabled = DayMargins.IsEnabled = _writable;
        DayInclude.IsEnabled = DayExclude.IsEnabled = DayInherit.IsEnabled = ApplyDayMargin.IsEnabled = false;
        if (row is null || row.Number == 0 || ViewSource is not { } source || source.ProfileId == Guid.Empty ||
            source.Date != _viewDate)
        {
            DayFeedback(DayOverrideFeedback, "");
            _dayTarget = null;
            return;
        }

        CourseEditor.Visibility = Visibility.Visible;
        var target = (source.ProfileId, row.Key, row.Lesson);
        bool same = _dayTarget == target;
        if (!same)
        {
            _choosingMargin = false;
            DayFeedback(DayOverrideFeedback, "");
        }
        _dayTarget = target;
        DayCourse.Text = $"{row.Subject}   {row.ClassTime}   ·   {source.Date:M月d日}";
        var saved = _book.Overrides.FirstOrDefault(o => o.ProfileId == source.ProfileId && o.Date == source.Date && o.Number == row.Number);
        DayInherit.Content = OnlyExplicit.IsChecked == true ? "按当天设置" : "按每周安排";
        DayInherit.IsChecked = saved is null;
        DayInclude.IsChecked = saved?.Mode == "Include";
        DayExclude.IsChecked = saved?.Mode == "Exclude";
        DayInherit.IsEnabled = saved is not null || row.Lesson.Enabled;
        DayMarginPicker.Visibility = Visibility.Collapsed;
        if (!row.Lesson.Enabled || !source.Lessons.Contains(row.Lesson))
        {
            DayPreview.Text = saved is not null ? "原课程已停用或移除，可清除单节设置。" : "这节课已停用。";
            return;
        }
        DayInclude.IsEnabled = DayExclude.IsEnabled = true;
        // Include keeps its original margins. Offer the weekly alternatives as well when editing it.
        var weekly = saved?.Mode == "Include" ? _book with { Overrides = _book.Overrides.Where(o => o != saved).ToArray() } : _book;
        var options = CalendarRecordingPlanner.DayMarginOptions(weekly, source, row.Lesson);
        var choices = options.Select(m => new DayMargin(m.Before, m.After)).ToArray();
        if (choices.Length == 0)
        {
            var defaults = new RecordingRules();
            choices = [new(0, 0), new(defaults.BeforeMinutes, defaults.AfterMinutes)];
        }
        var applied = saved?.Mode == "Include" ? new DayMargin(saved.BeforeMinutes, saved.AfterMinutes) : null;
        if (applied is not null && !choices.Contains(applied)) choices = [applied, .. choices];
        if (!same || DayMargins.ItemsSource is not DayMargin[] previous || !previous.SequenceEqual(choices))
        {
            _settingDayMargins = true;
            try
            {
                DayMargins.ItemsSource = choices;
                DayMargins.SelectedIndex = choices.Length == 1 ? 0 : applied is null ? -1 : Array.IndexOf(choices, applied);
            }
            finally { _settingDayMargins = false; }
        }

        bool choosing = choices.Length > 1 && (_choosingMargin || applied is not null);
        DayMarginPicker.Visibility = choosing ? Visibility.Visible : Visibility.Collapsed;
        DayPreview.Text = row.Skipped ? "这节课已跳过" : row.Scheduled ? $"预计录制 {row.CaptureTime}" : row.Status;
        if (!choosing) return;
        MarginHint.Visibility = DayMargins.SelectedIndex < 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyDayMargin.Content = applied is null ? "确认录制" : "应用时长";
        if (_choosingMargin && applied is null) DayInclude.IsChecked = true;
        if (DayMargins.SelectedItem is not DayMargin margin)
        {
            DayPreview.Text = options.Length == 0 ? "还未保存，请选择录制时长。" : "每周安排的时长不同，请先选择本次时长。";
            return;
        }
        if (margin == applied && saved!.OriginalStart == row.Lesson.Start && saved.OriginalEnd == row.Lesson.End && saved.Subject == row.Subject) return;
        var proposed = WithDayOverride(_book, source, row.Lesson, "Include", margin);
        if (CalendarRecordingPlanner.Validate(proposed) is { } error) { DayPreview.Text = error; return; }
        var plan = CalendarRecordingPlanner.Build(proposed, source.Date, source).Single(p => p.Lesson.Number == row.Number);
        ApplyDayMargin.IsEnabled = _writable;
        DayPreview.Text = plan.Conflict ? "时段冲突，暂不录制" : !plan.Selected ? plan.Reason :
            (row.Skipped ? "已跳过 · 计划时段 " : "确认后预计录制 ") + $"{plan.Start:HH:mm}–{plan.End:HH:mm}" +
            (string.IsNullOrEmpty(plan.OverlapNotice) ? "" : " · 已按相邻时段调整");
    }

    private static RecordingPlanBook WithDayOverride(RecordingPlanBook book, DaySchedule source, LessonSlot lesson,
        string mode, DayMargin? margin)
    {
        var others = book.Overrides.Where(o => o.Date != source.Date || o.ProfileId != source.ProfileId || o.Number != lesson.Number);
        if (mode == "Inherit") return book with { Overrides = others.ToArray() };
        var item = new LessonDateOverride(Guid.NewGuid(), source.ProfileId, source.Date, lesson.Number,
            lesson.Start, lesson.End, lesson.Subject, mode, margin?.Before ?? 0, margin?.After ?? 0);
        return book with { Overrides = others.Append(item).ToArray() };
    }

    private void OverrideClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Control { IsEnabled: true, Tag: string mode } || !_writable || ViewSource is not { } source ||
            _viewDate != source.Date || Plans.SelectedItem is not PlanRow { Number: > 0 } row ||
            _dayTarget != (source.ProfileId, row.Key, row.Lesson)) { RefreshDayOverride(); return; }

        var saved = _book.Overrides.FirstOrDefault(o => o.ProfileId == source.ProfileId && o.Date == source.Date && o.Number == row.Number);
        if (sender == DayInclude && DayMargins.Items.Count > 1)
        {
            _choosingMargin = true;
            DayFeedback(DayOverrideFeedback, "");
            RefreshDayOverride();
            DayMargins.Focus();
            CourseEditor.BringIntoView();
            return;
        }
        if (sender != ApplyDayMargin && mode == (saved?.Mode ?? "Inherit") &&
            (saved is null || saved.OriginalStart == row.Lesson.Start && saved.OriginalEnd == row.Lesson.End && saved.Subject == row.Subject))
        {
            _choosingMargin = false;
            RefreshDayOverride();
            return;
        }
        var margin = DayMargins.SelectedItem as DayMargin;
        if (mode == "Include" && margin is null) { RefreshDayOverride(); return; }
        _choosingMargin = false;
        bool changed = ChangeBook(b =>
        {
            if (mode != "Inherit" && (!row.Lesson.Enabled || !source.Lessons.Contains(row.Lesson)))
                throw new InvalidDataException("课表已变化，请重新选择课程。");
            return WithDayOverride(b, source, row.Lesson, mode, margin);
        }, mode == "Inherit" ? $"{row.Subject} · 已清除单节设置。" :
            $"{row.Subject} · 已保存当天{(mode == "Include" ? "录制" : "不录")}。不会开启自动录课。",
            (text, error) => DayFeedback(DayOverrideFeedback, text, error));
        if (changed && mode != "Include" && DayMargins.Items.Count > 1)
        {
            _settingDayMargins = true;
            try { DayMargins.SelectedIndex = -1; }
            finally { _settingDayMargins = false; }
        }
        RefreshDayOverride();
        DayOverrideFeedback.BringIntoView();
    }
}
