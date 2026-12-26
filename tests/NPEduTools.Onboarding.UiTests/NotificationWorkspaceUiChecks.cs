using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private const BindingFlags NoticeMembers = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly string NoticeScope = new('a', 64);

    private static void RunNotificationWorkspaceChecks()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try
        {
            RunNotificationAuditChecks();
            RunNotificationPresentationChecks();
            RunNotificationHandoff();
            RunNotificationReaderChecks();
            RunNotificationRecoveryChecks();
            RunNotificationReadingPositionChecks();
            RunWorkspaceNavigationPositionChecks();
            RunLongNotificationChecks();
            RunNotificationEntryOrdering(previewFirst: false, stale: false);
            RunNotificationEntryOrdering(previewFirst: false, stale: true);
            RunNotificationEntryOrdering(previewFirst: false, stale: false, leaveInbox: true);
            RunNotificationEntryOrdering(previewFirst: true, stale: false);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void ShowNotificationSettings(MainWindow main, bool expandPreview = true)
    {
        // The fixture pipe serves notifications only. Reveal the school settings shell, then use its real entry.
        ((FrameworkElement)main.FindName("NpepSettingsPanel")).Visibility = Visibility.Visible;
        ((FrameworkElement)main.FindName("GeneralSettingsPanel")).Visibility = Visibility.Collapsed;
        typeof(MainWindow).GetMethod("SelectPage", NoticeMembers)!.Invoke(main, [true]);
        main.UpdateLayout();
        Assert(Button(main, "NotificationWorkspaceEntry").IsVisible, "school connection does not expose the inbox entry");
        Click(main, "NotificationWorkspaceEntry");
        if (expandPreview) ((Expander)main.FindName("NotificationPreviewExpander")).IsExpanded = true;
        main.UpdateLayout();
    }

    private static void ApplyNoticePage(MainWindow main, NpepInboxState state) =>
        typeof(MainWindow).GetMethod("ApplyNotificationInbox", NoticeMembers)!.Invoke(main, [state]);

    private static Button NoticeRow(MainWindow main, int index)
    {
        var list = (ItemsControl)main.FindName("NotificationInboxItems");
        list.UpdateLayout();
        var presenter = (ContentPresenter)list.ItemContainerGenerator.ContainerFromIndex(index)!;
        return (Button)list.ItemTemplate.FindName("NotificationInboxRow", presenter);
    }

    private static T? NoticeField<T>(MainWindow main, string field) =>
        (T?)typeof(MainWindow).GetField(field, NoticeMembers)!.GetValue(main);

    private static int VisibleNotices() => Application.Current.Windows.OfType<SchoolNotificationWindow>().Count(window => window.IsVisible);

    private static int DesktopScreenCount()
    {
        var screen = Type.GetType("System.Windows.Forms.Screen, System.Windows.Forms")!;
        return ((Array)screen.GetProperty("AllScreens")!.GetValue(null)!).Length;
    }

    private static void SendNoticeKey(UIElement focus, Key key) =>
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(focus)!,
            Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });

    private static bool SameBrush(Brush actual, Brush expected) =>
        actual is SolidColorBrush left && expected is SolidColorBrush right && left.Color == right.Color;

    private static void RunNotificationPresentationChecks()
    {
        var main = IsolatedMainWindow("NPEduTools.Test.notification-presentation." + Guid.NewGuid().ToString("N"));
        try
        {
            Exercise(main, _ =>
            {
                ShowNotificationSettings(main);
                main.Width = 1040;
                main.Height = FixtureWideHeight;
                var rows = new NpepNoticeSummary[]
                {
                    new("a", 1, "周五社团活动改到教学楼二层", "URGENT", true, false),
                    new("b", 1, "请在课前带齐实验记录和护目镜", "IMPORTANT", true, false),
                    new("c", 1, "下午第一节课在本班教室集合", "NORMAL", true, true),
                    new("d", 1, "本周图书借阅与归还时间", "MINOR", false, false)
                };
                var state = new NpepInboxState(NoticeScope, "ONLINE", "通知已同步。", rows.Length, rows);
                var list = (ItemsControl)main.FindName("NotificationInboxItems");
                var status = (TextBlock)main.FindName("NotificationInboxMessage");
                var range = (TextBlock)main.FindName("NotificationPageRange");
                var combo = (ComboBox)main.FindName("NotificationPreviewPriority");
                var previewButton = Button(main, "NotificationPreviewButton");
                var scroll = (ScrollViewer)main.FindName("NotificationListScroll");
                var reader = (FrameworkElement)main.FindName("NotificationReaderPane");
                ApplyNoticePage(main, state);
                main.UpdateLayout();
                Assert(range.Text == "第 1–4 条，共 4 条" && (combo.SelectedItem as ComboBoxItem)?.Tag as string == "Normal",
                    "verified range or default preview level is incorrect");
                Assert(NoticeRow(main, 0).Focus(), "inbox row could not take keyboard focus");
                var focusedRow = NoticeRow(main, 0);
                ApplyNoticePage(main, state with { Items = rows.ToArray() });
                Assert(ReferenceEquals(focusedRow, NoticeRow(main, 0)) && focusedRow.IsKeyboardFocused,
                    "unchanged poll replaced or unfocused a row");
                ApplyNoticePage(main, state with { Items = [rows[1], rows[0], rows[2], rows[3]] });
                Assert(NoticeRow(main, 1).IsKeyboardFocused &&
                    (NoticeRow(main, 1).Tag as NpepNoticeSummary)?.PublicationId == "a", "reordered page lost the focused publication");
                ApplyNoticePage(main, state);
                scroll.ScrollToTop();
                main.UpdateLayout();
                Assert(reader.IsVisible && Grid.GetColumn(reader) == 1, "standard window did not expose its same-window reading column");
                Assert(AutomationProperties.GetItemStatus(NoticeRow(main, 0)) == "待处理" &&
                    AutomationProperties.GetItemStatus(NoticeRow(main, 2)) == "已关闭" &&
                    AutomationProperties.GetItemStatus(NoticeRow(main, 3)) == "未查看", "priority rows lost delivery states after reordering");
                Snapshot(main, "inbox-standard.png");
                previewButton.BringIntoView(); main.UpdateLayout();
                Snapshot(main, "inbox-standard-preview.png");

                main.MinWidth = main.MinHeight = 0;
                main.Width = 760; main.Height = 520;
                previewButton.BringIntoView();
                main.UpdateLayout();
                // A compact app density can leave room for a side-by-side action at 760 DIP.
                var actions = (Grid)main.FindName("NotificationPreviewActions");
                var hintBlock = (TextBlock)main.FindName("NotificationPreviewHint");
                Assert(!RelativeBounds(hintBlock, main).IntersectsWith(RelativeBounds(previewButton, main)) &&
                    RelativeBounds(previewButton, main).Right <= main.ActualWidth + 1, "preview action overlaps the hint or leaves the window");
                if (actions.ActualWidth >= 680 || list.ActualWidth >= 680)
                {
                    Snapshot(main, "inbox-preview-760.png");
                    main.Width -= Math.Ceiling(Math.Max(actions.ActualWidth, list.ActualWidth) - 660);
                    main.UpdateLayout();
                    previewButton.BringIntoView();
                    main.UpdateLayout();
                }
                var firstRow = NoticeRow(main, 0);
                var presenter = (ContentPresenter)list.ItemContainerGenerator.ContainerFromIndex(0)!;
                var rowTitle = (TextBlock)list.ItemTemplate.FindName("NoticeRowTitle", presenter);
                var rowAction = (TextBlock)list.ItemTemplate.FindName("NoticeRowAction", presenter);
                Assert(!reader.IsVisible && Grid.GetColumn(reader) == 0 && Grid.GetRow(previewButton) == 1 &&
                    rowAction.Text == "弹窗处理 ›" && RelativeBounds(rowAction, firstRow).Right <= firstRow.ActualWidth + 1 &&
                    RelativeBounds(rowTitle, firstRow).Top >= RelativeBounds(rowAction, firstRow).Bottom,
                    $"narrow notification card did not reflow (window {main.ActualWidth}, list {list.ActualWidth}, preview row {Grid.GetRow(previewButton)})");
                Assert(combo.ActualHeight >= 44 && previewButton.ActualHeight >= 44 && NoticeRow(main, 0).ActualHeight >= 44,
                    "narrow controls are smaller than the intended touch targets");
                Snapshot(main, "inbox-narrow-preview.png");
                scroll.ScrollToTop(); main.UpdateLayout();
                Snapshot(main, "inbox-narrow-list.png");

                ApplyNoticePage(main, state with { Connection = "STALE", Message = "正在重新核对学校连接。" });
                Assert(range.Text == "缓存列表第 1–4 条" && status.Text.Contains("在线核对"),
                    "cached rows were presented as a verified total");
                Snapshot(main, "inbox-cached.png");
                ApplyNoticePage(main, state with { Connection = "DISABLED" });
                Assert(list.Items.Count == 0 && range.Text.Length == 0 && status.Text.Contains("暂时无法接收") &&
                    !Button(main, "NotificationPrevious").IsEnabled && !Button(main, "NotificationNext").IsEnabled &&
                    status.IsKeyboardFocused, "disabling the inbox left actionable old rows, a range or no local focus");
                Snapshot(main, "inbox-disabled.png");
                var connection = NoticeField<Button>(main, "_notificationConnectionEntry")!;
                Assert(connection.IsVisible && connection.ActualHeight >= 44 && !status.Text.Contains("启用"),
                    "unknown status incorrectly suggests enabling the connection");
                foreach (var (reason, text) in new[] { ("BUSY", "请稍候"), ("PAUSED", "恢复互联"),
                    ("UNPAIRED", "尚未配对"), ("SUSPENDED", "联系学校管理员") })
                {
                    ApplyNoticePage(main, state with { Connection = reason, Message = text });
                    main.UpdateLayout();
                    Assert(status.Text == text && connection.IsVisible == (reason != "BUSY") && list.Items.Count == 0,
                        $"connection guidance or row visibility was wrong for {reason}");
                }
                Checks.Add("Busy, paused, unpaired, suspended and unknown states clear old rows and offer only relevant navigation");
                ApplyNoticePage(main, state with { Scope = null, Connection = "OFFLINE", Message = "通知尚未同步。" });
                Assert(list.Items.Count == 0 && range.Text.Length == 0 && status.Text.Contains("尚未同步"), "unscoped result exposed old rows");
                ApplyNoticePage(main, state with { Total = 0, Items = [] });
                Assert(status.Text == "当前没有有效通知。" && range.Text.Length == 0 && !connection.IsVisible, "verified empty state lost its own copy");
                Snapshot(main, "inbox-empty.png");
                Checks.Add("Real inbox controls: trusted ranges, unchanged and reordered focus, cache without trusted total, disabled/unscoped/verified empty states, two viewport layouts and 44-DIP controls");

                combo.BringIntoView(); main.UpdateLayout();
                Assert(combo.Focus(), "native level selector could not take focus");
                SendNoticeKey(combo, Key.Down);
                Assert(combo.SelectedIndex == 2 && VisibleNotices() == 0, "Down did not select Important independently of preview");
                var theme = typeof(SchoolNotificationWindow).GetMethod("ApplyNotificationVisualTheme", NoticeMembers)!;
                foreach (var priority in Enum.GetValues<SchoolNotificationPriority>())
                {
                    combo.SelectedIndex = (int)priority;
                    var hint = ((TextBlock)main.FindName("NotificationPreviewHint")).Text;
                    bool cover = priority >= SchoolNotificationPriority.Normal;
                    Assert(hint.Contains("自习展示") && hint.Contains("所有屏幕") == cover &&
                        Equals(previewButton.Content, cover ? "在所有屏幕演示" : "演示通知窗口"), "preview impact did not follow priority");
                    var example = (Border)main.FindName("NotificationSample");
                    example.BringIntoView();
                    main.UpdateLayout();
                    Assert(example.IsVisible && Equals(example.DataContext, SchoolNotificationStyle.For(priority)) &&
                        ((TextBlock)main.FindName("NotificationSampleBody")).Text.Contains("无需行动") &&
                        VisibleNotices() == 0 && NoticeField<SchoolNotificationWindow>(main, "_notificationPreview") is null,
                        "changing the inline example opened a real presentation or left a stale sample");
                    if (priority == SchoolNotificationPriority.Normal) Snapshot(main, "inline-notification.png");
                    Click(main, "NotificationPreviewButton");
                    var notice = NoticeField<SchoolNotificationWindow>(main, "_notificationPreview")!;
                    Assert(notice.IsVisible && notice.Notification is { IsPreview: true } && notice.Notification.Priority == priority && notice.Notification.Body.Contains("无需行动") &&
                        notice.Backdrops.Count == (notice.RequiresResponse ? DesktopScreenCount() : 0) && VisibleNotices() == 1,
                        $"actual preview action did not show one {priority} window with the correct backdrops");
                    var body = (ScrollViewer)notice.FindName("MessageScroll");
                    var close = Button(notice, "DismissButton");
                    if (notice.RequiresResponse) PumpUntil(() => body.IsKeyboardFocused, $"{priority} preview did not focus the reading area");
                    Assert(close.ActualHeight >= 64 && close.ActualWidth >= 196 && !close.IsKeyboardFocused,
                        $"{priority} close target is too small or steals initial focus");
                    if (priority == SchoolNotificationPriority.Normal)
                    {
                        Assert(close.Focus(), "close button could not take focus before backdrop touch");
                        var backdrop = notice.Backdrops[0];
                        var finger = new FixtureTouch(401, backdrop, new Point(20, 20));
                        try
                        {
                            var touch = new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = UIElement.PreviewTouchDownEvent };
                            backdrop.RaiseEvent(touch);
                            Assert(touch.Handled && body.IsKeyboardFocused && notice.IsVisible && backdrop.IsVisible,
                                "synthetic WPF touch did not return focus from the backdrop to the message");
                        }
                        finally { finger.Stop(); }
                        Checks.Add("Normal preview: synthetic WPF PreviewTouchDown on the actual backdrop was consumed, refocused the body and left both windows visible");
                    }
                    var entrance = (TranslateTransform)notice.FindName("EntranceOffset");
                    PumpUntil(() => Math.Abs(entrance.Y) < .1 && notice.Opacity >= .999, "preview entrance animation did not settle");
                    Snapshot(notice, $"preview-{priority}.png");
                    theme.Invoke(notice, [true]);
                    Assert(SameBrush(notice.Background, SystemColors.WindowBrush) && SameBrush(notice.Foreground, SystemColors.WindowTextBrush) &&
                        SameBrush(close.Background, SystemColors.ControlBrush) && SameBrush(close.Foreground, SystemColors.ControlTextBrush) &&
                        ((TextBlock)notice.FindName("NotificationHeader")).Text.Contains(notice.Appearance.Label) &&
                        ((FrameworkElement)notice.FindName("PriorityMark")).IsVisible, $"system color mode lost {priority} colors or grade identification");
                    Snapshot(notice, $"preview-{priority}-system-colors.png");
                    theme.Invoke(notice, [false]);
                    Assert(SameBrush(notice.Background, notice.Surface), "normal priority surface did not return after switching themes");
                    Click(notice, "DismissButton");
                    PumpUntil(() => !notice.IsVisible && notice.Backdrops.Count == 0 && VisibleNotices() == 0, $"{priority} preview did not close cleanly");
                    if (main.IsActive)
                        PumpUntil(() => previewButton.IsKeyboardFocused, $"{priority} preview did not restore its trigger's focus");
                    Checks.Add($"Real selector and Preview button: {priority}, local preview only, native mask count, initial focus and forced system-color branch");
                }
                ApplyNoticePage(main, state with { Connection = "DISABLED" });
                connection.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(!((FrameworkElement)main.FindName("NotificationWorkspace")).IsVisible &&
                    ((FrameworkElement)main.FindName("NpepSettingsPanel")).IsVisible, "connection action did not return to school settings");
                main.Close();
            });
        }
        finally { main.Close(); }
    }

    private static void RunLongNotificationChecks()
    {
        string title = "学校活动安排".PadRight(160, '字');
        const string end = "正文最后一行。";
        string body = "请在上课前核对教室、时间和应带的材料。\n" + string.Concat(Enumerable.Repeat("安排一：请按各班次序到场。\n", 180));
        body = body.PadRight(8000 - end.Length, '文') + end;
        string source = string.Concat(Enumerable.Repeat("学校教务处", 24));
        var window = new SchoolNotificationWindow(new(title, body, source, DateTimeOffset.Now, SchoolNotificationPriority.Normal));
        try
        {
            window.Show(); window.Width = 640; window.Height = 460;
            window.UpdateLayout();
            var scroll = (ScrollViewer)window.FindName("MessageScroll");
            var close = Button(window, "DismissButton");
            var fullSource = (TextBlock)window.FindName("FullNotificationSource");
            var footer = (TextBlock)window.FindName("NotificationSource");
            Assert(((TextBlock)window.FindName("NotificationTitle")).Text.Length == 160 &&
                ((NotificationText)window.FindName("NotificationBody")).Text == body && body.Length == 8000 && source.Length == 120 &&
                fullSource.IsVisible && fullSource.Text.EndsWith(source) && footer.Text == window.TimeLabel && scroll.ScrollableHeight > 0,
                "compact notification did not retain the full title, body, scrollable source and timestamp");
            PumpUntil(() => scroll.IsKeyboardFocused, "compact notification initial focus was not on the reading area");
            var progress = (TextBlock)window.FindName("MessageProgress");
            var article = (NotificationText)window.FindName("NotificationBody");
            Assert(progress.IsVisible && progress.Text.EndsWith(" 0%") && article.Children.Count <= 129 &&
                string.Join("\n", article.Children.OfType<TextBlock>().Select(line => line.Text)) == body,
                "long classroom notice dropped a paragraph or progress indicator");
            Snapshot(window, "detail-compact-long-start.png");
            SendNoticeKey(scroll, Key.PageDown);
            PumpUntil(() => scroll.VerticalOffset > 0, "Page Down did not scroll the long body");
            scroll.ScrollToEnd(); window.UpdateLayout();
            PumpUntil(() => scroll.VerticalOffset >= scroll.ScrollableHeight - 1, "complete source could not be reached");
            Assert(scroll.PanningMode == PanningMode.VerticalOnly, "long text does not allow vertical touch panning");
            Assert(scroll.IsKeyboardFocused && scroll.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) && close.IsKeyboardFocused,
                $"Tab traversal did not reach close from the reading area ({Keyboard.FocusedElement})");
            var target = close.TranslatePoint(new Point(close.ActualWidth / 2, close.ActualHeight / 2), window);
            Assert(window.InputHitTest(target) is DependencyObject hit && (close == hit || close.IsAncestorOf(hit)),
                "close button centre cannot be hit at the bottom of the long notification");
            Assert(progress.Text.EndsWith("100%"), "projection progress did not reach the end");
            Snapshot(window, "detail-compact-long-end.png");

            window.BeforeDismissAsync = () => Task.FromResult(false);
            Click(window, "DismissButton");
            var retry = (TextBlock)window.FindName("NotificationCloseStatus");
            Assert(window.IsVisible && close.IsEnabled && Equals(close.Content, "重试关闭") &&
                AutomationProperties.GetName(close) == "重试关闭" && retry.IsVisible && retry.Text.Contains("关闭记录"),
                "close failure did not keep a visible retry action with a matching accessible name");
            Snapshot(window, "detail-compact-retry.png");
            window.PauseVerification();
            window.UpdateLayout();
            Assert(!fullSource.IsVisible && fullSource.Text.Length == 0 && !footer.Text.Contains(window.TimeLabel) &&
                !retry.IsVisible && !progress.IsVisible && article.Children.Count == 1 && !article.Text.Contains(body) &&
                window.Title.StartsWith("暂时无法核对通知"), "temporary failure exposed the article or implied withdrawal");
            Snapshot(window, "detail-compact-paused.png");
            window.ResumeVerifiedNotice();
            window.UpdateLayout();
            Assert(article.Text == body && fullSource.IsVisible && fullSource.Text.EndsWith(source) &&
                Equals(close.Content, "关闭通知"), "recovery did not restore long content and metadata");
            window.InvalidateNotice("学校已撤回这条通知。");
            window.UpdateLayout();
            Assert(!fullSource.IsVisible && fullSource.Text.Length == 0 && !footer.Text.Contains(window.TimeLabel) && !retry.IsVisible &&
                ((TextBlock)window.FindName("NotificationTitle")).Text == "此版本已失效" &&
                ((NotificationText)window.FindName("NotificationBody")).Text == "学校已撤回这条通知。" &&
                Equals(close.Content, "关闭窗口") && AutomationProperties.GetName(close) == "关闭窗口",
                "invalidated detail exposed replaced metadata or retained the old action");
            Assert(!progress.IsVisible && article.Children.Count == 1, "withdrawal left old paragraphs or progress visible");
            Snapshot(window, "detail-compact-invalidated.png");
            Click(window, "DismissButton");
            PumpUntil(() => !window.IsVisible && !window.DismissedByUser && window.Backdrops.Count == 0, "invalidated detail did not close and release its masks");
            Checks.Add("640×460 DIP detail: 160/8000/120-character content, Page Down and Tab traversal, close hit test, full source reachable, retry and withdrawal without a close receipt");
        }
        finally { if (window.IsVisible) window.Shutdown(); }
    }
}
