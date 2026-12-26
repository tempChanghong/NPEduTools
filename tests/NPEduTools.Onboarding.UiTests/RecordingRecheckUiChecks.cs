using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void CheckRecordingRecheck(Window main, AutoRecordingWindow plan, string pipe, RecordingClient client,
        RecordingExecution pending, RecordingExecution saved, Func<int, ListBoxItem> row)
    {
        var history = (ListBox)plan.FindName("RealEvents");
        var feedback = (TextBlock)plan.FindName("RecheckFeedback");
        var search = (TextBox)plan.FindName("RecordSearch");
        var timer = (DispatcherTimer)typeof(AutoRecordingWindow).GetField("_recheckWait",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plan)!;
        var confirmed = pending with { Phase = "Recorded", Reason = "已核实成品", OutputFile = saved.OutputFile };
        RecordingExecution[] recent = [pending];
        int requests = 0;
        bool immediate = false, offline = false;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            if (request.Automatic?.Action == "recheck")
            {
                Assert(request.Automatic.SessionId == pending.SessionId, "wrong session rechecked");
                Interlocked.Increment(ref requests);
                if (Volatile.Read(ref immediate)) Volatile.Write(ref recent, [confirmed]);
            }
            var status = new AutomaticRecordingState(false, Guid.Empty, "自动录课未开启", null, Volatile.Read(ref recent), NextState: "Disabled");
            return Task.FromResult(Volatile.Read(ref offline)
                ? new HostResponse(1, request.RequestId, "Rejected", "Unavailable", "未连接")
                : new HostResponse(1, request.RequestId, "Succeeded", null, "已受理", Recording: new("Idle", "准备录制"), Automatic: status));
        }, stop.Token));
        Button Recheck() => FlowElements<Button>(row(0)).Single(button => button.IsVisible && Equals(button.Content, "检查保存位置"));
        void Start(int count)
        {
            Volatile.Write(ref recent, [pending]);
            PumpUntil(() => client.StateAvailable && client.AutomaticAvailable &&
                client.Automatic.Recent.SequenceEqual([pending]) && history.Items.Count == 1, "pending history not available", 8);
            var button = Recheck();
            Assert(button.IsEnabled, "recheck did not become available");
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            PumpUntil(() => Volatile.Read(ref requests) == count &&
                (immediate ? feedback.Text.Contains("已确认保存") : timer.IsEnabled), "missing recheck receipt", 8);
        }
        try
        {
            Start(1);
            const string label = "信息技术 · 2026-12-04 09:30";
            Assert(!Recheck().IsEnabled && feedback.Text.Contains(label) && AutomationProperties.GetName(feedback).Contains(label),
                "waiting state allowed duplicate submission or lost its lesson");
            Volatile.Write(ref recent, [pending, saved]);
            PumpUntil(() => history.Items.Count == 2, "another lesson did not update");
            Assert(timer.IsEnabled && feedback.Text.Contains("正在检查"), "another saved lesson ended the wait");
            search.Text = "语文";
            Volatile.Write(ref recent, [confirmed, saved]);
            PumpUntil(() => feedback.Text.Contains("已确认保存"), "hidden lesson never reconciled");
            main.UpdateLayout();
            Assert(!timer.IsEnabled && feedback.Text.Contains(label) && !feedback.Text.Contains("正在检查") &&
                ((Button)plan.FindName("LocateRecheck")).IsVisible, "saved result still shows in progress");
            Snapshot(main, "recheck-saved.png");
            search.Clear();
            Start(2);
            Volatile.Write(ref recent, [saved]);
            PumpUntil(() => feedback.Text.Contains("已移出") && !timer.IsEnabled, "evicted session remained in progress");
            Start(3);
            Volatile.Write(ref offline, true);
            PumpUntil(() => feedback.Text.Contains("连接中断") && !timer.IsEnabled, "lost connection left a pending task");
            Volatile.Write(ref recent, [confirmed]);
            Volatile.Write(ref offline, false);
            PumpUntil(() => feedback.Text.Contains("已确认保存") && client.StateAvailable, "first reconnect snapshot was ignored");
            Assert(requests == 3, "reconnect replayed a request");
            Start(4);
            timer.Interval = TimeSpan.FromMilliseconds(40);
            PumpUntil(() => !timer.IsEnabled && feedback.Text.Contains("可重新检查"), "no timeout or retry");
            timer.Interval = TimeSpan.FromSeconds(15);
            Volatile.Write(ref immediate, true);
            Start(5);
            Assert(!timer.IsEnabled && requests == 5 && feedback.Text.Contains(label) &&
                ((TextBlock)plan.FindName("RecoveryFeedback")).Text.Length == 0, "immediate result was overwritten, replayed or used recovery feedback");
            Checks.Add("Private pipe rechecks resolve only the requested session, including a filtered result and a final acceptance snapshot. Disconnect, eviction and expiry release retry without replay.");
        }
        finally
        {
            client.Detach();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
