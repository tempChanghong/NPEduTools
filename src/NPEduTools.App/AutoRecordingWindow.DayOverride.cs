using System.IO;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private sealed record DayMargin(int Before, int After)
    {
        public override string ToString() => Before == 0 && After == 0 ? "按上课时间录制" : $"课前 {Before} 分钟 · 课后 {After} 分钟";
    }

    private (string Key, LessonSlot Lesson)? _dayTarget;
    private bool _settingDayMargins;

    private void DayMarginsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingDayMargins || !_ready) return;
        DayOverrideFeedback.Text = "";
        RefreshDayOverride();
    }

    private void RefreshDayOverride()
    {
        var row = Plans.SelectedItem as PlanRow;
        bool same = row is not null && _dayTarget == (row.Key, row.Lesson);
        if (!same) DayOverrideFeedback.Text = "";
        _dayTarget = row is null ? null : (row.Key, row.Lesson);
        DayOverrideActions.IsEnabled = DayMargins.IsEnabled = _writable;
        DayInclude.IsEnabled = DayExclude.IsEnabled = DayInherit.IsEnabled = false;
        DayPreview.Text = "选中课程，查看当天录制时间";
        if (row is null || row.Number == 0 || ViewSource is not { } source || source.ProfileId == Guid.Empty ||
            source.Date != _viewDate)
        {
            DayMarginPicker.Visibility = Visibility.Collapsed;
            return;
        }

        DayInherit.IsEnabled = _book.Overrides.Any(o => o.ProfileId == source.ProfileId && o.Date == source.Date && o.Number == row.Number);
        if (!row.Lesson.Enabled || !source.Lessons.Contains(row.Lesson))
        {
            DayMarginPicker.Visibility = Visibility.Collapsed;
            DayPreview.Text = DayInherit.IsEnabled ? "原课程已停用或移除，可恢复每周安排。" : "这节课已停用。";
            return;
        }

        var options = CalendarRecordingPlanner.DayMarginOptions(_book, source, row.Lesson);
        var choices = options.Select(m => new DayMargin(m.Before, m.After)).ToArray();
        if (choices.Length == 0)
        {
            var defaults = new RecordingRules();
            choices = [new(0, 0), new(defaults.BeforeMinutes, defaults.AfterMinutes)];
        }
        if (!same || DayMargins.ItemsSource is not DayMargin[] previous || !previous.SequenceEqual(choices))
        {
            _settingDayMargins = true;
            try
            {
                DayMargins.ItemsSource = choices;
                DayMargins.SelectedIndex = choices.Length == 1 ? 0 : -1;
            }
            finally { _settingDayMargins = false; }
        }
        DayMarginPicker.Visibility = choices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        DayExclude.IsEnabled = true;
        if (DayMargins.SelectedItem is not DayMargin margin)
        {
            DayPreview.Text = options.Length == 0 ? $"{row.Subject} · 没有匹配的每周规则" : $"{row.Subject} · 每周规则的时长不同";
            return;
        }

        // Preview exactly the change we will save, including pauses, conflicts and neighbouring lessons.
        var proposed = WithDayOverride(_book, source, row.Lesson, "Include", margin);
        if (CalendarRecordingPlanner.Validate(proposed) is { } error) { DayPreview.Text = error; return; }
        var plan = CalendarRecordingPlanner.Build(proposed, source.Date, source).Single(p => p.Lesson.Number == row.Number);
        DayInclude.IsEnabled = true;
        DayPreview.Text = $"{row.Subject} · " + (plan.Conflict ? "时段冲突，暂不录制" :
            !plan.Selected ? $"暂不录制 · {plan.Reason}" :
            (row.Skipped ? "已跳过 · 计划时段 " : row.Scheduled ? "预计录制 " : "若选择录制，预计 ") + $"{plan.Start:HH:mm}–{plan.End:HH:mm}" +
                (string.IsNullOrEmpty(plan.OverlapNotice) ? "" : " · 已按相邻时段调整"));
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
        if (sender is not Button { IsEnabled: true, Tag: string mode } || ViewSource is not { } source ||
            _viewDate != source.Date || Plans.SelectedItem is not PlanRow row || _dayTarget != (row.Key, row.Lesson)) return;
        var margin = DayMargins.SelectedItem as DayMargin;
        if (mode == "Include" && margin is null) return;
        ChangeBook(b =>
        {
            if (mode != "Inherit" && (!row.Lesson.Enabled || !source.Lessons.Contains(row.Lesson)))
                throw new InvalidDataException("课表已变化，请重新选择课程。");
            return WithDayOverride(b, source, row.Lesson, mode, margin);
        }, mode == "Inherit" ? $"{row.Subject} · 已恢复每周安排。" :
            $"{row.Subject} · 已保存当天{(mode == "Include" ? "录制" : "不录")}，执行前会核对生效课表。",
            (message, error) =>
            {
                DayOverrideFeedback.Text = message;
                DayOverrideFeedback.SetResourceReference(TextBlock.ForegroundProperty, error ? "TeacherErrorBrush" : "TeacherAccentBrush");
            });
    }
}
