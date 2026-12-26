using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunWorkspaceNavigationPositionChecks()
    {
        string pipe = "NPEduTools.Test.navigation-position." + Guid.NewGuid().ToString("N");
        var main = IsolatedMainWindow(pipe);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var now = DateTimeOffset.UtcNow;
        var notice = new NpepNotice("nav", 1, "图书借阅安排",
            string.Join("\n", Enumerable.Range(1, 50).Select(i => $"第 {i} 组，请按照班级顺序到达图书馆。")),
            "MINOR", now, now.AddHours(2), "图书馆", false);
        var page = new NpepInboxState(NoticeScope, "ONLINE", "通知已同步。", 1,
            [new(notice.PublicationId, notice.Revision, notice.Title, notice.Priority, false, false)], CanPresent: true);
        try
        {
            Exercise(main, _ =>
            {
                var scroll = main.WorkspaceNavigationScroll;
                var school = main.NpepSettingsTab;
                var footer = main.WorkspaceNavigationFooter;
                var reader = main.NotificationReaderScroll;
                void Settle()
                {
                    main.UpdateLayout();
                    main.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                    main.UpdateLayout();
                }
                void CheckCurrent(Button item)
                {
                    Settle();
                    Assert(Equals(item.Tag, "active") && FullyIn(item, scroll),
                        $"{item.Name} is cut off at {main.ActualWidth}×{main.ActualHeight}, offset {scroll.VerticalOffset}");
                    foreach (double y in new[] { 3, item.ActualHeight / 2, item.ActualHeight - 3 })
                    {
                        var point = item.TranslatePoint(new Point(item.ActualWidth / 2, y), main);
                        var hit = main.InputHitTest(point) as DependencyObject;
                        Assert(hit is not null && (item == hit || item.IsAncestorOf(hit)), $"{item.Name} blocked at {y}");
                    }
                    Assert(item.TranslatePoint(new Point(0, item.ActualHeight), footer).Y <= 1,
                        "navigation overlaps the fixed footer");
                }
                void CheckSchool(int width, int height)
                {
                    SizeFixtureWindow(main, new Size(width, height));
                    CheckCurrent(school);
                    double bottom = school.TranslatePoint(new Point(0, school.ActualHeight), main.WorkspaceNavigationItems).Y;
                    Assert(Math.Abs(scroll.VerticalOffset - Math.Max(0, bottom - scroll.ViewportHeight)) < 1,
                        "revealing the school entry scrolled farther than necessary");
                    Assert(main.NotificationInboxMessage.IsKeyboardFocused, "navigation stole focus from the inbox");
                }
                SizeFixtureWindow(main, new Size(1040, 600));
                main.Activate();
                main.HomeNotifications.BringIntoView();
                Settle();
                Assert(main.HomeNotifications.Focus(), "home notification shortcut not focusable");
                KeyPress(main.HomeNotifications, Key.Enter);
                PumpUntil(() => main.NotificationWorkspace.IsVisible, "Enter did not open the inbox");
                ApplyNoticePage(main, page);
                CheckSchool(1040, 600);
                CheckSchool(1040, 540);
                CheckSchool(840, 600);
                CheckSchool(1100, 700);
                CheckSchool(1040, 600);
                Checks.Add("Keyboard home shortcut reveals the whole school entry at all four review sizes with minimum scrolling, usable hit targets and inbox focus.");

                double fixedY = footer.TranslatePoint(new Point(), main).Y;
                scroll.ScrollToTop(); Settle();
                Assert(!FullyIn(school, scroll), "manual scroll fixture never displaced the current item");
                ApplyNoticePage(main, page); ApplyNoticePage(main, page);
                typeof(NPEduTools.App.MainWindow).GetMethod("UpdateSettingsNavigation", NoticeMembers)!.Invoke(main, null);
                Settle();
                Assert(scroll.VerticalOffset == 0 && Math.Abs(footer.TranslatePoint(new Point(), main).Y - fixedY) < 1,
                    "polling pulled back manual navigation or moved the footer");
                Click(main, "WorkspaceFoldNavigation"); CheckCurrent(school);
                Click(main, "WorkspaceFoldNavigation"); CheckCurrent(school);
                using (var exchange = new NoticeExchange(pipe, timeout.Token))
                {
                    var row = NoticeRow(main, 0);
                    Assert(row.Focus(), "notice row not focusable");
                    KeyPress(row, Key.Enter);
                    exchange.Expect(new("get", NoticeScope, notice.PublicationId, notice.Revision));
                    exchange.Reply(page with { Current = notice });
                    PumpUntil(() => main.NotificationReaderBody.Text == notice.Content, "body not verified");
                }
                Settle();
                Assert(reader.Focus(), "reader could not take focus");
                reader.ScrollToVerticalOffset(410); Settle();
                double offset = reader.VerticalOffset;
                main.Height = 540; CheckCurrent(school);
                Assert(reader.IsKeyboardFocused && offset > 0 && Math.Abs(reader.VerticalOffset - offset) < 1,
                    "revealing navigation moved the reader or stole keyboard focus");
                Checks.Add("Manual scrolling survives list refresh. Folding the navigation and reducing window height keeps the footer separate and the current passage focused.");

                Click(main, "NotificationWorkspaceBack");
                CheckCurrent(main.HomeNav);
                Assert(main.HomeNotifications.IsKeyboardFocused && main.HomePage.IsVisible,
                    "return lost the home notification entry");
                Click(main, "HomeNotifications"); CheckCurrent(school);
                KeyPress(main.NotificationInboxMessage, Key.Escape);
                CheckCurrent(main.HomeNav);
                Assert(main.HomeNotifications.IsKeyboardFocused, "Escape lost the home notification entry");
                Click(main, "AboutNav"); CheckCurrent(main.AboutNav);
                Click(main, "HomeNav"); CheckCurrent(main.HomeNav);
                ShowNotificationSettings(main, expandPreview: false); CheckCurrent(school);
                Click(main, "NotificationWorkspaceBack");
                scroll.ScrollToTop(); Settle();
                Click(main, "NotificationWorkspaceEntry"); CheckCurrent(school);
                Checks.Add("Home, About and school settings reveal the selected route both ways, including reopening the inbox inside the already selected school section.");
                main.Close();
            });
        }
        finally { main.Close(); }
    }
}
