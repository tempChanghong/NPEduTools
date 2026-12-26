using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunEmbeddedClassroomModeCheck()
    {
        string pipe = "NPEduTools.Test.classroom-mode-workspace." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var state = new ClassroomModeState(6, "Daily", Message: "已核实日常模式。",
            Actual: ClassroomExam().Recovery!.Startup, CheckedAt: DateTimeOffset.UtcNow, MatchesMode: true);
        int switches = 0, verifications = 0, setupReads = 0, remoteReads = 0;
        var pause = new RemoteExamStatus(new(1, true, null, Guid.NewGuid(), Guid.NewGuid(), true, "隔离许可"),
            7, true, Guid.NewGuid(), null, []);
        string mode = "deny";
        int loseRefresh = 0;
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();
        var thirdSession = Guid.NewGuid();
        RecordingState recording = new("Recording", "fixture", Control: new("Automatic", firstSession, "math", 0, 0));
        var now = DateTimeOffset.UtcNow;
        var entry = new RecordingExecution("math", Guid.Empty, DateOnly.FromDateTime(now.Date), false, now,
            now.AddMinutes(45), "数学", firstSession, "Recording", "fixture");
        var instance = Guid.NewGuid();
        var session = Guid.NewGuid();
        var version = new string('a', 64);
        var grants = new System.Collections.Concurrent.ConcurrentQueue<(Guid Request, Guid Ticket)>();
        var delayed = new TaskCompletionSource<HostResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        HostResponse? waiting = null;
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            var current = Volatile.Read(ref state);
            string rule = Volatile.Read(ref mode);
            var access = new NoiseProtectionState(rule == "default", true, instance, rule == "default" ? session : null,
                ManagementSource: "School", ClassroomPolicy: new(version, "default", "default", rule));
            switch (request.Capability)
            {
                case "remoteexam.status":
                    Interlocked.Increment(ref remoteReads);
                    return Task.FromResult(new HostResponse(1, request.RequestId, "Succeeded", null, "隔离暂停",
                        ClassroomMode: new(Mode: "Daily", MatchesMode: true), RemoteExam: pause));
                case "classroom.status":
                    return Task.FromResult(new HostResponse(1, request.RequestId, "Succeeded", null, current.Message, ClassroomMode: current, Recording: Volatile.Read(ref recording)));
                case "classroom.refresh":
                    if (Interlocked.Exchange(ref loseRefresh, 0) == 1) throw new System.IO.IOException("drop verification reply");
                    Interlocked.Increment(ref verifications);
                    Volatile.Write(ref state, current with { CheckedAt = DateTimeOffset.UtcNow, Message = "已重新核实实际设置，ClassIsland 仍在运行。" });
                    return Task.FromResult(new HostResponse(1, request.RequestId, "Accepted", null, "正在核实实际设置",
                        ClassroomMode: current with { Phase = "Checking" }));
                case "noise.management.command":
                    var command = request.NoiseManagement!;
                    Assert(command.Purpose == "switch-classroom-mode" && command.ClassroomPolicyVersion == version &&
                        command.InstanceId == instance && command.Secret == "synthetic-classroom-secret",
                        "mode grant lost its policy, credential or instance");
                    var ticket = Guid.NewGuid();
                    grants.Enqueue((command.TargetRequestId!.Value, ticket));
                    var grant = new HostResponse(1, request.RequestId, "Succeeded", null, "", NoiseProtection: access with { Ticket = ticket });
                    if (grants.Count == 1) { Volatile.Write(ref waiting, grant); return delayed.Task; }
                    return Task.FromResult(grant);
                case "classroom.set":
                    Assert(rule == "both" && grants.Last() == (request.RequestId, request.NoiseAuthorization) &&
                        request.ExpectedRevision == 8 && request.ClassroomMode is { Target: "Exam", SwitchRunning: true } change &&
                        change.StopAutomaticSession == thirdSession,
                        "the original confirmation or classroom policy was bypassed");
                    Interlocked.Increment(ref switches);
                    Volatile.Write(ref recording, recording with { Phase = "Saving" });
                    var incomplete = ClassroomExam();
                    Volatile.Write(ref state, incomplete with { Revision = 9, Message = "ExamAware2 已准备，ClassIsland 的弹窗阻止退出。",
                        RecentRequests = [request.RequestId], Runtime = new("Exam", incomplete.Actual!, DateTimeOffset.UtcNow) });
                    throw new System.IO.IOException("drop precisely the first switch response");
            }
            if (request.Capability.StartsWith("noise.management.status", StringComparison.Ordinal))
            {
                return Task.FromResult(new HostResponse(1, request.RequestId, "Succeeded", null, "隔离权限", NoiseProtection: access));
            }
            var setup = ClassroomSetupResponse(request.Capability) with { RequestId = request.RequestId };
            return Task.FromResult(setup);
        }, stop.Token));

        var main = IsolatedMainWindow(pipe);
        try
        {
            main.Show();
            PumpUntil(() => main.IsActive, "the isolated main window was not active");
            nint hwnd = new WindowInteropHelper(main).Handle;
            var homeEntry = Button(main, "HomeClassroomMode", true);
            Click(main, "HomeClassroomMode", true);
            Assert(main.FindName("ClassroomModeWorkspaceHost") is ContentControl { IsVisible: true, Content: WorkspacePanel }, "classroom mode opened a separate work window");
            var host = (ContentControl)main.FindName("ClassroomModeWorkspaceHost");
            var page = (ClassroomModeWindow)((WorkspacePanel)host.Content).Controller;
            typeof(ClassroomModeWindow).GetField("_setupCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page,
                SyntheticClassroomSetup((capability, _) =>
                {
                    Interlocked.Increment(ref setupReads);
                    return Task.FromResult(ClassroomSetupResponse(capability));
                }));
            Assert(new WindowInteropHelper(page).Handle == 0 && WorkspacePanel.DialogOwner(page) == main && new WindowInteropHelper(main).Handle == hwnd,
                "classroom mode did not share the original HWND and dialog owner");
            page.ReadExecution = id => entry.SessionId == id ? entry : null;
            var scroll = (ScrollViewer)page.FindName("ModeScroll");
            var details = (Expander)page.FindName("SetupDetails");
            var immediate = (CheckBox)page.FindName("SwitchRunning");
            var exam = Button(page, "ExamButton");
            var refresh = Button(page, "RefreshButton");
            var retry = Button(page, "RetryButton");
            var restore = Button(page, "RestoreButton");
            var feedback = (TextBlock)page.FindName("OperationFeedbackText");
            PumpUntil(() => exam.IsEnabled && Volatile.Read(ref setupReads) > 0, "embedded mode did not complete its initial read-only check");

            Capture(1040, 760, "ready", exam);
            Capture(840, 600, "ready", exam);
            Assert(page.ModeLabels.IsVisible && !page.StatusText.IsVisible && page.ActualCheckedAtText.IsVisible,
                "ready state repeated the confirmation or hid the verified timestamp");
            foreach (var item in new[] { page.SetupClassIslandButton, page.SetupAdminButton, page.SetupExamAwareButton })
                Assert(item.MinHeight >= 56, "setup action lost its touch target");
            main.MinWidth = 680;
            main.Width = 680;
            main.UpdateLayout();
            Assert(!page.ModeLabels.IsVisible && Grid.GetRow(page.ExamCard) == 0 &&
                Descendants<TextBlock>(page.ExamCard).Any(t => t.IsVisible && t.Text == "自动录课"),
                $"stacked exam choice must show its own labels and lead from daily mode, width={scroll.ActualWidth}, labels={page.ModeLabels.IsVisible}, exam={Grid.GetRow(page.ExamCard)}");
            Snapshot(main, "classroom-main-stacked.png");
            main.MinWidth = 840;
            main.Width = 840;
            main.UpdateLayout();
            var cancel = Button(page, "CancelModeReview");
            var confirm = Button(page, "ConfirmModeReview");
            Click(page, "DailyButton");
            PumpUntil(() => cancel.IsVisible, "daily review missing");
            Assert(page.ReviewChanges.Text.Contains("数学") && page.ReviewChanges.Text.Contains("录课继续") &&
                !confirm.Content.ToString()!.Contains("结束"), "matched daily suggested interrupting the recording");
            Snapshot(main, "keep-lesson.png");
            Click(main, "ClassroomConfirmReview", true);
            PumpUntil(() => verifications == 1 && exam.IsEnabled && !confirm.IsVisible, "matching daily check sent a mode change");
            Assert(switches == 0 && grants.IsEmpty, "read-only verification changed the mode");
            Click(main, "ClassroomExam", true);
            PumpUntil(() => cancel.IsVisible, "exam review missing");
            Assert(page.ReviewChanges.Text.Contains("数学") && page.ReviewChanges.Text.Contains("尝试保存") &&
                confirm.Content.ToString()!.Contains("结束录课"), "confirmation omitted the active lesson or promised a save");
            Snapshot(main, "end-lesson.png");
            entry = entry with { Subject = "语文", SessionId = secondSession };
            Volatile.Write(ref recording, recording with { Control = new("Automatic", secondSession, "chinese", 0, 0) });
            PumpUntil(() => !confirm.IsVisible && feedback.Text.Contains("未提交"), "changing only the recording left the previous review live");
            Assert(switches == 0 && exam.IsEnabled, "the previous lesson review sent a switch");
            Checks.Add("The same daily setup preserves the lesson. An exam review names the recording and expires on a new session even without a mode revision.");
            Click(main, "ClassroomExam", true);
            PumpUntil(() => cancel.IsVisible && cancel.IsKeyboardFocused, "missing settings-only review");
            Click(main, "ClassroomCancelReview", true);
            Assert(exam.IsVisible && exam.IsKeyboardFocused && switches == 0, "cancel lost focus or dispatched a mode request");
            immediate.IsChecked = true;
            Click(main, "ClassroomExam", true);
            PumpUntil(() => cancel.IsVisible, "missing hot switch review");
            Volatile.Write(ref state, state with { Revision = 7 });
            PumpUntil(() => !confirm.IsVisible && feedback.Text.Contains("未提交"), "changed revision did not invalidate review");
            Click(page, "ConfirmModeReview");
            Assert(switches == 0 && exam.IsVisible, "stale review issued a request");
            ConfirmExam();
            PumpUntil(() => feedback.Text.Contains("学校") && exam.IsEnabled, "classroom policy rejection was not visible on the page");
            Assert(Volatile.Read(ref switches) == 0, "a denied classroom command reached the Host");
            Capture(840, 600, "denied", exam);

            var verify = page.ModeVerification;
            void OpenVerification()
            {
                ConfirmExam();
                PumpUntil(() => verify.IsVisible, "mode switch did not present inline authorization");
                main.UpdateLayout();
                Assert(Window.GetWindow(verify) == main && new WindowInteropHelper(page).Handle == 0 &&
                    !page.ModeOverview.IsVisible && !confirm.IsVisible && verify.ManagementHeading.Text.Contains("即时切换到考试模式") &&
                    verify.TargetDetail.Text.Contains("正常退出") && Equals(verify.SubmitManagement.Content, "验证并即时切换"),
                    "the original runtime scope or main window was lost during authorization");
                CheckButtonCenters(main, verify.CancelManagement, verify.SubmitManagement);
            }
            void SubmitVerification()
            {
                verify.ManagementPassword.Password = "synthetic-classroom-secret";
                for (int i = 0; i < 2; i++)
                    verify.SubmitManagement.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(verify.ManagementPassword.Password.Length == 0, "submitted credential remained in the editor");
            }
            Volatile.Write(ref mode, "password");
            immediate.IsChecked = false;
            ConfirmExam();
            PumpUntil(() => verify.IsVisible && verify.ManagementPassword.IsKeyboardFocused, "settings verification did not focus the password");
            Assert(verify.TargetDetail.Text.Contains("不会自动退出") && Equals(verify.SubmitManagement.Content, "验证并应用设置"),
                "settings-only verification implied a runtime switch");
            verify.SubmitManagement.Focus();
            Assert(verify.SubmitManagement.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
                verify.ManagementPassword.IsKeyboardFocused, "Tab escaped verification to the page header");
            verify.ManagementPassword.Password = "discard-on-escape";
            verify.ManagementPassword.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(verify)!,
                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            PumpUntil(() => exam.IsKeyboardFocused && !verify.IsVisible, "Escape did not restore the settings action");
            Assert(verify.ManagementPassword.Password.Length == 0 && grants.IsEmpty, "Escape retained credentials or sent a grant");
            Checks.Add("Settings-only verification keeps Tab inside and returns focus to the initiating action on Escape.");
            immediate.IsChecked = true;
            Volatile.Write(ref mode, "default");
            OpenVerification();
            Assert(!verify.UsbHint.IsVisible && verify.PolicyHint.Text.Contains("定时监测"), "inherited interruption lost its scope");
            verify.ManagementPassword.Password = "discard-on-back";
            Click(main, "ClassroomModeBack", true);
            PumpUntil(() => exam.IsKeyboardFocused && !verify.IsVisible, "back did not return to the original action");
            Assert(verify.ManagementPassword.Password.Length == 0 && grants.IsEmpty && switches == 0,
                "back submitted an authorization or retained a password");

            Volatile.Write(ref mode, "both");
            OpenVerification();
            Assert(verify.UsbHint.IsVisible && verify.ManagementPassword.IsVisible, "both-factor verification lost one factor");
            Snapshot(main, "classroom-main-verification-840-600.png");
            SubmitVerification();
            PumpUntil(() => Volatile.Read(ref waiting) is not null, "missing authorization request");
            Click(main, "HomeNav");
            delayed.SetResult(waiting!);
            Click(main, "HomeClassroomMode", true);
            PumpUntil(() => exam.IsVisible && exam.IsEnabled && !verify.IsVisible, "navigation left the mode workspace locked");
            Assert(grants.Count == 1 && switches == 0, "leaving replayed the grant or switched classroom mode");
            Checks.Add("Mode verification retains the chosen action in the main window. Back clears the secret and leaving ignores a delayed ticket.");

            OpenVerification();
            Volatile.Write(ref state, state with { Revision = 8 });
            SubmitVerification();
            PumpUntil(() => feedback.Text.Contains("课堂状态已变化") && exam.IsEnabled, "stale grant did not require a fresh review");
            Assert(grants.Count == 2 && switches == 0, "stale authorization changed classroom mode");
            OpenVerification();
            entry = entry with { Subject = "物理", SessionId = thirdSession };
            Volatile.Write(ref recording, recording with { Control = new("Automatic", thirdSession, "physics", 0, 0) });
            SubmitVerification();
            PumpUntil(() => feedback.Text.Contains("当前录课已变化") && exam.IsEnabled, "changed recording did not invalidate the ticket");
            Assert(grants.Count == 3 && switches == 0 && !page.RecordingOutcome.IsVisible, "stale recording ticket sent a command or claimed a video");
            Checks.Add("A different lesson during verification invalidates the grant even with an unchanged classroom revision.");
            OpenVerification();
            SubmitVerification();
            PumpUntil(() => Volatile.Read(ref switches) == 1 && refresh.IsEnabled && feedback.Text.Contains("未收到后台结果"),
                "the lost response did not leave a read-only way to verify the original switch");
            Assert(grants.Count == 4 && !exam.IsEnabled && !retry.IsEnabled && !restore.IsEnabled, "an unverified switch still allowed a write");
            Capture(840, 600, "unconfirmed", refresh, feedback);

            PumpUntil(() => page.RecordingOutcome.IsVisible && page.RecordingOutcomeText.Text.Contains("正在保存"),
                "the mode acknowledgement was mistaken for a saved video");
            Snapshot(main, "saving-lesson.png");
            Volatile.Write(ref recording, recording with { Phase = "Idle", Control = null });
            entry = entry with { Phase = "Failed" };
            PumpUntil(() => page.RecordingOutcomeText.Text.Contains("未完成") && page.RecordingRecordsButton.IsVisible,
                "a failed recording lacks an in-window path to its record");
            entry = entry with { Phase = "Recorded", OutputFile = "fixture.mp4" };
            PumpUntil(() => page.RecordingOutcomeText.Text.Contains("视频已保存"), "confirmed video outcome was not shown");
            Checks.Add("During a lost switch acknowledgement the matching recording is shown as saving until its own receipt arrives.");

            int beforeSetup = Volatile.Read(ref setupReads);
            CheckReturn("ClassroomSetupClassIsland", "ReturnToClassroomCheck");
            CheckReturn("ClassroomSetupAdmin", "ReturnToClassroomCheck");
            CheckReturn("ClassroomSetupExamAware", "ExamAwareBack");
            PumpUntil(() => Volatile.Read(ref setupReads) > beforeSetup && refresh.IsEnabled, "return did not refresh setup or preserve verification");
            Assert(immediate.IsChecked == true && Volatile.Read(ref switches) == 1 && Volatile.Read(ref verifications) == 1,
                "configuration navigation cleared the option, replayed the original switch, or sent an unsolicited refresh command");
            Volatile.Write(ref loseRefresh, 1);
            Click(main, "ClassroomRefresh", true);
            PumpUntil(() => feedback.Text.Contains("未能核实实际设置"), "missing lost check result");
            PumpUntil(() => refresh.IsEnabled && feedback.Text.Contains("已重新连接"), "reconnected feedback still asks the user to wait");
            Assert(!retry.IsEnabled && !restore.IsEnabled && Equals(refresh.Content, "核实切换结果") &&
                Equals(page.SetupRefresh.Content, "检查软件配置"), "rechecking software could be mistaken for confirming the switch");
            scroll.ScrollToTop();
            Snapshot(main, "recheck-after-reconnect.png");
            Checks.Add("A failed verification followed by reconnection points to a single read-only switch check; no replay.");
            Click(main, "ClassroomRefresh", true);
            PumpUntil(() => refresh.IsEnabled && retry.IsEnabled && restore.IsEnabled, "verified partial result did not expose the recovery choices");
            Capture(1040, 760, "recovery", retry, feedback);
            Capture(840, 600, "recovery", retry, restore);
            Assert(!immediate.IsVisible && !exam.IsVisible && page.RecoveryText.IsVisible,
                "recovery should show the stored target and no new mode choices");
            Click(main, "ClassroomRestore", true);
            main.UpdateLayout();
            Assert(cancel.IsKeyboardFocused && ((TextBlock)page.FindName("ReviewChanges")).Text.Contains("日常模式") &&
                ((TextBlock)page.FindName("ReviewRuntime")).Text.Contains("保持原状"), "restore review lost the recovery target or scope");
            Snapshot(main, "classroom-main-restore-840-600.png");
            Click(main, "ClassroomModeBack", true);
            Assert(restore.IsKeyboardFocused && host.IsVisible, "Back did not return to the recovery action");
            Click(main, "ClassroomRetry", true);
            main.UpdateLayout();
            Assert(cancel.IsKeyboardFocused && ((TextBlock)page.FindName("ReviewTitle")).Text.Contains("考试模式"),
                "retry review lost its original runtime intent");
            cancel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(cancel)!,
                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Assert(retry.IsKeyboardFocused && !confirm.IsVisible, "Escape did not cancel retry and return focus");
            Volatile.Write(ref mode, "usb");
            Click(main, "ClassroomRestore", true);
            Click(main, "ClassroomConfirmReview", true);
            PumpUntil(() => verify.IsVisible && verify.CancelManagement.IsKeyboardFocused, "USB recovery lost safe initial focus");
            Assert(!verify.ManagementPassword.IsVisible && verify.UsbHint.IsVisible &&
                verify.ManagementTarget.Text.Contains("日常模式") && Equals(verify.SubmitManagement.Content, "验证并恢复"),
                "recovery verification lost the original target or showed a password");
            verify.CancelManagement.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            PumpUntil(() => restore.IsKeyboardFocused && !verify.IsVisible, "verification cancellation did not restore recovery focus");
            Volatile.Write(ref mode, "either");
            Click(main, "ClassroomRetry", true);
            Click(main, "ClassroomConfirmReview", true);
            PumpUntil(() => verify.IsVisible && verify.ManagementPassword.IsVisible, "retry did not offer a choice of factors");
            verify.ManagementPassword.Password = "discard-on-switch";
            verify.UsbChoice.IsChecked = true;
            Assert(verify.ManagementPassword.Password.Length == 0 && verify.UsbHint.IsVisible &&
                verify.ManagementHeading.Text.Contains("重试切换到考试模式") && Equals(verify.SubmitManagement.Content, "验证并重试"),
                "retry retained a password after switching to USB or lost the original intent");
            Click(main, "ClassroomModeBack", true);
            PumpUntil(() => retry.IsKeyboardFocused && !verify.IsVisible, "back did not restore retry focus");
            Assert(grants.Count == 4, "cancelling retry or restore issued a grant");
            Checks.Add("Recovery and retry show separate targets and actions. USB-only and either-factor cancellation send no grants.");
            CheckCaptionStateChanges(main, hwnd);
            Assert(Volatile.Read(ref switches) == 1 && Volatile.Read(ref verifications) == 2 && new WindowInteropHelper(page).Handle == 0,
                "an extra mode write or second native work window appeared");
            Click(main, "ClassroomModeBack", true);
            PumpUntil(() => !host.IsVisible && homeEntry.IsKeyboardFocused, "Back did not restore the homepage and original focus");
            Click(main, "SettingsTab", true);
            Click(main, "ConnectionsSettingsTab", true);
            main.UpdateLayout();
            var settingsEntry = Button(main, "SettingsClassroomMode", true);
            Click(main, "SettingsClassroomMode", true);
            Assert(host.IsVisible, "settings opened a separate classroom mode window");
            Click(main, "ClassroomModeBack", true);
            PumpUntil(() => !host.IsVisible && settingsEntry.IsKeyboardFocused, "Back did not restore the settings entry");
            Click(main, "NpepSettingsTab", true);
            main.RemoteExamSettings.Visibility = Visibility.Visible;
            main.RemoteExamSettings.IsExpanded = true;
            main.UpdateLayout();
            var remoteEntry = Button(main, "RemoteExamOpenClassroom", true);
            remoteEntry.BringIntoView();
            main.UpdateLayout();
            Reachable(main, remoteEntry);
            Click(main, "RemoteExamOpenClassroom", true);
            Assert(host.IsVisible && new WindowInteropHelper(main).Handle == hwnd,
                "remote exam shortcut did not reuse the classroom workspace");
            int beforeReturn = Volatile.Read(ref remoteReads);
            Click(main, "ClassroomModeBack", true);
            PumpUntil(() => !host.IsVisible && remoteEntry.IsKeyboardFocused && Volatile.Read(ref remoteReads) > beforeReturn &&
                main.RemoteExamModeText.Text == "课堂模式 · 日常", "Back lost the remote exam shortcut or skipped the fresh read");
            main.UpdateLayout();
            Reachable(main, remoteEntry);
            Assert(main.RemoteExamSettings.IsExpanded && main.NpepSettingsPanel.IsVisible && switches == 1 &&
                !main.RemoteExamEndButton.IsEnabled && main.RemoteExamRuntimeMessage.Text.Contains("学校已暂停"),
                "returning to remote exam closed the section or dispatched a switch");
            Checks.Add("Remote exam opens the existing classroom workspace and restores the school section and focus without applying settings.");
            Click(main, "OpenClassroomMode", true);
            Assert(host.IsVisible && ReferenceEquals(((WorkspacePanel)host.Content).Controller, page), "sidebar lost the original mode workspace");
            PumpUntil(() => restore.IsEnabled, "the recovery action did not return");
            Click(main, "ClassroomRestore", true);
            Assert(confirm.IsVisible, "recovery confirmation did not reopen");
            Click(main, "HomeTab", true);
            Click(main, "OpenClassroomMode", true);
            PumpUntil(() => restore.IsEnabled, "classroom mode could not resume after leaving review");
            Assert(!confirm.IsVisible && restore.IsVisible, "a stale confirmation survived navigation");
            Click(main, "CloseWindow", true);
            PumpUntil(() => !main.IsVisible, "the custom close button did not act on the main window");
            Checks.Add("Review stays on the page, defaults to cancellation and rejects stale revisions. Retry and restore retain their distinct scopes.");
            Checks.Add("Classroom mode has one HWND and shared caption controls; the three configuration links return to the original check and preserve the current option");
            Checks.Add("School policy denial sends no mutation. A lost response leaves one known switch and an explicit read-only verification; verified partial failure shows retry/recovery above the fold");

            void ConfirmExam()
            {
                Click(main, "ClassroomExam", true);
                PumpUntil(() => cancel.IsVisible && cancel.IsKeyboardFocused, "mode review must default to Cancel");
                main.UpdateLayout();
                Reachable(main, cancel);
                Reachable(main, confirm);
                Assert(new WindowInteropHelper(page).Handle == 0 && new WindowInteropHelper(main).Handle == hwnd &&
                    !Application.Current.Windows.OfType<Window>().Any(w => w != main && w.IsVisible),
                    "mode review opened another native window");
                Click(main, "ClassroomConfirmReview", true);
            }

            void CheckReturn(string entry, string back)
            {
                details.IsExpanded = true;
                main.UpdateLayout();
                var original = Button(main, entry, true);
                Click(main, entry, true);
                main.UpdateLayout();
                Assert(!host.IsVisible && new WindowInteropHelper(main).Handle == hwnd, "configuration did not open in the same main window");
                Click(main, back, true);
                PumpUntil(() => host.IsVisible && original.IsKeyboardFocused, "return did not focus the original configuration check: " + entry);
            }

            void Capture(int width, int height, string phase, Button primary, params FrameworkElement[] visible)
            {
                main.MinWidth = Math.Min(main.MinWidth, width);
                main.MinHeight = Math.Min(main.MinHeight, height);
                main.Width = width;
                main.Height = height;
                scroll.ScrollToTop();
                main.UpdateLayout();
                CheckCaptionHitTargets(main, hwnd);
                var buttons = new[] { Button(page, "DailyButton"), exam, refresh, retry, restore };
                Assert(buttons.Count(button => ReferenceEquals(button.Style, page.FindResource("TeacherPrimary"))) == 1 &&
                    ReferenceEquals(primary.Style, page.FindResource("TeacherPrimary")), "classroom mode did not identify one safe primary action");
                foreach (var control in visible.Prepend(primary))
                {
                    Rect bounds = control.TransformToAncestor(scroll).TransformBounds(new Rect(control.RenderSize));
                    Assert(control.IsVisible && bounds.Top >= 0 && bounds.Bottom <= scroll.ViewportHeight + 1,
                        $"{phase} control {control.Name} is clipped at {width}x{height}: {bounds.Bottom:F1}/{scroll.ViewportHeight:F1}");
                }
                Snapshot(main, $"classroom-main-{phase}-{width}-{height}.png");
            }
        }
        finally
        {
            if (main.IsVisible) main.Close();
            delayed.TrySetCanceled();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }
}
