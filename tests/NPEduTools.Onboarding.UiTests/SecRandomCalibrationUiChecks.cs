using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunCalibrationDrawCheck()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string pipe = "NPEduTools.Test.draw-calibration." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var id = Guid.NewGuid();
        var pending = new SecRandomOperation(id, "quick-draw", "Unknown", "隔离待核实", DateTimeOffset.UtcNow);
        var ready = new SecRandomState("fixture.exe", 7, "Ready", DateTimeOffset.UtcNow, pending);
        var lookups = new ConcurrentQueue<Guid>();
        int commands = 0;
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            HostResponse Reply(SecRandomState state) => new(Protocol.Version, request.RequestId, "Succeeded", null, "隔离状态", SecRandom: state);
            if (request.Capability == "secrandom.status") return Task.FromResult(Reply(ready));
            if (request.Capability == "secrandom.receipt" && request.OperationId is { } operationId)
            {
                lookups.Enqueue(operationId);
                return Task.FromResult(Reply(ready with { Operation = pending with
                    { State = "Succeeded", Winner = new("fixture", "原请求同学", "") } }));
            }
            if (request.Capability == "secrandom.command") Interlocked.Increment(ref commands);
            return Task.FromResult(new HostResponse(Protocol.Version, request.RequestId, "Rejected", "Fixture", "隔离测试"));
        }, stop.Token));
        var main = IsolatedMainWindow(pipe);
        var quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, main.RestoreWindow, _ => { }, () => { }, () => { });
        var meter = new SoundMeterDevice("synthetic-draw-meter", "隔离测试仪表");
        var reference = new NoiseReferenceWindow(pipe, meter.Path);
        var sample = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampleField = typeof(NoiseReferenceWindow).GetField("_pendingUsbStart", flags)!;
        var settings = (string)typeof(QuickAccessWindow).GetField("_settingsPath", flags)!.GetValue(quick)!;
        typeof(MainWindow).GetField("_quick", flags)!.SetValue(main, quick);
        try
        {
            main.Show();
            PumpUntil(() => main.IsLoaded && main.IsActive, "draw fixture did not open");
            typeof(MainWindow).GetMethod("ShowWorkspaceCalibration", flags)!.Invoke(main, null);
            typeof(MainWindow).GetMethod("ShowWorkspaceReference", flags)!.Invoke(main, [reference, meter]);
            sampleField.SetValue(reference, sample);
            quick.SetSecRandomQuickDrawAction(
                typeof(MainWindow).GetMethod("QuickDrawSecRandomAsync", flags)!.CreateDelegate<Func<Task<SidebarDrawReceipt>>>(main),
                typeof(MainWindow).GetMethod("VerifySidebarDrawAsync", flags)!.CreateDelegate<Func<Task>>(main));
            quick.SetCompact(false);
            quick.ShowEntry();
            quick.UpdateLayout();
            var card = (FrameworkElement)quick.FindName("DrawReceiptCard");
            var label = (TextBlock)quick.FindName("RailSecRandomLabel");
            var host = (ContentControl)main.FindName("SecRandomWorkspaceHost");
            Click(quick, "RailSecRandom");
            PumpUntil(() => card.IsVisible && label.Text == "待核实", "outstanding draw was not reachable");
            Click(quick, "DrawReceiptAction");
            PumpUntil(() => main.WorkspaceDecision.IsVisible, "draw skipped the calibration decision");
            Assert(!host.IsVisible && lookups.IsEmpty, "draw read a result before confirmation");
            var controller = (SecRandomWindow)typeof(MainWindow).GetField("_secRandomWindow", flags)!.GetValue(main)!;
            var replace = typeof(SecRandomWindow).GetMethod("SetSidebarDrawPending", flags)!;
            replace.Invoke(controller, [Guid.NewGuid(), null]);
            Click(main, "DecisionContinue");
            Assert(!host.IsVisible && lookups.IsEmpty, "a stale confirmation followed another draw");
            Click(quick, "RailSecRandom");
            Click(quick, "DrawReceiptAction");
            Assert(!main.WorkspaceDecision.IsVisible && lookups.IsEmpty, "an expired request opened another decision");
            replace.Invoke(controller, [id, pending]);
            Click(quick, "RailSecRandom");
            Click(quick, "DrawReceiptAction");
            Assert(main.WorkspaceDecision.IsVisible, "matching request was not reviewable");
            quick.SetAutoHidden(true);
            Click(main, "DecisionStay");
            Assert(!quick.IsVisible && !card.IsVisible && lookups.IsEmpty, "stay reopened a suppressed rail");
            quick.SetAutoHidden(false);
            Click(quick, "RailSecRandom");
            Click(quick, "DrawReceiptAction");
            Assert(main.WorkspaceDecision.IsVisible, "resuming the pending draw bypassed calibration");
            Click(main, "DecisionStay");
            Assert(card.IsVisible && reference.HasActiveSample && main.WorkspaceCalibration.IsVisible && lookups.IsEmpty &&
                label.Text == "待核实", "declining changed the sample or lost the pending draw");
            Checks.Add("Expired draw confirmations cannot open roll call or query a different ID. Stay respects a suppressed rail");
            Click(quick, "DrawReceiptAction");
            PumpUntil(() => main.WorkspaceDecision.IsVisible, "second request skipped the calibration decision");
            Click(main, "DecisionContinue");
            Click(main, "DecisionContinue");
            PumpUntil(() => host.IsVisible, "confirmed navigation did not open roll call");
            var page = (SecRandomWindow)((WorkspacePanel)host.Content).Controller;
            var winner = (TextBlock)page.FindName("WinnerText");
            PumpUntil(() => winner.Text.Contains("原请求同学") && label.Text == "闪抽",
                $"confirmation did not verify the pending ID, lookups={lookups.Count}");
            Assert(lookups.SequenceEqual([id]) && commands == 0 && !card.IsVisible && reference.HasActiveSample,
                "verification lost the receipt, repeated the draw or stopped the sample");
            Snapshot(main, "verified-after-calibration.png");
            Checks.Add("Stay preserves pending draw and USB sample. Confirm verifies only the original receipt once without drawing again");
        }
        finally
        {
            sampleField.SetValue(reference, null);
            sample.TrySetResult();
            main.Close();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            File.Delete(settings);
        }
    }
}
