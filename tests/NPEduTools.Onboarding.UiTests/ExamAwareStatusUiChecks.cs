using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Interop;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static ExamAwareStatus ReadyExamAware(string name = "隔离旧方案") => new("fixture.exe", 7, "Connected",
        "隔离桥接已连接", "1.5.2", false, true, 12345, CanSetAutoStart: true, CanPresent: true,
        PreparedPlan: new(Guid.NewGuid(), new string('a', 64), name, "", [new("隔离考试", "09:00", "10:00", 5)]),
        Player: new(true, []));
    private static void ShowExamAware(ExamAwareWindow window, ExamAwareStatus? state) =>
        typeof(ExamAwareWindow).GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!.Invoke(window, [state]);
    private static Task RunExamAware(ExamAwareWindow window, string capability) =>
        (Task)typeof(ExamAwareWindow).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [capability, false, null, null, null])!;
    private static void RunExamAwareStatusChecks(bool plansOnly)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try
        {
            RunExamAwarePlanRecoveryChecks();
            if (plansOnly) return;
            RunExamAwareSlowProgramCheck();
            RunExamAwarePathDraftCheck();
            RunEmbeddedExamAwareWorkspaceCheck(); RunExamAwareLayoutAndStatesCheck(); RunExamAwareConfirmationChecks();
            RunExamAwareProtocolChecks(); RunExamAwareQuickChecks(); RunExamAwareOrderingCheck(); RunExamAwareOrderingCheck(true);
            RunExamAwareLostReplyCheck(); RunExamAwareExportCheck();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
    private static void RunExamAwareSlowProgramCheck()
    {
        var window = new ExamAwareWindow("NPEduTools.Test.exam-probe." + Guid.NewGuid().ToString("N"));
        int slowCalls = 0, fastCalls = 0;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = ReadyExamAware() with { ExecutablePath = @"Z:\Slow\ExamAware.exe" };
        var current = slow with { ExecutablePath = @"C:\New\ExamAware.exe", Revision = 8 };
        window.ProgramProbe = new(path =>
        {
            if (path == current.ExecutablePath) { Interlocked.Increment(ref fastCalls); return true; }
            Interlocked.Increment(ref slowCalls);
            Thread.Sleep(2000);
            finished.TrySetResult();
            return false;
        }) { Timeout = TimeSpan.FromMilliseconds(400) };
        Exercise(window, owner =>
        {
            var badge = (TextBlock)owner.FindName("BridgeStateLabel");
            var editor = (TextBox)owner.FindName("Executable");
            ShowExamAware(window, slow);
            PumpUntil(() => Volatile.Read(ref slowCalls) == 1, "slow program check did not start");
            Click(window, "ConfigureButton");
            editor.Text = "local-draft.exe";
            for (int i = 0; i < 10; i++) ShowExamAware(window, slow);
            Assert(!finished.Task.IsCompleted && editor.Text == "local-draft.exe" && !Button(window, "PreparePlanButton").IsEnabled,
                "input blocked on the file system or the unchecked path enabled plan preparation");
            PumpUntil(() => badge.Text == "程序位置待核实", "timeout reported a missing file");
            Assert(!finished.Task.IsCompleted && !Button(window, "StartButton").IsEnabled, "timeout enabled launch");
            ShowExamAware(window, current);
            PumpUntil(() => Button(window, "PreparePlanButton").IsEnabled, "a stalled drive blocked the replacement path");
            for (int i = 0; i < 10; i++) ShowExamAware(window, current);
            PumpUntil(() => finished.Task.IsCompleted, "delayed file probe did not finish");
            Assert(slowCalls == 1 && fastCalls == 1 && badge.Text == "已连接" && editor.Text == "local-draft.exe",
                "late path result replaced current state or unchanged polls repeated disk checks");
            Checks.Add("Two-second ExamAware file probe leaves input responsive, coalesces polls, times out as unknown and cannot replace a new path.");
            window.Shutdown();
        });
    }

    private static void RunExamAwarePathDraftCheck()
    {
        var window = new ExamAwareWindow("NPEduTools.Test.exam-path." + Guid.NewGuid().ToString("N"));
        window.ProgramProbe = new(_ => true);
        try
        {
            Exercise(window, owner =>
            {
                var input = (TextBox)owner.FindName("Executable");
                var draft = (TextBlock)owner.FindName("PathDraftNotice");
                var active = (TextBlock)owner.FindName("RegisteredPathText");
                var step = (TextBlock)owner.FindName("PathStepState");
                var save = Button(owner, "SaveProgramButton");
                var restore = Button(owner, "RestorePathButton");
                var first = ReadyExamAware() with { ExecutablePath = @"C:\Old\ExamAware.exe" };
                const string next = @"D:\New\ExamAware.exe";
                input.Text = next;
                ShowExamAware(window, first);
                Click(owner, "ConfigureButton");
                owner.Width = 1040; owner.Height = 760;
                owner.UpdateLayout();
                Assert(input.Text == next && draft.IsVisible && step.Text == "未保存" && save.IsEnabled &&
                    active.Text.Contains(first.ExecutablePath!) && restore.IsVisible, "initial status replaced an early draft or labelled a draft as saved");
                Snapshot(owner, "examaware-path-draft.png");
                Click(owner, "ConfigureButton");
                Assert(!input.IsVisible && draft.IsVisible && draft.Text.Contains("未保存"), "folding hid the pending program change");
                Snapshot(owner, "examaware-path-folded.png");
                ShowExamAware(window, null);
                Assert(input.Text == next && !save.IsEnabled, "unconfirmed status lost the draft or permitted a save");
                var updated = first with { ExecutablePath = @"C:\Other\ExamAware.exe", Revision = first.Revision + 1 };
                ShowExamAware(window, updated);
                Click(owner, "ConfigureButton");
                Assert(input.Text == next && active.Text.Contains(updated.ExecutablePath!), "recovery overwrote the draft or showed an obsolete registered path");
                owner.Width = 520; owner.Height = 440;
                owner.UpdateLayout();
                restore.BringIntoView(); owner.UpdateLayout(); Reachable(owner, restore);
                save.BringIntoView(); owner.UpdateLayout(); Reachable(owner, save);
                Snapshot(owner, "examaware-path-narrow.png");
                Click(owner, "RestorePathButton");
                Assert(input.Text == updated.ExecutablePath && !draft.IsVisible && step.Text == "已保存" && !save.IsEnabled,
                    "restore did not follow latest status or left redundant save enabled");
                input.Text = @"  c:\OTHER\.\ExamAware.exe  ";
                Assert(!save.IsEnabled && !draft.IsVisible, "equivalent program path enabled another save");
                ShowExamAware(window, first);
                Assert(input.Text == first.ExecutablePath, "clean editor did not follow the current registered path");
                input.Clear();
                Assert(!save.IsEnabled && draft.IsVisible && restore.IsEnabled, "empty draft could erase registration or could not be restored");
                Checks.Add("ExamAware distinguishes matching filenames in different folders, protects drafts through folding and reconnect, restores the latest path and blocks unchanged saves");
                window.Shutdown();
            });
        }
        finally { window.Shutdown(); }
    }

    private static void RunExamAwareLayoutAndStatesCheck()
    {
        string pipe = "NPEduTools.Test.examaware-layout." + Guid.NewGuid().ToString("N");
        var window = new ExamAwareWindow(pipe);
        window.ProgramProbe = new(_ => false);
        try
        {
            Exercise(window, owner =>
            {
                string Text(string name) => ((TextBlock)owner.FindName(name)).Text;
                var config = (FrameworkElement)owner.FindName("ConnectionSteps");
                var plans = (Expander)owner.FindName("PlanConfiguration");
                ((FrameworkElement)owner.Content).LayoutTransform = new System.Windows.Media.ScaleTransform(1, 1);
                owner.Width = 520; owner.Height = 440;

                // 1. Uninstalled / unregistered path: setup expands, local plan folds, narrow primary actions stay reachable.
                var unregistered = new ExamAwareStatus(null, 1, "Disconnected", "尚未登记程序位置", null, null, null, 12345);
                ShowExamAware(window, unregistered);
                ((ScrollViewer)owner.Content).ScrollToTop(); owner.UpdateLayout();
                Assert(Text("BridgeStateLabel").Contains("待登记程序") && config.IsVisible && !plans.IsExpanded &&
                    !Button(owner, "StartButton").IsEnabled && !Button(owner, "SettingsButton").IsEnabled &&
                    Button(owner, "BrowseProgramButton").IsVisible,
                    "unregistered state did not distinguish missing setup or fold local plan section");
                foreach (string id in new[] { "ExamAwareBridgeState", "ExamAwareNextAction", "ExamAwareBrowse" })
                    Reachable(owner, (FrameworkElement)Find(owner, id));
                Snapshot(owner, "examaware-narrow-unregistered.png");

                // 2. Missing local executable on disk (uninstalled/moved path).
                ShowExamAware(window, unregistered with { ExecutablePath = @"C:\Missing\ExamAware.exe" });
                PumpUntil(() => Text("BridgeStateLabel") == "程序文件缺失", "local program check did not finish");
                Assert(Text("BridgeStateLabel").Contains("程序文件缺失") && Text("ProgramSummaryText").Contains("未检测到"),
                    "missing local executable was not distinguished from a valid path");
                ShowExamAware(window, ReadyExamAware() with { ExecutablePath = @"C:\Missing\ExamAware.exe" });
                Assert(Text("BridgeStateLabel") == "程序文件缺失" && !Button(owner, "QuitButton").IsEnabled &&
                    !Button(owner, "PreparePlanButton").IsEnabled && Text("VersionText").Contains("已认证"),
                    "a healthy bridge must not make a missing registered executable actionable");

                // 3. Not running (after confirmed normal exit) vs Not running / unpaired.
                ShowExamAware(window, ReadyExamAware() with
                {
                    BridgeState = "Disconnected",
                    Message = "隔离已退出",
                    AppVersion = null,
                    Quit = new(Guid.NewGuid(), "Exited", "已确认目标 ExamAware 进程退出。", 42)
                });
                Assert(Text("BridgeStateLabel") == "桥接未连接" && Text("NextActionText").Contains("上次已正常退出") &&
                    Text("NextActionText").Contains("打开 ExamAware2"),
                    "exit receipt must stay historical when current process state has not been verified");
                ShowExamAware(window, ReadyExamAware() with
                {
                    Quit = new(Guid.NewGuid(), "Exited", "已确认目标 ExamAware 进程退出。", 42)
                });
                Assert(Text("BridgeStateLabel").Contains("已连接") && Text("QuitStatus").StartsWith("上次退出：", StringComparison.Ordinal) &&
                    Button(owner, "QuitButton").IsEnabled, "a past exit must not describe or disable the reconnected program");

                ShowExamAware(window, ReadyExamAware() with { BridgeState = "Disconnected", Message = "尚未连接桥接插件", AppVersion = null, Quit = null, PreparedPlan = null });
                ((ScrollViewer)owner.Content).ScrollToTop(); owner.UpdateLayout();
                Assert(Text("BridgeStateLabel") == "连接已断开" && Text("NextActionText").Contains("原配对") && !config.IsVisible,
                    "a disconnected bridge replaced its original setup with first-run guidance");
                foreach (string id in new[] { "ExamAwareBridgeState", "ExamAwareNextAction", "ExamAwareStart", "ExamAwareConfigure" })
                    Reachable(owner, (FrameworkElement)Find(owner, id));

                // 4. Version / protocol mismatch from Host.
                ShowExamAware(window, ReadyExamAware() with { BridgeState = "UnsupportedVersion", Message = "版本未受支持", AppVersion = "2.0.0", CanPresent = false, CanSetAutoStart = false, PreparedPlan = null });
                Assert(Text("BridgeStateLabel").Contains("不受支持") && Text("VersionText").Contains("2.0.0") &&
                    !Button(owner, "PreparePlanButton").IsEnabled && !Button(owner, "QuitButton").IsEnabled,
                    "unsupported version did not clearly distinguish mismatch or block actions");

                // 5. A connected bridge keeps optional tools closed and enforces existing capabilities.
                ShowExamAware(window, ReadyExamAware() with { AppVersion = "1.6.1", CanPresent = false, CanSetAutoStart = false, PreparedPlan = null });
                Assert(Text("BridgeStateLabel").Contains("部分功能不可用") && Text("VersionText").Contains("1.6.1") && Text("VersionText").Contains("已认证") &&
                    !plans.IsExpanded && !Button(owner, "PreparePlanButton").IsEnabled && !Button(owner, "EnableAutoStartButton").IsEnabled,
                    "permission-limited bridge lost authenticated version, opened optional plan tools, or enabled restricted operations");

                // 6. Connected and ready on 1.6.1 at 520x440: authenticated version and primary actions reachable.
                ShowExamAware(window, ReadyExamAware() with { AppVersion = "1.6.1" });
                ((ScrollViewer)owner.Content).ScrollToTop(); owner.UpdateLayout();
                Assert(Text("BridgeStateLabel").Contains("已连接") && Text("VersionText").Contains("1.6.1") && Text("VersionText").Contains("已认证") && !plans.IsExpanded && !config.IsVisible,
                    "connected 1.6.1 state did not show authenticated version or fold optional tools and setup");
                foreach (string id in new[] { "ExamAwareVersion", "ExamAwareBridgeState", "ExamAwareStart", "ExamAwareConfigure" })
                    Reachable(owner, (FrameworkElement)Find(owner, id));
                Snapshot(owner, "examaware-narrow-ready.png");

                Checks.Add("ExamAware 520x440 layout & state taxonomy: narrow primary actions reachable; authenticated 1.6.1 version displayed; uninstalled/not-running/unpaired/version-mismatch/permission-limited states clearly distinguished");
                window.Shutdown();
            });
        }
        finally { window.Shutdown(); }
    }
    private static void RunExamAwareConfirmationChecks()
    {
        string pipe = "NPEduTools.Test.examaware-consent." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var commands = new System.Collections.Concurrent.ConcurrentQueue<HostRequest>();
        var latest = ReadyExamAware() with { Revision = 8, ExecutablePath = "new-fixture.exe" };
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            if (request.Capability == "examaware.status")
                return Task.FromResult(new HostResponse(Protocol.Version, request.RequestId, "Succeeded", null, "隔离状态", ExamAware: latest));
            commands.Enqueue(request);
            Assert(Protocol.Validate(request) is null, "confirmed ExamAware action violates the pipe contract");
            bool conflict = request.ExpectedRevision != latest.Revision;
            return Task.FromResult(new HostResponse(Protocol.Version, request.RequestId, conflict ? "Rejected" : "Succeeded",
                conflict ? "RevisionConflict" : null, conflict ? "配置已变化，请重新确认。" : "隔离操作完成。", ExamAware: latest));
        }, stop.Token));
        var main = IsolatedMainWindow(pipe);
        try
        {
            main.Show();
            SizeFixtureWindow(main, new Size(840, 600));
            nint hwnd = new WindowInteropHelper(main).Handle;
            Click(main, "HomeOpenExamAware", true);
            var window = (ExamAwareWindow)((WorkspacePanel)((ContentControl)main.FindName("ExamAwareWorkspaceHost")).Content).Controller;
            var cancel = Button(window, "CancelReviewButton");
            var confirm = Button(window, "ConfirmReviewButton");
            var feedback = (TextBlock)window.FindName("Message");
            var plans = (Expander)window.FindName("PlanConfiguration");
            var auto = (Expander)window.FindName("AutoStartConfiguration");
            var maintenance = (Expander)window.FindName("ConnectionMaintenance");
            PumpUntil(() => Button(window, "QuitButton").IsEnabled && main.IsActive, "exam workspace did not connect");

            void Review(string name)
            {
                main.UpdateLayout();
                var source = Button(window, name);
                Assert(source.IsEnabled && source.IsVisible, name + " is not available");
                source.BringIntoView();
                main.UpdateLayout();
                Click(window, name);
                main.UpdateLayout();
                Assert(cancel.IsKeyboardFocused && confirm.IsVisible && !source.IsVisible && commands.IsEmpty &&
                    new WindowInteropHelper(window).Handle == 0 && Window.GetWindow(confirm) == main &&
                    new WindowInteropHelper(main).Handle == hwnd, "review did not stay in the original window with Cancel focused");
                Reachable(main, cancel);
                Reachable(main, confirm);
            }

            HostRequest Submit(string capability, long revision, string result)
            {
                Click(main, "ExamAwareConfirmReview", true);
                Click(window, "ConfirmReviewButton"); // A second queued click cannot reissue the command.
                PumpUntil(() => feedback.Text.Contains(result) && !commands.IsEmpty && Button(window, "QuitButton").IsEnabled,
                    "review did not receive its result for " + capability);
                Assert(commands.TryDequeue(out var request) && request.Capability == capability &&
                    request.ExpectedRevision == revision && commands.IsEmpty, "wrong revision, operation or replay after confirmation");
                return request!;
            }

            var ready = ReadyExamAware("期末考试") with { AppVersion = "1.6.1", ExecutablePath = "ExamAware.exe" };
            ready = ready with { PreparedPlan = ready.PreparedPlan! with
            {
                Exams = [new("语文", "2026-12-21T08:30:00", "2026-12-21T11:00:00", 10),
                    new("数学", "2026-12-21T14:00:00", "2026-12-21T16:00:00", 5)]
            } };
            plans.IsExpanded = true;
            ShowExamAware(window, ready);
            Review("PresentPlanButton");
            ShowExamAware(window, ready with { PreparedPlan = ready.PreparedPlan! with { Exams = [.. ready.PreparedPlan.Exams] } });
            Assert(confirm.IsVisible && ((ItemsControl)window.FindName("ReviewExams")).Items.Count == 2,
                "equivalent polling snapshots interrupted review or dropped exams");
            Assert(((TextBlock)window.FindName("PlanSummaryText")).Text.Contains("2026-12-21 08:30 – 11:00"),
                "local exam schedule dropped its date or times");
            Snapshot(main, "examaware-review-plan-840-600.png");
            ShowExamAware(window, ready with { PreparedPlan = ready.PreparedPlan with { PreparationId = Guid.NewGuid() } });
            Click(window, "ConfirmReviewButton");
            Assert(!confirm.IsVisible && commands.IsEmpty && feedback.Text.Contains("重新确认"), "another preparation took over the reviewed plan");
            ShowExamAware(window, ready);
            Review("PresentPlanButton");
            ShowExamAware(window, ready with { Player = new(true, [new("fixture", "ready", "已有放映")]) });
            Assert(!confirm.IsVisible && !Button(window, "PresentPlanButton").IsEnabled && commands.IsEmpty,
                "an active presentation did not cancel review");
            ShowExamAware(window, ready);
            Review("PresentPlanButton");
            ShowExamAware(window, ready with { CanPresent = false });
            Assert(!confirm.IsVisible && commands.IsEmpty && !Button(window, "PresentPlanButton").IsEnabled,
                "a withdrawn presentation capability left the plan actionable");
            ShowExamAware(window, latest);
            Review("PresentPlanButton");
            var start = Submit("examaware.plan", 8, "隔离操作完成");
            Assert(start.ExamPlan is { Action: "start", DataBase64: null } plan && plan.PreparationId == latest.PreparedPlan!.PreparationId,
                "review did not send exactly the checked plan ID");
            plans.IsExpanded = false;

            auto.IsExpanded = true;
            ((TextBox)window.FindName("Executable")).Text = "unsaved-fixture.exe";
            Review("EnableAutoStartButton");
            Assert(((TextBlock)window.FindName("ReviewTarget")).Text == latest.ExecutablePath, "review substituted the unsaved path");
            Snapshot(main, "examaware-review-startup-840-600.png");
            cancel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cancel)!,
                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Assert(commands.IsEmpty && Button(window, "EnableAutoStartButton").IsKeyboardFocused, "Escape lost the source or changed startup");
            Review("EnableAutoStartButton");
            ShowExamAware(window, latest with { AutoStartRegistered = true });
            Assert(!confirm.IsVisible && commands.IsEmpty, "a changed login registration did not invalidate review");
            Review("DisableAutoStartButton");
            Assert(Submit("examaware.autostart.set", 8, "隔离操作完成").AutoStartEnabled == false, "wrong startup direction");
            auto.IsExpanded = false;

            Click(main, "ExamAwareConfigure", true);
            maintenance.IsExpanded = true;
            foreach (var (name, capability) in new[] { ("QuitButton", "examaware.quit"), ("ResetPairingButton", "examaware.pairing.reset") })
            {
                ShowExamAware(window, ready);
                Review(name);
                Click(main, "ExamAwareCancelReview", true);
                Assert(commands.IsEmpty && Button(window, name).IsKeyboardFocused, "cancel lost focus or sent a command");
                Review(name);
                ShowExamAware(window, latest);
                Click(window, "ConfirmReviewButton");
                Assert(commands.IsEmpty && !confirm.IsVisible && feedback.Text.Contains("重新确认"), "stale visible revision was submitted");
                // A newer revision that only the Host knows must still reject the original request.
                ShowExamAware(window, ready);
                Review(name);
                Submit(capability, 7, "配置已变化");
                Review(name);
                Submit(capability, 8, "隔离操作完成");
            }
            Review("ResetPairingButton");
            ShowExamAware(window, null);
            Click(window, "ConfirmReviewButton");
            Assert(commands.IsEmpty && !confirm.IsVisible, "lost connection left confirmation active");
            ShowExamAware(window, latest);
            Review("QuitButton");
            ShowExamAware(window, latest with { Player = new(true, [new("fixture", "opening", "新的放映")]) });
            Assert(commands.IsEmpty && !confirm.IsVisible, "new presentation did not revoke pending quit");
            ShowExamAware(window, latest);
            Review("QuitButton");
            Click(main, "ExamAwareBack", true);
            Assert(Button(window, "QuitButton").IsKeyboardFocused && maintenance.IsExpanded, "back lost the maintenance section");
            Review("QuitButton");
            Click(main, "HomeTab", true);
            Click(main, "HomeOpenExamAware", true);
            PumpUntil(() => Button(window, "QuitButton").IsEnabled, "workspace did not resume");
            Assert(commands.IsEmpty && !confirm.IsVisible && ((TextBox)window.FindName("Executable")).Text == "unsaved-fixture.exe",
                "leaving and returning revived consent or lost the path draft");
            Checks.Add("Single-window ExamAware review: schedule and saved path, cancel and Esc, stale configuration, active session, plan ID, reconnect, server revision conflict, no replay");
        }
        finally
        {
            main.Close(); stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
    private static void RunExamAwareLostReplyCheck()
    {
        string pipe = "NPEduTools.Test.examaware-ui." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var window = new ExamAwareWindow(pipe);
        try
        {
            Exercise(window, owner =>
            {
                Assert(!((WrapPanel)owner.FindName("Actions")).IsEnabled, "unconfirmed initial backend permits commands");
                ShowExamAware(window, ReadyExamAware());
                Assert(Button(owner, "PresentPlanButton").IsEnabled && Button(owner, "EnableAutoStartButton").IsEnabled, "confirmed idle bridge did not enable configured operations");
                async Task<HostRequest> Read()
                {
                    await server.WaitForConnectionAsync(timeout.Token);
                    return await Protocol.ReadAsync<HostRequest>(server, timeout.Token);
                }
                var read = Read();
                var command = RunExamAware(window, "examaware.start");
                PumpUntil(() => read.IsCompleted, "start did not reach the isolated fake Host");
                var request = read.GetAwaiter().GetResult();
                Assert(request.Capability == "examaware.start" && Protocol.Validate(request) is null, "unexpected isolated command");
                bool presentWhileBusy = Button(owner, "PresentPlanButton").IsEnabled;
                Snapshot(owner, "examaware-pending.png");
                server.Disconnect();
                PumpUntil(() => command.IsCompleted, "lost start response did not settle");
                command.GetAwaiter().GetResult();
                Snapshot(owner, "examaware-unconfirmed.png");
                Assert(((TextBlock)owner.FindName("Connection")).Text.Contains("未确认"), "lost operation reply leaves the old connected bridge state visible");
                Assert(!presentWhileBusy && !Button(owner, "PresentPlanButton").IsEnabled && !Button(owner, "EnableAutoStartButton").IsEnabled,
                    "pending/lost command still permits presentation or startup changes");
                Assert(((TextBlock)owner.FindName("AutoStartText")).Text.Contains("未知") &&
                    ((TextBlock)owner.FindName("PlayerStateText")).Text.Contains("未知"), "lost reply preserves old startup/player facts");
                Assert(typeof(ExamAwareWindow).GetField("_prepared", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window) is null,
                    "lost reply retains an actionable prepared plan");
                var blocked = RunExamAware(window, "examaware.start");
                Assert(blocked.IsCompleted, "unknown state attempted a new start request");
                owner.Width = 650; owner.Height = 540;
                ((TextBlock)owner.FindName("Connection")).BringIntoView(); owner.UpdateLayout();
                Snapshot(owner, "examaware-disconnected-connection.png");
                ((TextBlock)owner.FindName("PlanSummaryText")).BringIntoView(); owner.UpdateLayout();
                Snapshot(owner, "examaware-disconnected-plan.png");
                Checks.Add("Real examination window and fake pipe: pending operation gates presentation; lost reply shows unknown connection/startup/player and disables commands");
                var path = (TextBox)owner.FindName("Executable");
                path.Text = "edited-fixture.exe";
                ShowExamAware(window, ReadyExamAware() with { BridgeState = "Disconnected", Message = "隔离桥接未连接", CanPresent = false, CanSetAutoStart = false });
                Assert(((WrapPanel)owner.FindName("Actions")).IsEnabled && ((WrapPanel)owner.FindName("PairingActions")).IsEnabled &&
                    !Button(owner, "PreparePlanButton").IsEnabled, "known Host without a bridge blocks repair or enables presentation");
                ShowExamAware(window, ReadyExamAware());
                Assert(path.Text == "edited-fixture.exe" && Button(owner, "PresentPlanButton").IsEnabled && Button(owner, "QuitButton").IsEnabled,
                    "fresh idle bridge does not restore controls or overwrites the path draft");
                typeof(ExamAwareWindow).GetField("_allowPreparedPlan", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, false);
                ShowExamAware(window, ReadyExamAware());
                Assert(!Button(owner, "PresentPlanButton").IsEnabled && Button(owner, "PreparePlanButton").IsEnabled,
                    "an invalid local replacement file re-enables the old prepared plan");
                Checks.Add("A fresh disconnected bridge allows repair; an idle bridge restores controls without overwriting path edits; invalid-file gate still rejects an old prepared plan; 650x540 layout");
                window.Shutdown();
            });
        }
        finally { window.Shutdown(); }
    }
    private static void RunExamAwareOrderingCheck(bool invalidOld = false)
    {
        string pipe = "NPEduTools.Test.examaware-order." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        NamedPipeServerStream Server() => new(pipe, PipeDirection.InOut, 2,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        async Task<HostRequest> Read(NamedPipeServerStream server)
        {
            await server.WaitForConnectionAsync(timeout.Token);
            return await Protocol.ReadAsync<HostRequest>(server, timeout.Token);
        }
        using var oldStatus = Server();
        var window = new ExamAwareWindow(pipe);
        var original = ReadyExamAware();
        var prepared = ReadyExamAware("隔离新方案");
        string file = Path.GetTempFileName();
        File.WriteAllBytes(file, ExamPlanBytes("隔离新方案"));
        try
        {
            Exercise(window, owner =>
            {
                string Summary() => ((TextBlock)owner.FindName("PlanSummaryText")).Text;
                ShowExamAware(window, original);
                var oldRead = Read(oldStatus);
                PumpUntil(() => oldRead.IsCompleted, "initial examination poll did not reach the fake pipe");
                var oldRequest = oldRead.GetAwaiter().GetResult();
                Assert(oldRequest.Capability == "examaware.status", "unexpected initial request");
                using var commandServer = Server();
                async Task ReplyToPrepare()
                {
                    var request = await Read(commandServer);
                    Assert(request.Capability == "examaware.plan" && request.ExamPlan?.Action == "prepare" && request.ExpectedRevision == 7 && Protocol.Validate(request) is null,
                        "plan command lost its expected revision or protocol bounds");
                    prepared = prepared with
                    {
                        PlanOperation = new(request.RequestId, "Prepared", "隔离方案已校验"),
                        PreparedPlan = prepared.PreparedPlan! with
                        {
                            Sha256 = Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(request.ExamPlan!.DataBase64!)))
                        }
                    };
                    await Protocol.WriteAsync(commandServer, new HostResponse(Protocol.Version, request.RequestId,
                        "Accepted", null, "隔离方案校验回执", ExamAware: prepared), timeout.Token);
                }
                var reply = ReplyToPrepare();
                // The fake Host returns a summary tied to the selected file and the received request ID.
                var command = SelectExamPlanForTest(window, file);
                PumpUntil(() => command.IsCompleted && reply.IsCompleted, "isolated plan response did not finish");
                command.GetAwaiter().GetResult(); reply.GetAwaiter().GetResult();
                Assert(Summary().Contains("隔离新方案"), "new preparation receipt did not render");
                var oldReply = Protocol.WriteAsync(oldStatus, new HostResponse(Protocol.Version, invalidOld ? Guid.NewGuid() : oldRequest.RequestId,
                    "Succeeded", null, "较早的隔离状态", ExamAware: original), timeout.Token);
                PumpUntil(() => oldReply.IsCompleted, "old examination status reply did not finish");
                oldReply.GetAwaiter().GetResult(); commandServer.Dispose();
                using var freshStatus = Server();
                var freshRead = Read(freshStatus);
                PumpUntil(() => freshRead.IsCompleted || Summary().Contains("隔离旧方案"), "poll did not continue after the old reply");
                oldStatus.Dispose();
                Snapshot(owner, invalidOld ? "examaware-after-old-invalid-query.png" : "examaware-after-old-query.png");
                Assert(Summary().Contains("隔离新方案") && !Summary().Contains("隔离旧方案"), "an older poll restored the previous exam plan after a new preparation receipt");
                var playing = prepared with { Player = new(true, [new("fixture-session", "ready", "隔离已放映")]) };
                var freshRequest = freshRead.GetAwaiter().GetResult();
                var freshReply = Protocol.WriteAsync(freshStatus, new HostResponse(Protocol.Version, freshRequest.RequestId,
                    "Succeeded", null, "新放映状态", ExamAware: playing), timeout.Token);
                PumpUntil(() => freshReply.IsCompleted, "fresh examination status reply did not finish");
                freshReply.GetAwaiter().GetResult();
                PumpUntil(() => ((TextBlock)owner.FindName("PlayerStateText")).Text.Contains("隔离已放映"), "current player snapshot did not render");
                Assert(!Button(owner, "PresentPlanButton").IsEnabled, "an active presentation permits a second presentation");
                Checks.Add((invalidOld ? "Old invalid query: " : "") + "Real status/plan request ordering retains revision checking and the new prepared summary; fresh active-player status blocks duplicate presentation");
                using var brokenStatus = Server();
                async Task DropStatus()
                {
                    var request = await Read(brokenStatus);
                    Assert(request.Capability == "examaware.status", "unexpected poll after a current presentation");
                    brokenStatus.Disconnect();
                }
                var loss = DropStatus();
                PumpUntil(() => loss.IsCompleted && ((TextBlock)owner.FindName("Connection")).Text.Contains("未确认"), "current poll loss does not clear the old bridge state");
                loss.GetAwaiter().GetResult();
                Assert(!Button(owner, "PresentPlanButton").IsEnabled && ((TextBlock)owner.FindName("PlanSummaryText")).Text.Contains("未知"),
                    "current polling loss treats the old prepared summary as current");
                Checks.Add("Real current status poll loss clears actionable preparation and displays unknown presentation state");
                window.Shutdown();
            });
        }
        finally { window.Shutdown(); File.Delete(file); }
    }
    private static void RunExamAwareExportCheck()
    {
        string pipe = "NPEduTools.Test.examaware-export." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string blocker = System.IO.Path.Combine(_output, "export-blocker-" + Guid.NewGuid().ToString("N"));
        string output = System.IO.Path.Combine(_output, "synthetic-pairing-" + Guid.NewGuid().ToString("N") + ".json");
        var window = new ExamAwareWindow(pipe);
        async Task Reply(bool lose = false)
        {
            await server.WaitForConnectionAsync(timeout.Token);
            var request = await Protocol.ReadAsync<HostRequest>(server, timeout.Token);
            Assert(request.Capability == "examaware.pairing.get", "export used an unexpected capability");
            if (!lose)
                await Protocol.WriteAsync(server, new HostResponse(Protocol.Version, request.RequestId,
                    "Succeeded", null, "隔离配对", ExamAware: ReadyExamAware() with { Message = "隔离最新桥接状态" },
                    ExamAwarePairing: new(1, "127.0.0.1", 12345, "fixture-not-a-real-key")), timeout.Token);
            server.Disconnect();
        }
        Task Export(string path) => (Task)typeof(ExamAwareWindow).GetMethod("ExportPairingAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [path])!;
        try
        {
            System.IO.File.WriteAllText(blocker, "synthetic file blocks a child path");
            Exercise(window, owner =>
            {
                ShowExamAware(window, ReadyExamAware());
                var reply = Reply();
                var export = Export(System.IO.Path.Combine(blocker, "pairing.json"));
                PumpUntil(() => export.IsCompleted && reply.IsCompleted, "export file failure did not finish");
                export.GetAwaiter().GetResult(); reply.GetAwaiter().GetResult();
                Assert(((TextBlock)owner.FindName("Message")).Text.Contains("未能导出") &&
                    ((TextBlock)owner.FindName("Connection")).Text == "隔离最新桥接状态" && Button(owner, "QuitButton").IsEnabled,
                    "local file-write failure falsely marks the backend disconnected or leaves confirmed controls disabled");
                AssertNoCredentialText(owner, "fixture-not-a-real-key");
                reply = Reply(true); export = Export(output);
                PumpUntil(() => export.IsCompleted && reply.IsCompleted, "lost export response did not finish");
                export.GetAwaiter().GetResult(); reply.GetAwaiter().GetResult();
                Assert(!System.IO.File.Exists(output) && !Button(owner, "QuitButton").IsEnabled &&
                    ((TextBlock)owner.FindName("Connection")).Text.Contains("未确认"), "lost export response claims connection or creates a pairing file");
                AssertNoCredentialText(owner, "fixture-not-a-real-key");
                Checks.Add("Pairing export: local file failure retains a freshly confirmed bridge; transport failure shows unknown state and writes no pairing file; no real credentials or plaintext credential display");
                window.Shutdown();
            });
        }
        finally
        {
            window.Shutdown();
            System.IO.File.Delete(blocker);
            if (System.IO.File.Exists(output)) System.IO.File.Delete(output);
        }
    }
    private static void AssertNoCredentialText(DependencyObject root, string secret)
    {
        if (root is TextBlock tb) Assert(!tb.Text.Contains(secret, StringComparison.OrdinalIgnoreCase), "pairing credential leaked into TextBlock: " + tb.Name);
        if (root is TextBox box) Assert(!box.Text.Contains(secret, StringComparison.OrdinalIgnoreCase), "pairing credential leaked into TextBox: " + box.Name);
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            AssertNoCredentialText(System.Windows.Media.VisualTreeHelper.GetChild(root, i), secret);
    }
}
