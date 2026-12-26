using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunNotificationReadingPositionChecks()
    {
        string pipe = "NPEduTools.Test.notice-position." + Guid.NewGuid().ToString("N");
        var main = IsolatedMainWindow(pipe);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var now = DateTimeOffset.UtcNow;
        string Paragraph(int n) => $"第 {n:00} 组　请同学们按班级名单顺序到图书馆服务台办理借阅与归还，核对书籍和随书材料。借阅结束后由班长清点人数并带队回到教室。";
        var original = new NpepNotice("library", 1, "借阅安排",
            string.Join("\r\n", Enumerable.Range(1, 50).Select(n => n == 18 ? "" : Paragraph(n))),
            "MINOR", now, now.AddHours(2), "图书馆", false);
        var longBlock = original with { PublicationId = "single", Content = string.Concat(Enumerable.Range(1, 90).Select(Paragraph)) };
        var merged = original with { PublicationId = "merged", Content = new string('\n', 128) +
            string.Join("\n", Enumerable.Range(1, 35).Select(Paragraph)) + "\n" +
            string.Join("\n", Enumerable.Range(36, 80).Select(n => $"第 {n} 组")) };
        var notices = new[] { original, longBlock, merged };
        var page = new NpepInboxState(NoticeScope, "ONLINE", "通知已同步。", notices.Length,
            notices.Select(n => new NpepNoticeSummary(n.PublicationId, n.Revision, n.Title, n.Priority, false, false)).ToArray(),
            CanPresent: true);
        try
        {
            Exercise(main, _ =>
            {
                SizeFixtureWindow(main, new Size(1040, 600));
                ShowNotificationSettings(main, expandPreview: false);
                ApplyNoticePage(main, page);
                var scroll = main.NotificationReaderScroll;
                var body = main.NotificationReaderBody;
                TextBlock Block(int i) => (TextBlock)body.Children[i];
                double Top(int i) => Block(i).TranslatePoint(new Point(), scroll).Y - scroll.Padding.Top;
                void Settle()
                {
                    main.UpdateLayout();
                    main.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                    main.UpdateLayout();
                }
                void Resize(int width) { main.Width = width; Settle(); }
                void Read(int i, bool retry = false)
                {
                    var notice = notices[i];
                    using var exchange = new NoticeExchange(pipe, timeout.Token);
                    if (retry) Click(main, "NotificationReaderRetry");
                    else NoticeRow(main, i).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    exchange.Expect(new("get", NoticeScope, notice.PublicationId, notice.Revision));
                    exchange.Reply(page with { Current = notice });
                    PumpUntil(() => body.Text == notice.Content && NoticeField<CancellationTokenSource>(main, "_notificationReaderRead") is null,
                        "requested version did not finish verification");
                    Settle();
                }
                void MoveTo(int i, double within = 0)
                {
                    scroll.ScrollToVerticalOffset(scroll.VerticalOffset + Top(i) + within - 5);
                    Settle();
                }
                void ExpectParagraph(int i, string scenario) =>
                    Assert(Block(i).Text == Paragraph(i + 1) && Math.Abs(Top(i) - 5) < 2,
                        $"{scenario}: paragraph {i + 1} at {Top(i)} instead of 5");
                void Offline()
                {
                    ApplyNoticePage(main, page with { Connection = "STALE", CanPresent = false });
                    Settle();
                    ApplyNoticePage(main, page);
                    Assert(body.Children.Count == 0 && main.NotificationReaderMeta.Text.Length == 0 &&
                        main.NotificationReaderRetry.IsVisible, "unverified reading position retained content");
                }
                Read(0);
                MoveTo(19);
                Resize(840); ExpectParagraph(19, "one column");
                Resize(1040); ExpectParagraph(19, "two columns");
                Click(main, "WorkspaceFoldNavigation"); Settle(); ExpectParagraph(19, "fold navigation");
                Click(main, "WorkspaceFoldNavigation"); Settle(); ExpectParagraph(19, "expand navigation");
                foreach (int width in new[] { 840, 1010, 880, 1060, 840, 1040 }) { main.Width = width; main.UpdateLayout(); }
                Settle(); ExpectParagraph(19, "rapid reflow");
                Read(0); ExpectParagraph(19, "same notice");
                Offline(); Read(0, retry: true); ExpectParagraph(19, "same-width retry");
                Offline(); Resize(840); Read(0, retry: true); ExpectParagraph(19, "cross-width retry");
                Snapshot(main, "reader-position-retry.png");
                MoveTo(27); Resize(1040); ExpectParagraph(27, "new scroll after restoration");
                Checks.Add("Paragraphs survive layout changes, sidebar toggles, fast resizing, reselect and same/cross-width verified retry. A subsequent scroll wins.");

                scroll.ScrollToEnd(); Settle(); Resize(840);
                Assert(Math.Abs(scroll.ScrollableHeight - scroll.VerticalOffset) < 1 && main.NotificationProgress.Text.EndsWith("100%"),
                    "reader did not stay at the end");
                Click(main, "NotificationReaderBack"); Settle(); Read(0);
                Assert(scroll.VerticalOffset < 1, "explicit close retained the previous position");
                Resize(1040); MoveTo(19);
                Checks.Add("End stays at 100% after reflow; explicit close and reopen starts over.");

                foreach (int i in new[] { 1, 2 })
                {
                    Read(i);
                    Assert(scroll.VerticalOffset < 1, "another publication inherited the previous position");
                    int block = i == 1 ? 0 : 128;
                    Assert(body.Children.Count == block + 1, "unexpected grouping of lines");
                    var text = Block(block);
                    string marker = i == 1 ? "第 45 组" : "第 63 组";
                    double MarkerY()
                    {
                        var start = text.ContentStart.GetNextInsertionPosition(LogicalDirection.Forward)!;
                        var pointer = start.GetPositionAtOffset(text.Text.IndexOf(marker, StringComparison.Ordinal))!;
                        return pointer.GetCharacterRect(LogicalDirection.Forward).Top;
                    }
                    MoveTo(block, MarkerY());
                    Resize(840);
                    double y = Top(block) + MarkerY();
                    Assert(y >= -1 && y + text.FontSize < scroll.ViewportHeight, $"{marker} left viewport after reflow: y={y}");
                    Snapshot(main, $"reader-position-block-{block}.png");
                    Offline(); Resize(1040); Read(i, retry: true);
                    text = Block(block);
                    y = Top(block) + MarkerY();
                    Assert(y >= -1 && y + text.FontSize < scroll.ViewportHeight, $"{marker} left viewport after retry: y={y}");
                    Checks.Add($"Original text {marker} remains visible in block {block} after reflow.");
                }
                main.Close();
            });
        }
        finally { main.Close(); }
    }
}
