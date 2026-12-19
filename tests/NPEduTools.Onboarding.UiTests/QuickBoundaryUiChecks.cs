using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NPEduTools.App;

internal static partial class Program
{
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern nint QuickForeground();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int QuickWindowStyle(nint window, int index);

    private static void TraceQuickFocus(QuickAccessWindow quick, Window other, string action, bool? activated = null)
    {
        var edge = (Button)quick.FindName("EdgeHandle");
        var handle = new WindowInteropHelper(quick).Handle;
        Checks.Add($"{action}: activation={activated?.ToString() ?? "unrequested"}, foreground={QuickForeground():X}, " +
            $"rail={handle:X}/{quick.IsActive}, fixture={new WindowInteropHelper(other).Handle:X}/{other.IsActive}, " +
            $"railExStyle={QuickWindowStyle(handle, -20):X}, mouseCapture={edge.IsMouseCaptured}, touches={edge.TouchesCaptured.Count()}");
    }

    private static bool HasForeground(Window window) => window.IsActive && QuickForeground() == new WindowInteropHelper(window).Handle;

    private static void ActivateFocusFixture(QuickAccessWindow quick, Window other)
    {
        other.Show();
        TraceQuickFocus(quick, other, "focus fixture", other.Activate());
        if (HasForeground(other)) return;
        // An OS-denied Activate may still mark a window active on its own WPF thread.
        // Establish actual foreground using a click on the fixture's own visible HWND.
        other.Topmost = true;
        try
        {
            other.UpdateLayout();
            ClickFixturePoint(new WindowInteropHelper(other).Handle, other.PointToScreen(new Point(36, 40)), QuickForeground(),
                () => PumpUntil(() => HasForeground(other), "the fixture did not acquire actual keyboard foreground"));
        }
        finally { other.Topmost = false; }
    }

    private static void RunQuickBoundaryChecks()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        string pipe = "NPEduTools.Test.quick-boundaries." + Guid.NewGuid().ToString("N");
        int settingsRequests = 0;
        var quick = new QuickAccessWindow(pipe, () => { }, () => { }, () => { }, () => settingsRequests++, _ => { }, () => { }, () => { });
        var failures = new List<string>();
        FixtureTouch? touch = null;
        Window? other = null;
        void Case(string name, Action test)
        {
            try { test(); Checks.Add(name + ": PASSED"); }
            catch (Exception e) { failures.Add(name + ": " + e.Message); Checks.Add(name + ": FAILED: " + e.Message); }
            finally
            {
                quick.SetCompact(false);
                quick.Collapse(false);
                other?.Close();
                other = null;
            }
        }
        void Settle()
        {
            var operation = Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            PumpUntil(() => operation.Task.IsCompleted, "input queue did not settle");
        }
        try
        {
            quick.Show(); quick.UpdateLayout();
            var edge = (Button)quick.FindName("EdgeHandle"); var panel = (FrameworkElement)quick.FindName("PanelSurface");
            var hint = (FrameworkElement)quick.FindName("MoveHint");
            var preference = (string)typeof(QuickAccessWindow).GetField("_settingsPath", flags)!.GetValue(quick)!;
            touch = new(301, quick, QuickHandleCenter(quick));
            void Touch(RoutedEvent routed) => edge.RaiseEvent(new TouchEventArgs(touch, Environment.TickCount) { RoutedEvent = routed });
            void Start()
            {
                touch.MoveTo(QuickHandleCenter(quick)); Touch(UIElement.PreviewTouchDownEvent);
                Assert(edge.TouchesCaptured.Any(t => t.Id == touch.Id), "handle did not capture the starting finger");
            }
            Point HandleTop() => quick.PointToScreen(edge.TranslatePoint(new Point(), quick));
            Point ScreenStart() => quick.PointToScreen(QuickHandleCenter(quick));
            double Dpi() => VisualTreeHelper.GetDpi(quick).DpiScaleY;
            void MoveTo(Point screenPoint, RoutedEvent routed)
            {
                touch.MoveTo(quick.PointFromScreen(screenPoint));
                Touch(routed);
            }
            void KeyEscape()
            {
                var source = PresentationSource.FromVisual(quick)!;
                quick.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Escape) { RoutedEvent = UIElement.PreviewKeyDownEvent });
            }
            Point At(Button button)
            {
                quick.UpdateLayout();
                return button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), quick);
            }
            void ToolTouch(Button button, RoutedEvent routed, Point at, FixtureTouch? finger = null)
            {
                var active = finger ?? touch;
                active.MoveTo(at);
                button.RaiseEvent(new TouchEventArgs(active, Environment.TickCount) { RoutedEvent = routed });
            }
            void RailButtonTap(string name, Func<bool> stillWaiting, Func<bool> completed)
            {
                var button = Button(quick, name);
                int clicks = 0;
                RoutedEventHandler count = (_, _) => clicks++;
                button.AddHandler(ButtonBase.ClickEvent, count, handledEventsToo: true);
                try
                {
                    Point at = At(button);
                    Assert(button.IsVisible && button.IsEnabled && stillWaiting(), "invalid setup for " + name);
                    ToolTouch(button, UIElement.PreviewTouchDownEvent, at);
                    Assert(ReferenceEquals(touch.Captured, button) && clicks == 0 && stillWaiting(),
                        name + " did not capture without triggering on touch down");
                    ToolTouch(button, UIElement.PreviewTouchMoveEvent, at + new Vector(0, 3));
                    ToolTouch(button, UIElement.PreviewTouchUpEvent, at);
                    Settle();
                    ToolTouch(button, UIElement.PreviewTouchUpEvent, at);
                    Settle();
                    Assert(clicks == 1 && !button.TouchesCaptured.Any() && completed(),
                        name + " did not complete exactly once after releasing capture");
                }
                finally { button.RemoveHandler(ButtonBase.ClickEvent, count); }
            }
            void WithForegroundPair(Action<Window, Window> test)
            {
                var first = new Window { Title = "NPEduTools.Test.foreground-first", Width = 240, Height = 160 };
                var second = new Window { Title = "NPEduTools.Test.foreground-second", Width = 240, Height = 160, ShowActivated = false };
                try
                {
                    second.Show();
                    first.Show();
                    SwitchOwnedForeground(first);
                    Settle();
                    Assert(HasForeground(first), "the first owned window did not retain foreground");
                    test(first, second);
                }
                finally
                {
                    quick.Collapse(false);
                    second.Close();
                    first.Close();
                }
            }
            void SwitchOwnedForeground(Window destination)
            {
                nint handle = new WindowInteropHelper(destination).Handle;
                destination.Activate();
                if (QuickForeground() != handle) ActivateSlide(handle);
                Assert(QuickForeground() == handle, "the owned foreground switch did not complete before dispatch");
            }
            Case("A compact tap shows the complete rail without focus or a preference write", () =>
            {
                other = new Window { Title = "NPEduTools.Test.compact-rail-focus", Width = 240, Height = 160 };
                ActivateFocusFixture(quick, other);
                quick.SetCompact(true); quick.UpdateLayout();
                var center = ScreenStart();
                var hwnd = new WindowInteropHelper(quick).Handle;
                Assert(ReadQuickTestRect(hwnd, out var surface), "the compact handle has no native window bounds");
                string before = File.ReadAllText(preference);
                DateTime lastWrite = File.GetLastWriteTimeUtc(preference);
                var tools = Button(quick, "RailTools");
                int GeometryRevision() => (int)typeof(QuickAccessWindow).GetField("_handleInputRevision", flags)!.GetValue(quick)!;
                Start();
                var pressContext = typeof(QuickAccessWindow).GetField("_handleInputContext", flags)!.GetValue(quick);
                int pressRevision = GeometryRevision();
                Touch(UIElement.PreviewTouchUpEvent);
                int releaseRevision = GeometryRevision();
                Settle();
                if (!tools.IsVisible || panel.IsVisible || !HasForeground(other))
                {
                    var observed = typeof(QuickAccessWindow).GetField("_observedForeground", flags)!.GetValue(quick);
                    var observedRevision = typeof(QuickAccessWindow).GetField("_foregroundRevision", flags)!.GetValue(quick);
                    var observedTick = typeof(QuickAccessWindow).GetField("_foregroundChangedAt", flags)!.GetValue(quick);
                    Checks.Add($"First compact tap: {pressContext}, gesture revisions {pressRevision}/{releaseRevision}/{GeometryRevision()}; " +
                        $"observed HWND={observed}, foreground revision={observedRevision}, tick={observedTick}; tools={tools.IsVisible}, panel={panel.IsVisible}.");
                    TraceQuickFocus(quick, other, "after first compact tap");
                }
                Assert(!panel.IsVisible && tools.IsVisible && HasForeground(other) && !edge.TouchesCaptured.Any(),
                    "one touch failed to show the light rail without opening the detail panel or taking focus");
                Assert((ScreenStart() - center).Length <= 2 && ReadQuickTestRect(hwnd, out var expandedSurface) && expandedSurface.Equals(surface),
                    "temporary expansion moved the handle center or resized the native input surface");
                Snapshot(quick, "compact-handle-open-rail.png");
                Start(); Touch(UIElement.PreviewTouchUpEvent); Settle();
                Assert(!panel.IsVisible && !tools.IsVisible && HasForeground(other) && (ScreenStart() - center).Length <= 2,
                    "a second tap failed to fold the rail at the same center");

                for (int press = 1; press <= 5; press++)
                {
                    Start(); Touch(UIElement.PreviewTouchUpEvent); Settle();
                    Assert(tools.IsVisible == (press % 2 == 1) && !panel.IsVisible && HasForeground(other),
                        "consecutive taps left the temporary rail in the wrong state");
                }
                Click(quick, "RailTools"); Settle();
                Assert(panel.IsVisible && tools.IsVisible && HasForeground(quick),
                    "the explicit classroom entry did not open the panel beside the full rail");
                Click(quick, "CollapseButton");
                Settle();
                Assert(!panel.IsVisible && !tools.IsVisible && HasForeground(other) && File.ReadAllText(preference) == before &&
                    File.GetLastWriteTimeUtc(preference) == lastWrite && (ScreenStart() - center).Length <= 2,
                    "closing the panel lost the saved compact shape, changed its file or failed to restore foreground");
                quick.OpenPanel(); Click(quick, "LayoutButton"); Click(quick, "LayoutShape");
                Assert(!panel.IsVisible && Button(quick, "RailSecRandom").IsVisible,
                    "switching back to the full rail lost direct access to flash draw");
                other.Close(); other = null;
            });
            Case("A queued handle tap cannot open over a newly foreground window", () => WithForegroundPair((_, second) =>
            {
                quick.SetCompact(true);
                quick.UpdateLayout();
                var tools = Button(quick, "RailTools");
                Start();
                Touch(UIElement.PreviewTouchUpEvent);
                Assert(!tools.IsVisible && !panel.IsVisible && !edge.TouchesCaptured.Any(),
                    "the handle tap was not deferred until capture released");
                SwitchOwnedForeground(second);
                Settle();
                Assert(!tools.IsVisible && !panel.IsVisible && HasForeground(second),
                    "the old handle release opened over the new foreground");

                Start();
                Touch(UIElement.PreviewTouchUpEvent);
                Settle();
                Assert(tools.IsVisible && !panel.IsVisible && HasForeground(second),
                    "a fresh handle tap could not open the toolbar in the new foreground context");
            }));
            Case("A foreground detour cannot revive a handle tap when the same window returns", () => WithForegroundPair((first, second) =>
            {
                quick.SetCompact(true);
                quick.UpdateLayout();
                var tools = Button(quick, "RailTools");
                var observe = typeof(QuickAccessWindow).GetMethod("ObserveForeground", flags)
                    ?? throw new InvalidOperationException("the foreground observer is unavailable");
                void DeliverForeground(Window window, uint tick) =>
                    observe.Invoke(quick, [new WindowInteropHelper(window).Handle, tick]);

                DeliverForeground(first, unchecked((uint)Environment.TickCount));
                Start();
                // Hold actual foreground stable while delivering both notifications.
                // This fails if release compares only the current HWND with the starting HWND.
                uint afterPress = unchecked((uint)Environment.TickCount + 1);
                DeliverForeground(second, afterPress);
                DeliverForeground(first, afterPress);
                Touch(UIElement.PreviewTouchUpEvent);
                Settle();
                Assert(!tools.IsVisible && !panel.IsVisible && !edge.TouchesCaptured.Any() && HasForeground(first),
                    "the older tap survived an observed foreground detour");
                Start();
                Touch(UIElement.PreviewTouchUpEvent);
                Settle();
                Assert(tools.IsVisible && !panel.IsVisible && HasForeground(first),
                    "the new touch could not start after foreground returned");
            }));
            Case("A queued toolbar action cannot activate its panel over a newly foreground window", () => WithForegroundPair((_, second) =>
            {
                quick.SetCompact(true);
                quick.UpdateLayout();
                var tools = Button(quick, "RailTools");
                Start();
                Touch(UIElement.PreviewTouchUpEvent);
                Settle();
                Point at = At(tools);
                ToolTouch(tools, UIElement.PreviewTouchDownEvent, at);
                Assert(ReferenceEquals(touch.Captured, tools), "the toolbar did not capture the starting finger");
                ToolTouch(tools, UIElement.PreviewTouchUpEvent, at);
                Assert(!panel.IsVisible && !tools.TouchesCaptured.Any(), "the toolbar action was not deferred until capture released");
                SwitchOwnedForeground(second);
                Settle();
                Assert(!panel.IsVisible && HasForeground(second), "the queued toolbar action took the new window's foreground");

                if (!tools.IsVisible)
                {
                    Start();
                    Touch(UIElement.PreviewTouchUpEvent);
                    Settle();
                }
                RailButtonTap("RailTools", () => tools.IsVisible && !panel.IsVisible && HasForeground(second),
                    () => panel.IsVisible && HasForeground(quick));
                quick.Collapse();
                Settle();
                Assert(HasForeground(second), "the fresh toolbar action restored the wrong foreground");
            }));
            Case("Foreground loss rolls back an armed drag and ignores its late release", () => WithForegroundPair((_, second) =>
            {
                quick.SetCompact(true);
                quick.UpdateLayout();
                string before = File.ReadAllText(preference);
                Point origin = HandleTop();
                Start();
                Point start = ScreenStart();
                var workArea = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(quick).Handle).WorkingArea;
                double destination = start.Y < (workArea.Top + workArea.Bottom) / 2 ? 38 : -38;
                var end = start + new Vector(0, destination * Dpi());
                MoveTo(end, UIElement.PreviewTouchMoveEvent);
                quick.UpdateLayout();
                Assert((HandleTop() - origin).Length > 20 && edge.TouchesCaptured.Any() && File.ReadAllText(preference) == before,
                    "the fixture did not first arm and move a captured drag without saving");

                SwitchOwnedForeground(second);
                Settle();
                Assert(HasForeground(second), "the interrupted drag reclaimed foreground before release");
                MoveTo(end, UIElement.PreviewTouchUpEvent);
                Settle();
                quick.UpdateLayout();
                Assert((HandleTop() - origin).Length <= 2 && File.ReadAllText(preference) == before &&
                    !edge.TouchesCaptured.Any() && !panel.IsVisible && !hint.IsVisible && HasForeground(second),
                    "late release saved the interrupted drag, reopened the sidebar, or took focus");
            }));
            Case("Flash Draw remains actionable from the temporary toolbar", () =>
            {
                quick.SetCompact(true); quick.UpdateLayout();
                int calls = 0;
                var id = Guid.NewGuid();
                quick.SetSecRandomQuickDrawAction(() =>
                {
                    calls++;
                    return Task.FromResult(new SidebarDrawReceipt(SidebarDrawState.Pending, "隔离待核实", id));
                }, () => Task.CompletedTask);
                Start(); Touch(UIElement.PreviewTouchUpEvent); Settle();
                var flash = Button(quick, "RailSecRandom");
                Assert(flash.IsVisible && flash.IsEnabled, "the temporarily visible Flash Draw could not be used");
                RailButtonTap("RailSecRandom", () => calls == 0, () => calls == 1);
                Assert(calls == 1 && flash.IsVisible && ((FrameworkElement)quick.FindName("DrawReceiptCard")).IsVisible && !panel.IsVisible,
                    "the temporary rail swallowed Flash Draw or hid its pending receipt");
                quick.ApplyVerifiedSidebarDraw(new(SidebarDrawState.Reconciled, "隔离已确认", id));
                Assert(!flash.IsVisible && !panel.IsVisible && !((FrameworkElement)quick.FindName("DrawReceiptCard")).IsVisible,
                    "the resolved one-time action left a toolbar or receipt visible");
            });
            Case("Rail and panel buttons capture on press and invoke exactly once on release", () =>
            {
                other = new Window { Title = "NPEduTools.Test.touch-tool-focus", Width = 240, Height = 160 };
                ActivateFocusFixture(quick, other);
                var layout = (FrameworkElement)quick.FindName("LayoutOptions");
                var toolsPage = (FrameworkElement)quick.FindName("ToolsPage");
                var shortcutsPage = (FrameworkElement)quick.FindName("ShortcutsPage");
                var railTools = Button(quick, "RailTools");
                quick.SetCompact(true);
                RevealToolbar();
                RailButtonTap("RailTools", () => railTools.IsVisible && !panel.IsVisible && HasForeground(other),
                    () => panel.IsVisible && toolsPage.IsVisible && HasForeground(quick));
                RailButtonTap("RailShortcuts", () => toolsPage.IsVisible, () => shortcutsPage.IsVisible && !toolsPage.IsVisible);
                RailButtonTap("RailTools", () => shortcutsPage.IsVisible, () => toolsPage.IsVisible && !shortcutsPage.IsVisible);
                RailButtonTap("LayoutButton", () => !layout.IsVisible, () => layout.IsVisible && !toolsPage.IsVisible);
                RailButtonTap("LayoutBack", () => layout.IsVisible, () => !layout.IsVisible && toolsPage.IsVisible);
                RailButtonTap("CollapseButton", () => panel.IsVisible, () => !panel.IsVisible && !railTools.IsVisible && HasForeground(other));
                RevealToolbar();
                RailButtonTap("RailShortcuts", () => !panel.IsVisible, () => panel.IsVisible && shortcutsPage.IsVisible);
                quick.Collapse();
                RevealToolbar();
                int previous = settingsRequests;
                RailButtonTap("RailSettings", () => settingsRequests == previous && railTools.IsVisible,
                    () => settingsRequests == previous + 1 && !railTools.IsVisible && !panel.IsVisible);
                quick.SetCompact(false);
                RailButtonTap("RailFold", () => railTools.IsVisible, () => !railTools.IsVisible && !panel.IsVisible);

                void RevealToolbar()
                {
                    quick.UpdateLayout();
                    Start();
                    Touch(UIElement.PreviewTouchUpEvent);
                    Settle();
                    Assert(railTools.IsVisible && !panel.IsVisible, "could not reveal the temporary toolbar");
                }
            });
            Case("Tool drag-out, lost capture, and hiding ignore late release and a second finger", () =>
            {
                var settings = Button(quick, "RailSettings");
                var tools = Button(quick, "RailTools");
                Point at = At(settings);
                int previous = settingsRequests;
                ToolTouch(settings, UIElement.PreviewTouchDownEvent, at);
                ToolTouch(settings, UIElement.PreviewTouchMoveEvent, at + new Vector(-75, 0));
                ToolTouch(settings, UIElement.PreviewTouchMoveEvent, at);
                ToolTouch(settings, UIElement.PreviewTouchUpEvent, at);
                Settle();
                Assert(settingsRequests == previous && !settings.TouchesCaptured.Any(), "dragging outside and back still invoked Settings");
                ToolTouch(settings, UIElement.PreviewTouchDownEvent, at);
                ToolTouch(settings, UIElement.PreviewTouchMoveEvent, at + new Vector(0, 14));
                ToolTouch(settings, UIElement.PreviewTouchUpEvent, at);
                Settle();
                Assert(settingsRequests == previous && !settings.TouchesCaptured.Any(), "large in-button drift still invoked Settings");

                ToolTouch(settings, UIElement.PreviewTouchDownEvent, at);
                Assert(settings.ReleaseTouchCapture(touch), "Settings had no capture to lose");
                ToolTouch(settings, UIElement.PreviewTouchUpEvent, at);
                Settle();
                Assert(settingsRequests == previous && !settings.TouchesCaptured.Any(), "the late up after capture loss invoked Settings");
                ToolTouch(settings, UIElement.PreviewTouchDownEvent, at);
                quick.SetAutoHidden(true);
                Assert(!settings.TouchesCaptured.Any(), "automatic hiding retained the captured button");
                quick.SetAutoHidden(false);
                ToolTouch(settings, UIElement.PreviewTouchUpEvent, at);
                Settle();
                Assert(settingsRequests == previous, "showing the rail let a previous contact invoke Settings");

                ToolTouch(settings, UIElement.PreviewTouchDownEvent, At(settings));
                var otherFinger = new FixtureTouch(302, quick, At(tools));
                try
                {
                    ToolTouch(tools, UIElement.PreviewTouchDownEvent, At(tools), otherFinger);
                    ToolTouch(tools, UIElement.PreviewTouchUpEvent, At(tools), otherFinger);
                    Settle();
                    Assert(settingsRequests == previous && !panel.IsVisible && ReferenceEquals(touch.Captured, settings) &&
                        !tools.TouchesCaptured.Any(), "a second finger opened Classroom or displaced the first contact");
                    ToolTouch(settings, UIElement.PreviewTouchUpEvent, At(settings));
                    Settle();
                    Assert(settingsRequests == previous + 1 && !settings.TouchesCaptured.Any(),
                        "the original finger could not finish normally after the second contact");
                }
                finally { otherFinger.Stop(); }
            });
            Case("A drag starting on a tool scrolls the short rail without opening the panel", () =>
            {
                var viewport = (ScrollViewer)quick.FindName("RailToolsViewport");
                var tools = Button(quick, "RailTools");
                double height = viewport.MaxHeight;
                try
                {
                    viewport.MaxHeight = 100;
                    viewport.ScrollToTop();
                    Settle();
                    Point start = At(tools);
                    Assert(viewport.ScrollableHeight > 30 && viewport.VerticalOffset == 0 && !panel.IsVisible,
                        "the short rail fixture did not create an overflowing tool list");
                    ToolTouch(tools, UIElement.PreviewTouchDownEvent, start);
                    ToolTouch(tools, UIElement.PreviewTouchMoveEvent, start - new Vector(0, 6));
                    Settle();
                    Assert(viewport.VerticalOffset == 0 && !panel.IsVisible, "touch jitter scrolled or opened the tools");
                    var end = start - new Vector(0, 42);
                    ToolTouch(tools, UIElement.PreviewTouchMoveEvent, end);
                    Settle();
                    Assert(viewport.VerticalOffset > 15 && ReferenceEquals(touch.Captured, tools) && !panel.IsVisible,
                        "dragging from a tool did not scroll with the original capture or triggered Classroom");
                    ToolTouch(tools, UIElement.PreviewTouchUpEvent, end);
                    Settle();
                    Assert(!tools.TouchesCaptured.Any() && viewport.VerticalOffset > 15 && !panel.IsVisible,
                        "scroll release invoked Classroom, lost the scroll position or retained capture");
                }
                finally
                {
                    viewport.MaxHeight = height;
                    viewport.ScrollToTop();
                    Settle();
                }
            });
            Case("Rail buttons still support native mouse and keyboard activation", () =>
            {
                other = new Window { Title = "NPEduTools.Test.rail-mouse-keyboard", Width = 240, Height = 160 };
                ActivateFocusFixture(quick, other);
                var tools = Button(quick, "RailTools");
                var hwnd = new WindowInteropHelper(quick).Handle;
                ClickFixturePoint(hwnd, quick.PointToScreen(At(tools)), QuickForeground(),
                    () => PumpUntil(() => panel.IsVisible && HasForeground(quick), "the classroom button ignored the mouse"));
                var collapse = Button(quick, "CollapseButton");
                Keyboard.Focus(collapse);
                Assert(collapse.IsKeyboardFocused && HasForeground(quick), "the fixture cannot safely send keyboard input");
                const uint keyboardInput = 1, keyUp = 2;
                Assert(SendInput(2, [new() { Type = keyboardInput, Keyboard = new() { VirtualKey = 0x20 } },
                    new() { Type = keyboardInput, Keyboard = new() { VirtualKey = 0x20, Flags = keyUp } }], Marshal.SizeOf<NativeInput>()) == 2,
                    "Windows did not send Space to the focused sidebar button");
                PumpUntil(() => !panel.IsVisible && HasForeground(other), "Space did not close the panel and restore focus");
            });
            Case("Escape during a pressed handle cannot reopen on release", () =>
            {
                Start();
                KeyEscape(); Touch(UIElement.PreviewTouchUpEvent); Settle();
                Assert(panel.Visibility == Visibility.Collapsed && !edge.TouchesCaptured.Any(), "Escape was undone by the old finger release");
            });
            Case("Closing a panel during a pressed handle aborts the gesture", () =>
            {
                quick.OpenPanel(); quick.UpdateLayout();
                Start();
                quick.Collapse(false); Touch(UIElement.PreviewTouchUpEvent); Settle();
                Assert(panel.Visibility == Visibility.Collapsed && !edge.TouchesCaptured.Any(), "dismissed panel reopened after release");
            });
            Case("A coalesced horizontal outside touch-up cannot open or move the handle", () =>
            {
                var top = HandleTop();
                string before = File.ReadAllText(preference);
                Start();
                var inward = new Vector((quick.LeftSide ? 1 : -1) * 60 * Dpi(), 0);
                MoveTo(ScreenStart() + inward, UIElement.PreviewTouchUpEvent); Settle();
                Assert(!panel.IsVisible && !edge.TouchesCaptured.Any() && (HandleTop() - top).Length <= 2 &&
                    File.ReadAllText(preference) == before, "a horizontal outside release opened or moved the handle");
            });
            Case("Collapsed direct drag distinguishes jitter, horizontal cancellation, and vertical placement", () =>
            {
                foreach (bool compact in new[] { false, true })
                {
                    quick.SetSide(compact); quick.SetCompact(compact); quick.UpdateLayout();
                    var top = HandleTop();
                    var start = ScreenStart();
                    double dpi = Dpi();
                    string before = File.ReadAllText(preference);
                    var inward = new Vector((quick.LeftSide ? 1 : -1) * 60 * dpi, -17 * dpi);
                    Start();
                    MoveTo(start + inward, UIElement.PreviewTouchMoveEvent);
                    MoveTo(start, UIElement.PreviewTouchMoveEvent);
                    MoveTo(start, UIElement.PreviewTouchUpEvent); Settle();
                    Assert(!panel.IsVisible && !edge.TouchesCaptured.Any() && (HandleTop() - top).Length <= 2 &&
                        File.ReadAllText(preference) == before, "horizontal slide and re-entry opened or moved the handle");

                    Start();
                    MoveTo(start - new Vector(0, 6 * dpi), UIElement.PreviewTouchMoveEvent);
                    Assert((HandleTop() - top).Length <= 2, "small vertical jitter moved the locked position");
                    var end = start + new Vector(0, (compact ? 34 : -34) * dpi);
                    MoveTo(end, UIElement.PreviewTouchMoveEvent); quick.UpdateLayout();
                    Assert(!panel.IsVisible && edge.TouchesCaptured.Any(t => t.Id == touch.Id) &&
                        Math.Abs(HandleTop().Y - top.Y - (end.Y - start.Y)) <= 2 &&
                        File.ReadAllText(preference) == before, "direct drag jumped, opened the panel, lost capture or saved early");
                    MoveTo(end, UIElement.PreviewTouchUpEvent); Settle();
                    Assert(!panel.IsVisible && !hint.IsVisible && !edge.TouchesCaptured.Any() &&
                        File.ReadAllText(preference) != before && quick.LeftSide == compact &&
                        Button(quick, "RailTools").IsVisible != compact, "direct release did not save while preserving the side and rail shape");
                }
            });
            Case("Failed direct-drag save restores both location and preference", () =>
            {
                quick.UpdateLayout();
                var top = HandleTop();
                string before = File.ReadAllText(preference);
                using var lockPreference = File.Open(preference, FileMode.Open, FileAccess.Read, FileShare.Read);
                Start();
                var end = ScreenStart() - new Vector(0, 44 * Dpi());
                MoveTo(end, UIElement.PreviewTouchMoveEvent); quick.UpdateLayout();
                Assert((HandleTop() - top).Length > 20, "the handle never moved before the forced write failure");
                MoveTo(end, UIElement.PreviewTouchUpEvent); Settle();
                quick.UpdateLayout();
                var restored = HandleTop();
                Assert((restored - top).Length <= 2, $"failed save restored to {restored} instead of {top}");
                Assert(File.ReadAllText(preference) == before, "failed save changed the existing preferences");
                Assert(!panel.IsVisible && !edge.TouchesCaptured.Any(), "failed save toggled the panel or retained capture");
                Assert(hint.IsVisible && ((TextBlock)quick.FindName("MoveHintTitle")).Text == "位置未保存" &&
                    ((TextBlock)quick.FindName("MoveHintDetail")).Text == "已回到原位，请重试。",
                    "failed placement did not explain that the position was restored");
            });
            Case("Folding the active panel returns focus to the previous application", () =>
            {
                other = new Window { Title = "NPEduTools.Test.quick-focus", Width = 240, Height = 160 };
                ActivateFocusFixture(quick, other);
                quick.OpenPanel(); TraceQuickFocus(quick, other, "panel opened");
                PumpUntil(() => HasForeground(quick), "quick panel could not become foreground");
                Click(quick, "RailFold"); Settle();
                Assert(HasForeground(other) && !quick.IsActive, "folded rail retained keyboard focus");
                other.Close(); other = null;
            });
            Case("Explicit touch move keeps the original shape and only saves on release", () =>
            {
                foreach (bool compact in new[] { false, true })
                {
                    quick.SetSide(compact); quick.SetCompact(compact); EnterQuickMove(quick);
                    var hintLeft = hint.TranslatePoint(new Point(), quick).X;
                    var handleLeft = edge.TranslatePoint(new Point(), quick).X;
                    Assert((hintLeft > handleLeft) == quick.LeftSide, "position tips appeared beyond the screen edge");
                    if (compact) Snapshot(quick, "compact-handle-position-mode.png");
                    var top = HandleTop();
                    string before = File.ReadAllText(preference);
                    Start();
                    var start = quick.PointToScreen(QuickHandleCenter(quick));
                    double dpi = VisualTreeHelper.GetDpi(quick).DpiScaleY;
                    var end = start - new Vector(0, 30 * dpi);
                    MoveTo(start - new Vector(0, 9 * dpi), UIElement.PreviewTouchMoveEvent);
                    Assert((HandleTop() - top).Length <= 2, "small jitter moved the handle in position mode");
                    MoveTo(end, UIElement.PreviewTouchMoveEvent);
                    quick.UpdateLayout();
                    Assert(edge.TouchesCaptured.Any(t => t.Id == touch.Id) && Math.Abs(HandleTop().Y - (top.Y - 30 * dpi)) <= 2 &&
                        File.ReadAllText(preference) == before, "the captured handle jumped, lost capture or saved before release");
                    MoveTo(end, UIElement.PreviewTouchUpEvent); Settle();
                    Assert(!panel.IsVisible && !hint.IsVisible && !edge.TouchesCaptured.Any() && File.ReadAllText(preference) != before &&
                        Button(quick, "RailTools").IsVisible != compact, "release did not save and restore the original sidebar shape");
                }
            });
            Case("Lost capture rolls back visible position and preserves the saved position", () =>
            {
                EnterQuickMove(quick);
                var top = HandleTop();
                string before = File.ReadAllText(preference);
                Start();
                var end = quick.PointToScreen(QuickHandleCenter(quick)) - new Vector(0, 65);
                MoveTo(end, UIElement.PreviewTouchMoveEvent);
                Assert((HandleTop() - top).Length > 10, "test did not first move the handle");
                edge.ReleaseTouchCapture(touch);
                MoveTo(end, UIElement.PreviewTouchUpEvent); Settle();
                Assert(!hint.IsVisible && !panel.IsVisible && (HandleTop() - top).Length <= 2 &&
                    File.ReadAllText(preference) == before, "lost capture saved a partial move or a late up reopened the panel");
            });
            Case("Touch can cancel position mode without a keyboard", () =>
            {
                EnterQuickMove(quick);
                string before = File.ReadAllText(preference);
                Start(); Touch(UIElement.PreviewTouchUpEvent); Settle();
                Assert(!hint.IsVisible && !panel.IsVisible && File.ReadAllText(preference) == before,
                    "tapping did not cancel positioning without changing preferences");
            });
            Case("Fullscreen suppression while touching releases capture and ignores late up", () =>
            {
                EnterQuickMove(quick);
                string before = File.ReadAllText(preference);
                Start();
                MoveTo(quick.PointToScreen(QuickHandleCenter(quick)) - new Vector(0, 55), UIElement.PreviewTouchMoveEvent);
                quick.SetAutoHidden(true);
                Assert(!quick.IsVisible && !edge.TouchesCaptured.Any(), "suppression retained touch capture");
                quick.SetAutoHidden(false); Touch(UIElement.PreviewTouchUpEvent); Settle();
                Assert(!hint.IsVisible && !panel.IsVisible && !edge.TouchesCaptured.Any() && File.ReadAllText(preference) == before,
                    "suppression kept position mode, saved a move or let a late release revive the panel");
            });
            Case("An explicit move returns keyboard focus only after touch release", () =>
            {
                other = new Window { Title = "NPEduTools.Test.drag-focus", Width = 240, Height = 160 };
                ActivateFocusFixture(quick, other);
                quick.OpenPanel(); quick.UpdateLayout(); PumpUntil(() => HasForeground(quick), "expanded drag could not become foreground");
                EnterQuickMove(quick);
                var start = QuickHandleCenter(quick);
                Start();
                double scale = (double)typeof(QuickAccessWindow).GetField("_gestureScale", flags)!.GetValue(quick)!;
                var end = quick.PointToScreen(start) - new Vector(0, 30 * scale);
                touch.MoveTo(quick.PointFromScreen(end)); Touch(UIElement.PreviewTouchMoveEvent);
                Assert(quick.IsActive && edge.TouchesCaptured.Any(), "drag restores focus before releasing capture");
                touch.MoveTo(quick.PointFromScreen(end)); Touch(UIElement.PreviewTouchUpEvent); Settle();
                Assert(HasForeground(other) && !quick.IsActive && !edge.TouchesCaptured.Any(), "completed expanded drag retained foreground focus");
                other.Close(); other = null;
            });
            Case("The same expanded routed touch drag collapses without a jump and commits only on release", () =>
            {
                quick.OpenPanel(); quick.UpdateLayout();
                Assert(panel.IsVisible, "could not open the panel for routed drag");
                var top = HandleTop();
                var start = ScreenStart();
                string before = File.ReadAllText(preference);
                Start();
                var end = start - new Vector(0, 38 * Dpi());
                MoveTo(end, UIElement.PreviewTouchMoveEvent); quick.UpdateLayout();
                Assert(!panel.IsVisible && edge.TouchesCaptured.Any(t => t.Id == touch.Id) &&
                    Math.Abs(HandleTop().Y - top.Y - (end.Y - start.Y)) <= 2 && File.ReadAllText(preference) == before,
                    "the collapsing panel jumped, saved early or released the original finger before drag completed");
                end -= new Vector(0, 13 * Dpi());
                MoveTo(end, UIElement.PreviewTouchMoveEvent); quick.UpdateLayout();
                Assert(Math.Abs(HandleTop().Y - top.Y - (end.Y - start.Y)) <= 2, "the folded rail stopped following the original touch");
                // WPF may reproject the release against the window that has just moved.
                MoveTo(end - new Vector(0, 12 * Dpi()), UIElement.PreviewTouchUpEvent); Settle();
                Assert(Math.Abs(HandleTop().Y - top.Y - (end.Y - start.Y)) <= 2 &&
                    !edge.TouchesCaptured.Any() && !panel.IsVisible && File.ReadAllText(preference) != before,
                    "release lost the new position, retained the touch or reopened the panel");
            });
        }
        finally
        {
            touch?.Stop(); other?.Close(); quick.Shutdown();
            string preference = (string)typeof(QuickAccessWindow).GetField("_settingsPath", flags)!.GetValue(quick)!;
            File.Delete(preference); File.Delete(preference + ".tmp");
        }
        if (failures.Count > 0) throw new InvalidOperationException(string.Join("\n", failures));
    }
}
