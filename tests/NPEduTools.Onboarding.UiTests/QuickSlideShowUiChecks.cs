using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostSlideKey(nint window, uint message, nint key, nint keyData);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static extern bool ActivateSlide(nint window);
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public nuint Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public nuint Extra;
    }
    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public NativeInputData Data;
        public MouseInput Mouse { set => Data.Mouse = value; }
        public KeyboardInput Keyboard { set => Data.Keyboard = value; }
    }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(CursorPoint point);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)]
    private struct TouchPointer
    {
        public uint Type, Id, FrameId, Flags;
        public nint Device, Window;
        public CursorPoint Pixel, Himetric, RawPixel, RawHimetric;
        public uint Time, History;
        public int Data;
        public uint KeyStates;
        public ulong PerformanceCount;
        public uint ButtonChange;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TouchContact
    {
        public TouchPointer Pointer;
        public uint Flags, Mask;
        public int Left, Top, Right, Bottom, RawLeft, RawTop, RawRight, RawBottom;
        public uint Orientation, Pressure;
    }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InitializeTouchInjection(uint maxCount, uint feedbackMode);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectTouchInput(uint count, in TouchContact contact);

    private static void ClickFixturePoint(nint window, Point center, nint foreground, Action settle)
    {
        var target = new CursorPoint { X = (int)Math.Round(center.X), Y = (int)Math.Round(center.Y) };
        PumpUntil(() => WindowFromPoint(target) == window && QuickForeground() == foreground,
            $"test target ({target.X},{target.Y}) is covered or foreground changed");
        Assert(GetCursorPos(out var original), "could not read the original cursor position");
        var source = HwndSource.FromHwnd(window);
        var root = source?.RootVisual as UIElement;
        nint TraceMouseMessage(nint _, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message is 0x06 or 0x21 or 0x201 or 0x202 or 0x215)
                Checks.Add($"Mouse HWND={window:X} message={message:X} wParam={wParam:X} foreground={QuickForeground():X}.");
            return 0;
        }
        void TraceMouseEvent(object sender, MouseButtonEventArgs args)
        {
            var hit = args.OriginalSource as FrameworkElement;
            Checks.Add($"Mouse WPF {args.RoutedEvent.Name} hit={hit?.Name} stylus={args.StylusDevice?.TabletDevice.Type} foreground={QuickForeground():X}.");
        }
        var observe = new MouseButtonEventHandler(TraceMouseEvent);
        source?.AddHook(TraceMouseMessage);
        root?.AddHandler(Mouse.PreviewMouseDownEvent, observe, handledEventsToo: true);
        root?.AddHandler(Mouse.PreviewMouseUpEvent, observe, handledEventsToo: true);
        try
        {
            Assert(SetCursorPos(target.X, target.Y), "could not move the fixture cursor");
            Pause(60); // Clear pointer movement/hover before pressing, then allow WPF to observe the held button.
            Assert(GetCursorPos(out var actual) && actual.X == target.X && actual.Y == target.Y &&
                WindowFromPoint(actual) == window && QuickForeground() == foreground, "test window moved before click");
            Checks.Add($"One paced Windows mouse click on ({target.X},{target.Y}) hit={window:X} foreground={foreground:X}.");
            SendMouseButton(2);
            try { Pause(55); }
            finally { SendMouseButton(4); }
            settle();
        }
        finally
        {
            if (source is { IsDisposed: false }) source.RemoveHook(TraceMouseMessage);
            root?.RemoveHandler(Mouse.PreviewMouseDownEvent, observe);
            root?.RemoveHandler(Mouse.PreviewMouseUpEvent, observe);
            if (GetCursorPos(out var current) && current.X == target.X && current.Y == target.Y) SetCursorPos(original.X, original.Y);
        }

        static void SendMouseButton(uint flags) =>
            Assert(SendInput(1, [new() { Mouse = new() { Flags = flags } }], Marshal.SizeOf<NativeInput>()) == 1,
                $"Windows did not inject mouse frame {flags:X}");
    }

    private static void TouchFixtureSlide(nint slide, Func<int> page, int before, int expected, string after)
    {
        var area = System.Windows.Forms.Screen.FromHandle(slide).Bounds;
        var point = new CursorPoint { X = area.Left + area.Width / 2, Y = area.Top + area.Height / 2 };
        nint hit = GetAncestor(WindowFromPoint(point), 2); // GA_ROOT
        Assert(page() == before && QuickForeground() == slide && hit == slide,
            $"the original PowerPoint show was not the native target after {after}: hit={hit:X}, foreground={QuickForeground():X}, show={slide:X}");
        Checks.Add($"One native touch on ({point.X},{point.Y}) over PowerPoint {slide:X} after {after}, page={before}.");
        SendPacedTouchStroke(point, 0, 4);
        if (expected != before)
            PumpUntil(() => page() != before, $"one native touch on PowerPoint did not advance after {after}");
        Pause(800);
        Assert(page() == expected && QuickForeground() == slide,
            $"the show did not stay on page {expected} after one touch after {after}");
    }

    // Opt-in integration check. Only create and close our own unsaved presentation.
    private static void RunQuickSlideShowChecks(bool drawReceipt = false, bool classroomTools = false, bool recordingControls = false,
        bool layoutSide = false, bool sidebarVisibility = false, bool nativeTouch = false, bool touchAssist = false, bool railCenter = false,
        bool mixedInput = false)
    {
        var existing = Process.GetProcessesByName("POWERPNT");
        bool startedOffice = existing.Length == 0;
        try
        {
            // Office may retain its empty, windowless automation server after Quit.
            Assert(startedOffice || existing.Length == 1 && existing[0].MainWindowHandle == 0, "PowerPoint is already in use");
        }
        finally { foreach (var process in existing) process.Dispose(); }
        var powerpoint = Type.GetTypeFromProgID("PowerPoint.Application", true)!;
        dynamic office = Activator.CreateInstance(powerpoint)!;
        dynamic? deck = null;
        dynamic? show = null;
        QuickAccessWindow? quick = null;
        TouchAssistService? fixtureAssist = null;
        string? railPlacement = null;
        try
        {
            Assert((int)office.Presentations.Count == 0 && (int)office.SlideShowWindows.Count == 0, "PowerPoint already owns an open presentation");
            deck = office.Presentations.Add(0); // Create the fixture without a separate editor window.
            bool legacyTouch = !touchAssist && !(classroomTools || recordingControls || drawReceipt);
            int slideCount = touchAssist || legacyTouch ? 4 : 2;
            for (int number = 1; number <= slideCount; number++)
            {
                dynamic slide = deck.Slides.Add(number, 12); // ppLayoutBlank
                slide.Shapes.AddTextbox(1, 55, 70, 550, 70).TextFrame.TextRange.Text = $"课堂演示 · 第 {number} 页";
                // Reserve page one for the no-turn control. The rest permit PowerPoint's own click.
                if (touchAssist || legacyTouch) slide.SlideShowTransition.AdvanceOnClick = number == 1 ? 0 : -1;
            }
            deck.SlideShowSettings.ShowType = 1; // ppShowTypeSpeaker
            show = deck.SlideShowSettings.Run();
            using var process = Process.GetProcessesByName("POWERPNT").Single();
            nint slideHandle = 0;
            bool FindSlide()
            {
                // The Office version used by PowerPointReader exposes its show HWND through screenClass.
                var candidate = FindWindowEx(0, 0, "screenClass", null);
                GetWindowThreadProcessId(candidate, out uint owner);
                if (owner != process.Id || FindWindowEx(0, candidate, "screenClass", null) != 0) return false;
                slideHandle = candidate;
                return true;
            }
            PumpUntil(FindSlide, "could not identify the single test slide show");
            show.Activate();
            bool activated = ActivateSlide(slideHandle);
            Checks.Add($"PowerPoint initial activation={activated}, show={slideHandle:X}, foreground={QuickForeground():X}");
            PumpUntil(() => QuickForeground() == slideHandle, "PowerPoint show did not become foreground");

            if (touchAssist)
            {
                show.View.PointerType = 1;
                StartTouchInjector();
                VerifyRailAndPowerPointTouchAssist(slideHandle, (uint)process.Id, () => (int)show.View.CurrentShowPosition);
                return;
            }

            int CurrentPage() => (int)show.View.CurrentShowPosition;
            void TouchPage(int before, int expected, string action)
            {
                PumpUntil(() => fixtureAssist is not null && FixtureTouchAssistReady(fixtureAssist),
                    "strict touch assist did not become ready on the original PowerPoint show", 8);
                TouchFixtureSlide(slideHandle, CurrentPage, before, expected, action);
            }
            if (legacyTouch)
            {
                show.View.PointerType = 1;
                StartTouchInjector();
                TouchFixtureSlide(slideHandle, CurrentPage, 1, 1, "the initial touch on the click-disabled PowerPoint slide");
                show.View.GotoSlide(2);
                PumpUntil(() => CurrentPage() == 2 && QuickForeground() == slideHandle,
                    "the fixture did not settle on the first reading slide after the no-turn control");
                if (!railCenter)
                {
                    fixtureAssist = CreateFixtureTouchAssist();
                    var enable = EnableFixtureTouchAssist(fixtureAssist);
                    PumpUntil(() => enable.IsCompleted, "strict touch assist did not start");
                    var response = enable.GetAwaiter().GetResult();
                    Assert(response.Outcome == "Succeeded" && FixtureTouchAssistEnabled(fixtureAssist),
                        "could not enable strict touch assist: " + response.Message);
                    Checks.Add("The owned Host touch assist is enabled in strict mode for native PowerPoint page turns.");
                }
            }

            if (drawReceipt)
            {
                RunScreenEdgeDrawReceiptChecks(slideHandle, () => (int)show.View.CurrentShowPosition);
                return;
            }
            if (classroomTools)
            {
                RunQuickClassroomToolsChecks(slideHandle, () => (int)show.View.CurrentShowPosition);
                return;
            }
            if (recordingControls)
            {
                RunQuickRecordingControlChecks(slideHandle);
                return;
            }
            if (layoutSide || sidebarVisibility || railCenter)
            {
                RunQuickLayoutSideChecks(slideHandle, CurrentPage, TouchPage, visibilityOnly: sidebarVisibility, centerOnly: railCenter);
                return;
            }
            if (nativeTouch)
            {
                VerifyPacedNativeRail(slideHandle,
                    () => TouchPage(2, 3, "the saved drag"),
                    () => TouchPage(3, 4, "the rolled-back drag"));
                return;
            }
            if (mixedInput)
            {
                VerifyMixedRailInput(slideHandle, CurrentPage, () => TouchPage(2, 3, "alternating touchscreen and mouse on the sidebar"));
                return;
            }

            string pipe = "NPEduTools.Test.slide-focus." + Guid.NewGuid().ToString("N");
            railPlacement = Path.Combine(_output, pipe + ".json");
            string display = System.Windows.Forms.Screen.FromHandle(slideHandle).DeviceName;
            File.WriteAllText(railPlacement, JsonSerializer.Serialize(new { LeftSide = true, RelativeY = .55, Display = display, Compact = false }));
            int shortcutOpens = 0;
            quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, () => { }, _ => shortcutOpens++, () => { }, () => { },
                canRestoreHiddenSidebar: true, placementPath: railPlacement);
            quick.ShowEntry();
            Assert(QuickForeground() == slideHandle, "the collapsed entry took focus when first shown");
            quick.UpdateLayout();
            var handleButton = (Button)quick.FindName("EdgeHandle");
            var center = handleButton.PointToScreen(new Point(handleButton.ActualWidth / 2, handleButton.ActualHeight / 2));
            var rail = new WindowInteropHelper(quick).Handle;
            ClickFixturePoint(rail, center, slideHandle, () => PumpUntil(() =>
                quick.IsActive && QuickForeground() == rail && ((FrameworkElement)quick.FindName("PanelSurface")).IsVisible,
                "expanded rail did not receive focus after a mouse click"));
            var prior = typeof(QuickAccessWindow).GetField("_previous", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(quick);
            Checks.Add($"After rail click: foreground={QuickForeground():X}, rail={new WindowInteropHelper(quick).Handle:X}, previous={prior:X}");
            Snapshot(quick, "quick-over-slide-show.png");
            quick.Collapse();
            Checks.Add($"After collapse: foreground={QuickForeground():X}, expected={slideHandle:X}");
            PumpUntil(() => QuickForeground() == slideHandle, "PowerPoint did not regain foreground after collapse");

            // Begin native input with a fresh compact HWND and isolated placement.
            quick.Shutdown();
            quick = null;
            PumpUntil(() => CurrentPage() == 2 && QuickForeground() == slideHandle,
                "the slideshow did not settle before the fresh touch fixture");
            string touchPipe = "NPEduTools.Test.slide-touch." + Guid.NewGuid().ToString("N");
            File.WriteAllText(railPlacement, JsonSerializer.Serialize(new { LeftSide = true, RelativeY = .55, Display = display, Compact = true }));
            quick = new QuickAccessWindow(touchPipe, () => { }, () => { }, () => { }, () => { }, _ => shortcutOpens++, () => { }, () => { },
                canRestoreHiddenSidebar: true, placementPath: railPlacement);
            quick.SetDensity(.9);
            quick.ShowEntry();
            quick.UpdateLayout();
            rail = new WindowInteropHelper(quick).Handle;
            var compactHandle = Button(quick, "EdgeHandle");
            int touchDowns = 0, opens = 0;
            bool passiveBeforeRelease = false;
            var panel = (FrameworkElement)quick.FindName("PanelSurface");
            var shortcutsEntry = Button(quick, "RailShortcuts");
            quick.AddHandler(UIElement.PreviewTouchDownEvent, new EventHandler<TouchEventArgs>((_, _) => touchDowns++), true);
            quick.AddHandler(UIElement.PreviewTouchUpEvent, new EventHandler<TouchEventArgs>((_, _) =>
            {
                if (touchDowns == 1)
                    passiveBeforeRelease = !shortcutsEntry.IsVisible && !panel.IsVisible && QuickForeground() == slideHandle;
            }), true);
            panel.IsVisibleChanged += (_, _) => { if (panel.IsVisible) opens++; };
            TraceRailTouch(quick, compactHandle, rail);
            var nativeReady = Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            PumpUntil(() => nativeReady.Task.IsCompleted && compactHandle.IsVisible && compactHandle.ActualHeight > 0 &&
                WindowFromPoint(ScreenCenter(compactHandle)) == rail && QuickForeground() == slideHandle,
                "the fresh compact rail did not settle over the foreground slideshow");
            var target = ScreenCenter(compactHandle);
            Checks.Add($"Fresh compact native target ({target.X},{target.Y}): hwnd={rail:X}, foreground={QuickForeground():X}.");
            SendPacedTouchStroke(target, 0, 4);
            PumpUntil(() => shortcutsEntry.IsVisible, "one native touch did not reveal the fresh compact toolbar");
            var settle = Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            PumpUntil(() => settle.Task.IsCompleted, "touch-generated messages did not settle");
            Assert(touchDowns == 1 && passiveBeforeRelease && opens == 0 && !panel.IsVisible && QuickForeground() == slideHandle,
                "the passive toolbar appeared before release, toggled twice, or took focus");
            Snapshot(quick, "compact-toolbar-over-powerpoint.png");

            var shortcuts = Enumerable.Range(0, 32).Select(i =>
                new ShortcutEntry(Guid.NewGuid(), $"测试课件 {i + 1}", "file", "isolated.txt")).ToArray();
            quick.SetShortcuts(shortcuts);
            TapSidebarButton(shortcutsEntry, slideHandle);
            PumpUntil(() => panel.IsVisible && HasForeground(quick), "one native touch on Shortcuts did not open its panel");
            Assert(opens == 1 && shortcutsEntry.IsVisible, "opening shortcuts lost the expanded toolbar or toggled the panel twice");
            Snapshot(quick, "compact-panel-over-powerpoint.png");
            quick.UpdateLayout();
            var scroll = (ScrollViewer)quick.FindName("ShortcutsPage");
            var slideFrom = Button(quick, shortcuts[6].OpenId, automation: true);
            var startPan = slideFrom.PointToScreen(new Point(slideFrom.ActualWidth / 2, slideFrom.ActualHeight / 2));
            target = new CursorPoint { X = (int)Math.Round(startPan.X), Y = (int)Math.Round(startPan.Y) };
            Assert(scroll.ScrollableHeight > 100 && WindowFromPoint(target) == rail && HasForeground(quick),
                "the touch-scroll target is not on the open shortcut list");
            for (int step = 1; step <= 6; step++)
            {
                var next = new CursorPoint { X = target.X, Y = target.Y - step * 17 };
                Assert(WindowFromPoint(next) == rail, "touch scroll would leave the test rail");
            }
            SendPacedTouchStroke(target, -102, 6);
            PumpUntil(() => scroll.VerticalOffset > 15, "native touch did not pan the shortcut list");
            Assert(shortcutOpens == 0 && panel.IsVisible, "scrolling activated a shortcut or closed the panel");
            Checks.Add("Native Windows touch pan beginning on a shortcut scrolled the panel without launching a shortcut.");

            TapSidebarButton(Button(quick, "CollapseButton"), rail);
            PumpUntil(() => QuickForeground() == slideHandle, "PowerPoint did not regain foreground after touch");
            Assert(!Button(quick, "RailTools").IsVisible && CurrentPage() == 2,
                "native touch changed slides or closing the panel expanded the rail");
            TouchPage(2, 3, "closing the detail panel by touch");
            Checks.Add("One native touch unveiled the toolbar without taking PowerPoint focus. A second touch explicitly opened Shortcuts beside the toolbar; closing restored the compact handle and PowerPoint foreground.");

            void TapSidebarButton(Button button, nint expectedForeground)
            {
                button.UpdateLayout();
                PumpUntil(() => button.IsVisible && button.ActualHeight > 0 &&
                    WindowFromPoint(ScreenCenter(button)) == rail && QuickForeground() == expectedForeground,
                    "the sidebar button did not settle as a native hit target: " + button.Name);
                SendPacedTouchStroke(ScreenCenter(button), 0, 4);
            }

            quick.Shutdown();
            quick = null;
            show.View.GotoSlide(2);
            PumpUntil(() => CurrentPage() == 2 && QuickForeground() == slideHandle,
                "the test slide show was not ready for a notification");
            VerifyNotificationOverSlideShow(slideHandle);
            Assert(CurrentPage() == 2 && QuickForeground() == slideHandle,
                "reading the notification changed slides or lost foreground");
            TouchPage(2, 3, "closing the notification");
            Checks.Add($"PowerPoint {office.Version}: minor notice preserved foreground; normal notice focused its text, closed by mouse, and one touch advanced the original show to slide 3.");
        }
        finally
        {
            StopTouchInjector();
            if (fixtureAssist is not null) StopFixtureTouchAssist(fixtureAssist);
            quick?.Shutdown();
            if (railPlacement is not null) File.Delete(railPlacement);
            if (deck is not null) deck.Saved = -1;
            if (show is not null) { show.View.Exit(); Marshal.FinalReleaseComObject(show); }
            if (deck is not null)
            {
                // A presentation created without an editor window can close itself when its show ends.
                try { deck.Close(); }
                catch (COMException error) when (error.HResult == unchecked((int)0x80048010)) { }
                finally { Marshal.FinalReleaseComObject(deck); }
            }
            int remainingDecks = (int)office.Presentations.Count;
            if (startedOffice && remainingDecks == 0) office.Quit();
            Checks.Add($"Fixture cleanup: remaining presentations={remainingDecks}");
            Marshal.FinalReleaseComObject(office);
        }
    }

    private static void SendTouch(uint flags, CursorPoint point)
    {
        var contact = new TouchContact
        {
            // The one permitted PT_TOUCH contact has index zero.
            Pointer = new TouchPointer { Type = 2, Flags = flags, Pixel = point },
            Mask = 7, Orientation = 90, Pressure = 32000,
            Left = point.X - 2, Top = point.Y - 2, Right = point.X + 2, Bottom = point.Y + 2
        };
        Assert(InjectTouchInput(1, in contact), $"Windows rejected touch frame {flags:X}: {Marshal.GetLastWin32Error()}");
    }

    private static void VerifyNotificationOverSlideShow(nint slideHandle)
    {
        var minor = new SchoolNotificationWindow(SchoolNotification.Preview(SchoolNotificationPriority.Minor));
        try
        {
            minor.Show();
            Assert(minor.IsVisible && QuickForeground() == slideHandle, "a minor notification interrupted the slide show");
        }
        finally { minor.Shutdown(); }

        string pipe = "NPEduTools.Test.notice-slide." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var payload = new NpepNotice("classroom-demo", 1, "下节课调整至实验楼 203", "请带上学习单和笔。", "NORMAL",
            DateTimeOffset.Now, null, "教务处", true);
        int displayed = 0, dismissed = 0;
        var server = Task.Run(() => WorkspaceProxy(pipe, request =>
        {
            var command = request.Notification!;
            Assert(request.Capability == "npep.notifications" && NpepNotificationContract.Valid(command), "unexpected slide fixture request");
            if (command.Action != "poll")
                Assert(command.Scope == NoticeScope && command.PublicationId == payload.PublicationId &&
                    command.Revision == payload.Revision, "the slide-show notification changed identity");
            if (command.Action == "displayed") Interlocked.Increment(ref displayed);
            if (command.Action == "dismissed") Interlocked.Increment(ref dismissed);
            var inbox = new NpepInboxState(NoticeScope, "ONLINE", "已同步", 1,
                [new(payload.PublicationId, payload.Revision, payload.Title, payload.Priority, true, dismissed > 0)],
                Current: dismissed == 0 ? payload : null, CanPresent: true);
            return Task.FromResult(new HostResponse(Protocol.Version, request.RequestId, "Succeeded", null, "isolated", Inbox: inbox));
        }, stop.Token));
        var main = IsolatedMainWindow(pipe);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(main.Dispatcher));
        Task? poll = null;
        try
        {
            poll = (Task)typeof(MainWindow).GetMethod("NotificationPollAsync", NoticeMembers)!.Invoke(main, null)!;
            PumpUntil(() => NoticeField<SchoolNotificationWindow>(main, "_schoolNotification")?.IsVisible == true &&
                Volatile.Read(ref displayed) == 1, "verified school notification did not appear over the slide show");
            var notice = NoticeField<SchoolNotificationWindow>(main, "_schoolNotification")!;
            var handle = new WindowInteropHelper(notice).Handle;
            var message = (ScrollViewer)notice.FindName("MessageScroll");
            PumpUntil(() => notice.IsActive && QuickForeground() == handle && message.IsKeyboardFocusWithin,
                "normal notification did not focus its text above PowerPoint");
            var close = (Button)notice.FindName("DismissButton");
            var center = close.PointToScreen(new Point(close.ActualWidth / 2, close.ActualHeight / 2));
            ClickFixturePoint(handle, center, handle, () => PumpUntil(() => !notice.IsVisible &&
                QuickForeground() == slideHandle, "closing the notification did not restore the slide show"));
            Assert(displayed == 1 && dismissed == 1 && notice.Backdrops.Count == 0, "the notification did not release its masks and record the two receipts");
        }
        finally
        {
            main.Close();
            stop.Cancel();
            try
            {
                if (poll is not null) PumpUntil(() => poll.IsCompleted, "notification polling did not stop");
                server.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }
    }
}
