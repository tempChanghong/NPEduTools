using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunSecRandomRecoveryChecks()
    {
        string pipe = "NPEduTools.Test.secrandom-recovery." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var ready = new SecRandomState("SecRandomLauncher.exe", 7, "Ready", DateTimeOffset.UtcNow, null);
        var commands = new ConcurrentQueue<SecRandomCommand>();
        int dropAcknowledgement = 0;
        var state = ready;
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            var current = Volatile.Read(ref state);
            if (request.SecRandom is { } command)
            {
                commands.Enqueue(command);
                if (command.Action == "check")
                    current = ready with { Operation = new(request.RequestId, "check", "Running", "", DateTimeOffset.UtcNow) };
                else
                {
                    Assert(command.Action == "acknowledge" && current.Operation?.RequestId == command.AcknowledgeOperation,
                        "recovery replayed an action or acknowledged a different request");
                    if (Interlocked.Exchange(ref dropAcknowledgement, 0) == 1)
                        throw new IOException("Drop a single acknowledgement on the isolated pipe.");
                    current = ready with { Operation = current.Operation! with { State = "Acknowledged" } };
                }
                Volatile.Write(ref state, current);
            }
            return Task.FromResult(new HostResponse(Protocol.Version, request.RequestId, "Succeeded", null, "已核实", SecRandom: current));
        }, stop.Token));
        var main = IsolatedMainWindow(pipe);
        try
        {
            main.Show();
            SizeFixtureWindow(main, new Size(840, 600));
            Click(main, "HomeOpenSecRandom", true);
            var panel = (WorkspacePanel)((ContentControl)main.FindName("SecRandomWorkspaceHost")).Content;
            var page = (SecRandomWindow)panel.Controller;
            var acknowledge = Button(page, "AcknowledgeButton");
            var cancel = Button(page, "CancelReceipt");
            var confirm = Button(page, "ConfirmReceipt");
            var draw = Button(page, "DrawButton");
            var scroll = (ScrollViewer)page.FindName("PageScroll");
            var text = (TextBlock)page.FindName("OperationText");
            var heading = (TextBlock)page.FindName("ResultHeading");
            PumpUntil(() => draw.IsEnabled && main.IsActive, "roll call workspace did not become ready");

            SecRandomState Unknown(string action) => ready with
            {
                Operation = new(Guid.NewGuid(), action, "Unknown", "后台重启", DateTimeOffset.UtcNow)
            };
            foreach (var (action, title, label, host, effect) in new[]
            {
                ("check", "连接检查", "已核对连接", "ConnectionRecovery", "连接状态"),
                ("open", "打开点名页", "已核对点名页", "ConnectionRecovery", "打开点名页"),
                ("show-float", "显示浮窗", "已核对浮窗", "FloatRecovery", "显示浮窗"),
                ("hide-float", "隐藏浮窗", "已核对浮窗", "FloatRecovery", "隐藏浮窗"),
                ("other", "上次操作", "已核对上次操作", "ConnectionRecovery", "上次操作"),
                ("quick-draw", "闪抽", "已查过抽取历史", "DrawResult", "不会自动重抽")
            })
            {
                var pending = Unknown(action);
                Volatile.Write(ref state, pending);
                PumpUntil(() => acknowledge.IsVisible && acknowledge.IsEnabled && Equals(acknowledge.Content, label),
                    $"missing recovery for {action}");
                main.UpdateLayout();
                var section = (Border)page.FindName(host);
                Assert(section.IsAncestorOf(acknowledge) && !draw.IsEnabled && !Button(page, "ShowFloatButton").IsEnabled &&
                    !Button(page, "HideFloatButton").IsEnabled && !Button(page, "OpenButton").IsEnabled &&
                    AutomationProperties.GetName(acknowledge).Contains(title) &&
                    (action == "quick-draw" ? text.Text.Contains("抽取历史") : heading.IsVisible &&
                        heading.Text.Contains(title) && !text.Text.Contains("抽取") && !draw.IsVisible),
                    $"wrong section, recovery text or enabled actions for {action}");
                InView(acknowledge);
                Snapshot(main, $"recovery-{action}.png");
                if (action == "check")
                {
                    Click(main, "SecRandomCheck", true);
                    PumpUntil(() => commands.Count == 1 && !acknowledge.IsEnabled, "connection check did not start");
                    Assert(acknowledge.IsVisible && heading.Text.Contains(title) && !draw.IsEnabled,
                        "running check displaced the original request");
                    Volatile.Write(ref state, pending with { CheckedAt = DateTimeOffset.UtcNow });
                    PumpUntil(() => acknowledge.IsEnabled && text.Text.Contains("已重新检查"), "lost recovery after recheck");
                }
                int before = commands.Count;
                Click(main, "SecRandomAcknowledge", true);
                main.UpdateLayout();
                Assert(cancel.IsKeyboardFocused && section.IsAncestorOf(confirm) &&
                    AutomationProperties.GetName(confirm).Contains(title) &&
                    ((TextBlock)page.FindName("ConfirmHint")).Text.Contains(effect) &&
                    (action == "quick-draw" || !((TextBlock)page.FindName("ConfirmTitle")).Text.Contains("抽取")),
                    $"unexpected focus or confirmation wording for {action}");
                InView(cancel);
                InView(confirm);
                Snapshot(main, $"recovery-{action}-confirm.png");
                Click(main, "SecRandomCancelReceipt", true);
                Assert(acknowledge.IsKeyboardFocused && !draw.IsEnabled && commands.Count == before,
                    "cancel dispatched a command, released the lock or lost focus");
                Click(main, "SecRandomAcknowledge", true);
                if (action == "show-float")
                {
                    pending = Unknown("open");
                    Volatile.Write(ref state, pending);
                    PumpUntil(() => !confirm.IsVisible && heading.Text.Contains("打开点名页"), "stale confirmation stayed open");
                    Click(page, "ConfirmReceipt");
                    Assert(commands.Count == before, "stale input acknowledged the replacement");
                    PumpUntil(() => acknowledge.IsKeyboardFocused, "focus did not return to the new connection recovery");
                    pending = Unknown(action);
                    Volatile.Write(ref state, pending);
                    PumpUntil(() => heading.Text.Contains(title) && acknowledge.IsKeyboardFocused, "focus did not follow the pending action");
                    Click(main, "SecRandomAcknowledge", true);
                }
                if (action == "hide-float")
                {
                    Volatile.Write(ref dropAcknowledgement, 1);
                    Click(main, "SecRandomConfirmReceipt", true);
                    PumpUntil(() => acknowledge.IsEnabled && text.Text.Contains("未能确认是否已解除限制"),
                        "lost acknowledgement was hidden after reconnect");
                    Assert(text.IsVisible && !draw.IsEnabled && commands.Count == before + 1 &&
                        commands.Last().AcknowledgeOperation == pending.Operation!.RequestId, "missing acknowledgement unlocked or replayed an action");
                    Snapshot(main, "recovery-hide-float-reconnect.png");
                    before++;
                    Click(main, "SecRandomAcknowledge", true);
                }
                Click(main, "SecRandomConfirmReceipt", true);
                PumpUntil(() => draw.IsEnabled && !acknowledge.IsVisible, "explicit acknowledgement did not finish");
                Assert(commands.Count == before + 1 && commands.Last().AcknowledgeOperation == pending.Operation!.RequestId,
                    "confirmation did not target only the reviewed request");
                Checks.Add($"Embedded {action} recovery has scoped copy, accessible names, visible controls, safe focus and no replay.");
            }

            void InView(FrameworkElement item)
            {
                var bounds = item.TransformToAncestor(scroll).TransformBounds(new Rect(item.RenderSize));
                Assert(item.IsVisible && bounds.Top >= -1 && bounds.Bottom <= scroll.ViewportHeight + 1 &&
                    bounds.Left >= -1 && bounds.Right <= scroll.ViewportWidth + 1 && bounds.Height >= 44,
                    $"{item.Name} is clipped or too small in the compact workspace");
            }
        }
        finally
        {
            if (main.IsVisible) main.Close();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
