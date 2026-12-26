using System.IO.Pipes;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Core;
internal static partial class Program
{
    private static IEnumerable<DependencyObject> ExitVisuals(DependencyObject node)
    {yield return node;for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)foreach(var child in ExitVisuals(VisualTreeHelper.GetChild(node,i)))yield return child;}
    private static void CheckSilentStudyRecovery()
    {
        var pipe = "NPEduTools.Test.silent-recovery." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var main = PrivateWorkspace(pipe);
        var reads = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var recovery = new StudyExitState(Guid.NewGuid(), "Failed", "ProcessRecovery", 0, 30, "Captured", "SavedLocal");
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            reads.Enqueue(request.Capability);
            var state = request.Capability == "study.recovery.status" ? recovery :
                new StudyExitState(Guid.Empty, "NotRequired", null, 0, 0, "Unavailable", "NotRequired");
            return Task.FromResult(new HostResponse(1, request.RequestId, "Succeeded", null, "fixture", StudyExit: state));
        }, stop.Token));
        try
        {
            var poll = (Task)typeof(MainWindow).GetMethod("PollStudyExitAsync", WorkspaceFlags)!.Invoke(main, [false])!;
            PumpUntil(() => poll.IsCompleted, "exit poll did not finish");
            poll.GetAwaiter().GetResult();
            Assert(reads.SequenceEqual(["study.exit.status"]), "recovery still polled as an exit warning");
            Assert(!StudyExitWarningWindow.AppliesTo(recovery), "legacy recovery status raised a warning");
            WorkspaceCall(main, "ShowStudyExitWarning", recovery);
            Assert(WorkspaceField<StudyExitWarningWindow>(main, "_exitWarning") is null &&
                !WorkspaceField<HashSet<Guid>>(main, "_shownExitWarnings").Contains(recovery.AttemptId),
                "recovery occupied an exit warning slot");
            foreach (string reason in new[] { "Timeout", "WrongPassword" })
            {
                var failure = recovery with { Reason = reason };
                Assert(StudyExitWarningWindow.AppliesTo(failure) &&
                    !StudyExitWarningWindow.AppliesTo(failure with { WarningRemainingSeconds = 0 }),
                    "exit warning no longer follows its original deadline: " + reason);
            }
            Checks.Add("Recovery stays silent and leaves the warning slot free for wrong passwords and timeouts.");
        }
        finally
        {
            main.Close();
            stop.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }

    private static void RunStudyExitChecks()
    {
        var prior=SynchronizationContext.Current;SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try {
            CheckSilentStudyRecovery();
            var owner=new Window{Left=5000,Top=5000,Width=600,Height=400,ShowActivated=false};owner.Show();
            try { CheckStudyWarning(owner); CheckWarningDeadline(owner); }
            finally { owner.Close(); }
            RunExitDialogCheck(false);RunExitDialogCheck(true);RunColdTrayExitCheck();RunNoiseManagementChecks();
            RunScheduledStopSafetyChecks();
        }finally{SynchronizationContext.SetSynchronizationContext(prior);}
    }
    private static void CheckStudyWarning(Window owner)
    {
        var original = new StudyExitState(Guid.NewGuid(), "Failed", "Timeout", 0, 30, "Captured", "Stored");
        var current = original;
        int reads = 0;
        var warning = new StudyExitWarningWindow(owner, original, () =>
        {
            reads++;
            return Task.FromResult<StudyExitState?>(current);
        }) { Left = 5000, Top = 5000, Topmost = false, ShowActivated = false };
        void NextRead()
        {
            var count = reads;
            PumpUntil(() => reads > count, "no status read");
        }
        void CheckSize(int width, int height, string file)
        {
            SizeFixtureWindow(warning, new Size(width, height));
            Assert(Math.Abs(warning.ActualWidth - width) <= 1 && Math.Abs(warning.ActualHeight - height) <= 1,
                $"unexpected warning viewport {warning.ActualWidth}x{warning.ActualHeight}");
            Snapshot(warning, file);
            var languages = RelativeBounds(warning.Languages, warning);
            var details = RelativeBounds(warning.Details, warning);
            var footer = RelativeBounds(warning.Footer, warning);
            Assert(width < height ? languages.Bottom <= details.Top :
                languages.Right <= details.Left && languages.Width > details.Width, "language and status sections overlap");
            Assert(details.Bottom <= footer.Top && languages.Bottom <= footer.Top &&
                RelativeBounds(warning.Countdown, warning).Right <= RelativeBounds(warning.TimeBar, warning).Left &&
                warning.TimeBar.ActualWidth > 150, "footer obscured or countdown clipped");
            var screen = new Rect(warning.RenderSize);
            var bar = RelativeBounds(warning.TimeBar, warning);
            // Transforming shared edges through the Viewbox can introduce floating-point roundoff.
            Assert(Rect.Inflate(screen, 1e-6, 1e-6).Contains(footer) && Rect.Inflate(footer, 1e-6, 1e-6).Contains(bar),
                $"progress outside the footer or screen: {bar}, {footer}, {screen}");
            Checks.Add($"Warning {width}x{height} DIP: footer bottom {footer.Bottom:R}, bar right {bar.Right:R}, footer right {footer.Right:R}.");
            foreach (var text in ExitVisuals(warning).OfType<TextBlock>())
            {
                Assert(screen.Contains(RelativeBounds(text, warning)) && LayoutInformation.GetLayoutClip(text) is null,
                    $"warning text clipped at {width}x{height}: {text.Text}");
                Assert(text.Foreground is SolidColorBrush { Color: var color } && color == Colors.White,
                    "warning text lost its white foreground");
            }
        }
        try
        {
            warning.Show();
            warning.UpdateLayout();
            Assert(ExitVisuals(warning).OfType<UIElement>().All(v => v.Effect is null), "warning has glow, blur or shadow");
            var lines = StudyExitNotice.Translations.Split('\n');
            Assert(lines.Length == 10 && warning.Headline.Text == lines[4] && warning.Headline.Text == "非法规避监管" &&
                warning.Translations.Text.Split('\n').SequenceEqual(lines.Where((_, i) => i != 4)) &&
                warning.Translations.Text.Contains("Die Aufsicht rechtswidrig umgehen") &&
                warning.Headline.FontSize > warning.Translations.FontSize && warning.Translations.FontSize >= 49 &&
                warning.Translations.TextAlignment == TextAlignment.Left, "ten original translations or emphasis changed");
            Assert(warning.ReasonTitle.Text == "验证超时" && warning.PhotoStatus.Text.Contains("等待上传") &&
                warning.AuditStatus.Text.Contains("已上传") && warning.Privacy.Text.Contains("第二管理员"),
                "photo incorrectly inherited audit status or access information missing");
            CheckSize(1280, 720, "study-exit-plain-white.png");
            CheckSize(1024, 768, "study-exit-4x3.png");
            CheckSize(540, 960, "study-exit-portrait.png");
            CheckSize(600, 800, "study-exit-tall-tablet.png");
            warning.Close();
            Assert(warning.IsVisible, "unverified closing dismissed warning");
            current = original with { AttemptId = Guid.NewGuid(), Reason = "ProcessRecovery" };
            NextRead();
            Assert(warning.IsVisible && warning.ReasonTitle.Text == "验证超时", "recovery displaced a real warning");
            current = original with { WarningRemainingSeconds = 12, PhotoState = "Stored", AuditState = "Stored" };
            NextRead();
            Assert(warning.TimeBar.Value <= 12 && warning.Seconds.Text == "12" &&
                warning.PhotoStatus.Text.Contains("已上传") &&
                System.Windows.Automation.AutomationProperties.GetHelpText(warning) == StudyExitNotice.Explanation(current),
                "Host time or photo receipt not applied to the screen and accessibility description");
            CheckSize(1280, 720, "study-exit-countdown.png");
            var fill = (FrameworkElement)warning.TimeBar.Template.FindName("PART_Indicator", warning.TimeBar);
            Assert(Math.Abs(fill.ActualWidth / warning.TimeBar.ActualWidth - warning.TimeBar.Value / 30) < 0.01,
                "remaining time and visible progress disagree");
            var before = warning.TimeBar.Value;
            current = current with { WarningRemainingSeconds = 30 };
            NextRead();
            Assert(warning.TimeBar.Value < before, "stale reply extended the warning");
            current = original with { State = "Completed", WarningRemainingSeconds = 0 };
            PumpUntil(() => !warning.IsVisible, "completed warning did not return to study");
            Checks.Add("Ten original languages, white glyphs, no effects, protected close and live receipts at four aspect ratios.");
            Checks.Add("Countdown accepts a shorter Host deadline, ignores extensions and closes on completion.");
        }
        finally { warning.Shutdown(); }
    }

    private static void CheckWarningDeadline(Window owner)
    {
        var state = new StudyExitState(Guid.NewGuid(), "Failed", "WrongPassword", 0, 1.5, "Failed", "SavedLocal");
        var delayed = new TaskCompletionSource<StudyExitState?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var warning = new StudyExitWarningWindow(owner, state, () => { reads++; return delayed.Task; })
            { Left = 5000, Top = 5000, Topmost = false, ShowActivated = false };
        try
        {
            warning.Show();
            SizeFixtureWindow(warning, new Size(840, 600));
            Assert(warning.ReasonTitle.Text == "管理口令错误" && warning.PhotoStatus.Text.Contains("失败") &&
                warning.AuditStatus.Text.Contains("等待上传") && warning.Seconds.Text == "2", "partial warning reset or wrong status");
            Snapshot(warning, "study-exit-password.png");
            PumpUntil(() => !warning.IsVisible, "late Host response kept a protected warning open", 4);
            Assert(reads == 1, "concurrent warning reads");
            Checks.Add("Wrong password starts at actual remaining time and expires during a stalled status read.");
        }
        finally { delayed.TrySetResult(state); warning.Shutdown(); }
    }

    private static void RunExitDialogCheck(bool correct)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        string pipe="NPEduTools.Test.exit-ui."+Guid.NewGuid().ToString("N");using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server=new NamedPipeServerStream(pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        var owner=new Window{Left=5000,Top=5000,Width=600,Height=400,ShowActivated=false};owner.Show();
        var protection=new NoiseProtectionState(true,true,Guid.NewGuid(),Guid.NewGuid());var id=Guid.NewGuid();
        var state=new StudyExitState(id,"Waiting",null,30,0,"Suppressed","NotRequired");
        var target=new HostRequest(1,id,"host.stop");var type=typeof(NoiseWindow).Assembly.GetType("NPEduTools.App.NoiseManagementDialog")!;
        Func<Task<StudyExitState?>> read=()=>Task.FromResult<StudyExitState?>(state);
        var dialog=new NoiseManagementDialog(owner,pipe,protection,target,state,read);
        dialog.WindowStartupLocation=WindowStartupLocation.Manual;dialog.Left=5000;dialog.Top=5000;dialog.ShowActivated=false;
        async Task<HostRequest> Incoming(){await server.WaitForConnectionAsync(deadline.Token);return await Protocol.ReadAsync<HostRequest>(server,deadline.Token);}
        var pending=Incoming();var ticket=Guid.NewGuid();
        try {Exercise(dialog,_=>{
            Assert(!ExitVisuals(dialog).OfType<Button>().Any(b=>b.IsCancel || Equals(b.Content,"取消")),"strict exit dialog exposes cancellation");
            dialog.Close();Assert(dialog.IsVisible,"Alt-F4/Close bypassed strict verification");
            var secret=(PasswordBox)type.GetField("_old",flags)!.GetValue(dialog)!;secret.Password=correct?"synthetic-teacher-secret":"bad";
            ((Button)type.GetField("_submit",flags)!.GetValue(dialog)!).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            PumpUntil(()=>pending.IsCompleted,"verification was not sent");var request=pending.GetAwaiter().GetResult();
            Assert(request.NoiseManagement is{Purpose:"maintenance"} c && c.TargetRequestId==id,"exit authorization lost its attempt/purpose binding");
            state=state with{State=correct?"Succeeded":"Failed",Reason=correct?null:"WrongPassword",VerificationRemainingSeconds=0,WarningRemainingSeconds=correct?0:30};
            if(correct){var elapsed=System.Diagnostics.Stopwatch.StartNew();PumpUntil(()=>elapsed.ElapsedMilliseconds>350,"timer did not run");Assert(dialog.IsVisible,"accepted status closed before scoped authorization ticket arrived");}
            var writing=Protocol.WriteAsync(server,new HostResponse(1,request.RequestId,correct?"Succeeded":"Rejected",correct?null:"InvalidNoiseManagementCommand","Synthetic result",NoiseProtection:protection with{Ticket=correct?ticket:null}),deadline.Token);
            PumpUntil(()=>writing.IsCompleted,"reply did not finish");writing.GetAwaiter().GetResult();PumpUntil(()=>!dialog.IsVisible,"verification result did not close dialog");
            Assert(secret.Password=="","closed verification retained a secret");
            if(correct)Assert(Equals(type.GetProperty("Ticket")!.GetValue(dialog),ticket),"accepted in-flight ticket was discarded");
            else Assert(((StudyExitState?)type.GetProperty("FailedExit")!.GetValue(dialog))?.Reason=="WrongPassword","first invalid password did not expose this attempt's failed state");
            Checks.Add(correct?"Strict exit: early accepted status waits for the scoped ticket":"Strict exit: no cancel/close, first invalid short password ends verification; no microphone or camera");
        });}finally{type.GetField("_completed",flags)!.SetValue(dialog,true);dialog.Close();owner.Close();}
    }
}
