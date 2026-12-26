using System.IO.Pipes;
using System.IO;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NPEduTools.App;
using NPEduTools.Contracts;
internal static partial class Program
{
    private static void RunSeatingLifecycleChecks()
    {
        var prior = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try
        {
            CheckSeatingReading();
            CheckSeatingRevisions(SeatSwitch.BeforeFailure);
            CheckSeatingRevisions(SeatSwitch.DuringRetry);
            CheckSeatingRevisions(SeatSwitch.DuringReplacement);
            foreach (var (transition, busy) in new[] { ("Review", false), ("Stage", false), ("StageRevision", false), ("StageBinding", false), ("LateDraft", false), ("Hide", false), ("Hide", true),
                ("Ended", false), ("Policy", true), ("Shutdown", true), ("Clock", false) })
                RunSeatingLifecycleCheck(transition, busy);
        }
        finally { SynchronizationContext.SetSynchronizationContext(prior); }
    }
    private static void RunSeatingLifecycleCheck(string transition,bool busy)
    {
        string pipe="NPEduTools.Test.seating-lifecycle."+Guid.NewGuid().ToString("N");
        using var lifetime=new CancellationTokenSource();
        var sent=new TaskCompletionSource<StudySeatingUploadCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stage = transition.StartsWith("Stage", StringComparison.Ordinal);
        int reads = 0;
        var server=Task.Run(async()=>{
            while(!lifetime.IsCancellationRequested) {
                using var stream=new NamedPipeServerStream(pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                await stream.WaitForConnectionAsync(lifetime.Token);
                var request=await Protocol.ReadAsync<HostRequest>(stream,lifetime.Token);
                if(request.Capability=="study.seating.upload.scoped") {
                    sent.TrySetResult(request.SeatingUpload!);await Task.Delay(Timeout.Infinite,lifetime.Token);continue;
                }
                if (stage && request.StudyReminder?.Phase == "Preparing")
                {
                    await Protocol.WriteAsync(stream, new HostResponse(1, request.RequestId, "Suppressed", null, "fixture"), lifetime.Token);
                    continue;
                }
                Assert(request.Capability == "study.seating.upload.status.scoped", "unexpected classroom request " + request.Capability);
                bool again = ++reads > 1;
                int revision = again && transition == "StageRevision" ? 1 : 0;
                var binding = new string(again && transition == "StageBinding" ? 'c' : 'b', 64);
                await Protocol.WriteAsync(stream,new HostResponse(1,request.RequestId,"Succeeded",null,"synthetic",
                    SeatingUpload:new(Guid.NewGuid(),new string('a',64),"one","高二（7）班",revision,null,"Ready",binding)),lifetime.Token);
            }
        });
        var clock = new StudyUiClock();
        var state = stage ? StudyFixture("Preparing", -300) : StudyFixture();
        var owner = new StudyWindow(pipe, () => { }, true, clock) { Width = 1100, Height = 700, Topmost = false, Left = 5000, Top = 5000 };
        var surface = (StudySurface)owner.Content;
        void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        void KeyOn(UIElement source, Key key)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(owner)!, Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            source.RaiseEvent(e);
            Assert(e.Handled, "unhandled seating key " + key);
        }
        try
        {
            owner.Show();
            var hwnd = new WindowInteropHelper(owner).Handle;
            owner.Apply(state, null);
            clock.Ms = 6000;
            state = state with { SchoolNow = state.SchoolNow!.Value.AddSeconds(6) };
            owner.Apply(state, null);
            Press(surface.SeatingButton);
            owner.InvalidateSeating();
            owner.Apply(state, null);
            Assert(surface.SeatingEmpty.IsVisible && !surface.SeatingVisible, "empty pulse closed upload or reported a visible seat image");
            if (transition == "Review") Snapshot(owner, "seating-empty.png");
            Press(surface.FirstSeating);
            var page = surface.SeatingController!;
            PumpUntil(() => page.ChooseImage.IsEnabled && page.ScopeText.Text.Contains("高二"), "upload did not load");
            Assert(surface.SeatingEditor.IsVisible && !surface.StudyBase.IsEnabled &&
                new WindowInteropHelper(page).Handle == 0 && Window.GetWindow(page.ChooseImage) == owner,
                "seating opened a second window or left background tools active");
            if (busy || stage || transition == "Review")
            {
                string path = Path.Combine(_output, "lifecycle-source.png");
                DrawSeatingFixture(path);
                var load = page.LoadDraftAsync(path);
                PumpUntil(() => load.IsCompleted && page.SaveImage.IsEnabled, "lifecycle draft not loaded");
                load.GetAwaiter().GetResult();
            }
            if (busy)
            {
                Press(page.SaveImage);
                PumpUntil(() => sent.Task.IsCompleted, "pending upload did not arrive");
                KeyOn(page.SaveImage, Key.Escape);
                Press(surface.SeatingEditorBack);
                Assert(surface.SeatingEditor.IsVisible && !surface.SeatingEditorBack.IsEnabled,
                    "ordinary return abandoned an in-flight upload");
            }
            switch (transition)
            {
                case "LateDraft":
                    var latePath = Path.Combine(_output, "late-draft.png");
                    DrawSeatingFixture(latePath);
                    var lateLoad = page.LoadDraftAsync(latePath);
                    owner.Apply(state with { Display = state.Display! with { InstanceId = Guid.NewGuid() } }, null);
                    PumpUntil(() => lateLoad.IsCompleted, "late draft did not settle after the session changed");
                    lateLoad.GetAwaiter().GetResult();
                    Assert(!sent.Task.IsCompleted && !page.SaveImage.IsEnabled, "late selection reached the new session");
                    break;
                case "Stage":
                case "StageRevision":
                case "StageBinding":
                    Press(page.InspectDraft);
                    PumpUntil(() => page.Inspection.IsVisible, "stage fixture did not open the draft");
                    owner.UpdateLayout();
                    var draft = page.DraftViewer;
                    draft.Larger.Focus();
                    Press(draft.Larger);
                    if (transition == "Stage") SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyDownEvent);
                    else Press(draft.Larger);
                    PumpUntil(() => draft.Scroll.ScrollableWidth > 0, "inspection did not zoom");
                    draft.Scroll.ScrollToHorizontalOffset(105);
                    PumpUntil(() => Math.Abs(draft.Scroll.HorizontalOffset - 105) < 2, "inspection did not pan");
                    clock.Ms = 180000;
                    owner.Apply(state with { SchoolNow = state.Window!.Start.AddSeconds(-120) }, null);
                    Assert(surface.StageNotice.IsVisible && !surface.SeatingEditor.IsVisible && !surface.SeatingOverlay.IsEnabled &&
                        page.Preview.Source is null && page.DraftViewer.Map.Source is null, "stage left a draft visible or interactive");
                    clock.Ms = 190000;
                    owner.Apply(state with { SchoolNow = state.Window.Start.AddSeconds(-110) }, null);
                    PumpUntil(() => surface.SeatingEditor.IsVisible && page.ChooseImage.IsEnabled, "stage did not recheck the binding");
                    Assert(!surface.StageNotice.IsVisible && !sent.Task.IsCompleted && reads == 2, "interruption submitted or skipped verification");
                    if (transition == "Stage")
                    {
                        PumpUntil(() => page.Inspection.IsVisible && draft.Larger.IsKeyboardFocused &&
                            draft.ScaleLabel.Text == "200%" && Math.Abs(draft.Scroll.HorizontalOffset - 105) < 3,
                            "same-binding inspection did not recover zoom, pan and focus");
                        Snapshot(owner, "seating-inspection-resumed.png");
                        SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyDownEvent);
                        SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyUpEvent);
                        Assert(draft.ScaleLabel.Text == "200%", "a held key continued zooming after the stage interruption");
                        KeyPress(draft.Larger, Key.Enter);
                        Assert(draft.ScaleLabel.Text == "300%", "resumed inspection ignored a fresh press");
                    }
                    else
                    {
                        Assert(!page.Inspection.IsVisible && draft.Map.Source is null &&
                            (page.Preview.Source is null) == (transition == "StageBinding"),
                            "changed target or revision revived an old inspection or lost an eligible draft");
                    }
                    owner.HideDisplay();
                    break;
                case "Review":
                    CheckButtonCenters(owner, page.InspectDraft, page.SaveImage, surface.SeatingEditorBack);
                    Snapshot(owner, "seating-upload.png");
                    var sourceFile = Path.Combine(_output, "lifecycle-source.png");
                    var original = File.ReadAllBytes(sourceFile);
                    File.WriteAllBytes(sourceFile, SeatImage(Colors.Black, 900, 500));
                    Press(page.InspectDraft);
                    PumpUntil(() => page.Inspection.IsVisible && page.DraftViewer.Map.Source is not null, "missing enlarged draft");
                    Assert(page.DraftViewer.Map.Source is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 800 }, "review reopened a replaced file instead of the normalized draft");
                    CheckSeatingZoomKeys(owner, page.DraftViewer, "draft");
                    KeyOn(page.CloseInspectionButton, Key.Add);
                    PumpUntil(() => page.DraftViewer.Scroll.ScrollableWidth > 0, "draft did not zoom");
                    Snapshot(owner, "seating-inspection.png");
                    KeyOn(page.CloseInspectionButton, Key.Escape);
                    Assert(page.DraftViewer.Map.Source is null && page.InspectDraft.IsVisible && page.SaveImage.IsEnabled, "review lost the draft");
                    surface.ApplySeating("one", 1, SeatFrame(original));
                    Assert(!surface.SeatingVisible, "covered seating reported as shown");
                    KeyOn(page.InspectDraft, Key.Escape);
                    Assert(surface.SeatingVisible && surface.SeatingMore.IsVisible && page.Preview.Source is null,
                        "return did not release the draft preview or restore the seat map");
                    var viewer = surface.SeatingViewer;
                    SizeFixtureWindow(owner, new Size(540, 700));
                    Assert(surface.SeatingClock.IsVisible && viewer.Map.TranslatePoint(new Point(0, viewer.Map.ActualHeight), viewer).Y <=
                        viewer.ZoomBar.TranslatePoint(new Point(), viewer).Y + 1, "clock hidden or controls obscured the fitted chart");
                    Snapshot(owner, "seating-map-compact.png");
                    CheckButtonCenters(owner, surface.SeatingMore, surface.CloseSeating, viewer.Larger);
                    SizeFixtureWindow(owner, new Size(840, 600));
                    Snapshot(owner, "seating-map.png");
                    CheckButtonCenters(owner, surface.SeatingMore, surface.CloseSeating, viewer.Larger);
                    CheckSeatingZoomKeys(owner, viewer, "map");
                    CheckSeatingGestures(owner, viewer);
                    Press(viewer.Fit);
                    owner.UpdateLayout();
                    Press(viewer.Larger);
                    KeyOn(viewer.Larger, Key.Add);
                    PumpUntil(() => viewer.ScaleLabel.Text == "200%" && viewer.Scroll.HorizontalOffset > 0, "centre lost on zoom");
                    double offset = viewer.Scroll.HorizontalOffset;
                    KeyOn(viewer.Larger, Key.Right);
                    PumpUntil(() => viewer.Scroll.HorizontalOffset > offset, "arrow did not pan seat map");
                    double mapHeight = viewer.Scroll.ActualHeight;
                    surface.ApplySeating("two", 2, SeatFrame(SeatImage(Colors.White)));
                    Assert(surface.SeatingRevision == 1 && surface.ShowNewSeating.IsVisible, "update replaced the visible image");
                    Snapshot(owner, "seating-update.png");
                    Assert(viewer.Scroll.ActualHeight == mapHeight && viewer.ScaleLabel.Text == "200%", "notification resized the zoomed chart");
                    SizeFixtureWindow(owner, new Size(540, 700));
                    Assert(surface.SeatingUpdate.Text == "切换到 2" &&
                        System.Windows.Automation.AutomationProperties.GetName(surface.ShowNewSeating).Contains("切换到版本 2"),
                        "seating action failed to identify the revision it will switch to");
                    CheckButtonCenters(owner, surface.ShowNewSeating, surface.SeatingMore, surface.CloseSeating);
                    Snapshot(owner, "seating-compact-update.png");
                    SizeFixtureWindow(owner, new Size(480, 600));
                    double narrowHeight = viewer.Scroll.ActualHeight;
                    surface.Apply(state with { Reason = "OFFLINE_CONTINUING" }, null, connection:
                        new NpepState(1, "ACTIVE", "OFFLINE", "fixture", LastReceivedAt: "2026-10-14T12:00:00.000Z"));
                    surface.ApplySeating("twelve", 12, SeatFrame(SeatImage(Colors.White)));
                    surface.SetSeatingDownload("thirteen", 13, failed: true);
                    owner.UpdateLayout();
                    Assert(viewer.Scroll.ActualHeight == narrowHeight && surface.SeatingConnection.Text.Contains("本次继续") &&
                        surface.SeatingConnection.TranslatePoint(new Point(surface.SeatingConnection.ActualWidth, 0), owner).X <=
                            surface.SeatingClock.TranslatePoint(new Point(), owner).X, "offline status moved the map or covered the clock");
                    Assert(surface.SeatingUpdate.Text == "切换到 12" && surface.SeatingProgress.Text.Contains("版本 13 获取失败") &&
                        surface.SeatingUpdate.ActualWidth + 20 <= surface.ShowNewSeating.ActualWidth &&
                        surface.SeatingProgress.TranslatePoint(new Point(surface.SeatingProgress.ActualWidth, 0), owner).X <=
                            surface.RetrySeating.TranslatePoint(new Point(), owner).X &&
                        surface.SeatingClock.TranslatePoint(new Point(surface.SeatingClock.ActualWidth, 0), owner).X <=
                            surface.SeatingMore.TranslatePoint(new Point(), owner).X, "compact version actions overlap or clip the target");
                    CheckButtonCenters(owner, surface.ShowNewSeating, surface.RetrySeating, surface.SeatingMore, surface.CloseSeating);
                    Assert(surface.RetrySeating.Focus() && surface.RetrySeating.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) &&
                        surface.ShowNewSeating.IsKeyboardFocused, "Tab did not follow Retry to the verified version");
                    Snapshot(owner, "seating-retry-480.png");
                    surface.Apply(state, null);
                    surface.ApplySeating("two", 2, SeatFrame(SeatImage(Colors.White)));
                    SizeFixtureWindow(owner, new Size(840, 600));
                    Assert(viewer.Larger.Focus(), "cannot focus zoom before replacement");
                    SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyDownEvent);
                    Assert(viewer.ScaleLabel.Text == "300%", "replacement fixture did not start zooming");
                    Press(surface.ShowNewSeating);
                    SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyDownEvent);
                    Assert(viewer.Larger.Focus(), "replacement left the map inaccessible");
                    SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyDownEvent);
                    SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyUpEvent);
                    Assert(surface.SeatingRevision == 2 && viewer.ScaleLabel.Text == "100%" && !surface.ShowNewSeating.IsVisible,
                        "version switch retained zoom, the old revision or an outstanding press");
                    KeyPress(viewer.Larger, Key.Enter);
                    Assert(viewer.ScaleLabel.Text == "150%", "new image ignored a fresh Enter");
                    KeyPress(viewer.Larger, Key.D0);
                    Press(surface.SeatingMore);
                    owner.UpdateLayout();
                    Assert(surface.SeatingMenu.IsVisible && surface.UploadSeating.IsKeyboardFocused && !viewer.IsEnabled, "menu did not isolate the map");
                    CheckButtonCenters(owner, surface.UploadSeating);
                    Snapshot(owner, "seating-menu.png");
                    KeyOn(surface.UploadSeating, Key.Escape);
                    Assert(!surface.SeatingMenu.IsVisible && surface.SeatingMore.IsKeyboardFocused && viewer.IsEnabled, "Escape did not leave the menu");
                    Press(surface.SeatingMore);
                    Press(surface.UploadSeating);
                    PumpUntil(() => page.SaveImage.IsEnabled, "draft not restored after binding check");
                    owner.InvalidateSeating();
                    Assert(viewer.Map.Source is null && surface.SeatingHash is null && surface.SeatingEditor.IsVisible,
                        "withdrawal retained the old map or discarded the active editor");
                    Press(surface.SeatingEditorBack);
                    Assert(surface.FirstSeating.IsVisible && surface.FirstSeating.IsKeyboardFocused && !surface.SeatingVisible,
                        "return after withdrawal did not restore the empty page and its entry");
                    Assert(new WindowInteropHelper(owner).Handle == hwnd && !sent.Task.IsCompleted, "review changed window or wrote an image");
                    owner.HideDisplay();
                    break;
                case "Hide": owner.HideDisplay(); break;
                case "Ended": owner.Apply(state with { Phase = "Ended", SchoolNow = state.Window!.End }, null); break;
                case "Policy": owner.Apply(state with { Version = new string('b', 64) }, null); break;
                case "Clock": owner.Apply(state with { ClockReady = false }, null); break;
                case "Shutdown": owner.Shutdown(); break;
            }
            Assert(surface.SeatingController is null && !surface.SeatingEditor.IsVisible && page.Preview.Source is null,
                $"editor remained after {transition}, busy={busy}");
            if (busy) Assert(!File.Exists(NPEduTools.Core.StudySeatingTransfer.PathFor(pipe, sent.Task.Result.UploadId)),
                "retired controller retained transfer file");
            Checks.Add($"Single-window seating lifecycle: {transition}, write in progress = {busy}.");
        }
        finally
        {
            owner.Shutdown();
            lifetime.Cancel();
            try { server.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }

    private static void SeatingKey(Window owner, Key key, RoutedEvent route)
    {
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(owner)!,
            Environment.TickCount, key) { RoutedEvent = route });
        owner.UpdateLayout();
    }

    private static void CheckSeatingZoomKeys(Window owner, SeatingViewer viewer, string view)
    {
        void Hold(Key key, params int[] expected)
        {
            try
            {
                foreach (int scale in expected)
                {
                    SeatingKey(owner, key, Keyboard.PreviewKeyDownEvent);
                    Assert(viewer.ScaleLabel.Text == $"{scale}%",
                        $"{view}: held {key} expected {scale}%, got {viewer.ScaleLabel.Text}");
                }
            }
            finally { SeatingKey(owner, key, Keyboard.PreviewKeyUpEvent); }
        }
        Assert(viewer.Larger.Focus(), $"{view}: cannot focus zoom in");
        Hold(Key.Enter, 150, 200, 300, 400, 400, 400, 400);
        Assert(viewer.Smaller.IsKeyboardFocused && !viewer.Larger.IsEnabled, "zoom limit lost focus");
        Snapshot(owner, $"seating-{view}-held-maximum.png");
        Hold(Key.Enter, 300, 200, 150, 100, 100, 100);
        Assert(viewer.Larger.IsKeyboardFocused && !viewer.Smaller.IsEnabled, "fit lost focus");
        Hold(Key.Enter, 150);
        Hold(Key.Enter, 200);
        Assert(viewer.Fit.Focus(), "cannot focus fit");
        Hold(Key.Enter, 100, 100, 100);
        Assert(viewer.Larger.IsKeyboardFocused, "fit did not hand focus to zoom in");
        Hold(Key.Space, 100, 100, 100);
        Assert(viewer.ScaleLabel.Text == "150%", $"{view}: Space must activate once on release");
        Assert(viewer.Fit.Focus(), "cannot focus fit after Space");
        Hold(Key.Space, 150, 150, 150);
        Assert(viewer.ScaleLabel.Text == "100%" && viewer.Larger.IsKeyboardFocused, "Space on fit did not reset the zoom");
        Hold(Key.Add, 150, 200, 300, 400, 400);
        Hold(Key.Subtract, 300, 200, 150, 100, 100);
        Hold(Key.OemPlus, 150, 200);
        double offset = viewer.Scroll.HorizontalOffset;
        Hold(Key.Right, 200, 200);
        Assert(viewer.Scroll.HorizontalOffset > offset, $"{view}: arrows no longer pan");
        Hold(Key.OemMinus, 150);
        Hold(Key.D0, 100);
        SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyDownEvent);
        Assert(viewer.Scroll.Focus() && viewer.Larger.Focus(), "focus round trip failed");
        SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyDownEvent);
        SeatingKey(owner, Key.Enter, Keyboard.PreviewKeyUpEvent);
        Assert(viewer.ScaleLabel.Text == "150%", $"{view}: focus return revived an interrupted press");
        Hold(Key.NumPad0, 100);
        Checks.Add($"Seat {view}: held Enter stops at each limit, fresh presses, fit, Space, zoom shortcuts and arrows.");
    }

    private static void CheckSeatingGestures(Window owner, SeatingViewer viewer)
    {
        var tap = new Point(420, 210);
        var first = new FixtureTouch(501, owner, tap);
        var second = new FixtureTouch(502, owner, new Point(450, 190));
        void Touch(FixtureTouch device, RoutedEvent routed, int time)
        {
            var args = new TouchEventArgs(device, time) { RoutedEvent = routed };
            viewer.Scroll.RaiseEvent(args);
            Assert(args.Handled, "map ignored " + routed.Name);
        }
        void Tap(int time)
        {
            Touch(first, UIElement.PreviewTouchDownEvent, time);
            Touch(first, UIElement.PreviewTouchUpEvent, time + 50);
        }
        try
        {
            Tap(10); Tap(210);
            PumpUntil(() => viewer.ScaleLabel.Text == "200%" && viewer.VerticalThumb.IsVisible && viewer.HorizontalThumb.IsVisible,
                "double tap did not reveal the zoomed map and both scroll indicators");
            double toolbarTop = viewer.ZoomBar.TranslatePoint(new Point(), viewer).Y;
            Assert(viewer.Scroll.TranslatePoint(new Point(0, viewer.Scroll.ActualHeight), viewer).Y + 5 <= toolbarTop &&
                viewer.HorizontalThumb.TranslatePoint(new Point(0, viewer.HorizontalThumb.ActualHeight), viewer).Y <= toolbarTop,
                "zoomed viewport or scroll indicator extends underneath the toolbar");
            CheckButtonCenters(owner, viewer.Smaller, viewer.Larger, viewer.Fit);
            Tap(500); Tap(650);
            PumpUntil(() => viewer.ScaleLabel.Text == "100%" && !viewer.VerticalThumb.IsVisible, "double tap did not restore fit");
            first.MoveTo(new Point(350, 190));
            Touch(first, UIElement.PreviewTouchDownEvent, 750);
            Touch(second, UIElement.PreviewTouchDownEvent, 800);
            Assert(viewer.Scroll.TouchesCaptured.Count() == 2, "pinch lost one contact");
            second.MoveTo(new Point(550, 190));
            Touch(second, UIElement.PreviewTouchMoveEvent, 860);
            PumpUntil(() => viewer.ScaleLabel.Text == "200%" && viewer.Scroll.VerticalOffset > 0, "pinch did not magnify the chart");
            Touch(second, UIElement.PreviewTouchUpEvent, 900);
            first.MoveTo(new Point(350, -800));
            Touch(first, UIElement.PreviewTouchMoveEvent, 1050);
            Touch(first, UIElement.PreviewTouchUpEvent, 1200);
            PumpUntil(() => viewer.Scroll.VerticalOffset == viewer.Scroll.ScrollableHeight, "single-finger pan after pinch failed");
            Assert(!viewer.Scroll.TouchesCaptured.Any() && viewer.Map.TranslatePoint(new Point(0, viewer.Map.ActualHeight), viewer).Y <=
                viewer.ZoomBar.TranslatePoint(new Point(), viewer).Y + 1, "capture retained or last row hidden by controls");
            Snapshot(owner, "seating-panned-end.png");
            Checks.Add("Routed WPF touches: double-tap, pinch, single-finger handoff, bottom row above controls, capture release");
        }
        finally { first.Stop(); second.Stop(); }
    }
}
