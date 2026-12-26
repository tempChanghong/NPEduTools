using System.Windows;
using System.Windows.Input;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunNotificationRecoveryChecks()
    {
        string pipe = "NPEduTools.Test.notice-recovery." + Guid.NewGuid().ToString("N");
        var main = IsolatedMainWindow(pipe);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var now = DateTimeOffset.UtcNow;
        var notice = new NpepNotice("library", 4, "借阅安排", "周五下午开放。", "MINOR", now, now.AddHours(2), "图书馆", false);
        var row = new NpepNoticeSummary(notice.PublicationId, notice.Revision, notice.Title, notice.Priority, false, false);
        var other = row with { PublicationId = "other", Revision = 9 };
        var page = new NpepInboxState(NoticeScope, "ONLINE", "通知已同步。", 11,
            [row, other, .. Enumerable.Range(2, 8).Select(i => other with { PublicationId = $"other-{i}" })],
            NextOffset: 10, CanPresent: true);
        var stale = page with { Connection = "STALE", CanPresent = false };
        var get = new NpepNotificationCommand("get", NoticeScope, notice.PublicationId, notice.Revision);
        NoticeExchange Listen() => new(pipe, timeout.Token);
        try
        {
            Exercise(main, _ =>
            {
                SizeFixtureWindow(main, new Size(840, 600));
                ShowNotificationSettings(main, expandPreview: false);
                main.Activate();
                PumpUntil(() => main.IsActive, "keyboard fixture not active");
                main.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() => { }));
                var status = main.NotificationReaderStatus;
                var back = main.NotificationReaderBack;
                var retry = main.NotificationReaderRetry;
                bool Hidden() => main.NotificationReaderBody.Text.Length == 0 && main.NotificationReaderMeta.Text.Length == 0 &&
                    main.NotificationReaderTitle.Text.Length == 0 && !main.NotificationProgress.IsVisible;
                void Apply(NpepInboxState snapshot) { ApplyNoticePage(main, snapshot); main.UpdateLayout(); }
                void Open(NoticeExchange exchange)
                {
                    var button = NoticeRow(main, 0);
                    Assert(button.Focus(), "could not focus the selected row");
                    SendNoticeKey(button, Key.Enter);
                    exchange.Expect(get);
                    Assert(status.IsKeyboardFocused && Hidden() && back.IsVisible,
                        $"initial check at {main.ActualWidth}: focus={Keyboard.FocusedElement}, back={back.IsVisible}, hidden={Hidden()}");
                }
                Apply(page);
                using (var first = Listen())
                {
                    Open(first);
                    first.Reply(page with { Current = notice });
                    PumpUntil(() => main.NotificationReaderTitle.IsKeyboardFocused, "verified title did not receive focus");
                }
                Apply(stale);
                Assert(Hidden() && retry.IsKeyboardFocused && status.Text.Contains("无法在线核对"), "offline state leaked data or lost retry");
                Apply(page);
                Assert(Hidden() && retry.IsKeyboardFocused && status.Text == "列表已同步，重试可重新核对正文。" &&
                    NoticeField<CancellationTokenSource>(main, "_notificationReaderRead") is null, "poll silently retried a paused notice");
                Snapshot(main, "reader-ready-to-retry.png");
                using (var failed = Listen())
                {
                    SendNoticeKey(retry, Key.Enter);
                    failed.Expect(get);
                    failed.Reply(page, "Failed");
                    PumpUntil(() => retry.IsKeyboardFocused, "failed get did not focus retry");
                }
                string failure = status.Text;
                Apply(page); Apply(page);
                Assert(Hidden() && status.Text == failure && failure.Contains("无法在线核对正文") && retry.IsKeyboardFocused,
                    "a successful list poll overwrote a single-notice failure");
                Snapshot(main, "reader-single-failure.png");
                Checks.Add("Compact keyboard reader follows status, verified title and retry. List recovery does not reveal the body or clear a failed get.");

                using (var success = Listen())
                {
                    SendNoticeKey(retry, Key.Enter);
                    success.Expect(get);
                    Assert(back.Focus(), "could not move to Back before the response");
                    success.Reply(page with { Current = notice });
                    PumpUntil(() => main.NotificationReaderBody.Text == notice.Content, "explicit retry failed");
                }
                Assert(back.IsKeyboardFocused, "verified title stole focus from Back");
                Apply(stale); Apply(page);
                Assert(back.IsKeyboardFocused && Hidden(), "recovery stole focus from Back");
                var shifted = page with { Items = [other with { PublicationId = "new" }, .. page.Items.Skip(1)] };
                Apply(shifted);
                Assert(back.IsKeyboardFocused && !retry.IsVisible && Hidden() && status.Text == "列表已更新，这条通知不在当前页。" &&
                    NoticeField<int>(main, "_inboxOffset") == 0, "same title with another ID was mistaken for an update or opened");
                Snapshot(main, "reader-outside-page.png");
                SendNoticeKey(back, Key.Enter);
                PumpUntil(() => main.NotificationInboxMessage.IsKeyboardFocused, "Back focused an unrelated row");
                Click(main, "NotificationNext");
                Apply(page with { Items = [row], NextOffset = null });
                using (var next = Listen())
                {
                    Open(next);
                    next.Reply(page with { Current = notice });
                    PumpUntil(() => main.NotificationReaderBody.Text == notice.Content, "same revision could not be opened on the next page");
                }
                Assert(VisibleNotices() == 0 && NoticeField<int>(main, "_inboxOffset") == 10, "reading navigated or opened a popup");
                Checks.Add("Back keeps intentional focus. A different publication with the same title is not a revision; the original reopens only after manual paging and exact verification.");
                Apply(stale with { Items = [other], NextOffset = null });
                Assert(Hidden() && !retry.IsVisible && status.Text.Contains("等待"), "stale cache was used to infer a move");
                Apply(page with { Items = [row], NextOffset = null });
                Assert(Hidden() && retry.IsKeyboardFocused && status.Text.Contains("列表已同步"), "restored selection did not offer retry");
                Apply(page with { Items = [row with { PopupEnabled = true }], NextOffset = null });
                Assert(Hidden() && !retry.IsVisible && VisibleNotices() == 0, "reader promoted a pending popup into an inline retry");
                Checks.Add("A missing cached row waits for an online list. A pending classroom popup never inherits a manual retry.");
                main.Close();
            });
        }
        finally { main.Close(); }
    }
}
