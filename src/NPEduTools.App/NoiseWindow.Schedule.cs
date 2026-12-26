using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class NoiseWindow
{
    internal Func<DateTimeOffset> ReservationNow { get; set; } = () => DateTimeOffset.UtcNow;
    private bool _startEdited, _endEdited;
    private DateTime _defaultDay = DateTime.Today;
    private TextBox? _pickingTime;
    private int? _leadSeconds;

    private void ReadManualLead()
    {
        try { _leadSeconds = new ManualStudyPreferencesStore(ManualStudyPreferencesStore.PathFor(_pipe)).Read().DisplayLeadSeconds; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { _leadSeconds = null; }
    }

    internal void RefreshManualLead()
    {
        ReadManualLead();
        UpdateButtons();
    }

    private void TimeEdited(TextBox input)
    {
        if (_adjustingTime) return;
        if (input == ManualStartTime) _startEdited = true;
        else _endEdited = true;
        HideTimePicker();
        ManualDraftChanged();
    }

    private void DateEdited(bool start)
    {
        if (_adjustingTime) return;
        if (start) _startEdited = true;
        else _endEdited = true;
        ManualDraftChanged();
    }

    // A long-running classroom session can keep this page alive for several days.
    // Do not change a teacher's draft, an incomplete date, or a submitted reservation.
    private void RefreshReservationDate(DateTime today)
    {
        if (_defaultDay == today || ManualStartDate.IsKeyboardFocusWithin || ManualEndDate.IsKeyboardFocusWithin ||
            ManualStartDate.IsDropDownOpen || ManualEndDate.IsDropDownOpen || _pickingTime is not null) return;
        _adjustingTime = true;
        try
        {
            if (!_startEdited && _startDate.ConfirmedDate == _defaultDay) _startDate.Load(today);
            if (!_endEdited && _endDate.ConfirmedDate == _defaultDay) _endDate.Load(today);
            _defaultDay = today;
        }
        finally { _adjustingTime = false; }
    }

    private static bool TryClockTime(TextBox input, out TimeOnly time) =>
        TimeOnly.TryParseExact(input.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private void ChooseDay(object sender, RoutedEventArgs e)
    {
        if (!ReservationDays.IsEnabled || ReservationDays.Visibility != Visibility.Visible) return;
        bool booking = UseStart.IsChecked == true;
        var date = ReservationNow().LocalDateTime.Date.AddDays(sender == ChooseTomorrow ? 1 : 0);
        // Shift the whole interval on a date shortcut. A manual calendar edit still
        // affects only its endpoint, as does crossing midnight with a five-minute step.
        // Use the last selection only to preserve an overnight interval while correcting
        // rejected text. Both new dates come from the shortcut, never from that selection.
        var span = ManualEndDate.SelectedDate - ManualStartDate.SelectedDate;
        // Midnight can also separate a stale edited start from an untouched end that rolled forward.
        bool overnight = booking && span == TimeSpan.FromDays(1) &&
            TryClockTime(ManualStartTime, out var start) && TryClockTime(ManualEndTime, out var end) && end < start;
        _adjustingTime = true;
        try
        {
            if (booking) { _startDate.Load(date); _startEdited = true; }
            if (UseEnd.IsChecked == true || (!_endEdited && _endDate.ConfirmedDate.HasValue))
            {
                _endDate.Load(overnight ? date.AddDays(1) : date);
                _endEdited = true;
            }
        }
        finally { _adjustingTime = false; }
        ManualDraftChanged();
    }

    private bool TryReadReturnTime(out int? seconds)
    {
        seconds = null;
        if (NoManualReturn.IsChecked == true) return true;
        if (!int.TryParse(ManualHideMinutes.Text, out int minutes) || minutes is < 1 or > 180) return false;
        seconds = minutes * 60;
        return true;
    }

    private sealed record ReservationDraft(DateTimeOffset? Start = null, DateTimeOffset? End = null,
        int? Hide = null, string? Error = null);

    private ReservationDraft ReadDraft(DateTimeOffset now, int? hide)
    {
        DateTimeOffset? start = null, end = null;
        string field = "开始";
        try
        {
            if (UseStart.IsChecked == true) start = ReadLocalTime(_startDate, ManualStartTime.Text);
            field = "结束";
            if (UseEnd.IsChecked == true) end = ReadLocalTime(_endDate, ManualEndTime.Text);
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        { return new(Error: $"请检查{field}日期和时间，时间格式为 HH:mm。"); }
        var errorMessage = ManualStudyTiming.Validate(now, start, end, hide);
        if (_leadSeconds is null) errorMessage ??= "无法读取提前时间，请在「设备与连接」的「课堂工具」中重新保存。";
        return new(start, end, hide, errorMessage);
    }

    private void EditReturnTimeClicked(object sender, RoutedEventArgs e)
    {
        if (!EditReturnTime.IsVisible || !ManualHideMinutes.IsEnabled || _busy || _manualResultUnconfirmed) return;
        ManualReturnSettings.IsExpanded = true;
        ManualReturnSettings.UpdateLayout();
        ManualHideMinutes.Focus();
        ManualHideMinutes.SelectAll();
        // Focusing the text box requests its own scroll. Reveal the surrounding context last.
        var target = ManualReturnSettings.ActualHeight + 12 <= ManualPageScroll.ViewportHeight
            ? (FrameworkElement)ManualReturnSettings : ManualReturnEditor;
        target.BringIntoView(new Rect(0, 0, target.ActualWidth, target.ActualHeight + 12));
    }

    private bool UpdateReservationPreview(bool ready)
    {
        var now = ReservationNow();
        var today = now.LocalDateTime.Date;
        var selected = UseStart.IsChecked == true ? _startDate.ConfirmedDate : _endDate.ConfirmedDate;
        ChooseToday.IsChecked = selected == today;
        ChooseTomorrow.IsChecked = selected == today.AddDays(1);
        StartDateProblem.Text = UseStart.IsChecked == true ? _startDate.DateError("开始日期", required: true) : "";
        EndDateProblem.Text = UseEnd.IsChecked == true ? _endDate.DateError("结束日期", required: true) : "";
        // Polling may refresh the warning, but only the teacher opens the disclosure.
        bool validReturn = TryReadReturnTime(out int? hide);
        bool invalidReturn = !validReturn && ManualConfiguration.Visibility == Visibility.Visible;
        ManualReturnWarning.Text = invalidReturn ? "请检查返回时间" : "";
        System.Windows.Automation.AutomationProperties.SetName(ManualReturnSettings,
            invalidReturn ? "临时使用电脑后返回，请检查返回时间" : "临时使用电脑后返回");
        ManualReturnProblem.Text = invalidReturn ? "请输入 1–180 分钟，或勾选「不自动返回」。" : "";
        EditReturnTime.Visibility = invalidReturn && ManualConfiguration.IsEnabled && _pickingTime is null
            ? Visibility.Visible : Visibility.Collapsed;
        if (StartDateProblem.Text.Length > 0 || EndDateProblem.Text.Length > 0)
        {
            ManualTimeHint.Text = ManualDraftSummary.Text = ManualDraftProblem.Text = "";
            return false;
        }
        // The calendar can return focus to the date field after confirming a selection.
        var draft = ReadDraft(now, hide);
        bool valid = validReturn && _pickingTime is null && draft.Error is null;
        string summary = "", hint = "按 Windows 时间执行，最长 3 小时。学校定时自习优先。";
        if (ready && valid)
        {
            if (draft.Start is { } start)
            {
                var local = start.LocalDateTime;
                var date = local.Date == today ? "今天" : local.Date == today.AddDays(1) ? "明天" : local.ToString("yyyy/M/d");
                var end = (draft.End ?? start.Add(ManualStudyTiming.Limit)).LocalDateTime;
                string last = (end.Date > local.Date ? "次日 " : "") + end.ToString("HH:mm");
                summary = draft.End.HasValue
                    ? $"{date} {local:HH:mm} – {last} · {(draft.End.Value - start).TotalMinutes:0} 分钟"
                    : $"{date} {local:HH:mm} 开始 · 最晚 {last} 结束";
                summary = "待保存　" + summary;
                if (_leadSeconds is { } lead) hint = DisplayTiming(start, now, lead);
            }
            else if (draft.End is { } end) summary = $"现在开始 · {(end.LocalDateTime.Date > today ? "明天 " : "")}{end.LocalDateTime:HH:mm} 结束";
        }
        ManualTimeHint.Text = hint;
        ManualDraftSummary.Text = summary;
        ManualDraftProblem.Text = ready && _feedbackSource != FeedbackSource.TimeError && _pickingTime is null ? draft.Error ?? "" : "";
        return valid;
    }

    private static string DisplayTiming(DateTimeOffset start, DateTimeOffset now, int lead)
    {
        if (lead == 0) return "到点显示画面并开始监测。学校定时自习优先。";
        var display = start.AddSeconds(-lead).LocalDateTime;
        string when = start.AddSeconds(-lead) <= now ? "预约后立即" :
            (display.Date < start.LocalDateTime.Date ? "前一天 " : "") + display.ToString(lead % 60 == 0 ? "HH:mm" : "HH:mm:ss") + " ";
        return $"{when}显示画面，{start.LocalDateTime:HH:mm} 开始监测。学校定时自习优先。";
    }

    private void PickTime(object sender, RoutedEventArgs e)
    {
        if (_busy || _manualResultUnconfirmed) return;
        var input = sender == PickStartTime ? ManualStartTime : ManualEndTime;
        if (_pickingTime == input) { CloseTimePicker(sender, e); return; }
        _pickingTime = input;
        TimePickerLabel.Text = input == ManualStartTime ? "开始时间" : "结束时间";
        ManualHour.ItemsSource ??= Enumerable.Range(0, 24).Select(i => i.ToString("00")).ToArray();
        ManualMinute.ItemsSource ??= Enumerable.Range(0, 60).Select(i => i.ToString("00")).ToArray();
        bool valid = TryClockTime(input, out var time);
        ManualHour.SelectedIndex = valid ? time.Hour : -1;
        ManualMinute.SelectedIndex = valid ? time.Minute : -1;
        ApplyManualTime.IsEnabled = valid;
        ManualTimePicker.Visibility = Visibility.Visible;
        UpdateButtons();
        ManualTimePicker.BringIntoView();
        ManualHour.Focus();
    }

    private void PickedTimeChanged(object sender, SelectionChangedEventArgs e) =>
        ApplyManualTime.IsEnabled = ManualHour.SelectedIndex >= 0 && ManualMinute.SelectedIndex >= 0;

    private void HideTimePicker()
    {
        _pickingTime = null;
        ManualTimePicker.Visibility = Visibility.Collapsed;
    }

    private void CloseTimePicker(object sender, RoutedEventArgs e)
    {
        if (_pickingTime is not { } input || _busy || _manualResultUnconfirmed) return;
        HideTimePicker();
        if (sender == ApplyManualTime && ApplyManualTime.IsEnabled)
            input.Text = $"{ManualHour.SelectedItem}:{ManualMinute.SelectedItem}";
        UpdateButtons();
        (input == ManualStartTime ? PickStartTime : PickEndTime).Focus();
    }
}
