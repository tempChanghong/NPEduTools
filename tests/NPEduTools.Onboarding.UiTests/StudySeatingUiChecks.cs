using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NPEduTools.App;
using NPEduTools.Contracts;
internal static partial class Program
{
    private static byte[] SeatImage(Color color, int width = 800, int height = 480)
    {
        var bitmap=new WriteableBitmap(width,height,96,96,PixelFormats.Bgra32,null);var pixels=new byte[width*height*4];
        for(int i=0;i<pixels.Length;i+=4) { pixels[i]=color.B;pixels[i+1]=color.G;pixels[i+2]=color.R;pixels[i+3]=255; }
        bitmap.WritePixels(new Int32Rect(0,0,width,height),pixels,width*4,0);
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen()) {
            draw.DrawImage(bitmap, new Rect(0,0,width,height));
            if (width == 800) {
                var text = new FormattedText("自习座位表测试样张 · 非真实学生数据", System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 24, Brushes.Black, 1);
                draw.DrawText(text, new Point(30,24));
                for(int row=0;row<4;row++) for(int col=0;col<6;col++) {
                    var rect=new Rect(30+col*125,100+row*85,105,60);draw.DrawRoundedRectangle(null,new Pen(Brushes.Gray,1),rect,4,4);
                    draw.DrawText(new FormattedText($"A{row*6+col+1:00}",System.Globalization.CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface("Segoe UI"),22,Brushes.Black,1),new Point(rect.X+29,rect.Y+15));
                }
            }
        }
        var rendered = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);rendered.Render(visual);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(rendered));using var buffer=new MemoryStream();encoder.Save(buffer);return buffer.ToArray();
    }
    private static BitmapFrame SeatFrame(byte[] bytes) { using var stream=new MemoryStream(bytes);var frame=BitmapFrame.Create(stream,BitmapCreateOptions.None,BitmapCacheOption.OnLoad);frame.Freeze();return frame; }
    private static void RunSeatingVisualChecks()
    {
        var clock=new StudyUiClock();var state=StudyFixture();var surface=new StudySurface(()=>Task.CompletedTask,()=>{},true,clock);
        var window=new Window {Content=surface,Width=1100,Height=700};
        try { Exercise(window,_=>{
            surface.Apply(state,null);clock.Ms=6000;surface.Apply(state with {SchoolNow=state.SchoolNow!.Value.AddSeconds(6)},null);
            surface.SeatingScope("one");surface.ApplySeating("a",1,SeatFrame(SeatImage(Colors.White)));
            var overlay=(FrameworkElement)surface.FindName("SeatingOverlay");var button=(Button)surface.FindName("SeatingButton");
            Assert(overlay.Visibility==Visibility.Collapsed,"seat download auto-opened");Assert(button.IsEnabled,"seat button did not become available");
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));Assert(overlay.Visibility==Visibility.Visible && surface.SeatingRevision==1,"seat button did not open loaded image");
            surface.ApplySeating("b",2,SeatFrame(SeatImage(Colors.LightGray)));Assert(surface.SeatingRevision==1,"replacement interrupted current reader");
            Snapshot(window,"study-seating-button-view.png");
            ((Button)surface.FindName("CloseSeating")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert(overlay.Visibility==Visibility.Collapsed && surface.SeatingRevision==2,"close did not adopt pending seat image");
            clock.Ms+=61000;surface.Apply(state with {SchoolNow=state.SchoolNow!.Value.AddSeconds(67)},null);
            Assert(overlay.Visibility==Visibility.Collapsed,"homework timer opened seat image");
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));surface.Suspend();Assert(overlay.Visibility==Visibility.Collapsed,"temporary hide retained an open seat view");
            surface.Apply(state,null);Assert(overlay.Visibility==Visibility.Collapsed,"return reopened seat image");
            surface.ClearSeating();Assert(surface.SeatingHash is null && button.IsEnabled && overlay.Visibility==Visibility.Collapsed && surface.SeatingViewer.Map.Source is null,"withdraw did not clear rendered image or retain explicit upload entry");
            surface.Stop();Checks.Add("Seating WPF: button-only open, old image held until close, no rotation/return auto-open, withdrawal clears");window.Close();
        }); } finally {surface.Stop();window.Close();}
        RunSeatingInputFocusChecks();
    }
    private static void RunSeatingInputFocusChecks()
    {
        var clock = new StudyUiClock();
        var state = StudyFixture();
        var surface = new StudySurface(() => Task.CompletedTask, () => { }, true, clock);
        var window = new Window { Content = surface, Width = 1100, Height = 700 };
        T Element<T>(string name) where T : FrameworkElement => (T)surface.FindName(name);
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        try
        {
            Exercise(window, _ =>
            {
                PumpUntil(() => window.IsActive, "seating focus fixture did not activate");
                surface.Apply(state, null);
                clock.Ms = 6000;
                state = state with { SchoolNow = state.SchoolNow!.Value.AddSeconds(6) };
                surface.Apply(state, null);
                surface.ApplySeating("focus", 1, SeatFrame(SeatImage(Colors.White)));
                var overview = Element<Canvas>("StudyOverview");
                var overlay = Element<Border>("SeatingOverlay");
                var open = Element<Button>("SeatingButton");
                var close = Element<Button>("CloseSeating");
                Assert(open.Focus(), "fixture could not focus the seat-map entry");
                Click(open);
                Assert(overlay.IsVisible, "fixture did not open the seat map");
                bool closeFocused = close.IsKeyboardFocused;
                bool overviewEnabled = overview.IsEnabled;
                bool overviewHitTest = overview.IsHitTestVisible;
                bool tabStayedInMap = true;
                for (int i = 0; i < 6; i++)
                {
                    if (Keyboard.FocusedElement is UIElement focused)
                        focused.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                    tabStayedInMap &= overlay.IsKeyboardFocusWithin;
                }
                Snapshot(window, "study-seat-focus-open.png");
                var target = Keyboard.FocusedElement as UIElement ?? surface;
                var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                target.RaiseEvent(escape);
                bool escapeClosed = escape.Handled && !overlay.IsVisible;
                bool originalFocusRestored = escapeClosed && open.IsKeyboardFocused && overview.IsEnabled && overview.IsHitTestVisible;
                if (overlay.IsVisible) Click(close);

                Click(open);
                surface.Apply(state with { Phase = "Ended", SchoolNow = state.Window!.End }, null);
                bool closedAtEnd = !overlay.IsVisible && surface.SeatingViewer.Map.Source is null;
                Snapshot(window, "study-seat-focus-ended.png");
                Assert(closeFocused && !overviewEnabled && !overviewHitTest && tabStayedInMap && escapeClosed &&
                    originalFocusRestored && closedAtEnd,
                    $"seat-map interaction: closeFocused={closeFocused}, overviewEnabled={overviewEnabled}, overviewHitTest={overviewHitTest}, " +
                    $"tabStayedInMap={tabStayedInMap}, escapeClosed={escapeClosed}, originalFocusRestored={originalFocusRestored}, closedAtEnd={closedAtEnd}");
                Checks.Add("Seat map: close receives keyboard focus, Tab stays inside, Escape restores the overview entry, and the session end removes the open map.");
                window.Close();
            });
        }
        finally { surface.Stop(); window.Close(); }
    }
    private enum SeatSwitch { BeforeFailure, DuringRetry, DuringReplacement }
    private static void CheckSeatingRevisions(SeatSwitch scenario)
    {
        string pipe = "NPEduTools.Test.seating-revisions." + Guid.NewGuid().ToString("N");
        var clock = new StudyUiClock();
        var state = StudyFixture();
        var images = new[] { SeatImage(Colors.White), SeatImage(Colors.LightGray), SeatImage(Colors.LightBlue) };
        var seats = images.Select((bytes, i) => new StudySeatingState("READY", state.Version, i + 1,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            (bytes.Length + 16383) / 16384, bytes.Length, 800, 480)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            foreach (var attempt in new[] { 1, 2, 3, 4 })
            {
                var seat = seats[Math.Min(3, attempt) - 1];
                for (int i = 0; i < seat.Chunks; i++)
                {
                    using var stream = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await stream.WaitForConnectionAsync(timeout.Token);
                    var request = await Protocol.ReadAsync<HostRequest>(stream, timeout.Token);
                    Assert(request.Capability == "study.seating" && request.StudySeating?.Revision == seat.Revision &&
                        request.StudySeating.Index == i, "unexpected revision or duplicate read");
                    if (attempt == 3)
                    {
                        entered.SetResult();
                        await fail.Task.WaitAsync(timeout.Token);
                        await Protocol.WriteAsync(stream, new HostResponse(1, request.RequestId, "Failed", null, "fixture"), timeout.Token);
                        break;
                    }
                    if (attempt == 4 && i == 0)
                    {
                        retryEntered.SetResult();
                        await finishRetry.Task.WaitAsync(timeout.Token);
                    }
                    var bytes = images[seat.Revision - 1];
                    var data = Convert.ToBase64String(bytes, i * 16384, Math.Min(16384, bytes.Length - i * 16384));
                    await Protocol.WriteAsync(stream, new HostResponse(1, request.RequestId, "Succeeded", null, "fixture",
                        SeatingChunk: new(seat.Revision, seat.Hash!, i, seat.Chunks, data)), timeout.Token);
                }
            }
        });
        var window = new StudyWindow(pipe, () => { }, true, clock) { Width = 540, Height = 700, Topmost = false };
        var surface = (StudySurface)window.Content;
        void Apply(int revision) => window.Apply(state with { Seating = seats[revision - 1] }, null);
        void Enter(RoutedEvent route) => InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(window)!, Environment.TickCount, Key.Enter) { RoutedEvent = route });
        void Press(Button button)
        {
            Assert(button.IsVisible && button.IsEnabled, "missing seat action " + button.Name);
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            window.UpdateLayout();
        }
        try
        {
            Exercise(window, _ =>
            {
                Apply(1);
                PumpUntil(() => surface.SeatingRevision == 1, "initial seat image missing");
                clock.Ms = 6000;
                state = state with { SchoolNow = state.SchoolNow!.Value.AddSeconds(6) };
                Apply(1);
                Press(surface.SeatingButton);
                Apply(2);
                PumpUntil(() => surface.ShowNewSeating.IsVisible, "version 2 missing");
                Apply(3);
                PumpUntil(() => entered.Task.IsCompleted, "version 3 was not requested");
                Assert(surface.SeatingProgress.Text.Contains("当前版本 1") && surface.SeatingProgress.Text.Contains("正在获取版本 3") &&
                    surface.SeatingUpdate.Text.Contains("2"), "download hid the current or available revision");
                Snapshot(window, "seating-downloading.png");
                Press(surface.CloseSeating);
                Assert(surface.SeatingRevision == 1, "closing promoted an intermediate version during download");
                Press(surface.SeatingButton);
                if (scenario == SeatSwitch.BeforeFailure)
                {
                    Press(surface.ShowNewSeating);
                    Assert(surface.SeatingRevision == 2 && surface.SeatingProgress.Text.Contains("正在获取版本 3"),
                        "selecting the verified fallback hid the download");
                }
                else Assert(surface.ShowNewSeating.Focus(), "could not focus the downloaded revision");
                var original = surface.SeatingViewer.Map.Source;
                double viewport = surface.SeatingViewer.Scroll.ActualHeight;
                fail.SetResult();
                PumpUntil(() => surface.RetrySeating.IsVisible, "retry missing");
                Apply(3);
                window.UpdateLayout();
                int current = scenario == SeatSwitch.BeforeFailure ? 2 : 1;
                Assert(surface.SeatingProgress.Text.Contains("版本 3 获取失败") && surface.SeatingProgress.Text.Contains($"当前版本 {current}") &&
                    ReferenceEquals(surface.SeatingViewer.Map.Source, original) && surface.SeatingViewer.Scroll.ActualHeight == viewport,
                    "failure displaced the visible chart");
                if (current == 1)
                {
                    Assert(surface.ShowNewSeating.IsKeyboardFocused && surface.SeatingUpdate.Text == "切换到 2" &&
                        System.Windows.Automation.AutomationProperties.GetName(surface.RetrySeating).Contains("版本 3"),
                        "failure removed or retargeted the verified fallback");
                    CheckButtonCenters(window, surface.ShowNewSeating, surface.RetrySeating, surface.CloseSeating);
                    Snapshot(window, "seating-retry-and-switch.png");
                    KeyPress(surface.ShowNewSeating, Key.Add);
                    Assert(surface.SeatingViewer.ScaleLabel.Text == "150%", "lost keyboard zoom after failure");
                    KeyPress(surface.ShowNewSeating, Key.Escape);
                    Assert(!surface.SeatingOverlay.IsVisible, "lost Esc after failure");
                    Press(surface.SeatingButton);
                    Assert(surface.ShowNewSeating.IsVisible && surface.RetrySeating.IsVisible && surface.SeatingRevision == 1,
                        "reopening after failure promoted or discarded a pending version");
                }
                else Snapshot(window, "seating-retry.png");

                if (scenario == SeatSwitch.DuringReplacement)
                {
                    Assert(surface.RetrySeating.Focus(), "retry not focusable");
                    Enter(Keyboard.PreviewKeyDownEvent);
                    Assert(surface.RetrySeating.IsPressed, "retry did not receive the initial press");
                    // Expire only the retry cooldown while the teacher is still holding Enter.
                    typeof(StudyWindow).GetField("_seatingRetryAt", WorkspaceFlags)!.SetValue(window,
                        System.Diagnostics.Stopwatch.GetTimestamp() - 6 * System.Diagnostics.Stopwatch.Frequency);
                    Apply(3);
                    Enter(Keyboard.PreviewKeyDownEvent);
                    Enter(Keyboard.PreviewKeyUpEvent);
                    Assert(surface.CloseSeating.IsKeyboardFocused && surface.SeatingOverlay.IsVisible,
                        "automatic retry lost focus or reactivated Return");
                }
                else Press(surface.RetrySeating);
                PumpUntil(() => retryEntered.Task.IsCompleted, "retry was not requested");
                Apply(3);
                if (scenario == SeatSwitch.DuringRetry)
                {
                    Press(surface.ShowNewSeating);
                    Assert(surface.SeatingRevision == 2 && surface.SeatingProgress.Text.Contains("正在获取版本 3"),
                        "switching during retry lost the outstanding download");
                }
                if (scenario == SeatSwitch.DuringReplacement)
                {
                    Assert(surface.ShowNewSeating.Focus(), "could not focus version 2");
                    Enter(Keyboard.PreviewKeyDownEvent);
                    Assert(surface.ShowNewSeating.IsPressed, "missing pending switch press");
                }
                finishRetry.SetResult();
                PumpUntil(() => surface.SeatingUpdate.Text == "切换到 3" && server.IsCompleted, "retry did not finish");
                server.GetAwaiter().GetResult();
                if (scenario == SeatSwitch.DuringReplacement) Enter(Keyboard.PreviewKeyUpEvent);
                Assert(surface.SeatingRevision == (scenario == SeatSwitch.DuringReplacement ? 1 : 2) && !surface.RetrySeating.IsVisible,
                    "download replaced the visible chart before selection");
                if (scenario == SeatSwitch.DuringReplacement)
                {
                    Apply(1);
                    Assert(surface.CloseSeating.IsKeyboardFocused && !surface.ShowNewSeating.IsVisible &&
                        surface.ShowNewSeating.Target is null && surface.ShowNewSeating.ToolTip is null &&
                        surface.SeatingProgress.Text == "当前版本 1", "rollback retained a stale action or lost focus");
                }
                else
                {
                    Press(surface.ShowNewSeating);
                    Assert(surface.SeatingRevision == 3 && surface.SeatingProgress.Text == "当前版本 3", "failed to switch to version 3");
                }
                window.InvalidateSeating();
                Assert(surface.SeatingHash is null && surface.SeatingProgress.Text == "" && !surface.RetrySeating.IsVisible,
                    "withdrawal left a stale chart or action");
                Checks.Add($"Seating revisions/{scenario}: verified fallback, failure, private pipe retry, selection and withdrawal.");
                window.Shutdown();
            });
        }
        finally { timeout.Cancel(); window.Shutdown(); }
    }

    private static void RunSeatingPipeChecks()
    {
        string pipe="NPEduTools.Test.seating."+Guid.NewGuid().ToString("N");var fixturePng=Environment.GetEnvironmentVariable("NPEP_SEATING_FIXTURE_PNG");
        var bytes=fixturePng is null?SeatImage(Colors.White):File.ReadAllBytes(fixturePng);var hash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        int count=(bytes.Length+16383)/16384;var state=StudyFixture() with {Seating=new("READY",new string('a',64),1,hash,count,bytes.Length,800,480)};
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server=Task.Run(async()=>{for(int i=0;i<count;i++) { using var stream=new NamedPipeServerStream(pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            await stream.WaitForConnectionAsync(timeout.Token);var request=await Protocol.ReadAsync<HostRequest>(stream,timeout.Token);
            Assert(request.Capability=="study.seating" && Protocol.Validate(request) is null,"seat IPC used an invalid or sensor command");
            await Protocol.WriteAsync(stream,new HostResponse(1,request.RequestId,"Succeeded",null,"fixture",SeatingChunk:new(1,hash,i,count,Convert.ToBase64String(bytes,i*16384,Math.Min(16384,bytes.Length-i*16384)))),timeout.Token);
        }});
        var window=new StudyWindow(pipe,()=>{},true) {Width=1100,Height=700};
        try {Exercise(window,_=>{window.Apply(state,null);var surface=(StudySurface)window.Content;
            PumpUntil(()=>surface.SeatingHash==hash,"actual Named Pipe image did not decode into WPF");
            Assert(((FrameworkElement)surface.FindName("SeatingOverlay")).Visibility==Visibility.Collapsed,"IPC download auto-opened image");
            window.Apply(state with {Seating=new("NOT_PUBLISHED",state.Version,2,null,0,0,0,0)},null);Assert(surface.SeatingHash is null,"withdrawal did not clear actual decoded image");
            PumpUntil(()=>server.IsCompleted,"seat pipe did not settle");server.GetAwaiter().GetResult();window.Shutdown();
            Checks.Add("Seating pipe: actual private Named Pipe, SHA256/full PNG decode into WPF, no auto-open, withdrawal clears; no sensors; chunks="+count);
        });}finally{timeout.Cancel();window.Shutdown();}
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Retired, WeakReference Current, WeakReference Pending) LoadSeatingMemory(StudySurface surface)
    {
        surface.SeatingScope("memory");
        var one=SeatFrame(SeatImage(Colors.White,2000,3000));surface.ApplySeating("one",1,one);
        ((Button)surface.FindName("SeatingButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        var two=SeatFrame(SeatImage(Colors.Gray,2000,3000));surface.ApplySeating("two",2,two);
        var three=SeatFrame(SeatImage(Colors.LightGray,2000,3000));surface.ApplySeating("three",3,three);
        return (new(two),new(one),new(three));
    }
    private static void RunSeatingMemoryChecks()
    {
        var clock=new StudyUiClock();var state=StudyFixture();var surface=new StudySurface(()=>Task.CompletedTask,()=>{},true,clock);
        var window=new Window {Content=surface,Width=1100,Height=700};
        try {Exercise(window,_=>{
            surface.Apply(state,null);clock.Ms=6000;surface.Apply(state with {SchoolNow=state.SchoolNow!.Value.AddSeconds(6)},null);
            long before=GC.GetTotalMemory(true);var references=LoadSeatingMemory(surface);
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
            Assert(!references.Retired.IsAlive && references.Current.IsAlive && references.Pending.IsAlive,"seat replacement retained more than current plus pending images");
            using var process=System.Diagnostics.Process.GetCurrentProcess();process.Refresh();
            long loaded=GC.GetTotalMemory(false), workingSet=process.WorkingSet64, privateBytes=process.PrivateMemorySize64;
            surface.Stop();GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
            Assert(!references.Current.IsAlive && !references.Pending.IsAlive,"seat stop retained decoded images");
            File.WriteAllText(Path.Combine(_output,"seating-memory-fixture.json"),System.Text.Json.JsonSerializer.Serialize(new {
                kind="isolated-WPF-two-6MP-images-after-forced-GC",maximumPixels=6000000,retainedDecodedImages=2,
                workingSetBytes=workingSet,privateBytes,managedBefore=before,managedLoaded=loaded,managedAfterClear=GC.GetTotalMemory(false),
                retiredImageReleased=true,currentAndPendingReleased=true,fullApp=false,realDevices=false}));
            Checks.Add("Seating memory: at most current plus pending 6MP images; retired and stopped image objects reclaimed; isolated WPF only");window.Close();
        });}finally{surface.Stop();window.Close();}
    }

}
