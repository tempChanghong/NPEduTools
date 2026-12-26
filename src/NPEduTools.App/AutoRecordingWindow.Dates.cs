namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private DatePickerInput _fromInput = null!, _untilInput = null!, _pauseInput = null!, _dayInput = null!;

    private void InitializePlanDates()
    {
        _fromInput = new(RuleFrom, RuleDateEdited, RuleDateEdited);
        _untilInput = new(RuleUntil, RuleDateEdited, RuleDateEdited);
        _pauseInput = new(PauseThrough, PauseEdited, PauseEdited);
        _dayInput = new(PlanDate, RefreshDateTarget, PlanDateChanged);
    }

    private void RuleDateEdited()
    {
        if (_setting) return;
        ShowRuleDateErrors();
        CaptureRuleDraft();
    }

    private void ShowRuleDateErrors()
    {
        DayFeedback(RuleFromError, _fromInput.DateError("生效日期"), true);
        DayFeedback(RuleUntilError, _untilInput.DateError("结束日期"), true);
    }

    private bool CheckRuleDates()
    {
        if (_fromInput.Pending || _untilInput.Pending)
        {
            var first = _fromInput.Pending ? _fromInput : _untilInput;
            if (first.Rejected is null)
                DayFeedback(first == _fromInput ? RuleFromError : RuleUntilError, "请按回车确认日期，或用日历选择。", true);
            first.Focus(first == _fromInput ? RuleFromError : RuleUntilError);
            return false;
        }
        if (RuleFrom.SelectedDate > RuleUntil.SelectedDate)
        {
            DayFeedback(RuleUntilError, "结束日期不能早于生效日期。", true);
            _untilInput.Focus(RuleUntilError);
            return false;
        }
        return true;
    }

    private void RefreshDateTarget()
    {
        bool pending = _dayInput.Pending;
        DayActions.IsEnabled = DayEditors.IsEnabled = SkippedLessons.IsEnabled = !pending && PlanDate.SelectedDate.HasValue;
        if (_dayInput.Rejected is not null)
        {
            DayFeedback(PlanDateError, _today is { } today
                ? $"请选择 {today:yyyy-MM-dd} 至 {today.AddDays(30):yyyy-MM-dd} 之间的有效日期。"
                : _dayInput.DateError("课程日期"), true);
            Dispatcher.InvokeAsync(() =>
            {
                if (PlanDateError.IsVisible && _dayInput.Rejected is not null &&
                    (Plans.IsKeyboardFocusWithin || PlanDate.IsKeyboardFocusWithin))
                    DayScroll.ScrollToTop();
            });
        }
        else if (pending)
            DraftFeedback(PlanDateError, "按回车确认日期后再修改当天安排。");
        else DayFeedback(PlanDateError, "");
    }
}
