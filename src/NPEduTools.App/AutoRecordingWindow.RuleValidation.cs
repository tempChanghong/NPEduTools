using System.Windows;
using System.Windows.Controls;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private TextBlock? _ruleFieldError;

    private void ClearRuleFieldError()
    {
        if (_ruleFieldError is null) return;
        DayFeedback(_ruleFieldError, "");
        _ruleFieldError = null;
    }

    private bool RuleFieldError(Control field, TextBlock message, string text)
    {
        ClearPlanFeedback();
        ClearRuleFieldError();
        _ruleFieldError = message;
        DayFeedback(message, text, true);
        RuleScroll.UpdateLayout();
        field.Focus();
        // Include the message and focus ring even when the editor is scrolled to the other end.
        if (field.IsVisible && message.IsVisible)
        {
            double bottom = message.TranslatePoint(new Point(0, message.ActualHeight), field).Y;
            double top = field is TextBox ? 32 : 6;
            // Fit as many choices as possible without scrolling the checkbox or error away.
            if (field == AllSubjects && Subjects.HasItems)
            {
                double listBottom = Subjects.TranslatePoint(new Point(0, Subjects.ActualHeight), field).Y;
                bottom = Math.Max(bottom, Math.Min(listBottom, RuleScroll.ViewportHeight - top - 12));
            }
            field.BringIntoView(new Rect(-4, -top, field.ActualWidth + 8, Math.Max(bottom, field.ActualHeight) + top + 10));
        }
        return false;
    }

    private bool CheckRuleMargins()
    {
        if (LeadMinutes.SelectedItem is int && TailMinutes.SelectedItem is int) return true;
        RecordingMarginsDetails.IsExpanded = true;
        return LeadMinutes.SelectedItem is not int
            ? RuleFieldError(LeadMinutes, RuleMarginError, "请选择提前录制的分钟数。")
            : RuleFieldError(TailMinutes, RuleMarginError, "请选择课后续录的分钟数。");
    }

    // Check only the rule being saved. Existing plans with empty filters must remain
    // readable, and a margin-only save must not commit or validate an unrelated draft.
    private bool CheckRuleFields(bool fixedTime, out TimeOnly? start, out TimeOnly? end, out int[]? numbers)
    {
        start = end = null;
        numbers = null;
        ClearPlanFeedback();
        ClearRuleFieldError();
        if (!fixedTime && !CheckRuleMargins()) return false;
        if (CalendarRecordingPlanner.ValidateRuleName(RuleName.Text.Trim()) is { } nameError)
            return RuleFieldError(RuleName, RuleNameError, nameError);
        if (!CheckRuleDates()) return false;
        if (fixedTime)
        {
            if (!TryReadTime(RuleStart.Text, out var from))
                return RuleFieldError(RuleStart, RuleStartError, "请填写开始时间，例如 09:00。");
            if (!TryReadTime(RuleEnd.Text, out var until))
                return RuleFieldError(RuleEnd, RuleEndError, "请填写结束时间，例如 09:40。");
            if (until <= from)
                return RuleFieldError(RuleEnd, RuleEndError, "结束时间必须晚于开始时间。");
            start = from;
            end = until;
        }
        if (RuleEnabled.IsChecked == true && SelectedWeekdays == 0)
            return RuleFieldError((CheckBox)Weekdays.Children[0], WeekdaysError, "请至少选择一个生效星期。");
        if (fixedTime) return true;
        numbers = ParseLessonNumbers(Numbers.Text);
        if (numbers is null)
            return RuleFieldError(Numbers, NumbersError, "节次请填 1 到 64 的数字，多个节次用逗号隔开。");
        return CheckRuleSubjects();
    }
}
