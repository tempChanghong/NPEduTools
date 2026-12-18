using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunExitWorkspaceChecks()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try
        {
            foreach (var scenario in new[] { "Leave", "WrongAttempt", "Cancel", "LateGrant", "Changed", "Failed", "UsbRetry", "Offline", "Accepted", "Lost" })
                CheckWorkspaceExit(scenario);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void CheckWorkspaceExit(string scenario)
    {
        bool timed = scenario is not ("Cancel" or "LateGrant");
        bool wrongPassword = scenario is "Failed" or "UsbRetry";
        var pipe = "NPEduTools.Test.exit-workspace." + Guid.NewGuid().ToString("N");
        using var host = new Mutex(false, @"Local\" + pipe + ".Host");
        using var stop = new CancellationTokenSource();
        var main = PrivateWorkspace(pipe);
        var view = main.ExitVerification;
        var requests = new ConcurrentQueue<HostRequest>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticket = Guid.NewGuid();
        var access = new NoiseProtectionState(timed, true, Guid.NewGuid(), timed ? Guid.NewGuid() : null,
            ManagementSource: "School", ClassroomPolicy: new(new string('f', 64), "deny",
                scenario == "Cancel" ? "either" : scenario == "LateGrant" ? "usb" : "both"));
        StudyExitState? attempt = null;
        var server = Task.Run(() => WorkspaceProxy(pipe, async request =>
        {
            requests.Enqueue(request);
            HostResponse Success() => new(1, request.RequestId, "Succeeded", null, "fixture");
            switch (request.Capability)
            {
                case "classroom.status":
                    if (scenario == "Leave") await release.Task.WaitAsync(stop.Token);
                    return Success() with { ClassroomMode = new(Phase: "Idle") };
                case "recording.status": return Success() with
                {
                    Recording = new("Idle", "fixture"), Automatic = new(false, Guid.Empty, "fixture", null, [])
                };
                case "recording.automatic" when request.Automatic?.Action == "lease": return Success();
                case ClassroomActionAccess.StatusCapability: return Success() with { NoiseProtection = access };
                case "study.exit.begin":
                    Volatile.Write(ref attempt, new(scenario == "WrongAttempt" ? Guid.NewGuid() : request.RequestId, timed ? "Waiting" : "NotRequired", null,
                        scenario == "Offline" ? 1.5 : 30, 0, "Disabled", "NotRequired"));
                    return Success() with { StudyExit = attempt };
                case "study.exit.status":
                    if (scenario == "Offline") throw new IOException("simulated status loss");
                    var status = Volatile.Read(ref attempt);
                    if (status?.State == "Failed") await release.Task.WaitAsync(stop.Token);
                    return Success() with { StudyExit = status };
                case "noise.management.command":
                    if (scenario == "UsbRetry" && requests.Count(r => r.Capability == request.Capability) == 1)
                        return new(1, request.RequestId, "Rejected", "CLASSROOM_USB_REQUIRED", "缺少教师 U 盘");
                    if (wrongPassword)
                    {
                        Volatile.Write(ref attempt, attempt! with { State = "Failed", Reason = "WrongPassword" });
                        return new(1, request.RequestId, "Rejected", "MANAGEMENT_SECRET_INVALID", "口令错误");
                    }
                    if (timed) Volatile.Write(ref attempt, attempt! with { State = "Succeeded" });
                    await release.Task.WaitAsync(stop.Token);
                    if (scenario == "Lost") throw new IOException("simulated scoped grant loss");
                    return Success() with { NoiseProtection = access with { Ticket = ticket } };
                case "study.photos.flush": return Success();
                case "noise.management.prepare-exit":
                    return new(1, request.RequestId, "Rejected", "TestBoundary", "已核对模拟授权，测试到此结束。");
                default: return new(1, request.RequestId, "Rejected", "Unexpected", "未实现");
            }
        }, stop.Token));
        try
        {
            if (scenario == "Accepted")
            {
                WorkspaceCall(main, "InitializeRecording");
                var recording = WorkspaceField<RecordingClient>(main, "_recording");
                PumpUntil(() => recording.StateAvailable && recording.AutomaticAvailable, "missing synthetic recording status");
            }
            main.Show();
            SizeFixtureWindow(main, new Size(840, 600));
            var hwnd = new WindowInteropHelper(main).Handle;
            Click(main, "AboutNav");
            Click(main, "ExitButton");
            Assert(main.DecisionNotice.Text.Contains("无法取消") && !requests.Any(r => r.Capability == "study.exit.begin"),
                "timed attempt started before the explanation");
            Click(main, "DecisionContinue");
            if (scenario is "Leave" or "WrongAttempt")
            {
                if (scenario == "Leave")
                {
                    PumpUntil(() => requests.Any(r => r.Capability == "classroom.status"), "preflight did not start");
                    Click(main, "HomeNav");
                    release.SetResult();
                }
                PumpUntil(() => main.ExitButton.IsEnabled, "stale preflight did not settle");
                if (scenario == "Leave")
                    Assert(main.HomeMessage.Text.Contains("未继续退出") && !requests.Any(r => r.Capability == "recording.status"),
                        "leaving kept stale progress or continued preflight");
                Assert(!view.IsVisible && requests.Count(r => r.Capability == "study.exit.begin") == (scenario == "Leave" ? 0 : 1) &&
                    !requests.Any(r => r.Capability is "noise.management.command" or "noise.management.prepare-exit" or "host.stop"),
                    "leaving preflight or mismatched attempt started a new verification");
                Checks.Add("Stale preflight and unrelated attempts cannot authorize shutdown: " + scenario);
                return;
            }
            PumpUntil(() => view.IsVisible && view.SubmitManagement.IsEnabled, "no inline verification for " + scenario);
            main.UpdateLayout();
            Assert(Window.GetWindow(view) == main && !main.WorkspaceSidebarSurface.IsEnabled &&
                !Application.Current.Windows.OfType<Window>().Any(w => w != main && w.IsVisible) &&
                view.CancelManagement.IsVisible != timed && main.ExitCountdown.IsVisible == timed,
                "verification overlay, cancel policy or window ownership incorrect");
            CheckButtonCenters(main, view.SubmitManagement);
            if (scenario == "Cancel")
            {
                Assert(view.FactorChoices.IsVisible && view.PasswordChoice.IsChecked == true, "no factor choice");
                view.ManagementPassword.Password = "discard-on-switch";
                view.UsbChoice.IsChecked = true;
                Assert(!view.PasswordFields.IsVisible && view.UsbHint.IsVisible && view.ManagementPassword.Password.Length == 0,
                    "factor switch retained a password");
                CheckButtonCenters(main, view.CancelManagement, view.SubmitManagement);
                Snapshot(main, "exit-choice-840-600.png");
                KeyPress(view.CancelManagement, Key.Escape);
            }
            else
            {
                if (timed)
                {
                    Assert(view.ManagementPassword.IsVisible && view.UsbHint.IsVisible, "both-factor requirement lost");
                    view.ManagementPassword.Password = "isolated-exit-pass";
                    KeyPress(view.ManagementPassword, Key.Escape);
                    Press(view.CancelManagement);
                    main.Close();
                    Assert(main.IsVisible && view.IsVisible && !main.StudyNav.IsEnabled && main.ExitTimeBar.Value > 0,
                        "timed exit dismissed through the shell");
                }
                if (scenario == "Changed")
                {
                    Volatile.Write(ref attempt, attempt! with { VerificationRemainingSeconds = 10 });
                    PumpUntil(() => main.ExitTimeBar.Value <= 10 && main.ExitRemaining.Text.Contains("秒"), "missed Host time adjustment");
                    Assert(Equals(main.ExitRemaining.Foreground, main.FindResource("TeacherWarningBrush")), "no countdown warning");
                    Snapshot(main, "exit-deadline-840-600.png");
                    Volatile.Write(ref attempt, attempt! with { AttemptId = Guid.NewGuid() });
                }
                else if (scenario != "Offline")
                {
                    if (scenario == "Accepted")
                    {
                        view.ManagementPassword.Clear();
                        Snapshot(main, "exit-both-840-600.png");
                        view.ManagementPassword.Password = "isolated-exit-pass";
                    }
                    if (scenario == "Accepted") KeyPress(view.ManagementPassword, Key.Enter);
                    else Press(view.SubmitManagement);
                    Press(view.SubmitManagement);
                    PumpUntil(() => requests.Any(r => r.Capability == "noise.management.command"), "no exit grant request");
                    if (scenario == "UsbRetry")
                    {
                        PumpUntil(() => view.ManagementError.Text.Contains("U 盘") && view.SubmitManagement.IsEnabled,
                            "missing USB prevented retry");
                        Assert(view.ManagementPassword.Password.Length == 0 && !view.ManagementProgress.IsVisible,
                            "missing USB retained input or stale progress");
                        view.ManagementPassword.Password = "isolated-exit-pass";
                        Press(view.SubmitManagement);
                    }
                    if (wrongPassword)
                    {
                        PumpUntil(() => view.ManagementError.Text.Contains("口令未通过"), "wrong password not reported");
                        Assert(!view.SubmitManagement.IsEnabled, "wrong password allowed another timed attempt");
                        Press(view.SubmitManagement);
                        release.SetResult();
                    }
                    else
                    {
                        Assert(view.ManagementProgress.IsVisible && !view.ManagementError.IsVisible &&
                            view.ManagementPassword.Password.Length == 0 && !view.SubmitManagement.IsEnabled, "waiting looked like failure or retained input");
                        if (timed)
                            PumpUntil(() => main.ExitRemaining.Text.Contains("确认验证结果"), "success status overtook its ticket");
                        else Press(view.CancelManagement);
                        release.SetResult();
                    }
                }
            }
            PumpUntil(() => !view.IsVisible && main.ExitButton.IsEnabled, "verification did not settle: " + scenario, 8);
            Assert(main.WorkspaceSidebarSurface.IsEnabled && main.AboutPageView.IsVisible &&
                new WindowInteropHelper(main).Handle == hwnd && view.ManagementPassword.Password.Length == 0 &&
                requests.Count(r => r.Capability == "study.exit.begin") == 1 && !requests.Any(r => r.Capability == "host.stop"),
                "exit changed pages, retained a password or sent a stop");
            var grants = requests.Where(r => r.Capability == "noise.management.command").ToArray();
            int expectedGrants = scenario == "UsbRetry" ? 2 : scenario is "LateGrant" or "Accepted" or "Failed" or "Lost" ? 1 : 0;
            Assert(grants.Length == expectedGrants && grants.All(r => r.NoiseManagement is { Purpose: "maintenance" } command &&
                command.TargetRequestId == attempt?.AttemptId && command.SessionId == access.SessionId &&
                command.InstanceId == access.InstanceId && command.ClassroomPolicyVersion == access.ClassroomPolicy!.Version &&
                command.Secret == (timed ? "isolated-exit-pass" : null)), "incorrect exit target, factor or repeated submission");
            var prepared = requests.Where(r => r.Capability == "noise.management.prepare-exit").ToArray();
            Assert(scenario == "Accepted" ? prepared.Length == 1 && prepared[0].RequestId == attempt?.AttemptId &&
                prepared[0].NoiseAuthorization == ticket : prepared.Length == 0, "unconfirmed or cancelled grant reached exit preparation");
            if (wrongPassword) Assert(main.ExitFeedbackText.Text.Contains("未通过"), "lost failed attempt");
            if (scenario == "Offline") Assert(main.ExitFeedbackText.Text.Contains("时间已到"), "lost bounded offline deadline");
            Checks.Add("Visible exit in original workspace with private Host and no shutdown: " + scenario);
        }
        finally
        {
            release.TrySetResult();
            view.Cancel();
            main.Close();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }

        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    }
}
