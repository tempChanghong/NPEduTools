using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    private DateOnly? DraftPause => PauseThrough.SelectedDate is { } date ? DateOnly.FromDateTime(date) : null;
    private string SavedExclusions => string.Join(Environment.NewLine, _book.ExcludedNames);
    private string? ViewedPause => _viewDate is { } date ? _book.PauseReason(date) : null;

    private void InitializePolicyEditors()
    {
        ExcludedNames.Text = SavedExclusions;
        PauseThrough.SelectedDate = _book.PauseThrough?.ToDateTime(TimeOnly.MinValue);
        ExcludedNames.TextChanged += (_, _) =>
        {
            RefreshExclusions();
            DraftFeedback(ExclusionsFeedback, SaveExclusions.IsEnabled ? "排除名单尚未保存。" : "");
        };
        PauseThrough.SelectedDateChanged += (_, _) => PauseEdited();
        PauseThrough.DateValidationError += (_, _) =>
            DayFeedback(PauseFeedback, "日期无效，未保存。请用日历选择截止日期。", true);
        // Typed text can precede SelectedDate until the editor loses focus.
        PauseThrough.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, args) =>
        {
            if (args.OriginalSource is DatePickerTextBox { IsKeyboardFocused: true }) PauseEdited();
        }), true);
    }

    private static void DraftFeedback(TextBlock block, string text)
    {
        block.Text = text;
        block.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        block.SetResourceReference(TextBlock.ForegroundProperty, "TeacherWarningBrush");
    }

    private void RefreshExclusions()
    {
        bool edited = ExcludedNames.Text != SavedExclusions;
        ExcludedNames.IsEnabled = _writable;
        SaveExclusions.IsEnabled = _writable && edited;
        ResetExclusions.Visibility = edited ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshPolicyEditors()
    {
        RefreshExclusions();
        PauseThrough.IsEnabled = _writable;
        PauseSummary.Text = _book.PauseThrough switch
        {
            null => "未设置日期暂停",
            { } until when _today > until => $"上次暂停已于 {until:yyyy-MM-dd} 结束",
            { } until => $"暂停至 {until:yyyy-MM-dd}（含当天），单次录课也暂停"
        };
        RefreshPauseActions();
    }

    private void RefreshPauseActions()
    {
        bool pending = HasPendingDateText();
        bool edited = DraftPause != _book.PauseThrough || pending;
        SavePause.IsEnabled = _writable && edited;
        SavePause.Content = !pending && edited && DraftPause is null ? "保存并清除日期" : "保存暂停日期";
        ResetPause.Visibility = edited ? Visibility.Visible : Visibility.Collapsed;
        ReleasePause.Visibility = !edited && _book.PauseThrough.HasValue ? Visibility.Visible : Visibility.Collapsed;
        ReleasePause.IsEnabled = _writable;
        ReleasePause.Content = _today > _book.PauseThrough ? "清除过期日期" : "解除日期暂停";
    }

    private bool HasPendingDateText()
    {
        if (!PauseThrough.IsLoaded || PauseThrough.Template?.FindName("PART_TextBox", PauseThrough) is not DatePickerTextBox input)
            return false;
        if (string.IsNullOrWhiteSpace(input.Text)) return DraftPause.HasValue;
        return !DateTime.TryParse(input.Text, PauseThrough.Language.GetSpecificCulture(), out var date) ||
            DateOnly.FromDateTime(date) != DraftPause;
    }

    private void PauseEdited()
    {
        RefreshPauseActions();
        DraftFeedback(PauseFeedback, SavePause.IsEnabled ? "暂停日期尚未保存。" : "");
    }

    private void ResetExclusionsClicked(object sender, RoutedEventArgs e)
    {
        ExcludedNames.Text = SavedExclusions;
        ExcludedNames.Focus();
    }

    private void ResetPauseClicked(object sender, RoutedEventArgs e)
    {
        PauseThrough.SelectedDate = _book.PauseThrough?.ToDateTime(TimeOnly.MinValue);
        PauseThrough.Focus();
    }

    private void ExclusionsClicked(object sender, RoutedEventArgs e)
    {
        if (!SaveExclusions.IsEnabled) return;
        ChangeBook(b => b with
        {
            ExcludedNames = ExcludedNames.Text.Split(['\r', '\n', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(CalendarRecordingPlanner.NormalizeSubject).Distinct().ToArray(),
            Subjects = b.Subjects.Where(s => s.Explicit).ToArray()
        }, "排除名单已保存。", (text, error) => DayFeedback(ExclusionsFeedback, text, error),
            () => ExcludedNames.Text = SavedExclusions);
    }

    private void PauseThroughClicked(object sender, RoutedEventArgs e)
    {
        if (!SavePause.IsEnabled) return;
        if (HasPendingDateText())
        {
            DayFeedback(PauseFeedback, "请先确认截止日期，或用日历重新选择。", true);
            return;
        }
        if (DraftPause == _book.PauseThrough) return;
        SavePauseDate(DraftPause);
    }

    private void ReleasePauseClicked(object sender, RoutedEventArgs e)
    {
        if (ReleasePause.Visibility != Visibility.Visible || _book.PauseThrough is null) return;
        SavePauseDate(null);
    }

    private void SavePauseDate(DateOnly? until)
    {
        bool expired = _book.PauseThrough < _today;
        ChangeBook(b => b with { PauseThrough = until }, until.HasValue ? "暂停日期已保存。" :
            expired ? "已清除过期日期。" : "已解除日期暂停。其他录课设置不变。",
            (text, error) => DayFeedback(PauseFeedback, text, error), () =>
            {
                PauseThrough.SelectedDate = until?.ToDateTime(TimeOnly.MinValue);
                DayFeedback(DatedFeedback, "");
            });
    }

    private void ViewPauseClicked(object sender, RoutedEventArgs e)
    {
        if (ViewedPause is null) return;
        SubjectTab.IsSelected = true;
        BackToDay.Visibility = Visibility.Visible;
        PausePane.UpdateLayout();
        BackToDay.Focus();
        PausePane.BringIntoView();
    }

    private void BackToDayClicked(object sender, RoutedEventArgs e)
    {
        // The grid retains its date and stable selection. Never replay an index after a timetable refresh.
        AutoSections.SelectedIndex = 0;
        DayScroll.UpdateLayout();
        if (CourseEditor.IsVisible)
        {
            var current = DayInherit.IsChecked == true ? DayInherit : DayInclude.IsChecked == true ? DayInclude : DayExclude;
            if (!current.Focus()) Plans.Focus();
            CourseEditor.BringIntoView();
        }
        else
        {
            Plans.Focus();
            if (Plans.SelectedItem is { } row) Plans.ScrollIntoView(row);
            Plans.BringIntoView();
        }
    }
}
