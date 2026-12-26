using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunNotificationReaderChecks()
    {
        string pipe = "NPEduTools.Test.notice-reader." + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var main = IsolatedMainWindow(pipe);
        var study = new StudyWindow(pipe, () => { }, muted: true, time: new StudyUiClock(), manual: true) { ShowActivated = false, Topmost = false };
        typeof(MainWindow).GetField("_manualStudyWindow", NoticeMembers)!.SetValue(main, study);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string paragraph = "请在图书馆服务台办理借阅与归还。各班可安排同学按小组依次前往，归还前核对书籍及随书材料。\n";
        var notice = new NpepNotice("library-notice", 4, "本周图书借阅与归还安排",
            string.Concat(Enumerable.Repeat(paragraph, 55)) + "以上为本周安排。", "MINOR", now, now.AddHours(2), "学校图书馆", false);
        var rows = Enumerable.Range(0, 10).Select(i => new NpepNoticeSummary("notice-" + i, 1, $"校内第 {i + 11} 条通知", "MINOR", false, false)).ToArray();
        var earlier = notice with { PublicationId = "library-earlier", PublishAt = now.AddDays(-1), Source = "教务处", Content = "上周安排" };
        rows[6] = new(earlier.PublicationId, earlier.Revision, earlier.Title, earlier.Priority, false, false);
        rows[7] = new(notice.PublicationId, notice.Revision, notice.Title, notice.Priority, false, false);
        var closed = new NpepNotice("closed-notice", 2, "已处理的教务提醒", "课前请到教务处领取签到表。", "NORMAL",
            now, now.AddHours(2), "学校教务处", true);
        rows[0] = new(closed.PublicationId, closed.Revision, closed.Title, closed.Priority, true, true);
        var inbox = new NpepInboxState(NoticeScope, "ONLINE", "通知已同步。", 23, rows, NextOffset: 20, CanPresent: true);
        NpepNotificationCommand ForNotice(NpepNotice item) => new("get", NoticeScope, item.PublicationId, item.Revision);
        try
        {
            Exercise(main, _ =>
            {
                study.Apply(StudyFixture(), null);
                study.ShowDisplay();
                Assert(study.IsVisible, "isolated active study fixture was not displaying");
                main.Activate();
                main.Width = 1040; main.Height = FixtureWideHeight;
                var home = (ScrollViewer)main.FindName("HomePage");
                var homeEntry = Button(main, "HomeNotifications");
                homeEntry.BringIntoView(); main.UpdateLayout();
                double homeOffset = home.VerticalOffset;
                Click(main, "HomeNotifications"); main.UpdateLayout();
                Assert(Button(main, "NotificationWorkspaceBack").IsVisible &&
                    Equals(Button(main, "NotificationWorkspaceBack").Content, "← 返回主页"), "home shortcut lost its origin");
                Click(main, "NotificationWorkspaceBack"); main.UpdateLayout();
                Assert(home.IsVisible && Math.Abs(home.VerticalOffset - homeOffset) < 2 && homeEntry.IsKeyboardFocused,
                    "inbox did not return to the home shortcut");
                Checks.Add("Home opens the same inline inbox and returns to its original scroll position and keyboard focus");
                ShowNotificationSettings(main, expandPreview: false);
                Assert(Equals(Button(main, "NotificationWorkspaceBack").Content, "← 返回学校互联"), "settings inherited home return");
                Assert(!((Expander)main.FindName("NotificationPreviewExpander")).IsExpanded, "style preview replaces the main task by default");
                typeof(MainWindow).GetField("_inboxOffset", NoticeMembers)!.SetValue(main, 10);
                ApplyNoticePage(main, inbox);
                var listPane = (FrameworkElement)main.FindName("NotificationListPane");
                var listScroll = (ScrollViewer)main.FindName("NotificationListScroll");
                var readerPane = (FrameworkElement)main.FindName("NotificationReaderPane");
                var readerScroll = (ScrollViewer)main.FindName("NotificationReaderScroll");
                var body = (NotificationText)main.FindName("NotificationReaderBody");
                var status = (TextBlock)main.FindName("NotificationReaderStatus");
                var title = (TextBlock)main.FindName("NotificationReaderTitle");
                var meta = (TextBlock)main.FindName("NotificationReaderMeta");
                var back = Button(main, "NotificationReaderBack");
                var progress = (TextBlock)main.FindName("NotificationProgress");
                var unopened = (TextBlock)main.FindName("NotificationUnopened");
                string State(int index) => AutomationProperties.GetItemStatus(NoticeRow(main, index));
                var row = NoticeRow(main, 7);
                string Label(int index) => AutomationProperties.GetName(NoticeRow(main, index));
                Assert(Label(6).EndsWith("本页第 7 条") && Label(7).EndsWith("本页第 8 条") && Label(0) == closed.Title,
                    "same-title rows lack a local distinction or leaked unverified metadata");
                Assert(State(0) == "已关闭" && State(7) == "未查看" && unopened.Text == "本页 9 条未查看",
                    "session-only indicator conflated classroom dismissals with unread list entries");
                row.BringIntoView(); main.UpdateLayout();
                Assert(row.Focus(), "notice row could not be focused before opening");
                using (var first = new NoticeExchange(pipe, deadline.Token))
                {
                    row.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    first.Expect(ForNotice(notice));
                    Assert(State(7) == "未查看" && !progress.IsVisible, "pending verification already marked the notice viewed");
                    Assert(study.IsVisible && VisibleNotices() == 0 && !NoticeField<bool>(main, "_notificationOpening"),
                        "reading a listed notice interrupts the classroom or takes the classroom presentation gate");
                    first.Reply(inbox with { Current = notice });
                    PumpUntil(() => body.Text.EndsWith("以上为本周安排。"), "verified note was not rendered in the reader");
                }
                Assert(main.ActualWidth == 1040 && main.ActualHeight == FixtureWideHeight && listPane.IsVisible && readerPane.IsVisible && Grid.GetColumn(readerPane) == 1 &&
                    Window.GetWindow(body) == main && meta.Text.Contains("学校图书馆") && meta.Text.Contains("仅在列表显示") && title.Text == notice.Title,
                    "standard width did not show the verified details beside their list in the same window");
                PumpUntil(() => progress.IsVisible && progress.Text.EndsWith(" 0%"), "long reader has no initial progress");
                Assert(State(7) == "阅读中" && unopened.Text == "本页 8 条未查看" && body.Children.Count == 56 &&
                    string.Join("\n", body.Children.OfType<TextBlock>().Select(line => line.Text)) == notice.Content,
                    "opening changed paragraph content or did not update the current row");
                Snapshot(main, $"notification-reader-1040-{FixtureWideHeight}.png");

                main.Width = 840; main.Height = 600; main.UpdateLayout();
                PumpUntil(() => main.ActualWidth == 840 && main.ActualHeight == 600, "compact main window did not resize");
                Snapshot(main, "notification-reader-840-600.png");
                var workspace = (FrameworkElement)main.FindName("NotificationWorkspace");
                Assert(main.ActualWidth == 840 && main.ActualHeight == 600 && !listPane.IsVisible && back.IsVisible &&
                    Grid.GetColumn(readerPane) == 0 && title.Text == notice.Title && readerScroll.ViewportHeight > 120,
                    $"compact layout body width {workspace.ActualWidth}, list {listPane.IsVisible}, return {back.IsVisible}, column {Grid.GetColumn(readerPane)}, scroll viewport {readerScroll.ViewportHeight}, title '{title.Text}'");
                var backPosition = back.TranslatePoint(new(back.ActualWidth / 2, back.ActualHeight / 2), main);
                Assert(main.InputHitTest(backPosition) is DependencyObject hit && (hit == back || back.IsAncestorOf(hit)),
                    "the narrow return action is clipped or covered");
                readerScroll.ScrollToEnd(); main.UpdateLayout();
                PumpUntil(() => progress.Text.EndsWith("100%"), "long reader progress did not reach the end");
                Snapshot(main, "notification-reader-end.png");
                var retry = Button(main, "NotificationReaderRetry");
                double readingOffset = readerScroll.VerticalOffset;
                ApplyNoticePage(main, inbox with { Connection = "STALE", CanPresent = false });
                main.UpdateLayout();
                Assert(retry.IsVisible && back.IsVisible && !progress.IsVisible && body.Text.Length == 0 &&
                    title.Text.Length == 0 && meta.Text.Length == 0, "offline reader retained content or lost retry");
                Snapshot(main, "notification-retry-840-600.png");
                ApplyNoticePage(main, inbox);
                Assert(retry.IsVisible && body.Text.Length == 0, "poll automatically exposed a paused notice");
                using (var resume = new NoticeExchange(pipe, deadline.Token))
                {
                    Click(main, "NotificationReaderRetry"); Click(main, "NotificationReaderRetry");
                    resume.Expect(ForNotice(notice));
                    Assert(!retry.IsVisible && body.Text.Length == 0, "retry was not single-flight");
                    resume.Reply(inbox with { Current = notice });
                    PumpUntil(() => body.Text.Length > 0 && Math.Abs(readerScroll.VerticalOffset - readingOffset) < 2,
                        "verified retry failed to restore the long article position");
                }
                Checks.Add("Inline retry hides stale body and progress, verifies the same notice once and restores its scroll offset");
                Assert(readerScroll.VerticalOffset > 0 && back.TranslatePoint(new(back.ActualWidth / 2, back.ActualHeight / 2), main) == backPosition,
                    "long notice scrolled away the fixed return action");
                Click(main, "NotificationReaderBack");
                PumpUntil(() => NoticeRow(main, 7).IsKeyboardFocused, "return did not focus the original notice row");
                Assert(listPane.IsVisible && !readerPane.IsVisible && listScroll.VerticalOffset > 0 &&
                    ((TextBlock)main.FindName("NotificationPageRange")).Text == "第 11–20 条，共 23 条" && study.IsVisible,
                    "return lost page, list position or the active classroom display");
                Assert(State(7) == "已查看" && !progress.IsVisible && body.Children.Count == 0, "back retained the reading view or forgot session history");
                Snapshot(main, "notification-return-840-600.png");
                Assert(Label(7).Contains(notice.Source) && Label(6).EndsWith("本页第 7 条"), "verified metadata leaked to an unopened row");
                using (var other = new NoticeExchange(pipe, deadline.Token))
                {
                    NoticeRow(main, 6).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    other.Expect(ForNotice(earlier));
                    other.Reply(inbox with { Current = earlier });
                    PumpUntil(() => body.Text == earlier.Content, "duplicate title did not open the selected publication");
                    Click(main, "NotificationReaderBack");
                    main.UpdateLayout();
                    Assert(Label(6).Contains(earlier.Source) && Label(6).Contains(earlier.PublishAt.ToLocalTime().ToString("yyyy-MM-dd")) &&
                        Label(7).Contains(notice.Source) && unopened.Text == "本页 7 条未查看", "verified metadata or read counts crossed publications");
                    Snapshot(main, "notification-same-title.png");
                }
                Checks.Add("Two matching notice titles use page positions before reading and independent verified dates and sources after reading.");
                var revised = rows.ToArray();
                revised[7] = revised[7] with { Revision = notice.Revision + 1 };
                ApplyNoticePage(main, inbox with { Items = revised });
                Assert(State(7) == "未查看" && !Label(7).Contains(notice.Source), "a revision reused the earlier version's read marker");
                ApplyNoticePage(main, inbox);
                Assert(State(7) == "已查看", "returning to the same revision lost its read marker");
                Checks.Add("Session-only list state tracks verified versions, preserves literal paragraphs and clears scroll progress on return");
                Checks.Add($"Real main-window inbox at 1040x{FixtureWideHeight} and 840x600: verified long body, unchanged study presentation and no receipt commands; narrow return restores the page and original row");

                using (var history = new NoticeExchange(pipe, deadline.Token))
                {
                    NoticeRow(main, 0).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    history.Expect(ForNotice(closed)); history.Reply(inbox with { Current = closed });
                    PumpUntil(() => body.Text == closed.Content, "already closed notice did not use inline reading");
                    main.UpdateLayout();
                    Assert(!progress.IsVisible, "short notice retained progress from a long notice");
                    Assert(meta.Text.Contains("已手动关闭") && study.IsVisible && VisibleNotices() == 0,
                        "reopening history changed its delivery state or reopened a classroom popup");
                    Click(main, "NotificationReaderBack"); main.UpdateLayout();
                }

                using (var again = new NoticeExchange(pipe, deadline.Token))
                {
                    NoticeRow(main, 7).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    again.Expect(ForNotice(notice)); again.Reply(inbox with { Current = notice });
                    PumpUntil(() => body.Text.Length > 0, "notification did not reopen");
                }
                ApplyNoticePage(main, inbox with { Connection = "STALE", CanPresent = false });
                ApplyNoticePage(main, inbox with { Items = revised });
                Assert(!retry.IsVisible && body.Text.Length == 0 && status.Text.Contains("已有新版本"), "revised item retained retry");
                Click(main, "NotificationReaderBack"); main.UpdateLayout();
                ApplyNoticePage(main, inbox);
                using (var reopen = new NoticeExchange(pipe, deadline.Token))
                {
                    NoticeRow(main, 7).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    reopen.Expect(ForNotice(notice)); reopen.Reply(inbox with { Current = notice });
                    PumpUntil(() => body.Text.Length > 0, "original item did not reopen");
                }
                using (var recheck = new NoticeExchange(pipe, deadline.Token))
                {
                    ApplyNoticePage(main, inbox);
                    recheck.Expect(ForNotice(notice));
                    recheck.Reply(inbox with { Current = null });
                    PumpUntil(() => body.Text.Length == 0 && status.Text.Contains("未找到这个版本"), "withdrawn body stayed visible after exact recheck");
                }
                Assert(!progress.IsVisible && body.Children.Count == 0, "withdrawal retained long notice progress or paragraphs");
                Assert(back.IsVisible && title.Text.Length == 0 && meta.Text.Length == 0 && study.IsVisible &&
                    !NoticeField<bool>(main, "_notificationOpening") && VisibleNotices() == 0,
                    "withdrawal leaked old fields, obscured back, or promoted manual reading to classroom delivery");
                Snapshot(main, "notification-withdrawn-840-600.png");
                Click(main, "NotificationReaderBack"); main.UpdateLayout();
                using (var old = new NoticeExchange(pipe, deadline.Token))
                {
                    NoticeRow(main, 7).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    old.Expect(ForNotice(notice));
                    var other = new NpepNoticeSummary(notice.PublicationId, notice.Revision, "另一学校的同号通知", "MINOR", false, false);
                    ApplyNoticePage(main, inbox with { Scope = new string('b', 64), Items = [other], Total = 11, NextOffset = null });
                    try { old.Reply(inbox with { Current = notice }); }
                    catch (IOException) { /* old read is cancelled on a school change */ }
                    PumpUntil(() => NoticeField<CancellationTokenSource>(main, "_notificationReaderRead") is null, "old school read did not clear");
                    Assert(body.Text.Length == 0 && title.Text.Length == 0 && meta.Text.Length == 0 && Label(0) == other.Title,
                        "late call exposed another school's notice or cached source");
                    Assert(status.Text == "通知列表已更新，请重新选择。", "scope change did not prompt a new selection");
                    Click(main, "NotificationReaderBack");
                    main.UpdateLayout();
                    Assert(State(0) == "未查看", "another school inherited a local read marker");
                    Assert((NoticeRow(main, 0).Tag as NpepNoticeSummary) == other, "return did not show the new scoped list");
                }
                using (var disabled = new NoticeExchange(pipe, deadline.Token))
                {
                    NoticeRow(main, 0).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    disabled.Expect(ForNotice(notice) with { Scope = new string('b', 64) });
                    ApplyNoticePage(main, inbox with { Connection = "DISABLED" });
                    main.UpdateLayout();
                    Assert(listPane.IsVisible && !readerPane.IsVisible && !progress.IsVisible && unopened.Text.Length == 0 &&
                        ((TextBlock)main.FindName("NotificationInboxMessage")).Text.Contains("暂时无法接收"),
                        "disabling school connection left the compact reader in front of the inbox status");
                }
                Checks.Add("Reader invalidation cancels obsolete reads, clears title, metadata and body after withdrawal or school change, and leaves the classroom display visible");
                // Reconnect on the first page with mixed delivery types and an explicit blank line.
                main.Width = 1040; main.Height = FixtureWideHeight;
                var library = notice with
                {
                    Revision = 5, Priority = "NORMAL",
                    Content = "本周图书馆开放时间为周一至周五 12:30–13:30、16:30–17:30。请带好校园卡，到一楼服务台办理借阅和归还。\r\n\r\n" +
                        "借书\n每人可借 3 本，借期 30 天。借阅前请核对书名和随书材料，发现缺页或破损可直接交给值班老师。\n\n" +
                        "还书\n请将书签和便签取出，确认随书材料齐全。闭馆后可将图书投入门口的还书箱，次日再核对归还记录。\n\n" +
                        "续借\n如需继续阅读，请在到期前带书到服务台办理续借。已有同学预约的图书请按时归还。"
                };
                var mixed = inbox with { Total = 5, NextOffset = null, Items = [
                    new("hall", 1, "下午的年级集会改在报告厅举行", "URGENT", true, false),
                    new("lab", 2, "化学实验课前准备清单", "IMPORTANT", false, false),
                    new(library.PublicationId, library.Revision, library.Title, library.Priority, false, false),
                    new("club", 1, "社团活动室开放时间调整", "NORMAL", true, true),
                    new("art", 1, "校园摄影展作品征集", "MINOR", false, false)] };
                ApplyNoticePage(main, mixed);
                listScroll.ScrollToTop(); main.UpdateLayout();
                using (var reopened = new NoticeExchange(pipe, deadline.Token))
                {
                    NoticeRow(main, 2).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    reopened.Expect(ForNotice(library)); reopened.Reply(mixed with { Current = library });
                    PumpUntil(() => body.Text == library.Content, "reconnected notice was not readable");
                    main.UpdateLayout();
                    Assert(State(2) == "阅读中" && unopened.Text == "本页 2 条未查看" && State(0) == "待处理" && State(3) == "已关闭" &&
                        string.Join("\n", body.Children.OfType<TextBlock>().Select(line => line.Text)) == library.Content.ReplaceLineEndings("\n"),
                        "mixed page included classroom actions in the unopened count or lost a paragraph break");
                    Snapshot(main, "notification-mixed-reader.png");
                    Checks.Add("Reconnected mixed inbox counts only unopened list items and preserves CRLF, blank lines and paragraph order");
                }
                main.Close();
            });
        }
        finally { main.Close(); }
    }
}
