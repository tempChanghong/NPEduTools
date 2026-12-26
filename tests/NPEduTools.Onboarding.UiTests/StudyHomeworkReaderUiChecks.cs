using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;

internal static partial class Program
{
    private static void RunStudyHomeworkReaderChecks(bool manual)
    {
        var clock = new StudyUiClock();
        int hides = 0, ends = 0;
        var surface = new StudySurface(() => { hides++; return Task.CompletedTask; }, () => { }, true, clock,
            end: manual ? () => { ends++; return Task.CompletedTask; } : null);
        // Windows can cap a top-level window to the monitor. Exercise the intended viewport even on small runners.
        surface.Width = 1920;
        surface.Height = 1080;
        var viewport = new Canvas { Children = { surface } };
        var owner = new Window { Content = viewport, Width = surface.Width, Height = surface.Height, WindowStyle = WindowStyle.None };
        var state = StudyFixture(seconds: 50);
        var originalId = new string('a', 64);
        var updatedId = new string('b', 64);
        state = state with { Homework = new("READY", originalId, 1, "2026-10-12", state.Version) };
        if (manual)
            state = state with
            {
                Execution = state.Execution! with { Owner = "Manual" },
                Manual = new(Guid.NewGuid(), 1, state.Execution!.SessionId, "Active", null, null, null, true, 600),
                ClockSource = "Windows"
            };
        StudyHomeworkItem Work(string id, string group, string body, string title = "") =>
            new(id, 1, "物理", title, body, [new(id + "-source", group)]);
        string longText = string.Concat(Enumerable.Range(1, 26).Select(i => $"第 {i} 步：记录实验现象，写出判断依据。\n"));
        StudyHomeworkItem[] work =
        [
            Work("lab", "行政一班", longText, "实验记录"),
            Work("a", "行政一班", "完成 42 页练习，写出受力分析。", "课后练习"),
            Work("b", "行政一班", "完成 55 页练习，写出速度公式。", "课后练习"),
            Work("empty", "空白来源", " ")
        ];
        var original = new StudyHomeworkSnapshot(state.Version!, "2026-10-12", work);
        var superseded = original with { Items = [Work("b", "物理走班 B", "中间版作业。") with { Revision = 2 }] };
        var updated = original with { Items = [Work("b", "行政一班", "改为完成 60 页练习，写出速度公式。", "课后练习") with { Revision = 3 }] };
        var latest = original with { Items = [Work("b", "行政一班", "改为完成 68 页练习，写出速度公式。", "课后练习") with { Revision = 4 }] };
        string kind = manual ? "manual" : "school";
        T Element<T>(string name) where T : FrameworkElement => (T)surface.FindName(name);
        var body = Element<HomeworkReaderView>("ReaderBody");
        var overview = Element<Canvas>("StudyOverview");
        var reader = Element<Border>("HomeworkReader");
        var open = Element<Button>("OpenHomeworkReader");
        var openLabel = Element<TextBlock>("OpenHomeworkLabel");
        var resumeTitle = Element<TextBlock>("ResumeHomeworkTitle");
        var back = Element<Button>("ReturnFromReader");
        var picker = Element<Grid>("HomeworkPicker");
        var choices = Element<ListBox>("HomeworkChoices");
        var pick = Element<Button>("PickHomework");
        var previous = Element<Button>("ReaderPrevious");
        var next = Element<Button>("ReaderNext");
        var ring = Element<Border>("ReaderFocusRing");
        var density = Element<TextBlock>("ReaderDensityHint");
        var status = Element<TextBlock>("ReaderStatus");
        var badge = Element<Border>("PreviewBadge");
        var expired = Element<StackPanel>("ExpiredPreview");
        var viewLatest = Element<TargetedActionButton>("ReaderLatest");
        var hint = Element<TextBlock>("ExpiredPreviewHint");
        var pager = (StudyHomeworkPager)typeof(StudySurface).GetField("_pager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(surface)!;
        StudyHomeworkPage[] Pages() =>
            (StudyHomeworkPage[])typeof(StudySurface).GetField("_pages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(surface)!;
        void Apply() => surface.Apply(state, null);
        void Activate(UIElement control) => control.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        void Press(UIElement control, Key key) => control.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(control)!, Environment.TickCount, key) { RoutedEvent = UIElement.PreviewKeyDownEvent });
        void Ready()
        {
            try
            {
                owner.UpdateLayout();
                PumpUntil(() => !body.IsLayingOut && body.PageCount > 0, "reader did not finish WPF layout", 12);
            }
            catch (InvalidOperationException error)
            {
                string message = string.Join(" ", body.Children.OfType<TextBlock>().Select(label => label.Text));
                throw new InvalidOperationException(
                    $"Reader: visible={reader.IsVisible}, size={body.RenderSize}, pending={body.IsLayingOut}, pages={body.PageCount}, position={body.Position}, message={message}", error);
            }
        }
        void Target(FrameworkElement control) => AssertStudyReaderTarget(surface, control);
        void FocusAndPress(UIElement control, Key key)
        {
            Assert(control.Focus() && control.IsKeyboardFocused, $"could not focus {control} before {key}");
            KeyPress(control, key);
            owner.UpdateLayout();
        }
        void RepeatKey(Key key)
        {
            var source = PresentationSource.FromVisual(owner)!;
            KeyEventArgs Send(RoutedEvent route)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = route };
                InputManager.Current.ProcessInput(args);
                return args;
            }
            Send(Keyboard.PreviewKeyDownEvent);
            var repeated = Send(Keyboard.PreviewKeyDownEvent);
            Send(Keyboard.PreviewKeyUpEvent);
            Assert(repeated.IsRepeat && repeated.Handled, $"held {key} was not filtered");
        }
        ListBoxItem Row(int index) => (ListBoxItem)choices.ItemContainerGenerator.ContainerFromIndex(index);
        void CheckChoiceRows()
        {
            owner.UpdateLayout();
            Assert(Row(0).ActualHeight == surface.ActionTarget && Descendants<TextBlock>(Row(0)).Count(t => t.IsVisible) == 3,
                "a distinct assignment acquired an extra line");
            foreach (int index in new[] { 1, 2 })
            {
                var row = Row(index);
                Target(row);
                string bodyText = work[index].Content;
                var detail = Descendants<TextBlock>(row).Single(t => t.IsVisible && t.Text == bodyText);
                var label = UIElementAutomationPeer.CreatePeerForElement(row)!.GetName();
                Assert(label.Contains(bodyText) && label.Contains("行政一班") && label.Contains("物理") && label.Contains("课后练习"),
                    "the accessible name omitted the distinction between assignments");
                Assert(detail.TranslatePoint(new Point(0, detail.ActualHeight), row).Y <= row.ActualHeight,
                    "the distinguishing text extends below the row");
            }
        }
        void Blocked(bool escapeClosesSeating = false)
        {
            var input = Element<Grid>("ReadingInput");
            Assert(!input.IsEnabled && !input.IsHitTestVisible && Element<Border>("ReaderInputShield").IsVisible,
                "covered reading controls still accept input");
            var location = back.TranslatePoint(new Point(back.ActualWidth / 2, back.ActualHeight / 2), surface);
            Assert(surface.InputHitTest(location) is DependencyObject hit && !input.IsAncestorOf(hit),
                "pointer hit a covered reading control");
            Activate(back);
            Press(surface, Key.Escape);
            Assert(reader.IsVisible, "covered reader accepted Return or Escape");
            if (escapeClosesSeating)
                Assert(!Element<Border>("SeatingOverlay").IsVisible, "Escape did not close only the visible seat map");
        }

        try
        {
            owner.Show();
            var window = owner;
            PumpUntil(() => window.IsActive, "reader fixture did not activate");
            Apply();
            Assert(!open.IsEnabled, "reader opened before an eligible snapshot loaded");
            surface.ApplyHomework(originalId, original);
            Activate(Element<Button>("Next"));
            int openedPage = pager.Page;
            var first = Pages()[openedPage].Items[0];
            Assert(first.StartOffset > 0, "fixture did not reach an overview continuation");
            Assert(openLabel.Text == "放大作业" && !resumeTitle.IsVisible, "first open offered an old bookmark");
            Snapshot(window, $"study-reader-{kind}-overview.png");

            Activate(open);
            Ready();
            Assert(reader.IsVisible && !overview.IsEnabled && back.IsKeyboardFocused &&
                body.Position == new HomeworkReadingPosition(first.Item.Id, first.StartOffset),
                "reader did not open at the overview homework and focus Return");
            Assert(Element<RadioButton>("ReaderFit").IsChecked == true &&
                Math.Abs(body.ActualWidth - 1776) < 1 && Math.Abs(body.ActualHeight - 792) < 1,
                "default Fit or reference content dimensions changed");
            Snapshot(window, $"study-reader-{kind}-fit.png");
            if (!manual)
            {
                var page = body.PageIndex;
                var position = body.Position;
                var time = surface.Clock.Text;
                var sheet = Descendants<HomeworkReadingPaper>(body).Single();
                ContrastCycle(window, "reader", (paper, ink) =>
                {
                    Assert(InkColor(reader.Background) == paper && InkColor(surface.Clock.Foreground) == ink &&
                        InkColor((Brush)sheet.GetValue(HomeworkReadingPaper.ContrastInkProperty)) == ink &&
                        body.PageIndex == page && body.Position == position && surface.Clock.Text == time, "Theme changed reading state or left stale ink");
                });
                Assert(sheet.GetValue(HomeworkReadingPaper.ContrastInkProperty) is null && body.Position == position, "Reader did not restore");
            }

            if (!manual)
            {
                state = state with { SchoolNow = state.Window!.Start };
                Apply();
                Assert(Element<Border>("StageNotice").IsVisible, "fixture did not show the school start notice");
                Blocked();
                clock.Ms += 6000;
                state = state with { SchoolNow = state.Window!.Start.AddSeconds(50) };
                Apply();
                Assert(back.IsKeyboardFocused && body.Position?.ItemId == "lab", "stage cover did not restore the reader focus and item");
                var image = BitmapSource.Create(3, 2, 96, 96, PixelFormats.Bgra32, null,
                    new uint[] { 0xff96ccb2, 0xfff8fbfa, 0xffd8d9fa, 0xfff8fbfa, 0xff96ccb2, 0xfff8fbfa }, 12);
                surface.ApplySeating("cover", 1, image);
                Assert(Element<Border>("SeatingOverlay").IsVisible, "automatic seating did not cover the reader");
                var viewer = surface.SeatingViewer;
                viewer.RestorePosition(new(2, new(.63, .42)));
                window.UpdateLayout();
                var seat = viewer.CapturePosition();
                ContrastCycle(window, "seating", (paper, ink) =>
                {
                    Assert(InkColor(viewer.Background) == paper && InkColor(viewer.GestureHint.Foreground) == ink &&
                        viewer.Map.Source == image && seat.Scale == 2 && viewer.CapturePosition() == seat, "Theme changed seat map or zoom");
                });
                viewer.RestorePosition(new(1, new(.5, .5)));
                Blocked(escapeClosesSeating: true);
                Assert(back.IsKeyboardFocused && body.Position?.ItemId == "lab", "seating did not restore reader focus and item");
            }

            var fitPosition = body.Position;
            var fitMode = Element<RadioButton>("ReaderFit");
            fitMode.Focus();
            Press(fitMode, Key.Right);
            Ready();
            Assert(Element<RadioButton>("ReaderEachItem").IsChecked == true && body.PageCount == 3 &&
                body.Position is { ItemId: "lab", Offset: > 0 } &&
                fitPosition is { ItemId: "lab" }, "keyboard mode switch lost the continuation or included an empty assignment");
            Snapshot(window, $"study-reader-{kind}-each.png");
            body.Focus();
            int beforeScroll = body.Position!.Value.Offset;
            Press(body, Key.PageDown);
            PumpUntil(() => body.Position is { ItemId: "lab" } moved && moved.Offset > beforeScroll,
                "Page Down did not scroll the long assignment in place");
            var middle = body.Position;
            HomeworkReadingScroll CurrentScroll() => Descendants<HomeworkReadingScroll>(body).Single();
            var initialScroll = CurrentScroll();
            double y = initialScroll.VerticalOffset;
            Assert(y > 0, "long assignment did not move");
            Activate(pick);
            Press(choices, Key.Enter);
            Assert(!picker.IsVisible && body.Position == middle && ReferenceEquals(initialScroll, CurrentScroll()) &&
                initialScroll.VerticalOffset == y, "reselecting the current assignment reset or rebuilt its scroll view");
            body.Focus();
            Press(body, Key.Right);
            Assert(body.Position is { ItemId: "a", Offset: 0 }, "first visit did not start at the beginning");
            initialScroll.SetVerticalOffset(0);
            Assert(body.Position is { ItemId: "a", Offset: 0 }, "a detached scroll view moved the current assignment");
            Press(body, Key.Left);
            Ready();
            Assert(body.Position == middle && CurrentScroll().FirstVisibleOffset == middle?.Offset,
                "returning to the previous assignment lost the visible paragraph");
            Activate(back);
            window.UpdateLayout();
            Assert(openLabel.Text == "继续阅读" && resumeTitle.IsVisible && resumeTitle.Text == "实验记录" &&
                AutomationProperties.GetName(open).Contains("实验记录") && pager.Page == openedPage,
                "the same overview page did not identify the assignment to resume");
            Snapshot(window, $"study-reader-{kind}-resume.png");
            Activate(open);
            Ready();
            Assert(body.Position == middle && CurrentScroll().FirstVisibleOffset == middle?.Offset,
                "reopening the same overview page did not restore the paragraph");
            Snapshot(window, $"study-reader-{kind}-restored.png");
            body.Focus();
            Press(body, Key.Right);

            Activate(pick);
            Assert(picker.IsVisible && !Element<Grid>("ReadingControls").IsEnabled && choices.Items.Count == 3,
                "picker did not isolate its input or filtered assignment list");
            CheckChoiceRows();
            if (!manual) CheckHomeworkChoiceLabels(surface);
            if (!manual)
            {
                Snapshot(window, "study-reader-school-picker.png");
                int index = choices.SelectedIndex;
                ContrastCycle(window, "picker", (paper, _) =>
                {
                    var selected = Row(index);
                    var tile = (Border)selected.Template.FindName("ChoiceSurface", selected);
                    var labels = Descendants<TextBlock>(selected).Where(t => t.IsVisible).ToArray();
                    Assert(selected.IsSelected && InkColor(tile.Background) != paper && labels.Length >= 3 &&
                        labels.All(t => InkColor(t.Foreground) == paper), "Selected assignment lost highlight text");
                });
            }
            Press(choices, Key.Escape);
            Assert(reader.IsVisible && !picker.IsVisible && pick.IsKeyboardFocused, "first Escape did not close only the picker");
            Activate(pick);
            var firstRow = Row(0);
            var secondRow = Row(1);
            void Pointer(UIElement target, RoutedEvent route)
            {
                MouseEventArgs input = route == UIElement.PreviewMouseMoveEvent || route == UIElement.LostMouseCaptureEvent
                    ? new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                    : new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left);
                input.RoutedEvent = route;
                target.RaiseEvent(input);
            }
            Pointer(firstRow, UIElement.PreviewMouseUpEvent);
            Assert(picker.IsVisible && body.Position?.ItemId == "a", "orphan mouse release chose an assignment");
            Pointer(firstRow, UIElement.PreviewMouseDownEvent);
            Pointer(secondRow, UIElement.PreviewMouseUpEvent);
            Assert(picker.IsVisible, "cross-row release dismissed the picker");
            Pointer(firstRow, UIElement.PreviewMouseDownEvent);
            Pointer(secondRow, UIElement.PreviewMouseMoveEvent);
            Pointer(firstRow, UIElement.PreviewMouseUpEvent);
            Assert(picker.IsVisible, "dragging back to the initial row activated it");
            Pointer(firstRow, UIElement.PreviewMouseDownEvent);
            Pointer(firstRow, UIElement.LostMouseCaptureEvent);
            Pointer(firstRow, UIElement.PreviewMouseUpEvent);
            Assert(picker.IsVisible, "lost capture did not cancel selection");
            Pointer(firstRow, UIElement.PreviewMouseDownEvent);
            Pointer(firstRow, UIElement.PreviewMouseUpEvent);
            Assert(!picker.IsVisible && body.Position == middle, "clicking the previous assignment lost its paragraph");
            Activate(pick);
            var excerpt = Descendants<TextBlock>(Row(1)).Single(t => t.Text == work[1].Content);
            Pointer(excerpt, UIElement.PreviewMouseDownEvent);
            Pointer(excerpt, UIElement.PreviewMouseUpEvent);
            Assert(!picker.IsVisible && body.Position?.ItemId == "a", "clicking the 42-page excerpt chose the wrong item");
            Activate(pick);
            choices.SelectedIndex = 2;
            choices.Focus();
            Press(choices, Key.Enter);
            Assert(!picker.IsVisible && body.Position?.ItemId == "b", "keyboard picker failed to distinguish the second same-subject assignment");
            Activate(back);
            Assert(resumeTitle.Text.Contains("第3项") && resumeTitle.Text.Contains("课后练习") &&
                AutomationProperties.GetName(open).Contains("物理"), "reopening did not distinguish the last selected work");
            Activate(open);
            Ready();
            Assert(body.Position?.ItemId == "b", "same-page reopen jumped from the third assignment to the first");
            body.SelectItem("lab");
            Assert(body.Position == middle, "reopening retained only the last assignment's position");
            FocusAndPress(next, Key.Enter);
            Assert(next.IsKeyboardFocused && body.Position?.ItemId == "a" && !ring.IsVisible,
                "a still-available navigation button lost focus");
            KeyPress(next, Key.Enter);
            window.UpdateLayout();
            Assert(body.IsKeyboardFocused && ring.IsVisible && !next.IsEnabled && body.Position?.ItemId == "b",
                "last assignment lost focus instead of moving to the reading area");
            Snapshot(window, $"study-reader-{kind}-last-focus.png");
            RepeatKey(Key.Left);
            Assert(body.IsKeyboardFocused && body.Position?.ItemId == "a", "held reverse arrow skipped an assignment");
            FocusAndPress(previous, Key.Space);
            Assert(body.IsKeyboardFocused && ring.IsVisible && !previous.IsEnabled && body.Position == middle,
                "first assignment did not retain its paragraph and body focus");
            KeyPress(body, Key.Right);
            Assert(body.Position?.ItemId == "a", "could not go forward immediately from the first item");
            Assert(next.Focus(), "could not focus next item");
            RepeatKey(Key.Enter);
            Assert(body.IsKeyboardFocused && body.Position?.ItemId == "b" && reader.IsVisible,
                "held Enter escaped the reader or changed another action");

            Activate(Element<RadioButton>("ReaderOnePage"));
            Ready();
            Assert(body.PageCount == 1 && body.Position?.ItemId == "b" && !Element<FrameworkElement>("ReaderPageNavigation").IsVisible,
                "One Page lost the selected item or exposed pagination");
            var autoPage = Element<Button>("ReaderAutoPage");
            Assert(body.IsDense && density.IsVisible && autoPage.IsVisible && Equals(fitMode.Content, "自动分页"),
                $"dense one-page view did not offer automatic pagination: dense={body.IsDense}, hint={density.IsVisible}, " +
                $"autoPage={autoPage.IsVisible}, mode={fitMode.Content}, target={surface.ActionTarget}, surface={surface.RenderSize}");
            if (!manual) Snapshot(window, "study-reader-school-one.png");
            autoPage.Focus();
            surface.Apply(state, null, TimeSpan.FromSeconds(2));
            Assert(density.IsVisible && autoPage.IsKeyboardFocused && status.Text.Contains("上次同步"),
                "cached status displaced the density shortcut or took its focus");
            Snapshot(window, $"study-reader-{kind}-dense-cached.png");
            KeyPress(autoPage, Key.Enter);
            Ready();
            Assert(fitMode.IsChecked == true && fitMode.IsKeyboardFocused && !autoPage.IsVisible &&
                !density.IsVisible && body.Position?.ItemId == "b" && status.Text.Contains("上次同步"),
                "offline pagination lost the current item or changed the snapshot");
            Apply();
            Activate(Element<RadioButton>("ReaderOnePage"));
            Ready();
            autoPage.Focus();
            window.Width = surface.Width = 960;
            window.UpdateLayout();
            Assert(!autoPage.IsVisible && body.IsKeyboardFocused && density.IsVisible && ring.IsVisible,
                "narrowing the window dropped shortcut focus");
            window.Width = surface.Width = 1920;
            window.UpdateLayout();
            Assert(autoPage.IsVisible && body.IsKeyboardFocused, "widening the window stole reading focus");
            autoPage.Focus();

            clock.Ms += 61000;
            state = state with { Homework = state.Homework! with { SnapshotId = updatedId } };
            Apply();
            surface.ApplyHomework(updatedId, superseded);
            var newer = Element<Button>("ReaderUpdate");
            Assert(autoPage.IsKeyboardFocused && density.IsVisible && status.Text == "有新作业",
                "incoming homework displaced the density shortcut or stole keyboard focus");
            Snapshot(window, $"study-reader-{kind}-dense-new.png");
            Assert(newer.IsVisible && pager.Page == openedPage && !badge.IsVisible && !expired.IsVisible && body.IsVisible,
                "incoming updates replaced official homework or interrupted copying");
            newer.Focus();
            var supersedingId = new string('c', 64);
            state = state with { Homework = state.Homework! with { SnapshotId = supersedingId } };
            Apply();
            surface.ApplyHomework(updatedId, superseded);
            Assert(body.IsKeyboardFocused && !newer.IsVisible && !Element<TextBlock>("WorkUpdateLabel").Text.Contains("有新作业"),
                "the reader offered a superseded revision while the current assignment was downloading");
            Checks.Add($"Study keyboard ({kind}): item and page boundaries, immediate reverse, held keys, disappearing preview action, cached and updated density shortcuts");
            Activate(newer);
            Activate(pick);
            Assert(choices.Items.Count == 3, "an obsolete update replaced the student's pinned assignments");
            Press(choices, Key.Escape);
            surface.ApplyHomework(supersedingId, updated);
            Assert(newer.IsVisible, "the latest verified assignment did not restore the update action");
            Activate(newer);
            Ready();
            Assert(body.Position?.ItemId == "b" && !newer.IsVisible && Pages().SelectMany(p => p.Items).Any(p => p.Item.Id == "lab"),
                "adopting the update in the reader also replaced the overview");
            var showPreview = Element<Button>("ShowReaderUpdate");
            Assert(showPreview.IsVisible && showPreview.IsEnabled && Equals(back.Content, "返回原页") &&
                badge.IsVisible && body.IsVisible && !expired.IsVisible, "preview omitted badge, presentation or return action");
            Snapshot(window, $"study-reader-{kind}-preview.png");
            showPreview.Focus();
            surface.Apply(state, null, TimeSpan.FromSeconds(2));
            Activate(showPreview);
            Assert(!showPreview.IsEnabled && body.IsVisible && body.IsKeyboardFocused && badge.IsVisible && !expired.IsVisible,
                "a cached preview was expired, lost focus or could be presented");
            Assert(reader.IsVisible && Element<TextBlock>("ReaderStatus").Text.Contains("上次同步的作业"),
                "short loss of transport removed still-eligible cached work or failed to label it");
            surface.Apply(state with { Reason = "OFFLINE_CONTINUING" }, null);
            Activate(showPreview);
            Assert(reader.IsVisible && !showPreview.IsVisible, "offline continuation accepted a stale update");
            Apply();
            Assert(showPreview.IsVisible, "reconnection did not restore the verified presentation action");

            // Announcements precede the payload. A held gesture must never follow a revision change.
            showPreview.Focus();
            Press(showPreview, Key.Space);
            Assert(showPreview.IsPressed, "preview presentation key did not arm");
            string nextId = new('6', 64);
            state = state with { Homework = state.Homework! with { SnapshotId = nextId } };
            Apply();
            ReleaseSpace(showPreview);
            surface.ApplyHomework(supersedingId, updated);
            window.UpdateLayout();
            Assert(expired.IsVisible && expired.IsKeyboardFocused && !badge.IsVisible && !body.IsVisible &&
                body.PageCount == 0 && body.Children.Count == 0 && !showPreview.IsPressed && !viewLatest.IsVisible &&
                !showPreview.IsVisible && !pick.IsVisible && !Element<Border>("ReaderModeBar").IsVisible &&
                hint.Text.Contains("获取") && pager.Page == openedPage, "obsolete content or controls survived the announcement");
            Snapshot(window, $"study-reader-{kind}-expired-loading.png");
            Activate(pick);
            Activate(newer);
            Activate(showPreview);
            Assert(!picker.IsVisible && expired.IsVisible && body.Position is null, "a stale input reopened the old preview");
            surface.ApplyHomework(nextId, latest);
            window.UpdateLayout();
            Assert(expired.IsVisible && viewLatest.IsEnabled && Equals(viewLatest.Target, nextId) &&
                !body.IsVisible && !showPreview.IsVisible && pager.Page == openedPage, "new payload skipped explicit preview");
            Target(viewLatest);
            Snapshot(window, $"study-reader-{kind}-expired-ready.png");
            viewLatest.Focus();
            surface.Apply(state with { Reason = "OFFLINE_CONTINUING" }, null);
            Activate(viewLatest);
            Assert(expired.IsKeyboardFocused && !viewLatest.IsVisible && !body.IsVisible && hint.Text.Contains("连接"),
                "connection loss exposed an expired assignment or accepted the next one");
            Apply();
            viewLatest.Focus();
            Press(viewLatest, Key.Space);
            Assert(viewLatest.IsPressed, "latest preview key did not arm");
            Publish('7', superseded);
            ReleaseSpace(viewLatest);
            Assert(!viewLatest.IsPressed && expired.IsVisible && !body.IsVisible && !showPreview.IsVisible,
                "releasing a held key opened another revision");
            Publish('8', latest);
            Activate(viewLatest);
            Ready();
            Assert(badge.IsVisible && body.IsVisible && !expired.IsVisible && showPreview.IsEnabled &&
                Equals(((TargetedActionButton)showPreview).Target, new string('8', 64)) && pager.Page == openedPage,
                "latest preview did not require explicit presentation or lost the original page");
            Snapshot(window, $"study-reader-{kind}-preview-latest.png");
            Press(back, Key.Escape);
            Assert(!reader.IsVisible && overview.IsEnabled && open.IsKeyboardFocused && pager.Page == openedPage,
                "Escape did not restore the original overview page and entry focus");
            var show = Element<Button>("ShowHomeworkUpdate");
            Assert(show.IsEnabled && show.IsVisible, "overview missing explicit update");
            Activate(open);
            Ready();
            Assert(body.Position?.ItemId == "b" && newer.IsVisible, "returning from preview lost the original reading position");
            body.SelectItem("lab");
            Assert(body.Position == middle, "preview or its replacement overwrote the original item bookmarks");
            body.SelectItem("b");
            FocusAndPress(autoPage, Key.Enter);
            Ready();
            Assert(newer.IsVisible && !badge.IsVisible && body.Position?.ItemId == "b" && pager.Page == openedPage,
                "automatic pagination opened a pending revision");
            Assert(body.PageCount > 1, "automatic boundary test requires multiple pages");
            body.ChangePage(body.PageCount - 2 - body.PageIndex);
            FocusAndPress(next, Key.Enter);
            Assert(body.IsKeyboardFocused && body.PageIndex == body.PageCount - 1, "last automatic page lost focus");
            KeyPress(body, Key.Left);
            Assert(body.PageIndex == body.PageCount - 2, "cannot reverse from last automatic page");
            body.ChangePage(1 - body.PageIndex);
            FocusAndPress(previous, Key.Enter);
            Assert(body.IsKeyboardFocused && body.PageIndex == 0, "first automatic page lost focus");
            KeyPress(body, Key.Right);
            Assert(body.PageIndex == 1, "cannot reverse from first automatic page");
            body.SelectItem("b");
            Activate(Element<RadioButton>("ReaderOnePage"));
            Ready();
            Activate(back);
            clock.Ms += 59000;
            Apply();
            Assert(pager.Page == openedPage && Pages().Length > 1, "overview applied pending work before the new interval elapsed");
            clock.Ms += 1000;
            Apply();
            Assert(Pages() is [{ Items: [{ Item.Revision: 4 }] }], "overview did not adopt the pending snapshot at the boundary");
            Assert(openLabel.Text == "放大作业" && resumeTitle.Text == "", "a new revision reused an old bookmark");
            Checks.Add($"Study resume ({kind}): same-item selection, visible paragraph, per-item return, stale scrolling, same-page re-entry and preview isolation");

            void Publish(char id, StudyHomeworkSnapshot revision)
            {
                state = state with { Homework = state.Homework! with { SnapshotId = new string(id, 64) } };
                Apply();
                surface.ApplyHomework(state.Homework.SnapshotId!, revision);
                window.UpdateLayout();
            }
            void ReleaseSpace(Button button) => button.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(button)!, Environment.TickCount, Key.Space) { RoutedEvent = UIElement.PreviewKeyUpEvent });
            Publish('d', superseded);
            Assert(show.IsVisible && !Element<Button>("Next").IsVisible && Element<TextBlock>("RotationLabel").Text == "",
                "single-page update depended on pagination");
            show.Focus();
            Press(show, Key.Space);
            Assert(show.IsPressed, "update did not arm for keyboard input");
            Publish('e', original);
            ReleaseSpace(show);
            Assert(!show.IsPressed && Pages().Length == 1 && show.IsVisible, "a held press presented another revision");
            Snapshot(window, $"study-reader-{kind}-single-update.png");
            Press(show, Key.Space);
            ReleaseSpace(show);
            Assert(!show.IsVisible && Pages().Length > 1 && open.IsKeyboardFocused, "single-page update failed to present");
            Publish('f', updated);
            Activate(open);
            Ready();
            Assert(Element<RadioButton>("ReaderOnePage").IsChecked == true && newer.IsVisible, "missing preview entry");
            Activate(newer);
            Ready();
            Assert(showPreview.IsEnabled, "latest preview cannot be presented");
            Activate(pick);
            var obsoleteRow = Row(0);
            Pointer(obsoleteRow, UIElement.PreviewMouseDownEvent);
            if (!manual)
            {
                // A new scheduled window opens its seat map over the picker before the revision arrives.
                state = state with { Window = state.Window! with { Start = state.Window.Start.AddSeconds(-1) } };
                Apply();
                Assert(Element<Border>("SeatingOverlay").IsVisible, "scheduled seating failed to cover the preview");
            }
            var many = original with { Items = Enumerable.Range(1, 52).Select(i => Work("item" + i, "测试班", $"第 {i} 题", "练习")).ToArray() };
            Publish('1', many);
            Pointer(obsoleteRow, UIElement.PreviewMouseUpEvent);
            if (!manual)
            {
                Assert(Element<Border>("SeatingOverlay").IsKeyboardFocusWithin, "expiring preview took focus from seating");
                Press(surface, Key.Escape);
                Assert(expired.IsKeyboardFocused, "closing seating restored focus to an obsolete choice");
            }
            Activate(showPreview);
            Assert(expired.IsVisible && !picker.IsVisible && choices.Items.Count == 0 && !body.IsVisible &&
                !showPreview.IsVisible && !newer.IsVisible && !viewLatest.IsVisible, "old choices survived an unfinished update");
            Publish('2', superseded);
            Activate(showPreview);
            Assert(reader.IsVisible && viewLatest.IsVisible && !showPreview.IsVisible && Pages().Length > 1,
                "a superseded preview displayed a different revision");
            Activate(viewLatest);
            Ready();
            Activate(showPreview);
            Assert(!reader.IsVisible && open.IsKeyboardFocused && Pages() is [{ Items: [{ Text: "中间版作业。" }] }],
                "presenting a reviewed correction failed");
            Publish('3', many);
            PumpUntil(() => show.IsVisible, "large update never finished background layout");
            Activate(open);
            Ready();
            Activate(newer);
            Ready();
            Activate(pick);
            Pointer(Row(0), UIElement.PreviewMouseDownEvent);
            choices.ScrollIntoView(choices.Items[51]);
            window.UpdateLayout();
            Pointer(Row(51), UIElement.PreviewMouseUpEvent);
            Assert(picker.IsVisible && AutomationProperties.GetName(Row(51)).Contains("第 52 题"),
                "scrolling selected an assignment or left a recycled label behind");
            choices.SelectedIndex = 51;
            Press(choices, Key.Enter);
            Assert(!picker.IsVisible && body.Position?.ItemId == "item52", "last row lost its assignment ID");
            Activate(showPreview);
            Assert(!reader.IsVisible && pager.Page > 0 && Pages()[pager.Page].Items.Any(part => part.Item.Id == "item52"),
                "presenting a large revision lost the teacher's selected item");
            Publish('5', updated);
            Activate(show);
            Activate(open);
            Ready();
            Assert(Element<RadioButton>("ReaderOnePage").IsChecked == true && !autoPage.IsVisible, "reopening did not retain the session's chosen layout");
            Activate(pick);
            state = state with { Homework = manual ? null : state.Homework! with { State = "DISABLED", SnapshotId = null } };
            Apply();
            surface.ApplyHomework(new string('5', 64), updated);
            Assert(!reader.IsVisible && !open.IsEnabled && choices.Items.Count == 0 && body.PageCount == 0 &&
                Pages() is [{ Items.Count: 0 }], "scope revocation or a late read left stale homework in one of the views");
            var manage = Element<Button>("ManageButton");
            Assert(manage.IsKeyboardFocused, "revocation from the picker left focus outside the overview");
            Assert(hides == 0 && ends == 0, "reader interaction invoked a Host exit");

            window.Width = surface.Width = 1280d / 1.5;
            window.Height = surface.Height = 720d / 1.5;
            state = state with { Homework = new("READY", originalId, 1, "2026-10-12", state.Version) };
            Apply();
            surface.ApplyHomework(originalId, original);
            window.UpdateLayout();
            Assert(manage.IsKeyboardFocused, "restored homework stole focus from a valid overview control");
            Target(open);
            Target(Element<Button>("Previous"));
            var hold = Element<Button>(manual ? "EndButton" : "HoldButton");
            Target(hold);
            Press(hold, Key.Space);
            clock.Ms += 1000;
            Apply();
            var progress = Element<Rectangle>(manual ? "EndHoldProgress" : "TemporaryHoldProgress");
            PumpUntil(() => progress.IsVisible && progress.Width > 0, "two-second hold did not produce visible button progress");
            Snapshot(window, $"study-reader-{kind}-compact-hold.png");
            surface.CancelHold();
            Assert(!progress.IsVisible && hides == 0 && ends == 0, "cancelling the hold kept progress or triggered exit");
            Activate(open);
            Ready();
            window.UpdateLayout();
            Target(back);
            Target(pick);
            Target(Element<RadioButton>("ReaderFit"));
            Assert(body.IsDense && !autoPage.IsVisible && density.IsVisible && density.Text.Contains("自动分页") &&
                AutomationProperties.GetHelpText(fitMode).Contains("内容较密"), "compact mode omitted its pagination cue");
            Snapshot(window, $"study-reader-{kind}-compact.png");
            Activate(pick);
            CheckChoiceRows();
            Snapshot(window, $"study-reader-{kind}-compact-picker.png");
            Press(choices, Key.Escape);
            Checks.Add($"Study picker ({kind}): visible and accessible excerpts, compact targets, pointer, keyboard and recycled rows");
            body.SelectItem("b");
            Activate(back);
            window.UpdateLayout();
            Target(open);
            Assert(resumeTitle.IsVisible && resumeTitle.ActualWidth > 0 && resumeTitle.ActualWidth <= open.ActualWidth &&
                resumeTitle.TranslatePoint(new Point(0, resumeTitle.ActualHeight), open).Y <= open.ActualHeight,
                "compact resume title overflowed its touch target");
            Snapshot(window, $"study-reader-{kind}-compact-resume.png");
            void CheckCurrentPage()
            {
                var part = Pages()[pager.Page].Items[0];
                Assert(openLabel.Text == "放大作业" && resumeTitle.Text == "" && open.ToolTip is null,
                    "a previous page's resume title was retained");
                Activate(open);
                Ready();
                Assert(body.Position == new HomeworkReadingPosition(part.Item.Id, part.StartOffset),
                    "a stale bookmark overrode the assignment on the overview page");
            }
            Activate(Element<Button>("Next"));
            CheckCurrentPage();
            body.SelectItem("b");
            Activate(back);
            int pageBeforeRotation = pager.Page;
            clock.Ms += 61000;
            Apply();
            Assert(pager.Page != pageBeforeRotation, "overview rotation fixture did not advance");
            CheckCurrentPage();
            body.SelectItem("b");
            Activate(back);
            state = manual ? state with { Manual = state.Manual! with { SessionId = Guid.NewGuid() } }
                : state with { Display = state.Display! with { InstanceId = Guid.NewGuid() } };
            Apply();
            Assert(!open.IsEnabled && resumeTitle.Text == "", "a new session retained the old work title");
            surface.ApplyHomework(originalId, original);
            CheckCurrentPage();
            Checks.Add($"Study resume boundaries ({kind}): compact title, manual paging, rotation and session change");
            Activate(Element<RadioButton>("ReaderOnePage"));
            Ready();
            Publish('4', updated);
            Target(newer);
            Assert(density.IsVisible && status.Text == "有新作业" && !autoPage.IsVisible && fitMode.IsVisible,
                "compact update hid the density cue or duplicated the shortcut");
            Snapshot(window, $"study-reader-{kind}-compact-dense-new.png");
            FocusAndPress(fitMode, Key.Space);
            Ready();
            Assert(fitMode.IsChecked == true && !density.IsVisible && newer.IsVisible && !badge.IsVisible &&
                body.Position?.ItemId == "lab", "compact pagination left the current assignment");
            Activate(newer);
            Ready();
            Target(showPreview);
            Snapshot(window, $"study-reader-{kind}-compact-preview.png");
            Publish('9', latest);
            Target(viewLatest);
            Target(back);
            Snapshot(window, $"study-reader-{kind}-compact-expired.png");
            state = state with { Homework = state.Homework! with { SnapshotId = originalId } };
            Apply();
            Assert(!viewLatest.IsVisible && hint.Text.Contains("原页") && expired.IsVisible,
                "withdrawing the update left the preview waiting forever");
            Publish('9', latest);
            Activate(back);
            window.UpdateLayout();
            Target(show);
            Snapshot(window, $"study-reader-{kind}-compact-update.png");
            Activate(open);
            Ready();
            Checks.Add($"Study homework ({kind}): same-row selection, preview bookmark, single-page presentation, held Space, superseded and offline revisions, compact actions");
            Checks.Add($"Study previews ({kind}): cleared expired body and picker, late results, held keys, offline recovery, explicit latest preview and return");
            Activate(newer);
            Publish('0', updated);
            Assert(expired.IsVisible && body.Children.Count == 0 && !body.IsLayingOut,
                "an interrupted preview layout retained its content");
            state = state with { Homework = manual ? null : state.Homework! with { State = "DISABLED", SnapshotId = null } };
            Apply();
            surface.ApplyHomework(new string('0', 64), updated);
            Assert(!reader.IsVisible && !open.IsEnabled && viewLatest.Target is null && body.PageCount == 0 &&
                resumeTitle.Text == "" && openLabel.Text == "放大作业" && open.ToolTip is null,
                "withdrawn access left the latest preview reachable");
            Assert(manage.IsKeyboardFocused, "revocation from the expired preview left focus outside the overview");
            Checks.Add($"Study reader recovery ({kind}): revoke and re-enable, compact pagination with pending homework, keyboard return");
            surface.Suspend();
            Assert(!reader.IsVisible && body.PageCount == 0, "whole-window suspend retained an interactive reading layer");
            Checks.Add($"Study reader ({kind}): outline continuation, three layouts, same-subject selection, two snapshot positions, input shield, revocation, 44-DIP compact targets and hold progress");
            if (!manual) CaptureClassroomHomeworkScreens(window, surface, state);
            window.Close();
        }
        finally
        {
            surface.Stop();
            owner.Close();
        }
    }

    private static void CheckHomeworkChoiceLabels(StudySurface surface)
    {
        StudyHomeworkItem Item(string id, string title, string content, string source = "一班") =>
            new("private-" + id, 1, "物理", title, content, [new("class", source)]);
        HomeworkChoice[] Build(params StudyHomeworkItem[] items) =>
            HomeworkChoice.Build(items, surface.FontFamily, (FontFamily)surface.FindResource("TeacherHeadingFont"));

        string prefix = new('练', 80);
        var rows = Build(Item("a", prefix + "甲", ""), Item("b", prefix + "乙", ""), Item("blank", "", "  "));
        Assert(rows.Length == 2 && rows[0].Summary == rows[1].Summary && rows[0].Detail!.Contains("甲") &&
            rows[1].Detail!.Contains("乙") && rows[0].AccessibleName.Contains(prefix + "甲"),
            "long titles were indistinguishable after ellipsis or lost their accessible title");
        rows = Build(Item("a", "实验", prefix + "👩‍🔬 42"), Item("b", "实验", prefix + "👩‍🔬 55"),
            Item("c", "实验", "另一项实验"));
        Assert(rows[0].Detail!.Contains("👩‍🔬 42") && rows[1].Detail!.Contains("👩‍🔬 55"),
            "long common text hid the difference or split a grapheme");
        rows = Build(Item("a", "", "实验\n完成 42 页"), Item("b", "实验", "完成 55 页"));
        Assert(rows[0].Detail!.Contains("42") && rows[1].Detail!.Contains("55"), "mixed title fallback lost an excerpt");
        rows = Build(Item("a", "练习", ""), Item("b", "练习", " \n "), Item("c", "练习", "", "二班"));
        Assert(rows[0].Detail != rows[1].Detail && rows[0].Detail!.Contains("1") && rows[1].Detail!.Contains("2") &&
            rows[2].Detail is null && rows.All(row => !row.AccessibleName.Contains("private-")),
            "identical assignments lacked local numbering, exposed IDs or affected a different class");
        rows = Build(Item("a", "练习", "同题", prefix + "甲班"), Item("b", "练习", "同题", prefix + "乙班"));
        Assert(rows[0].Detail!.Contains("甲班") && rows[1].Detail!.Contains("乙班"), "clipped sources were indistinguishable");
    }

    private static void AssertStudyReaderTarget(StudySurface surface, FrameworkElement control)
    {
        var bounds = control.TransformToAncestor(surface).TransformBounds(new Rect(control.RenderSize));
        Assert(bounds.Width >= 43.995 && bounds.Height >= 43.995, $"compact touch target {control.Name} is {bounds.Size}");
        var edge = control.TranslatePoint(new Point(control.ActualWidth / 2, 4), surface);
        Assert(surface.InputHitTest(edge) is DependencyObject hit &&
            (ReferenceEquals(hit, control) || control.IsAncestorOf(hit)), $"compact touch target {control.Name} was clipped");
    }

    private static void CaptureClassroomHomeworkScreens(Window window, StudySurface surface, StudyHostState state)
    {
        var formClass = new StudyHomeworkSource("form-class", "高二（3）班");
        var physicsClass = new StudyHomeworkSource("physics-class", "物理走班 A");
        var chemistryClass = new StudyHomeworkSource("chemistry-class", "化学走班 B");
        StudyHomeworkItem Work(string id, string subject, string title, string text, StudyHomeworkSource source) =>
            new(id, 1, subject, title, text, [source]);
        StudyHomeworkItem[] work =
        [
            Work("chinese", "语文", "《荷塘月色》批注", "标出两处描写光影的句子，各写一句批注。选一处说明景物描写怎样表现作者的心情。", formClass),
            Work("maths", "数学", "椭圆与双曲线", "完成练习册第 42 页第 3、5、7 题。第 7 题写清设点、联立和检验的步骤。", formClass),
            Work("english", "英语", "阅读理解订正", "订正阅读 B 篇第 25—28 题，在原文画出依据。整理两处误判，并注明干扰项改动了什么。", formClass),
            Work("physics", "物理", "小车运动实验记录", """
                1. 标出纸带上的计数点，注明相邻点的时间间隔。
                2. 比较前后两段的点距变化，写出判断依据。
                3. 画出小车的速度—时间图像，注明坐标轴单位。
                4. 用受力分析解释小车加速的原因。
                5. 附上原始记录，并写一条下次可做的改进。
                """.ReplaceLineEndings("\n"), physicsClass),
            Work("chemistry", "化学", "酸碱滴定错题", "订正学案第 6 题。画出滴定管读数示意图，写出终点判断，并说明一次俯视读数会怎样影响结果。", chemistryClass),
            Work("biology", "生物", "光合作用速率", "根据教材图中两条曲线，标明光补偿点和光饱和点。用一句话解释两条曲线起点为何不同。", formClass)
        ];
        var snapshotId = new string('d', 64);
        state = state with
        {
            SchoolNow = state.Window!.Start.AddMinutes(42).AddSeconds(18),
            Display = state.Display! with { InstanceId = Guid.NewGuid() },
            Homework = new("READY", snapshotId, 1, "2026-10-12", state.Version)
        };
        T Element<T>(string name) where T : FrameworkElement => (T)surface.FindName(name);
        void ClickControl(UIElement control) =>
            control.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        void SizeTo(int width, int height, double scale)
        {
            window.Width = surface.Width = width / scale;
            window.Height = surface.Height = height / scale;
            window.UpdateLayout();
            Assert(Math.Abs(surface.ActualWidth - width / scale) < .01 && Math.Abs(surface.ActualHeight - height / scale) < .01,
                "equivalent-DIP viewport was not arranged at the requested size");
        }
        var body = Element<HomeworkReaderView>("ReaderBody");
        void Ready()
        {
            window.UpdateLayout();
            PumpUntil(() => !body.IsLayingOut && body.PageCount > 0, "classroom screenshot layout did not finish", 12);
        }

        SizeTo(1920, 1080, 1);
        surface.Apply(state, null);
        surface.ApplyHomework(snapshotId, new(state.Version!, "2026-10-12", work));
        var open = Element<Button>("OpenHomeworkReader");
        window.UpdateLayout();
        AssertStudyReaderTarget(surface, open);
        SnapshotStudyReaderViewport(surface, 1920, 1080, 1, "classroom-1920x1080-100-overview.png");
        ClickControl(open);
        Ready();
        SnapshotStudyReaderViewport(surface, 1920, 1080, 1, "classroom-1920x1080-100-fit.png");
        ClickControl(Element<RadioButton>("ReaderOnePage"));
        Ready();
        SnapshotStudyReaderViewport(surface, 1920, 1080, 1, "classroom-1920x1080-100-one.png");
        ClickControl(Element<RadioButton>("ReaderEachItem"));
        Ready();
        body.SelectItem("physics");
        SnapshotStudyReaderViewport(surface, 1920, 1080, 1, "classroom-1920x1080-100-each.png");

        // The classroom runs its 2560×1440 panel at 200%. Keep the same assignment
        // selected so the three captures can be compared at its actual pixel size.
        SizeTo(2560, 1440, 2);
        foreach (var (control, label) in new[] { ("ReaderOnePage", "one"), ("ReaderFit", "fit"), ("ReaderEachItem", "each") })
        {
            var mode = Element<RadioButton>(control);
            ClickControl(mode);
            Ready();
            body.SelectItem("physics");
            window.UpdateLayout();
            Assert(mode.IsChecked == true && body.Position?.ItemId == "physics",
                $"classroom 200% reader did not show the selected physics assignment in {label}");
            if (control == "ReaderOnePage") Assert(body.PageCount == 1, "classroom one-page mode paginated");
            if (control == "ReaderEachItem") Assert(body.PageCount == work.Length, "classroom per-item mode lost an assignment");
            foreach (string action in new[] { "ReaderOnePage", "ReaderFit", "ReaderEachItem", "ReturnFromReader", "PickHomework" })
                AssertStudyReaderTarget(surface, Element<FrameworkElement>(action));
            SnapshotStudyReaderViewport(surface, 2560, 1440, 2, $"classroom-2560x1440-200-{label}.png");
        }
        Checks.Add("Classroom 2560×1440 at 200%: three layouts, selected physics assignment, reachable layout controls and return.");

        foreach (var (width, height, captureScale) in new[] { (1920, 1080, 1.0), (1366, 768, 1.25), (1280, 720, 1.5) })
            foreach (double scale in new[] { 1.0, 1.25, 1.5 })
            {
                SizeTo(width, height, scale);
                foreach (string name in new[] { "ReturnFromReader", "PickHomework", "ReaderNext" })
                    AssertStudyReaderTarget(surface, Element<Button>(name));
                foreach (string name in new[] { "ReaderOnePage", "ReaderFit", "ReaderEachItem" })
                    AssertStudyReaderTarget(surface, Element<RadioButton>(name));
                if (scale == captureScale && width != 1920)
                    SnapshotStudyReaderViewport(surface, width, height, scale, $"classroom-{width}x{height}-{scale * 100:0}-each.png");
            }
        Checks.Add($"Classroom reading controls: nine equivalent-DIP combinations of 1920×1080, 1366×768, 1280×720 and 100/125/150%; actual fixture monitor DPI {VisualTreeHelper.GetDpi(surface).PixelsPerDip:P0}");
        surface.Suspend();
    }

    private static void SnapshotStudyReaderViewport(StudySurface surface, int width, int height, double scale, string file)
    {
        surface.UpdateLayout();
        var drawing = new DrawingVisual();
        var viewport = new Rect(0, 0, width / scale, height / scale);
        using (var dc = drawing.RenderOpen())
            dc.DrawRectangle(new VisualBrush(surface) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = viewport }, null, viewport);
        var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(System.IO.Path.Combine(_output, file));
        encoder.Save(stream);
    }
}
