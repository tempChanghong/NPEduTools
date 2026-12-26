using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunSecRandomPageReceiptChecks()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try
        {
            RunSecRandomPageReceiptCheck(legacy: false);
            RunSecRandomPageReceiptCheck(legacy: true);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void RunSecRandomPageReceiptCheck(bool legacy)
    {
        string pipe = "NPEduTools.Test.secrandom-page-receipt." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var preceding = new SecRandomOperation(Guid.NewGuid(), "quick-draw", "Succeeded", "上次抽取已完成", DateTimeOffset.UtcNow,
            Winner: new("older", "以前的同学", ""));
        var ready = new SecRandomState("SecRandomLauncher.exe", 7, "Ready", DateTimeOffset.UtcNow, preceding);
        var configuration = ready;
        var draws = new ConcurrentQueue<Guid>();
        var lookups = new ConcurrentQueue<Guid>();
        var disconnected = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleReads = 0;
        bool loseReply = true, rejectNext = false;
        SecRandomOperation? exact = null;
        SecRandomOperation? global = preceding;
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            HostResponse Reply(string outcome, SecRandomOperation? operation, string? code = null) => new(Protocol.Version,
                request.RequestId, outcome, code, "隔离回执", SecRandom: Volatile.Read(ref configuration) with { Operation = operation });
            if (request.Capability == "secrandom.status")
            {
                if (disconnected.Task.IsCompleted) Interlocked.Increment(ref staleReads);
                return Task.FromResult(Reply("Succeeded", Volatile.Read(ref global)));
            }
            if (request.Capability == "secrandom.receipt" && request.OperationId is { } id)
            {
                lookups.Enqueue(id);
                var receipt = Volatile.Read(ref exact);
                return Task.FromResult(legacy ? Reply("Rejected", null, "UnknownCapability")
                    : receipt?.RequestId == id ? Reply("Succeeded", receipt)
                    : Reply("Rejected", null, "SecRandomReceiptNotFound"));
            }
            Assert(request.Capability == "secrandom.command" && request.SecRandom?.Action == "quick-draw" &&
                request.ExpectedRevision == 7, "unexpected mutation or revision in the isolated classroom fixture");
            draws.Enqueue(request.RequestId);
            if (Volatile.Read(ref rejectNext))
                return Task.FromResult(new HostResponse(Protocol.Version, request.RequestId, "Rejected", "Busy",
                    "本次闪抽未被接受。", SecRandom: ready with { Operation = Volatile.Read(ref global) }));
            if (!Volatile.Read(ref loseReply))
            {
                var running = new SecRandomOperation(request.RequestId, "quick-draw", "Running", "正在处理", DateTimeOffset.UtcNow);
                Volatile.Write(ref global, running);
                return Task.FromResult(Reply("Accepted", running));
            }
            disconnected.TrySetResult(request.RequestId);
            throw new IOException("Drop only the accepted draw reply on the isolated pipe.");
        }, stop.Token));

        var window = new SecRandomWindow(pipe) { Width = 520, Height = 440 };
        try
        {
            Exercise(window, owner =>
            {
                var draw = Button(owner, "DrawButton");
                var verify = Button(owner, "CheckSidebarDrawButton");
                var acknowledge = Button(owner, "AcknowledgeButton");
                var winner = (TextBlock)owner.FindName("WinnerText");
                var connection = (TextBlock)owner.FindName("Connection");
                var disposition = (TextBlock)owner.FindName("OperationText");
                var viewport = (ScrollViewer)owner.FindName("PageScroll");
                PumpUntil(() => draw.IsEnabled && winner.Text.Contains("以前的同学"), "initial ready state did not load");
                Click(owner, "DrawButton");
                PumpUntil(() => disconnected.Task.IsCompleted, "page did not send the first draw");
                Guid original = disconnected.Task.GetAwaiter().GetResult();
                PumpUntil(() => Volatile.Read(ref staleReads) > 0 && connection.Text.Contains("接口已就绪"),
                    "fixture did not exercise an older ready status after reconnect");
                Assert(!draw.IsEnabled && verify.IsVisible && verify.IsEnabled && disposition.Text.Contains("待核实") &&
                    winner.Text.StartsWith("上次回执：", StringComparison.Ordinal),
                    "after reconnect an older ready snapshot unlocked drawing or concealed the original pending ID/old winner label");
                viewport.ScrollToTop(); owner.UpdateLayout();
                foreach (var row in new FrameworkElement[] { disposition, verify })
                {
                    var bounds = row.TransformToAncestor(viewport).TransformBounds(new Rect(row.RenderSize));
                    Assert(bounds.Top >= -1 && bounds.Bottom <= viewport.ViewportHeight + 1,
                        $"pending control was clipped at 520x440: {row.Name} {bounds.Bottom:0.0}/{viewport.ViewportHeight:0.0}");
                }
                if (!legacy) Snapshot(owner, "page-draw-status-reconnected.png");

                // Re-enter the same classroom page and try both entry points. Neither should draw again.
                window.WorkspaceVisibilityChanged(false);
                window.WorkspaceVisibilityChanged(true);
                PumpUntil(() => connection.Text.Contains("接口已就绪"), "page re-entry did not poll the current configuration");
                Assert(!draw.IsEnabled && verify.IsVisible && winner.Text.StartsWith("上次回执：", StringComparison.Ordinal),
                    "re-entering the classroom page discarded the pending draw");
                Click(owner, "DrawButton");
                var rail = window.QuickDrawFromSidebarAsync();
                PumpUntil(() => rail.IsCompleted, "sidebar did not inspect the pending state");
                Assert(rail.GetAwaiter().GetResult() is { State: SidebarDrawState.Pending, RequestId: { } id } && id == original && draws.Count == 1,
                    "the classroom and sidebar did not share the original pending draw ID");

                Click(owner, "CheckSidebarDrawButton");
                PumpUntil(() => lookups.Count == 1 && verify.IsEnabled, "initial verify did not finish");
                Assert(!draw.IsEnabled && verify.IsVisible && lookups.Last() == original && acknowledge.IsVisible != legacy,
                    "an absent exact receipt or unrelated legacy snapshot released the gate or offered an unsafe confirmation");

                if (!legacy)
                {
                    Click(owner, "AcknowledgeButton");
                    Assert(((TextBlock)owner.FindName("ConfirmHint")).Text.Contains("再次查询") &&
                        Button(owner, "CancelReceipt").IsVisible, "missing receipt did not explain the last lookup");
                }
                var completed = new SecRandomOperation(original, "quick-draw", "Succeeded", "本次抽取已完成", DateTimeOffset.UtcNow,
                    Winner: new("current", "确属本次的同学", ""));
                Volatile.Write(ref exact, completed);
                if (legacy) Volatile.Write(ref global, completed);
                else Volatile.Write(ref global, new SecRandomOperation(Guid.NewGuid(), "check", "Succeeded", "另一项检查已覆盖状态", DateTimeOffset.UtcNow));
                if (!legacy) Click(owner, "ConfirmReceipt"); // A late exact receipt wins over manual dismissal.
                else if (verify.IsVisible) Click(owner, "CheckSidebarDrawButton");
                PumpUntil(() => draw.IsEnabled && !verify.IsVisible && winner.Text.Contains("确属本次的同学"),
                    "same-request final receipt did not show the actual winning result");
                Assert(draws.Count == 1 && lookups.All(id => id == original) && !winner.Text.Contains("以前的同学") &&
                    !winner.Text.StartsWith("上次回执：", StringComparison.Ordinal), "exact receipt verification drew again or displayed an unrelated winner");
                if (!legacy) Snapshot(owner, "page-draw-original-verified.png");
                Checks.Add(legacy
                    ? "Older Host without receipt lookup can recover only the matching original status, so a stale status never authorizes another draw."
                    : "Lost page draw reply, stale ready snapshot, page re-entry and sidebar attempt all preserve the same pending ID; the newer Host returns the exact winner even after its global status changes.");
                if (!legacy)
                {
                    Volatile.Write(ref global, completed with { State = "Unknown", Winner = null });
                    var previousPoll = Volatile.Read(ref staleReads);
                    PumpUntil(() => Volatile.Read(ref staleReads) >= previousPoll + 2, "did not poll a stale disposition for the completed draw");
                    Assert(draw.IsEnabled && !verify.IsVisible && winner.Text.Contains("确属本次的同学"),
                        "stale status for the same request reopened an already confirmed outcome");

                    SidebarDrawReceipt? sideReceipt = null;
                    window.SidebarDrawVerified += receipt => sideReceipt = receipt;
                    Volatile.Write(ref loseReply, false);
                    Click(owner, "DrawButton");
                    PumpUntil(() => draws.Count == 2 && disposition.Text.Contains("等待本次闪抽"), "second user draw did not reach its normal waiting state");
                    Guid second = draws.Last();
                    var join = window.QuickDrawFromSidebarAsync();
                    PumpUntil(() => join.IsCompleted, "sidebar did not join the normally running page draw");
                    Assert(join.GetAwaiter().GetResult() is { State: SidebarDrawState.Pending, RequestId: { } joined } && joined == second,
                        "joining a running draw did not return its request identity");
                    Volatile.Write(ref global, new SecRandomOperation(second, "quick-draw", "Succeeded", "本次已完成", DateTimeOffset.UtcNow,
                        Winner: new("second", "再次点击才抽中的同学", "")));
                    PumpUntil(() => sideReceipt is not null && winner.Text.Contains("再次点击才抽中的同学"),
                        "a normally running page draw completed without notifying the sidebar that joined it");
                    Assert(sideReceipt is { State: SidebarDrawState.Succeeded, RequestId: { } finished } && finished == second && draws.Count == 2,
                        "the sidebar dismissal acted on another operation or retried a draw");
                    Checks.Add("An older status for a resolved ID cannot overwrite the receipt; a rail action joining the next normally running draw is notified of that exact completion.");
                    Volatile.Write(ref rejectNext, true);
                    Click(owner, "DrawButton");
                    var feedback = (TextBlock)owner.FindName("Message");
                    PumpUntil(() => draws.Count == 3 && draw.IsEnabled && feedback.Text.Contains("未被接受"),
                        "a rejected request with a previous winning receipt did not return feedback");
                    Assert(winner.Text.StartsWith("上次回执：", StringComparison.Ordinal) && winner.FontSize <= 16 &&
                        !disposition.Text.Contains("已完成") && !verify.IsVisible,
                        "a rejected request advertised the preceding winner as a new draw");
                    Snapshot(owner, "page-draw-rejected.png");
                    Checks.Add("An explicit rejection keeps the previous winning receipt secondary and does not start a second draw.");
                    Volatile.Write(ref configuration, ready with { ExecutablePath = "another/SecRandomLauncher.exe", Revision = 8, Connection = "Unchecked" });
                    PumpUntil(() => connection.Text.Contains("待检查接口"), "the saved change of program location did not reach the page");
                    previousPoll = Volatile.Read(ref staleReads);
                    PumpUntil(() => Volatile.Read(ref staleReads) >= previousPoll + 2 && winner.Text.Length == 0 && feedback.Text.Length == 0,
                        "the former target's last draw reappeared through repeated status after changing the program location");
                    Assert(((TextBox)owner.FindName("Executable")).Text == "another/SecRandomLauncher.exe" &&
                        !((TextBlock)owner.FindName("DraftNotice")).IsVisible && !Button(owner, "SaveProgramButton").IsEnabled,
                        "the untouched path became a draft or could overwrite a later configuration");
                    Checks.Add("A different configured SecRandom location updates clean input and clears the previous winner without replaying the former target's unchanged slot.");
                }
                window.Shutdown();
            });
        }
        finally
        {
            window.Shutdown();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
