using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class StudySurface
{
    private const double DesignActionTarget = 72;
    private const double MinimumActionTarget = 44;
    private static readonly HomeworkReadingLayout[] ReaderLayouts =
        [HomeworkReadingLayout.OnePage, HomeworkReadingLayout.Fit, HomeworkReadingLayout.EachItem];

    public static readonly DependencyProperty ActionTargetProperty = DependencyProperty.Register(
        nameof(ActionTarget), typeof(double), typeof(StudySurface), new PropertyMetadata(DesignActionTarget));

    public double ActionTarget => (double)GetValue(ActionTargetProperty);

    private StudyHomeworkSnapshot? _readingSnapshot;
    private HomeworkReadingLayout _readingLayout = HomeworkReadingLayout.Fit;
    private IInputElement? _readerFocusBeforeCoverage;
    private bool ReaderOpen => _readingSnapshot is not null;
    private bool PickerOpen => HomeworkPicker.Visibility == Visibility.Visible;
    private bool ReaderCovered => StageNotice.Visibility == Visibility.Visible || SeatingOpen || _editingSeating;
    private bool ReaderAcceptsInput => ReaderOpen && !ReaderCovered && !_paused;
    private bool PreviewingHomework => ReaderOpen && !ReferenceEquals(_readingSnapshot, _overviewHomework);
    private bool CanShowPreview => !ReaderBody.IsLayingOut && ReaderBody.HasReadingPlan;
    private (HomeworkChoice Choice, Point Start, StylusDevice? Stylus)? _choicePress;

    private sealed record HomeworkChoice(string Id, string Subject, string Summary, string Sources);

    private void StudyViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double scale = Math.Min(e.NewSize.Width / 1920, e.NewSize.Height / 1080);
        if (scale > 0)
            SetValue(ActionTargetProperty, Math.Clamp(Math.Ceiling(MinimumActionTarget / scale), DesignActionTarget, 104));
    }

    private void OpenHomeworkReaderClicked(object sender, RoutedEventArgs e)
    {
        if (_paused || _busy || ReaderOpen || ReaderCovered || !OpenHomeworkReader.IsEnabled ||
            _overviewHomework is not { } snapshot || _pages[_pager.Page].Items.FirstOrDefault() is not { } first) return;

        CancelHold();
        _pager.Advance(false);
        _readingSnapshot = snapshot;
        UpdateOverviewInput();
        HomeworkReader.Visibility = Visibility.Visible;
        SelectReaderMode(_readingLayout);
        ReaderBody.Show(snapshot, _readingLayout, _readerBookmark ?? new HomeworkReadingPosition(first.Item.Id, first.StartOffset));
        _readerBookmark = null;
        UpdateReaderControls();
        ReturnFromReader.Focus();
    }

    private void ReturnFromReaderClicked(object sender, RoutedEventArgs e)
    {
        if (!ReaderAcceptsInput || PickerOpen) return;
        CloseReader(true);
        Render();
    }

    private void CloseReader(bool restoreFocus)
    {
        if (!ReaderOpen) return;
        _readingSnapshot = null;
        ReaderUpdate.SetTarget(null);
        ShowReaderUpdate.SetTarget(null);
        _readerFocusBeforeCoverage = null;
        HomeworkReader.Visibility = Visibility.Collapsed;
        ClosePicker(false);
        ReaderBody.Clear();
        ReaderInputShield.Visibility = Visibility.Collapsed;
        ReadingInput.IsEnabled = ReadingInput.IsHitTestVisible = true;
        UpdateOverviewInput();
        _pager.Advance(false);
        if (restoreFocus) OpenHomeworkReader.Focus();
    }

    private void UpdateOverviewInput() =>
        StudyOverview.IsEnabled = StudyOverview.IsHitTestVisible = !ReaderOpen && !SeatingOpen;

    private void ReaderCoverageChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender == StageNotice)
            SeatingOverlay.IsEnabled = !StageNotice.IsVisible;
        RefreshReadingInput();
    }

    private void RefreshReadingInput()
    {
        if (!ReaderOpen) { FocusOpenSeating(); return; }
        bool covered = ReaderCovered;
        bool changed = covered == ReadingInput.IsEnabled;
        if (changed)
        {
            if (covered && ReadingInput.IsKeyboardFocusWithin)
                _readerFocusBeforeCoverage = Keyboard.FocusedElement;
            ReadingInput.IsEnabled = ReadingInput.IsHitTestVisible = !covered;
            ReaderInputShield.Visibility = covered ? Visibility.Visible : Visibility.Collapsed;
        }
        if (covered)
        {
            _choicePress = null;
            FocusOpenSeating();
            return;
        }
        if (!changed) return;
        var previous = _readerFocusBeforeCoverage;
        _readerFocusBeforeCoverage = null;
        if (previous is null || !ReferenceEquals(Keyboard.Focus(previous), previous))
            (PickerOpen ? CloseHomeworkPicker : ReturnFromReader).Focus();
    }

    private void ReaderModeClicked(object sender, RoutedEventArgs e)
    {
        if (!ReaderAcceptsInput || PickerOpen || sender is not RadioButton mode) return;
        var layout = mode == ReaderOnePage ? HomeworkReadingLayout.OnePage :
            mode == ReaderEachItem ? HomeworkReadingLayout.EachItem : HomeworkReadingLayout.Fit;
        ChangeReaderMode(layout);
    }

    private void SelectReaderMode(HomeworkReadingLayout layout)
    {
        var selected = layout switch
        {
            HomeworkReadingLayout.OnePage => ReaderOnePage,
            HomeworkReadingLayout.EachItem => ReaderEachItem,
            _ => ReaderFit
        };
        selected.IsChecked = true;
        foreach (RadioButton button in ReaderModes.Children)
            button.IsTabStop = button == selected;
    }

    private void ChangeReaderMode(HomeworkReadingLayout layout)
    {
        if (_readingSnapshot is not { } snapshot || layout == _readingLayout) return;
        _readingLayout = layout;
        SelectReaderMode(layout);
        ReaderBody.Show(snapshot, layout);
        UpdateReaderControls();
    }

    private void ReaderAutoPageClicked(object sender, RoutedEventArgs e)
    {
        if (!ReaderAcceptsInput || PickerOpen || !ReaderAutoPage.IsVisible) return;
        ChangeReaderMode(HomeworkReadingLayout.Fit);
        ReaderFit.Focus();
    }

    private void ReaderUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (!ReaderAcceptsInput || PickerOpen || ReaderBody.IsLayingOut ||
            ReadyHomework is not { Snapshot: var snapshot } || ReferenceEquals(snapshot, _readingSnapshot)) return;

        if (!PreviewingHomework) _readerBookmark = ReaderBody.Position;
        _readingSnapshot = snapshot;
        ReaderBody.Show(snapshot, _readingLayout);
        UpdateReaderControls();
        ReturnFromReader.Focus();
    }

    private void ReaderPreviousClicked(object sender, RoutedEventArgs e) => ChangeReaderPage(-1);
    private void ReaderNextClicked(object sender, RoutedEventArgs e) => ChangeReaderPage(1);

    private void ChangeReaderPage(int direction)
    {
        if (!ReaderAcceptsInput || PickerOpen || ReaderBody.IsLayingOut || _readingLayout == HomeworkReadingLayout.OnePage) return;
        ReaderBody.ChangePage(direction);
    }

    private void UpdateReaderControls()
    {
        if (!ReaderOpen) return;
        bool loading = ReaderBody.IsLayingOut;
        bool eachItem = _readingLayout == HomeworkReadingLayout.EachItem;
        bool preview = PreviewingHomework;
        var ready = ReadyHomework;
        bool update = ready is not null && !ReferenceEquals(ready.Snapshot, _readingSnapshot);
        bool currentPreview = preview && ReferenceEquals(ready?.Snapshot, _readingSnapshot);
        bool cached = UsingCachedHomework;
        int count = ReaderBody.PageCount;
        int page = ReaderBody.PageIndex;
        bool dense = !loading && !cached && !update && ReaderBody.Position is not null &&
            _readingLayout == HomeworkReadingLayout.OnePage && ReaderBody.IsDense;
        ReaderAutoPage.Visibility = dense ? Visibility.Visible : Visibility.Collapsed;
        string status = cached ? "正在显示上次同步的作业" :
            update ? (preview ? "有更新的作业" : "有新作业") :
            preview && !currentPreview ? "预览已过期，请返回原页" :
            !loading && ReaderBody.Position is null ? "今日暂无作业" : dense ? "内容较密" : "";
        ReaderStatus.Text = !preview ? status : status.Length == 0 ? "新版预览" : $"新版预览 · {status}";
        ReturnFromReader.Content = preview ? "返回原页" : "返回自习";
        ReturnFromReader.ToolTip = preview ? "返回总览原页 (Esc)" : "返回自习 (Esc)";
        System.Windows.Automation.AutomationProperties.SetName(ReturnFromReader,
            preview ? "结束预览并返回总览原页" : "结束作业阅读并返回自习");
        ReaderUpdate.SetTarget(update ? ready?.Id : null);
        ShowReaderUpdate.SetTarget(currentPreview ? ready?.Id : null);
        ReaderUpdate.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
        ReaderUpdate.IsEnabled = update && !loading;
        ShowReaderUpdate.Visibility = currentPreview ? Visibility.Visible : Visibility.Collapsed;
        ShowReaderUpdate.IsEnabled = currentPreview && CanShowPreview;
        PickHomework.IsEnabled = !loading && count > 0;
        bool showPages = !loading && count > 0 && (eachItem || _readingLayout == HomeworkReadingLayout.Fit && count > 1);
        ReaderPageNavigation.Visibility = showPages ? Visibility.Visible : Visibility.Collapsed;
        ReaderPageLabel.Text = $"{page + 1} / {count}";
        ReaderPrevious.Content = eachItem ? "上一项" : "上一页";
        ReaderNext.Content = eachItem ? "下一项" : "下一页";
        ReaderPrevious.IsEnabled = page > 0;
        ReaderNext.IsEnabled = page + 1 < count;
    }

    private void PickHomeworkClicked(object sender, RoutedEventArgs e)
    {
        if (!ReaderAcceptsInput || PickerOpen || !PickHomework.IsEnabled || _readingSnapshot is not { } snapshot) return;
        HomeworkChoices.ItemsSource = snapshot.Items.Where(StudyHomeworkPages.IsDisplayable).Select(item => new HomeworkChoice(
            item.Id, item.Subject, HomeworkSummary(item), string.Join(" · ", item.Sources.Select(source => source.Name)))).ToArray();
        HomeworkChoices.SelectedItem = HomeworkChoices.Items.Cast<HomeworkChoice>().FirstOrDefault(item => item.Id == ReaderBody.Position?.ItemId);
        if (HomeworkChoices.SelectedIndex < 0 && HomeworkChoices.HasItems) HomeworkChoices.SelectedIndex = 0;
        HomeworkPicker.Visibility = Visibility.Visible;
        ReadingControls.IsEnabled = ReadingControls.IsHitTestVisible = false;
        if (HomeworkChoices.SelectedItem is { } current)
        {
            HomeworkChoices.ScrollIntoView(current);
            HomeworkChoices.UpdateLayout();
            if (HomeworkChoices.ItemContainerGenerator.ContainerFromItem(current) is ListBoxItem row && row.Focus()) return;
        }
        CloseHomeworkPicker.Focus();
    }

    private static string HomeworkSummary(StudyHomeworkItem item)
    {
        var text = (string.IsNullOrWhiteSpace(item.Title) ? item.Content : item.Title).AsSpan().TrimStart();
        int end = text.IndexOfAny('\r', '\n');
        if (end >= 0) text = text[..end];
        int length = 0;
        for (int i = 0; i < 64 && length < text.Length; i++)
            length += StringInfo.GetNextTextElementLength(text[length..]);
        return length < text.Length ? text[..length].ToString() + "…" : text.ToString();
    }

    private void CloseHomeworkPickerClicked(object sender, RoutedEventArgs e)
    {
        if (ReaderAcceptsInput && PickerOpen) ClosePicker(true);
    }

    private void ClosePicker(bool restoreFocus)
    {
        _choicePress = null;
        HomeworkPicker.Visibility = Visibility.Collapsed;
        HomeworkChoices.ItemsSource = null;
        ReadingControls.IsEnabled = ReadingControls.IsHitTestVisible = true;
        if (restoreFocus) PickHomework.Focus();
    }

    private HomeworkChoice? ChoiceAt(MouseEventArgs e) =>
        e.OriginalSource is DependencyObject source &&
        ItemsControl.ContainerFromElement(HomeworkChoices, source) is ListBoxItem { Content: HomeworkChoice choice }
            ? choice : null;

    private void HomeworkChoiceMouseDown(object sender, MouseButtonEventArgs e)
    {
        _choicePress = ReaderAcceptsInput && PickerOpen && ChoiceAt(e) is { } choice
            ? (choice, e.GetPosition(this), e.StylusDevice) : null;
    }

    private void CancelHomeworkChoice(object sender, RoutedEventArgs e) => _choicePress = null;

    private void HomeworkChoiceMouseMove(object sender, MouseEventArgs e)
    {
        if (_choicePress is not { } press) return;
        var delta = e.GetPosition(this) - press.Start;
        if (Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance ||
            e.StylusDevice != press.Stylus || !ReferenceEquals(press.Choice, ChoiceAt(e)))
            _choicePress = null;
    }

    private void HomeworkChoiceMouseUp(object sender, MouseButtonEventArgs e)
    {
        // A promoted touch release, scroll or recycled row cannot select a different assignment.
        HomeworkChoiceMouseMove(sender, e);
        if (_choicePress is not { } press) return;
        _choicePress = null;
        ChooseHomework(press.Choice);
        e.Handled = true;
    }

    private void ChooseHomework(HomeworkChoice choice)
    {
        if (!ReaderAcceptsInput || !PickerOpen) return;
        ReaderBody.SelectItem(choice.Id);
        ClosePicker(true);
    }

    private void StudyOverlayKeyDown(object sender, KeyEventArgs e)
    {
        if (_editingSeating)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (!e.IsRepeat && SeatingEditor.IsVisible && SeatingController?.CloseInspection() != true)
                    ReturnFromSeatingEditor();
            }
            return;
        }
        if (SeatingMenu.IsVisible && e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!e.IsRepeat) CloseSeatingMenu();
            return;
        }
        if (SeatingOpen && !_paused && StageNotice.Visibility != Visibility.Visible)
            SeatingViewer.HandleKey(e);
        if (e.Key == Key.Escape && !_paused && SeatingOpen && StageNotice.Visibility != Visibility.Visible)
        {
            e.Handled = true;
            if (!e.IsRepeat) CloseSeatingClicked(sender, e);
            return;
        }
        if (!ReaderAcceptsInput) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (e.IsRepeat) return;
            if (PickerOpen) ClosePicker(true);
            else ReturnFromReaderClicked(sender, e);
        }
        else if (PickerOpen && HomeworkChoices.IsKeyboardFocusWithin && e.Key is Key.Enter or Key.Space &&
            HomeworkChoices.SelectedItem is HomeworkChoice choice)
        {
            e.Handled = true;
            if (!e.IsRepeat) ChooseHomework(choice);
        }
        else if (ReaderModes.IsKeyboardFocusWithin && e.Key is Key.Left or Key.Right)
        {
            e.Handled = true;
            int direction = e.Key == Key.Right ? 1 : -1;
            int index = (Array.IndexOf(ReaderLayouts, _readingLayout) + ReaderLayouts.Length + direction) % ReaderLayouts.Length;
            ChangeReaderMode(ReaderLayouts[index]);
            ((RadioButton)ReaderModes.Children[index]).Focus();
        }
        else if (ReaderBody.IsKeyboardFocusWithin)
        {
            if (e.Key is Key.Left or Key.Right)
            {
                e.Handled = true;
                ChangeReaderPage(e.Key == Key.Right ? 1 : -1);
            }
            else if (_readingLayout == HomeworkReadingLayout.EachItem && e.Key is Key.PageUp or Key.PageDown)
            {
                e.Handled = true;
                if (!ReaderBody.IsLayingOut) ReaderBody.ScrollItem(e.Key == Key.PageDown ? 1 : -1);
            }
        }
    }
}
