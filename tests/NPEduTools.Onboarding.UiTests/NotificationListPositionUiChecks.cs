using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void CheckNotificationPageStart(MainWindow main)
    {
        main.UpdateLayout();
        var scroll = main.NotificationListScroll;
        var first = RelativeBounds(NoticeRow(main, 0), scroll);
        Assert(scroll.VerticalOffset <= 1 && first.Top >= -1 && first.Bottom <= scroll.ViewportHeight + 1,
            $"first notice not fully visible: {first}, scroll={scroll.VerticalOffset}/{scroll.ViewportHeight}");
    }

    private static void RunNotificationListPositionChecks()
    {
        var main = IsolatedMainWindow("NPEduTools.Test.notice-scroll." + Guid.NewGuid().ToString("N"));
        var rows = Enumerable.Range(1, 10).Select(n => new NpepNoticeSummary(
            $"item-{n}", 1, $"第 {n} 班读书节安排", "NORMAL", false, false)).ToArray();
        var page = new NpepInboxState(NoticeScope, "ONLINE", "通知已同步。", 25, rows, NextOffset: 10);
        var added = rows[0] with { PublicationId = "new", Title = "新安排" };
        var inserted = page with { Items = [added, .. rows.Take(9)], Total = 26 };
        try
        {
            Exercise(main, _ =>
            {
                ShowNotificationSettings(main, expandPreview: false);
                var scroll = main.NotificationListScroll;
                double Top(int index) => RelativeBounds(NoticeRow(main, index), scroll).Top;
                void Settle()
                {
                    main.UpdateLayout();
                    main.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                    main.UpdateLayout();
                }
                void Apply(NpepInboxState snapshot) { ApplyNoticePage(main, snapshot); Settle(); }
                foreach (int width in new[] { 1040, 840 })
                {
                    SizeFixtureWindow(main, new Size(width, 600));
                    main.NotificationInboxMessage.Focus();
                    Apply(page);
                    scroll.ScrollToTop();
                    Settle();
                    Apply(inserted);
                    CheckNotificationPageStart(main);
                    Assert(Equals(NoticeRow(main, 0).Tag, added), "new arrival not visible at top");
                    Apply(page);
                    var next = main.NotificationNext;
                    var position = RelativeBounds(next, main);
                    Assert(Grid.GetRow(main.NotificationPager) == (width == 1040 ? 1 : 0) &&
                        next.ActualHeight >= 44 && main.NotificationPrevious.ActualHeight >= 44 &&
                        !RelativeBounds(main.NotificationPageRange, main).IntersectsWith(position),
                        "pagination did not adapt to the list width");
                    scroll.ScrollToVerticalOffset(Top(4) + 18);
                    Settle();
                    double top = Top(4);
                    Assert(Math.Abs(top + 18) <= 1 && RelativeBounds(next, main) == position, "pager moved with the list");
                    Apply(inserted);
                    Assert(Math.Abs(Top(5) - top) <= 1, $"first partial notice moved after insertion at {width}");
                    Assert(NoticeRow(main, 6).Focus(), "could not focus a visible notice");
                    Settle();
                    double focused = Top(6);
                    Apply(page with { Items = [rows[0] with { Title = new string('长', 38) }, .. rows.Skip(1)] });
                    Assert(NoticeRow(main, 5).IsKeyboardFocused && Math.Abs(Top(5) - focused) <= 1,
                        $"focused notice moved after variable-height reorder at {width}");
                    Apply(page with { Items = [.. rows.Take(5), rows[5] with { Revision = 2 }, .. rows.Skip(6)] });
                    Assert(main.NotificationInboxMessage.IsKeyboardFocused, "a revised notice inherited another version's focus");
                    scroll.ScrollToBottom();
                    Settle();
                    Assert(Top(9) >= 0 && Top(9) + NoticeRow(main, 9).ActualHeight <= scroll.ViewportHeight + 1 &&
                        RelativeBounds(next, main) == position, "last notice or pager inaccessible");
                    Snapshot(main, $"inbox-fixed-pager-{width}.png");
                    Click(main, "NotificationNext");
                    Apply(page with { NextOffset = 20 });
                    CheckNotificationPageStart(main);
                    Click(main, "NotificationPrevious");
                    Apply(page);
                    CheckNotificationPageStart(main);
                    Checks.Add($"Inbox {width}×600: fixed pager, visible first and last rows, live top, partial row and keyboard anchors, revised focus and page reset.");
                }
                Assert(main.NotificationNext.Focus(), "could not focus Next before school change");
                Click(main, "NotificationNext");
                Apply(page with { Scope = new string('d', 64), NextOffset = 20 });
                Assert(main.NotificationInboxMessage.IsKeyboardFocused, "another school inherited a paging direction");
                CheckNotificationPageStart(main);
                Checks.Add("A new school cannot inherit the pending keyboard page direction.");
                main.Close();
            });
        }
        finally { main.Close(); }
    }
}
