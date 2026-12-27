using System.Windows;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static extern int CloakTestDesktop(nint window, int attribute, ref int value, int size);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int DesktopFixtureStyle(nint window, int index);

    private static void RunBanjianExitChecks()
    {
        foreach (string scenario in new[] { "normal", "empty", "write-failed", "timeout", "early" })
        {
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { typeof(Program).Assembly.Location, "--banjian-exit-fixture", scenario }
            };
            using var child = System.Diagnostics.Process.Start(start)!;
            using var watcher = System.Diagnostics.Process.GetProcessById(child.Id);
            _ = watcher.Handle;
            if (scenario == "early") Assert(child.WaitForExit(5000), "Fixture exits first");
            var output = child.StandardOutput.ReadToEndAsync();
            var closing = StudyWindow.CloseBanjianProcessAsync(child, 0);
            Assert(closing.Wait(6500) && watcher.WaitForExit(1000), $"Controlled return completes for {scenario}");
            Assert((output.Result.Trim() == "fixture flushed") == (scenario == "normal"), $"Fixture outcome for {scenario}");
            int code = watcher.ExitCode;
            Assert((code == 0) == (scenario is "normal" or "empty" or "write-failed"), $"Exit code for {scenario}");
            string? status = StudyWindow.BanjianExitStatus(true, code);
            Assert(code == 0 ? status == "班笺已关闭。" : status?.Contains("检查作业") == true,
                $"Report only observed closure or abnormal exit for {scenario}");
            Checks.Add($"Controlled exit ({scenario}): {status}");
        }
        Assert(StudyWindow.BanjianExitStatus(false, 0) is null, "Reading needs no save feedback");
        Checks.Add("Reading needs no save feedback");

        // Borrow a private test window only. Never enumerate or take over a desktop Banjian instance.
        var study = new StudyWindow("NPEduTools.Test.return." + Guid.NewGuid().ToString("N"), () => { }, muted: true);
        var desktop = new Window { ShowActivated = false, ShowInTaskbar = false };
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(desktop).EnsureHandle();
            int cloak = 1;
            Assert(CloakTestDesktop(handle, 13, ref cloak, sizeof(int)) == 0, "Cloak the private borrowing fixture");
            desktop.Show();
            using var owner = System.Diagnostics.Process.GetCurrentProcess();
            foreach (string title in new[] { "班笺 · 离线预览", "班笺 · 独立配置", "班笺 · 自习", "打开文件" })
            {
                desktop.Title = title;
                Assert(StudyWindow.FindBorrowedBanjianWindow(owner, Environment.ProcessPath!) == 0, $"Cannot borrow {title}");
            }
            desktop.Title = "班笺";
            Assert(StudyWindow.FindBorrowedBanjianWindow(owner, "another-installation.exe") == 0,
                "A matching title cannot cross installations");
            Assert(StudyWindow.FindBorrowedBanjianWindow(owner, Environment.ProcessPath!) == handle &&
                StudyWindow.OwnsBanjianWindow(owner, handle) && !StudyWindow.OwnsBanjianWindow(null, handle),
                "Only the matching desktop process owns the borrowed window");
            Checks.Add("Preview, alternate profile, controlled and picker windows are excluded from borrowing");
            bool closed = false;
            desktop.Closed += (_, _) => closed = true;
            void SetField(string name, object value) => typeof(StudyWindow).GetField(name, flags)!.SetValue(study, value);
            foreach (bool originallyTopmost in new[] { false, true })
            {
                desktop.Topmost = false;
                desktop.Topmost = true;
                SetField("_borrowedBanjianWindow", handle);
                SetField("_borrowedBanjianProcess", System.Diagnostics.Process.GetCurrentProcess());
                SetField("_borrowedWasTopmost", originallyTopmost);
                typeof(StudyWindow).GetMethod("CloseBanjian", flags)!.Invoke(study, null);
                Assert(!closed && ((DesktopFixtureStyle(handle, -20) & 8) != 0) == originallyTopmost,
                    "Releasing an independent desktop must restore its original topmost state");
            }
            Checks.Add("Borrowed desktop survives return with both initial topmost states preserved");

            // A denial can retire the owner while the exit-3 transition is waiting.
            // Use an already exited fixture so no real desktop can be selected.
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { typeof(Program).Assembly.Location, "--banjian-exit-fixture", "early" }
            };
            var exited = System.Diagnostics.Process.Start(start)!;
            Assert(exited.WaitForExit(5000), "Fixture must exit before handing off");
            var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var now = DateTimeOffset.UtcNow;
            var target = new StudyBanjianOpen(Guid.NewGuid(), "fixture", new(now, now.AddMinutes(1)), null, null);
            SetField("_banjianProcess", exited);
            SetField("_checkingBanjianPermit", exited);
            SetField("_permitRefresh", refresh.Task);
            var transition = (Task)typeof(StudyWindow).GetMethod("BorrowAfterConflictAsync", flags)!
                .Invoke(study, [exited, target, Guid.NewGuid()])!;
            Assert(!transition.IsCompleted, "Borrowing must wait for the previous lease response");
            typeof(StudyWindow).GetMethod("CloseBanjian", flags)!.Invoke(study, null);
            refresh.SetResult();
            PumpUntil(() => transition.IsCompleted, "Retired lease transition did not finish.");
            transition.GetAwaiter().GetResult();
            Assert(typeof(StudyWindow).GetField("_borrowedBanjianProcess", flags)!.GetValue(study) is null,
                "A late refresh must not borrow a window for a retired session");
            Checks.Add("Closing during lease refresh prevents a late borrow");
            typeof(StudyWindow).GetField("_borrowedBanjianWindow", flags)!.SetValue(study, handle);
            typeof(StudyWindow).GetField("_borrowedBanjianProcess", flags)!.SetValue(study, System.Diagnostics.Process.GetCurrentProcess());
            typeof(StudyWindow).GetField("_banjianEditMode", flags)!.SetValue(study, true);
            study.Shutdown();
            Assert(!closed && new System.Windows.Interop.WindowInteropHelper(desktop).Handle == handle &&
                typeof(StudyWindow).GetField("_borrowedBanjianProcess", flags)!.GetValue(study) is null,
                "Borrowed window survives study shutdown");
            Checks.Add("Study shutdown releases the borrowed window without closing it");
        }
        finally { desktop.Close(); }
    }

    private static void RunStudyPreemptionChecks()
    {
        string pipe = "NPEduTools.Test.study-preemption." + Guid.NewGuid().ToString("N");
        var protection = new NoiseProtectionState(
            Protected: true,
            Configured: true,
            InstanceId: Guid.NewGuid(),
            SessionId: null);

        StudyWindow? scheduled = null;
        StudyWindow? manual = null;
        NoiseManagementDialog? scheduledDialog = null;
        NoiseManagementDialog? manualDialog = null;
        NoiseManagementDialog? otherDialog = null;

        try
        {
            scheduled = new StudyWindow(pipe, () => { }, muted: true, manual: false)
            {
                ShowActivated = false,
                Width = 320,
                Height = 200
            };
            manual = new StudyWindow(pipe, () => { }, muted: true, manual: true)
            {
                ShowActivated = false,
                Width = 320,
                Height = 200
            };

            scheduledDialog = new NoiseManagementDialog(
                scheduled,
                pipe,
                protection,
                new HostRequest(Protocol.Version, Guid.NewGuid(), "study.banjian"))
            {
                ShowActivated = false
            };
            manualDialog = new NoiseManagementDialog(
                manual,
                pipe,
                protection,
                new HostRequest(Protocol.Version, Guid.NewGuid(), "manual.study.banjian"))
            {
                ShowActivated = false
            };
            otherDialog = new NoiseManagementDialog(
                scheduled,
                pipe,
                protection,
                new HostRequest(Protocol.Version, Guid.NewGuid(), "classroom.set",
                    ClassroomMode: new ClassroomModeCommand("Exam")))
            {
                ShowActivated = false
            };

            Assert(scheduledDialog.IsStudyBanjianAuthorizationFor(scheduled),
                "scheduled study window must match its own study.banjian dialog");
            Assert(!scheduledDialog.IsStudyBanjianAuthorizationFor(manual),
                "manual study window must not treat scheduled study.banjian dialog as its own");
            Assert(!scheduledDialog.IsStudyBanjianAuthorizationFor(null),
                "null target must not exempt a study.banjian dialog");

            Assert(manualDialog.IsStudyBanjianAuthorizationFor(manual),
                "manual study window must match its own manual.study.banjian dialog");
            Assert(!manualDialog.IsStudyBanjianAuthorizationFor(scheduled),
                "scheduled study window must not treat manual.study.banjian dialog as its own");

            Assert(!otherDialog.IsStudyBanjianAuthorizationFor(scheduled),
                "non-banjian NoiseManagementDialog must never be exempted");

            // Simulate repeated 500ms polling cycles while the user enters the password on the study window.
            for (int cycle = 0; cycle < 5; cycle++)
            {
                Assert(!MainWindow.ShouldBlockStudyPresentation(
                        commonBlocked: false,
                        [(true, scheduledDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                    $"scheduled study polling must stay unblocked during own banjian dialog (cycle {cycle})");

                Assert(!MainWindow.ShouldBlockStudyPresentation(
                        commonBlocked: false,
                        [(true, manualDialog.IsStudyBanjianAuthorizationFor(manual))]),
                    $"manual study polling must stay unblocked during own banjian dialog (cycle {cycle})");
            }

            // Cross-window, non-banjian, and higher-priority preemption rules must still block.
            Assert(MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: false,
                    [(true, manualDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                "sibling study window's banjian dialog must still block the other study window");
            Assert(MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: false,
                    [(true, scheduledDialog.IsStudyBanjianAuthorizationFor(manual))]),
                "scheduled study window's banjian dialog must still block manual study window");
            Assert(MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: false,
                    [(true, otherDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                "visible non-banjian NoiseManagementDialog must still block study presentation");
            Assert(MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: true,
                    [(true, scheduledDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                "notifications, exit, onboarding, and priority flags must override own banjian dialog");
            Assert(!MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: false,
                    [(false, otherDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                "hidden non-banjian dialog must not block study presentation");
        }
        finally
        {
            otherDialog?.Close();
            manualDialog?.Close();
            scheduledDialog?.Close();
            manual?.Shutdown();
            scheduled?.Shutdown();
        }
    }
}
