using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.App;
using NPEduTools.Contracts;
internal static partial class Program
{
    private static void RunManualStudyChecks()
    {
        RunManualStartPolicyChecks();
        RunStudyHomeworkReaderChecks(manual: true);
        RunManualHomeworkUiChecks();
        RunStudyHoldIntentCheck();
        var clock=new StudyUiClock();int ends=0;
        var surface=new StudySurface(()=>Task.CompletedTask,()=>{},true,clock,end:()=>{ends++;return Task.CompletedTask;});
        var owner=new Window{Content=surface,Width=1440,Height=810,WindowStyle=WindowStyle.None};
        T Element<T>(string name)where T:FrameworkElement=>(T)surface.FindName(name);
        var state=StudyFixture();state=state with{Execution=state.Execution! with{Owner="Manual"},Manual=new(Guid.NewGuid(),1,state.Execution!.SessionId,"Active",null,null,null,false,null)};
        var noise=new NoiseState(Guid.NewGuid(),1,"Active","synthetic","fixture","合成麦克风",null,-57,"Good",new(600,600,1,-60,-40,0,100),[],SessionId:state.Execution!.SessionId);
        try
        {
            Exercise(owner,w=>{
                surface.Apply(state,noise);
                Assert(Element<Button>("EndButton").Visibility==Visibility.Visible && Element<Button>("EndButton").IsEnabled,"manual long-end button missing");
                Assert(Element<Button>("SeatingButton").Visibility==Visibility.Collapsed,"manual study exposed seating control");
                Assert(Element<TextBlock>("ProgressPercent").Text=="" && Element<TextBlock>("RemainingLabel").Text=="已进行","three-hour ceiling was misrepresented as planned progress");
                Assert(Element<TextBlock>("HoldHint").Text.Contains("不自动返回"),"no-auto-return setting ignored");Snapshot(w,"manual-no-end.png");
                Assert(Element<TextBlock>("Remaining").Text != "—", "untimed manual session lost elapsed time");
                clock.Ms += 1800;
                PumpUntil(() => Element<TextBlock>("Remaining").Text == "—", "stale manual elapsed time stayed live");
                state=state with{Manual=state.Manual! with{HasPlannedEnd=true,HideSeconds=600}};surface.Apply(state,noise);
                Assert(Element<TextBlock>("Remaining").Text == "—", "replaying the stale timestamp renewed the manual clock");
                void ApplyFreshSample()
                {
                    surface.Apply(state with { SchoolNow = state.SchoolNow?.AddMilliseconds(clock.Ms) }, noise);
                }
                ApplyFreshSample();
                Assert(Element<TextBlock>("ProgressPercent").Text.EndsWith("%") &&
                    Element<TextBlock>("HoldHint").Text.Contains("10 分钟"), "planned end/default hide ignored");
                Snapshot(w,"manual-planned-end.png");
                Assert(Element<TextBlock>("HoldHint").Text.Contains("闲置") && !Element<TextBlock>("HoldHint").Text.Contains("后返回"),"manual return hint still describes elapsed-time return");
                Assert(Element<TextBlock>("HoldHint").DesiredSize.Width <= Element<Button>("HoldButton").ActualWidth - 12,"idle return hint overflows the existing study button");
                state=state with{Threshold=new(noise.SessionId!.Value,"High")};ApplyFreshSample();
                Assert(((FrameworkElement)surface.FindName("NoiseEdge")).Visibility==Visibility.Visible,"real manual study lost double-threshold visualization");
                var begin = typeof(StudySurface).GetMethod("TryBeginHold", WorkspaceFlags)!;
                void BeginEndHold() => Assert(begin.Invoke(surface, [true]) is true, "manual end hold did not start");
                BeginEndHold();clock.Ms+=1900;ApplyFreshSample();Assert(ends==0,"short end press ended session");surface.CancelHold();
                BeginEndHold();for(int i=0;i<4;i++){clock.Ms+=500;ApplyFreshSample();}PumpUntil(()=>ends==1,"long end press did not execute");
                Assert(ends==1,"long end repeated");Checks.Add("Manual display: no seating, long end even with planned end, optional progress, 10 min/no return; synthetic only");w.Close();
            });
        }
        finally{surface.Stop();owner.Close();}
        var settings=new NoiseWindow("NPEduTools.Test.manual-ui."+Guid.NewGuid().ToString("N"));
        try{Exercise(settings,w=>{
            Assert(((RadioButton)Find(settings,"ManualStartNow")).IsChecked == true && ((RadioButton)Find(settings,"ManualEndManually")).IsChecked == true,
                "manual defaults must be immediate start and manual end");
            Assert(((TextBox)settings.FindName("ManualHideMinutes")).Text=="10","manual hide default is not ten minutes");
            var date=(DatePicker)settings.FindName("ManualStartDate");date.ApplyTemplate();Assert(date.Template.FindName("InputSurface",date) is Border,"manual date lost common input style");
            var interrupted = state.Manual! with { State = "Interrupted", Reason = "SESSION_CHANGED", StartUtc = state.Window!.Start, EndUtc = state.Window.End };
            string details = ManualStudyPresentation.Details(interrupted);
            Assert(ManualStudyPresentation.Heading(interrupted).Contains("已中断") && details.Contains("会话已变更") &&
                !details.Contains("结束") && !details.Contains("SESSION_CHANGED"), "interruption reused a planned end as an actual end or displayed the protocol reason");
            Checks.Add("Interrupted manual session shows a localized reason and suppresses its unconfirmed end time");
            Snapshot(w,"manual-settings.png");Checks.Add("Manual settings: optional date/time, ten-minute default and shared native styles; no Host/devices");settings.Shutdown();
        });}finally{settings.Shutdown();}
    }

    private static void RunStudyHoldIntentCheck()
    {
        var clock = new StudyUiClock(); int hides = 0, ends = 0;
        var surface = new StudySurface(() => { hides++; return Task.CompletedTask; }, () => { }, true, clock,
            end: () => { ends++; return Task.CompletedTask; });
        var owner = new Window { Content = surface, Width = 1440, Height = 810 };
        FixtureTouch? first = null, second = null;
        try
        {
            Exercise(owner, _ =>
            {
                var state = ManualOperationState(); surface.Apply(state, null);
                var hide = (Button)surface.FindName("HoldButton"); var end = (Button)surface.FindName("EndButton");
                first = new(201, owner, new Point(30, 30)); second = new(202, owner, new Point(35, 35));
                void Touch(Button button, FixtureTouch touch, RoutedEvent routed) =>
                    button.RaiseEvent(new System.Windows.Input.TouchEventArgs(touch, Environment.TickCount) { RoutedEvent = routed });
                Touch(hide, first, UIElement.PreviewTouchDownEvent);
                clock.Ms += 1900; surface.Apply(state, null);
                Touch(end, second, UIElement.PreviewTouchDownEvent);
                Assert(!(bool)typeof(StudySurface).GetField("_endHold", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(surface)!,
                    "second button borrowed the temporary-use hold as an end gesture");
                Touch(end, second, UIElement.PreviewTouchUpEvent);
                Assert(ReferenceEquals(first.Captured, hide), "second contact released the first button's capture");
                clock.Ms += 100; surface.Apply(state, null);
                PumpUntil(() => hides + ends > 0, "original temporary-use hold did not finish");
                Assert(hides == 1 && ends == 0, "temporary use unexpectedly ended manual study");
                Touch(end, second, UIElement.PreviewTouchUpEvent); Touch(hide, first, UIElement.PreviewTouchUpEvent);
                Touch(end, second, UIElement.PreviewTouchDownEvent);
                clock.Ms += 1900; surface.Apply(state, null);
                Assert(ends == 0, "fresh end gesture did not require its own full hold");
                clock.Ms += 100; surface.Apply(state, null);
                PumpUntil(() => ends == 1, "fresh explicit end hold stopped working");
                Touch(end, second, UIElement.PreviewTouchUpEvent);
                Checks.Add("Two routed touch contacts on separate study controls cannot convert temporary use into an early end; a fresh two-second end remains usable, no sensors");
                owner.Close();
            });
        }
        finally { surface.CancelHold(); first?.Stop(); second?.Stop(); surface.Stop(); owner.Close(); }
    }
}
