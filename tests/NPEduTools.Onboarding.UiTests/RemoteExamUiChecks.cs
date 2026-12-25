using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    // Real WPF templates and handlers; no production Host or actual switch.
    private static void RunRemoteExamChecks()
    {
        RunRemoteExamRecoveryChecks();
        RunRemoteExamReadingChecks();
        var view = new RemoteExamHistoryView();
        Guid id = Guid.NewGuid();
        var history = new[]
        {
            new RemoteExamHistory(id, "PARTIAL", "SetStartup", "STARTUP_NOT_READY", DateTimeOffset.Now, null),
            new RemoteExamHistory(Guid.NewGuid(), "SUCCEEDED", "Verify", null, DateTimeOffset.Now, null, "Daily")
        };
        view.ShowHistory(history);
        var fixture = new Window
        {
            Title = "考试记录展示 · 隔离界面测试", Width = 680, Height = 720,
            Background = Brushes.White,
            Content = new ScrollViewer { Content = view, Padding = new Thickness(20), VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        Exercise(fixture, window =>
        {
            window.UpdateLayout();
            var items = (ItemsControl)view.FindName("HistoryItems");
            Assert(items.Items.Count == 2, "history rows missing");
            var blocks = Descendants<TextBlock>(view).Where(x => x.IsVisible).Select(x => x.Text).ToArray();
            Assert(blocks.Any(x => x.Contains("切换未完成")), "partial title not rendered");
            Assert(blocks.Any(x => x.Contains("登录自启动设置尚未得到确认")), "reason not rendered");
            Assert(blocks.Any(x => x.Contains("返回日常") && x.Contains("切换成功")), "daily receipt not rendered");
            var expanders = Descendants<Expander>(view).ToArray();
            Assert(expanders.Length == 2 && expanders.All(x => !x.IsExpanded), "technical details open by default");
            Assert(!Descendants<TextBox>(view).Any(x => x.IsVisible), "raw detail visible without expanding");
            Snapshot(window, "exam-history.png");
            expanders[0].IsExpanded = true; window.UpdateLayout();
            var details = Descendants<TextBox>(expanders[0]).Single();
            Assert(details.IsReadOnly && details.IsVisible, "technical details not visible/read-only");
            Assert(details.Text.Contains(id.ToString()) && details.Text.Contains("STARTUP_NOT_READY"), "copyable detail binding missing");
            details.Select(0, 4);
            view.ShowHistory(history.Select(entry => entry with { }).ToArray());
            window.UpdateLayout();
            Assert(details.IsVisible && expanders[0].IsExpanded && details.SelectionLength == 4,
                "an unchanged status poll discarded expanded exam history or the teacher's selection");
            Checks.Add("An identical history poll keeps copyable details expanded and text selected.");
            Snapshot(window, "exam-history-details.png");
            Checks.Add("Real history template renders partial cause and historical daily success; technical details are collapsed and copyable");

            view.ShowHistory([history[0] with { LocallyEndedAt = DateTimeOffset.Now }]); window.UpdateLayout();
            Assert(Descendants<TextBlock>(view).Any(x => x.IsVisible && x.Text.Contains("本机已解除该次远程录课暂停")), "locally ended evidence not rendered");
            Assert(Descendants<TextBlock>(view).Any(x => x.IsVisible && x.Text.Contains("切换未完成")), "local end overwrote original failure");
            view.ShowHistory([]); window.UpdateLayout();
            Assert(items.Items.Count == 0, "old rows survived empty refresh");
            Assert(((TextBlock)view.FindName("EmptyHistory")).IsVisible, "empty state missing");
            view.ShowHistory(null); window.UpdateLayout();
            Assert(((TextBlock)view.FindName("EmptyHistory")).Text.Contains("无法确认"), "unavailable history presented as no history");
            Checks.Add("Local pause clearance retains failure; empty/unavailable refresh removes stale rows and distinguishes unknown history");
            window.Close();
        });
    }

    private static void RunRemoteExamReadingChecks()
    {
        var view = new RemoteExamHistoryView();
        var scroll = new ScrollViewer { Content = view, Padding = new Thickness(12), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var now = DateTimeOffset.Now;
        RemoteExamHistory Entry(int minutes) => new(Guid.NewGuid(), "RUNNING", "Check", null, now.AddMinutes(minutes), null);
        var rows = Enumerable.Range(1, 7).Select(i => Entry(-i)).ToArray();
        var reading = rows[2];
        view.ShowHistory(rows);
        Exercise(new Window { Width = 390, Height = 420, Content = scroll, Background = Brushes.White }, window =>
        {
            void Settle()
            {
                window.UpdateLayout();
                var idle = window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                PumpUntil(() => idle.Task.IsCompleted, "history layout stalled");
                window.UpdateLayout();
            }
            void Poll(RemoteExamHistory[]? entries)
            {
                view.ShowHistory(entries);
                Settle();
            }
            Settle();
            var open = Descendants<Expander>(view).ElementAt(2);
            open.IsExpanded = true;
            Settle();
            var box = (TextBox)open.Content;
            Assert(box.IsVisible, "reading fixture did not expand the history details");
            box.Focus();
            box.Select(5, 12);
            string selected = box.SelectedText;
            double Top() => box.TranslatePoint(new Point(), scroll).Y;
            Settle();
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + Top() - 130);
            Settle();
            double start = Top();
            void Check(string step)
            {
                Assert(open.IsExpanded && box.IsVisible && box.IsKeyboardFocused && box.SelectedText == selected &&
                    box.SelectionStart == 5 && box.SelectionLength == 12 && Math.Abs(Top() - start) <= 1,
                    $"{step}: expanded={open.IsExpanded}, visible={box.IsVisible}, focus={box.IsKeyboardFocused}, selection={box.SelectionStart}+{box.SelectionLength}, top={Top()} vs {start}");
            }
            Check("before updates");
            Snapshot(window, "history-reading.png");
            Poll(rows.Select(x => x with { }).ToArray());
            Check("identical");
            rows = [Entry(0), .. rows];
            Poll(rows);
            Check("insert");
            Snapshot(window, "history-insert.png");
            rows[0] = rows[0] with { Outcome = "SUCCEEDED" };
            Poll(rows);
            Check("other result");
            rows[0] = rows[0] with { UpdatedAt = now.AddSeconds(1) };
            Poll(rows);
            Check("other time");
            rows[3] = reading = reading with { UpdatedAt = now.AddSeconds(2), LocallyEndedAt = now };
            Poll(rows);
            Check("same details");
            (rows[3], rows[1]) = (rows[1], rows[3]);
            Poll(rows);
            Check("move");
            Assert(Descendants<Expander>(view).ElementAt(1) == open, "the selected operation did not move to its new index");
            Checks.Add($"390 DIP: insert, reordered rows, state and time updates retain the same focused text box and 12 selected characters at y={start:F1} ±1 DIP.");

            rows[1] = reading = reading with { Outcome = "PARTIAL", Reason = "STARTUP_NOT_READY" };
            Poll(rows);
            Assert(open.IsExpanded && box.IsKeyboardFocused && box.Text.Contains("STARTUP_NOT_READY") &&
                box.SelectionLength == 0 && Math.Abs(Top() - start) <= 1, "changed details reused a selection or lost the reading position");
            Snapshot(window, "history-changed.png");
            var other = Descendants<Expander>(view).ElementAt(4);
            other.IsExpanded = true;
            Settle();
            var otherBox = (TextBox)other.Content;
            double OtherTop() => otherBox.TranslatePoint(new Point(), scroll).Y;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + OtherTop() - 150);
            Settle();
            double visibleTop = OtherTop();
            Assert(box.IsKeyboardFocused && Top() < -box.ActualHeight && Math.Abs(visibleTop - 150) <= 1,
                "fixture did not scroll away from the focused details");
            rows[0] = rows[0] with { Outcome = "PARTIAL", Reason = "STARTUP_NOT_READY" };
            Poll(rows);
            Assert(box.IsKeyboardFocused && Top() < -box.ActualHeight && other.IsExpanded && Math.Abs(OtherTop() - visibleTop) <= 1,
                "refresh pulled the reader back to a focused off-screen row");
            other.IsExpanded = false;
            Checks.Add("With two open receipts, scrolling away from the focused one keeps the other visible receipt anchored.");
            open.IsExpanded = false;
            rows[0] = Entry(1);
            Poll(rows);
            Assert(!open.IsExpanded && !box.IsVisible, "poll undid an explicit collapse");
            open.IsExpanded = true;
            Settle();
            box.Focus();
            box.Select(5, 12);
            rows = [.. rows.Where(row => row != reading), reading];
            Poll(rows);
            Assert(open.IsExpanded && box.SelectionLength == 12, "moving the oldest retained row lost its selection");
            Poll([Entry(2), .. rows[..7]]);
            Assert(!box.IsVisible && !box.IsKeyboardFocused && view.HistoryItems.Items.Count == 8 &&
                Descendants<Expander>(view).All(x => !x.IsExpanded), "ninth receipt retained or transferred evicted details");
            Poll(rows);
            Assert(Descendants<Expander>(view).All(x => !x.IsExpanded), "evicted row reopened on return");
            Poll([reading, reading]);
            Assert(view.HistoryItems.Items.Count == 0 && view.EmptyHistory.Text.Contains("无法确认"), "duplicate IDs reused another receipt");
            Checks.Add("Changed raw evidence clears selection, manual collapse sticks, eviction removes details and ambiguous identities fail closed.");
            window.Close();
        });
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
