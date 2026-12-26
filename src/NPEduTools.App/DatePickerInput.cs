using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace NPEduTools.App;

// A DatePicker replaces invalid text with its previous selection before the save button
// receives Click. Keep the rejected draft separate from the value used by the calendar.
internal sealed class DatePickerInput
{
    private readonly DatePicker _picker;
    private readonly Action _edited;
    private readonly Action _selected;
    private bool _loading, _reverting;
    private DateTime? _beforeCalendar;
    private DatePickerTextBox? Input => _picker.Template?.FindName("PART_TextBox", _picker) as DatePickerTextBox;
    public string? Rejected { get; private set; }

    public DatePickerInput(DatePicker picker, Action edited, Action selected)
    {
        _picker = picker;
        _edited = edited;
        _selected = selected;
        picker.SelectedDateChanged += (_, _) =>
        {
            if (_loading) return;
            Rejected = null;
            _reverting = false;
            _selected();
        };
        picker.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, e) =>
        {
            if (_loading || _reverting || e.OriginalSource is not DatePickerTextBox { IsLoaded: true }) return;
            Rejected = null;
            _edited();
        }), true);
        picker.DateValidationError += (_, e) => Reject(e.Text);
        picker.PreviewLostKeyboardFocus += (_, _) => PrepareCommit();
        picker.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Down) PrepareCommit();
        };
        picker.PreviewMouseDown += (_, _) =>
        {
            if (Input is { IsMouseOver: false }) PrepareCommit();
        };
        picker.AddHandler(UIElement.LostFocusEvent, new RoutedEventHandler((_, _) => FinishEditing()), true);
        picker.AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key == Key.Enter) FinishEditing();
        }), true);
        picker.CalendarOpened += (_, _) =>
        {
            // Choosing the previous date must count as a correction too.
            if (Rejected is not { } text) return;
            _beforeCalendar = picker.SelectedDate;
            Load(null, text);
        };
        picker.CalendarClosed += (_, _) =>
        {
            if (Rejected is { } text && _beforeCalendar is { } date) Load(date, text);
            _beforeCalendar = null;
        };
        picker.Loaded += (_, _) => RestoreText();
    }

    private void Reject(string text)
    {
        if (_loading) return;
        Rejected = text;
        _reverting = true;
        _edited();
        // Also covers validation initiated by automation, without a focus or key event.
        _picker.Dispatcher.InvokeAsync(FinishRollback);
    }

    private void PrepareCommit()
    {
        if (_loading || _reverting || Input is not { } input) return;
        string text = input.Text.Trim();
        if (text.Length == 0) { input.Text = ""; return; }
        // WPF infers the first day or the local year for two-part numeric dates.
        // It also reformats out-of-range dates before reporting them. Keep the original
        // draft and let WPF commit the previous selection in both cases.
        bool outsideRange = (_picker.DisplayDateStart.HasValue || _picker.DisplayDateEnd.HasValue) &&
            DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var date) &&
            (date.Date < _picker.DisplayDateStart?.Date || date.Date > _picker.DisplayDateEnd?.Date);
        if (!IsPartial(text) && !outsideRange) return;
        string raw = input.Text;
        Load(_picker.SelectedDate);
        Reject(raw);
    }

    private void FinishEditing()
    {
        FinishRollback();
        // Clearing an invalid entry can leave the calendar at null without raising a change.
        if (!_loading && Rejected is null && _picker.SelectedDate is null && string.IsNullOrWhiteSpace(Input?.Text))
            _selected();
    }

    private void FinishRollback()
    {
        if (!_reverting) return;
        _reverting = false;
        RestoreText();
    }

    private void RestoreText()
    {
        if (Rejected is not { } text || Input is not { } input || input.Text == text) return;
        _loading = true;
        try { input.Text = text; }
        finally { _loading = false; }
    }

    public void Load(DateTime? date, string? rejected = null)
    {
        _loading = true;
        try
        {
            _reverting = false;
            Rejected = rejected;
            _picker.SelectedDate = date;
            // A reset to the same SelectedDate does not raise SelectedDateChanged.
            if (Input is { } input)
                input.Text = rejected ?? date?.ToString("d", CultureInfo.CurrentCulture) ?? "";
        }
        finally { _loading = false; }
    }

    private static bool IsPartial(string text) => Regex.IsMatch(text, @"^\d{1,4}\s*[-./年月]\s*\d{1,4}\s*[-./月日]?$");

    public bool Pending
    {
        get
        {
            if (Rejected is not null) return true;
            if (Input is not { } input) return false;
            if (string.IsNullOrWhiteSpace(input.Text)) return _picker.SelectedDate.HasValue;
            return IsPartial(input.Text.Trim()) || !DateTime.TryParse(input.Text, CultureInfo.CurrentCulture, out var date) ||
                date.Date != _picker.SelectedDate?.Date;
        }
    }

    public DateTime? ConfirmedDate => Pending ? null : _picker.SelectedDate;

    public string DateError(string field, bool required = false)
    {
        if (Rejected is null && (!required || ConfirmedDate.HasValue)) return "";
        string text = (Rejected ?? Input?.Text ?? "").Trim();
        if (text.Length == 0) return $"请选择{field}。";
        if (IsPartial(text)) return $"请填写完整的{field}（年、月、日）。";
        if (text.TrimEnd('日').Split(['/', '-', '.', '年', '月']) is [var y, var m, var d] &&
            int.TryParse(y, out int year) && year is >= 1 and <= 9999 &&
            int.TryParse(m, out int month) && month is >= 1 and <= 12 &&
            int.TryParse(d, out int day) && day > DateTime.DaysInMonth(year, month))
            return $"{month} 月没有 {day} 日，请重新选择{field}。";
        if (Rejected is null && DateTime.TryParse(text, CultureInfo.CurrentCulture, out _))
            return $"请按回车确认{field}，或用日历选择。";
        return $"{field}无效，请重新输入或用日历选择。";
    }

    public void Focus(FrameworkElement? message = null)
    {
        _picker.BringIntoView();
        Input?.Focus();
        if (message is not null)
        {
            message.UpdateLayout();
            message.BringIntoView(new Rect(0, 0, message.ActualWidth, message.ActualHeight + 10));
        }
    }
}
