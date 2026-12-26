using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private bool _previewExpired;
    private HomeworkReadingLayout _readingLayout = HomeworkReadingLayout.Fit;
    private IInputElement? _readerFocusBeforeCoverage;
    private bool ReaderOpen => _readingSnapshot is not null || _previewExpired;
    private bool PickerOpen => HomeworkPicker.Visibility == Visibility.Visible;
    private bool ReaderCovered => StageNotice.Visibility == Visibility.Visible || SeatingOpen || _editingSeating;
    private bool ReaderAcceptsInput => ReaderOpen && !ReaderCovered && !_paused;
    private bool PreviewingHomework => _previewExpired || _readingSnapshot is not null && !ReferenceEquals(_readingSnapshot, _overviewHomework);
    private bool CanShowPreview => !ReaderBody.IsLayingOut && ReaderBody.HasReadingPlan;
    private (HomeworkChoice Choice, Point Start, StylusDevice? Stylus)? _choicePress;

    private void StudyViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double scale = Math.Min(e.NewSize.Width / 1920, e.NewSize.Height / 1080);
        if (scale <= 0) return;
        bool compact = ActionTarget > DesignActionTarget;
        SetValue(ActionTargetProperty, Math.Clamp(Math.Ceiling(MinimumActionTarget / scale), DesignActionTarget, 104));
        if (compact != (ActionTarget > DesignActionTarget)) UpdateReaderControls();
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
        ReaderBody.Show(snapshot, _readingLayout, new(first.Item.Id, first.StartOffset), _readerBookmark);
        SetReaderBookmark(null);
        UpdateReaderControls();
        ReturnFromReader.Focus();
    }

    private void ReturnFromReaderClicked(object sender, RoutedEventArgs e)
    {
        if (!ReaderAcceptsInput || PickerOpen) return;
        if (!PreviewingHomework) SetReaderBookmark(ReaderBody.CaptureBookmark());
        CloseReader(true);
        Render();
    }

    private void CloseReader(bool restoreFocus)
    {
        if (!ReaderOpen) return;
        _readingSnapshot = null;
        _previewExpired = false;
        ReaderUpdate.SetTarget(null);
        ReaderLatest.SetTarget(null);
        ShowReaderUpdate.SetTarget(null);
        _readerFocusBeforeCoverage = null;
        HomeworkReader.Visibility = Visibility.Collapsed;
        ClosePicker(false);
        ReaderBody.Clear();
        ReaderInputShield.Visibility = Visibility.Collapsed;
        ReadingInput.IsEnabled = ReadingInput.IsHitTestVisible = true;
        UpdateOverviewInput();
        _pager.Advance(false);
        if (restoreFocus) FocusHomeworkOverview();
    }

    private void FocusHomeworkOverview()
    {
        if (_paused || ReaderOpen || ReaderCovered || !StudyOverview.IsVisible) return;
        if (OpenHomeworkReader.Focus() || ManageButton.Focus() || SeatingButton.Focus()) return;
        HomeworkHeading.Focus();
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
        var previous = _previewExpired ? ExpiredPreview : _readerFocusBeforeCoverage;
        _readerFocusBeforeCoverage = null;
        if (previous is UIElement { IsEnabled: true, IsVisible: true } control && control.Focus()) return;
        if (PickerOpen) CloseHomeworkPicker.Focus();
        else FocusReaderBody();
    }

    private void FocusReaderBody()
    {
        if (!ReaderBody.Focus()) ReturnFromReader.Focus();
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
        ReaderFit.Focus();
        ChangeReaderMode(HomeworkReadingLayout.Fit);
    }

    private void ReaderUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (!ReaderAcceptsInput || PickerOpen || ReaderBody.IsLayingOut ||
            ReadyHomework is not { Snapshot: var snapshot } ready || ReferenceEquals(snapshot, _readingSnapshot) ||
            sender is not TargetedActionButton button || button != (_previewExpired ? ReaderLatest : ReaderUpdate) ||
            !Equals(button.Target, ready.Id)) return;

        if (!PreviewingHomework) SetReaderBookmark(ReaderBody.CaptureBookmark());
        _previewExpired = false;
        _readingSnapshot = snapshot;
        ReaderBody.Show(snapshot, _readingLayout);
        UpdateReaderControls();
        ReturnFromReader.Focus();
    }

    private void ExpireHomeworkPreview()
    {
        if (!PreviewingHomework || _previewExpired) return;
        bool moveFocus = ReaderAcceptsInput && ReadingInput.IsKeyboardFocusWithin && !ReturnFromReader.IsKeyboardFocused;
        // Keep the reader open (and rotation paused) without retaining selectable or pending preview content.
        _previewExpired = true;
        _readingSnapshot = null;
        ClosePicker(false);
        ReaderBody.Clear(); // Cancels outstanding layout and raises ReadingChanged.
        if (moveFocus) ExpiredPreview.Focus();
    }

    private void UpdatePreviewNotice(PreparedHomework? ready)
    {
        bool available = _previewExpired && ready is not null;
        bool restoreFocus = _previewExpired && ReaderLatest.IsKeyboardFocused && !available && ReaderAcceptsInput;
        ExpiredPreview.Visibility = _previewExpired ? Visibility.Visible : Visibility.Collapsed;
        ReaderModeBar.Visibility = ReaderFooter.Visibility = _previewExpired ? Visibility.Collapsed : Visibility.Visible;
        ReaderBody.Visibility = _previewExpired ? Visibility.Hidden : Visibility.Visible;
        PreviewBadge.Visibility = PreviewingHomework && !_previewExpired ? Visibility.Visible : Visibility.Collapsed;
        ReaderLatest.SetTarget(available ? ready?.Id : null);
        ReaderLatest.IsEnabled = available;
        ReaderLatest.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!_previewExpired) return;

        bool original = _loadedHomework is not null && _timeline.State?.Homework?.SnapshotId == _loadedHomework;
        bool waiting = !available && !original && !UsingCachedHomework && !_overviewPreparationFailed;
        ExpiredPreviewTitle.Text = waiting ? "作业已更新" : "这份预览已过期";
        ExpiredPreviewHint.Text = available ? "自习总览仍保留原来的作业。" :
            UsingCachedHomework ? "连接恢复后可查看最新作业。" :
            original ? "当前作业与原页一致，请返回原页。" :
            _overviewPreparationFailed ? "最新作业暂时无法排版，请返回原页。" : "正在获取最新内容…";
        if (restoreFocus) ExpiredPreview.Focus();
    }

    private void ReaderPreviousClicked(object sender, RoutedEventArgs e) => ChangeReaderPage(-1);
    private void ReaderNextClicked(object sender, RoutedEventArgs e) => ChangeReaderPage(1);

    private void ChangeReaderPage(int direction)
    {
        if (!ReaderAcceptsInput || _previewExpired || PickerOpen || ReaderBody.IsLayingOut || _readingLayout == HomeworkReadingLayout.OnePage) return;
        ReaderBody.ChangePage(direction);
    }

    private void UpdateReaderControls()
    {
        if (!ReaderOpen) return;
        bool loading = ReaderBody.IsLayingOut;
        bool eachItem = _readingLayout == HomeworkReadingLayout.EachItem;
        bool preview = PreviewingHomework;
        var ready = ReadyHomework;
        UpdatePreviewNotice(ready);
        bool update = !preview && ready is not null && !ReferenceEquals(ready.Snapshot, _readingSnapshot);
        bool currentPreview = preview && ready is not null && ReferenceEquals(ready.Snapshot, _readingSnapshot);
        bool cached = UsingCachedHomework;
        int count = ReaderBody.PageCount;
        int page = ReaderBody.PageIndex;
        bool dense = !_previewExpired && !loading && ReaderBody.Position is not null &&
            _readingLayout == HomeworkReadingLayout.OnePage && ReaderBody.IsDense;
        bool shortcut = dense && ActionTarget == DesignActionTarget;
        bool canPick = !loading && count > 0;
        bool showPages = canPick && (eachItem || _readingLayout == HomeworkReadingLayout.Fit && count > 1);
        bool canPresent = currentPreview && CanShowPreview;

        // Move before WPF disables the focused button, otherwise the next arrow goes to the window.
        if (ReaderAcceptsInput && !PickerOpen && !_previewExpired &&
            ((!shortcut && ReaderAutoPage.IsKeyboardFocused) ||
             ((!update || loading) && ReaderUpdate.IsKeyboardFocused) ||
             (!canPresent && ShowReaderUpdate.IsKeyboardFocused) ||
             (!canPick && PickHomework.IsKeyboardFocused) ||
             ((!showPages || page == 0) && ReaderPrevious.IsKeyboardFocused) ||
             ((!showPages || page + 1 >= count) && ReaderNext.IsKeyboardFocused)))
            FocusReaderBody();

        ReaderDensityHint.Visibility = dense ? Visibility.Visible : Visibility.Collapsed;
        ReaderDensityHint.Text = shortcut ? "内容较密" : "内容较密，建议自动分页";
        ReaderAutoPage.Visibility = shortcut ? Visibility.Visible : Visibility.Collapsed;
        ReaderStatus.Text = _previewExpired ? "" : cached ? "正在显示上次同步的作业" :
            update ? "有新作业" : !loading && ReaderBody.Position is null ? "今日暂无作业" : "";
        ReturnFromReader.Content = preview ? "返回原页" : "返回自习";
        ReturnFromReader.ToolTip = preview ? "返回总览原页 (Esc)" : "返回自习 (Esc)";
        System.Windows.Automation.AutomationProperties.SetName(ReturnFromReader,
            preview ? "结束预览并返回总览原页" : "结束作业阅读并返回自习");
        ReaderUpdate.SetTarget(update ? ready?.Id : null);
        ShowReaderUpdate.SetTarget(currentPreview ? ready?.Id : null);
        ReaderUpdate.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
        ReaderUpdate.IsEnabled = update && !loading;
        ShowReaderUpdate.Visibility = currentPreview ? Visibility.Visible : Visibility.Collapsed;
        ShowReaderUpdate.IsEnabled = canPresent;
        PickHomework.IsEnabled = canPick;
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
        HomeworkChoices.ItemsSource = HomeworkChoice.Build(snapshot.Items, FontFamily, (FontFamily)FindResource("TeacherHeadingFont"));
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
        if (restoreFocus && !PickHomework.Focus()) FocusReaderBody();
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
        // An update can retire a pressed action and move focus here before key-up.
        if (CloseSeating.IsKeyboardFocused && e.IsRepeat && e.Key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && !_paused && SeatingOpen && StageNotice.Visibility != Visibility.Visible)
        {
            e.Handled = true;
            if (!e.IsRepeat) CloseSeatingClicked(sender, e);
            return;
        }
        // A held activation key must not invoke a different action after a focus hand-off.
        if (e.IsRepeat && e.Key is Key.Enter or Key.Space && !ReaderCovered &&
            (ReadingInput.IsKeyboardFocusWithin || OpenHomeworkReader.IsKeyboardFocused || ManageButton.IsKeyboardFocused ||
             SeatingButton.IsKeyboardFocused || ShowHomeworkUpdate.IsKeyboardFocused ||
             Previous.IsKeyboardFocused || Next.IsKeyboardFocused))
        {
            e.Handled = true;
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
            if (e.IsRepeat) return;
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
                if (!e.IsRepeat) ChangeReaderPage(e.Key == Key.Right ? 1 : -1);
            }
            else if (_readingLayout == HomeworkReadingLayout.EachItem && e.Key is Key.PageUp or Key.PageDown)
            {
                e.Handled = true;
                if (!ReaderBody.IsLayingOut) ReaderBody.ScrollItem(e.Key == Key.PageDown ? 1 : -1);
            }
        }
    }
}
