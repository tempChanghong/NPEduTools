using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunRecordingHistoryReadingChecks()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.recording-reading." + Guid.NewGuid().ToString("N");
        var main = IsolatedMainWindow(pipe);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(main.Dispatcher));
        try
        {
            typeof(MainWindow).GetMethod("InitializeRecording", flags)!.Invoke(main, null);
            var client = (RecordingClient)typeof(MainWindow).GetField("_recording", flags)!.GetValue(main)!;
            client.Detach();
            main.Show();
            main.Activate();
            Click(main, "RecordingNav");
            Click(main, "RecordingRecordsTab");
            SizeFixtureWindow(main, new Size(840, 600));
            var plan = (AutoRecordingWindow)typeof(MainWindow).GetField("_autoRecordingWindow", flags)!.GetValue(main)!;
            var opened = new List<string>();
            plan.OpenRecordingPath = opened.Add;
            var list = plan.RealEvents;
            var at = new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);
            var profile = Guid.NewGuid();
            RecordingExecution Lesson(int i) => new(Guid.NewGuid().ToString("N"), profile, DateOnly.FromDateTime(at.Date),
                false, at.AddMinutes(30 * i), at.AddMinutes(30 * i + 20), "数学", Guid.NewGuid(), "Recorded",
                "录制完成", Path.Combine(_output, $"lesson-{i}.mp4"));
            void Settle()
            {
                main.UpdateLayout();
                main.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                main.UpdateLayout();
            }
            void Poll(RecordingExecution[] recent)
            {
                typeof(RecordingClient).GetMethod("Apply", flags)!.Invoke(client, [new HostResponse(
                    Protocol.Version, Guid.NewGuid(), "Succeeded", null, "隔离", Recording: new("Idle", "准备录制"),
                    Automatic: new(false, Guid.Empty, "自动录课未开启", null, [.. recent], NextState: "Disabled"))]);
                Settle();
            }
            var lessons = Enumerable.Range(1, 12).Select(Lesson).ToArray();
            Poll(lessons);
            var scroll = FlowElements<ScrollViewer>(list).First();
            ListBoxItem Row(int index) => (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
            Button Open(int index) => FlowElements<Button>(Row(index)).Single(b => b.IsVisible && Equals(b.Content, "打开原视频"));
            double Top(FrameworkElement element) => element.TranslatePoint(new Point(), scroll).Y;
            void Place(FrameworkElement element, double y)
            {
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + Top(element) - y);
                Settle();
            }
            list.SelectedIndex = 7;
            var original = list.SelectedItem;
            var button = Open(7);
            button.Focus();
            Settle();
            Place(button, 120);
            double start = Top(button);
            void CheckButton(int index) => Assert(ReferenceEquals(original, list.SelectedItem) &&
                ReferenceEquals(button, Open(index)) && button.IsKeyboardFocused && Math.Abs(Top(button) - start) <= 1 &&
                start > 0 && start + button.ActualHeight < scroll.ViewportHeight,
                $"lesson 8 lost focus, selection or position at {index}: {start} -> {Top(button)}, focus={button.IsKeyboardFocused}");
            Poll(lessons);
            CheckButton(7);
            var extra = Enumerable.Range(13, 4).Select(Lesson).ToArray();
            for (int count = 1; count <= 3; count++)
            {
                Poll([.. extra.TakeLast(count), .. lessons]);
                CheckButton(7 + count);
            }
            double before = Row(9).ActualHeight;
            lessons[6] = lessons[6] with { Reason = new string('长', 250) };
            lessons[7] = lessons[7] with { Reason = "已确认保存" };
            Poll([.. extra.Skip(1), .. lessons]);
            CheckButton(10);
            Assert(Row(9).ActualHeight > before && original.ToString()!.Contains("已确认保存"), "row height or reason did not update");
            Checks.Add($"Same-name lesson 8 retained selection and button focus at {start:F2} DIP after identical data, 1–3 insertions and taller reasons.");

            var reading = Row(3);
            Place(reading, -20);
            Poll([.. extra, .. lessons]);
            Assert(Math.Abs(Top(reading) + 20) <= 1 && Top(button) > scroll.ViewportHeight, "poll scrolled back to offscreen focus");
            plan.RecordSearch.Focus();
            scroll.ScrollToTop();
            Settle();
            Poll([Lesson(17), .. extra, .. lessons]);
            Assert(scroll.VerticalOffset == 0 && ReferenceEquals(Row(0).Content, list.Items[0]), "newest lesson left the top");
            Place(Row(8), 0);
            plan.RecordSearch.Text = "lesson-8.mp4";
            Settle();
            Assert(list.Items.Count == 1 && list.Items[0] == original && scroll.VerticalOffset == 0, "search restored an old viewport");
            plan.LocateRecovery.Tag = lessons[^1].SessionId;
            plan.LocateRecovery.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Settle();
            Assert(list.SelectedIndex == list.Items.Count - 1 && Top(Row(list.SelectedIndex)) >= 0 &&
                Top(Row(list.SelectedIndex)) < scroll.ViewportHeight, "locate failed to reveal the last lesson");
            plan.RecordFilter.SelectedIndex = 2;
            Settle();
            Assert(scroll.VerticalOffset == 0, "filter retained the old reading position");
            plan.RecordFilter.SelectedIndex = 0;
            Checks.Add("Scrolling away keeps the first partial row. Top, search, locate and filter respect explicit navigation.");

            void Space(Button target, RoutedEvent routed) => target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(target)!, Environment.TickCount, Key.Space) { RoutedEvent = routed });
            Poll(lessons);
            var held = Open(0);
            held.Focus();
            Space(held, Keyboard.PreviewKeyDownEvent);
            Assert(held.IsPressed, "no keyboard press in history");
            lessons[0] = lessons[0] with { Reason = "已核对", OutputFile = new string(lessons[0].OutputFile!.ToCharArray()) };
            Poll(lessons);
            Assert(held.IsPressed && list.Items[0].ToString()!.Contains("已核对"), "reason change failed or cancelled the same action");
            Space(held, Keyboard.PreviewKeyUpEvent);
            Assert(opened.SequenceEqual([lessons[0].OutputFile]), "reason update changed the pending action");
            opened.Clear();
            Space(held, Keyboard.PreviewKeyDownEvent);
            Assert(held.IsPressed, "missing press before a path change");
            lessons[0] = lessons[0] with { OutputFile = Path.Combine(_output, "corrected.mp4") };
            Poll(lessons);
            Space(held, Keyboard.PreviewKeyUpEvent);
            Assert(!held.IsPressed && opened.Count == 0, "changing the video reused a pending Space press");
            Space(held, Keyboard.PreviewKeyDownEvent);
            Assert(held.IsPressed, "new Space press missing");
            Poll(lessons[1..]);
            Space(Open(0), Keyboard.PreviewKeyUpEvent);
            Assert(!held.IsPressed && opened.Count == 0, "removed lesson handed Space to its successor");
            var touched = Open(0);
            var finger = new FixtureTouch(381, main, new Point(10, 10));
            void Touch(Button target, RoutedEvent routed) =>
                target.RaiseEvent(new TouchEventArgs(finger, Environment.TickCount) { RoutedEvent = routed });
            try
            {
                Touch(touched, UIElement.PreviewTouchDownEvent);
                Assert(touched.IsPressed && touched.TouchesCaptured.Any(), "history touch did not capture");
                Poll(lessons[2..]);
                Touch(Open(0), UIElement.PreviewTouchUpEvent);
                Assert(!touched.IsPressed && !touched.TouchesCaptured.Any() && opened.Count == 0,
                    "removed lesson handed touch to its successor");
                Touch(Open(0), UIElement.PreviewTouchDownEvent);
                Touch(Open(0), UIElement.PreviewTouchUpEvent);
                Assert(opened.SequenceEqual([lessons[2].OutputFile]), "fresh tap did not open exactly the intended lesson");
                Touch(Open(0), UIElement.PreviewTouchDownEvent);
                finger.MoveTo(new Point(10, -55));
                Touch(Open(0), UIElement.PreviewTouchMoveEvent);
                Settle();
                Assert(finger.Captured == list && scroll.VerticalOffset > 40 && opened.Count == 1,
                    "a swipe starting on an action did not transfer to the list");
            }
            finally { finger.Stop(); }
            Poll([lessons[2], lessons[2]]);
            Poll(lessons[2..]);
            Assert(list.Items.Count == lessons.Length - 2, "ambiguous session left duplicate rows");
            Checks.Add("Changed paths and removed rows cancel held actions. Simulated tap opens once, swipe scrolls, duplicate IDs clear.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            main.Close();
            foreach (string suffix in new[] { ".recording.json", ".recording-preview.json", ".recording-plans.json" })
                File.Delete(StartupPreferencesStore.PathFor(pipe).Replace(".startup.json", suffix, StringComparison.Ordinal));
        }
    }
}
