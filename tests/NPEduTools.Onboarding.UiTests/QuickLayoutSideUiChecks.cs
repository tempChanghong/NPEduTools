using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunQuickLayoutSideChecks(nint slide, Func<int> slideNumber, Action<int, int, string> touchPage,
        bool visibilityOnly = false, bool centerOnly = false)
    {
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        const uint down = 0x10006, move = 0x20006, up = 0x40000;
        string pipe = "NPEduTools.Test.quick-layout-side." + Guid.NewGuid().ToString("N");
        string path = Path.Combine(_output, pipe + ".placement.json");
        QuickAccessWindow MakeRail(bool canRecover = true) => new(pipe, () => { }, () => { }, () => { }, () => { }, _ => { },
            () => { }, () => { }, canRestoreHiddenSidebar: canRecover, placementPath: path);
        var quick = MakeRail();
        var area = System.Windows.Forms.Screen.FromHandle(slide);
        string display = area.DeviceName;
        const double initialHeight = .39;
        nint hwnd = 0;
        try
        {
            quick.Shutdown();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new { LeftSide = false, RelativeY = initialHeight, Display = display, Compact = true }));
            quick = MakeRail();
            quick.SetDensity(.9);
            quick.Update(new TouchAssistState(true, false, false, "启用"), "辅助已开启", true, "就绪", true);
            quick.SetShortcuts(Enumerable.Range(1, 24)
                .Select(index => new ShortcutEntry(Guid.NewGuid(), $"课件 {index}", "file", Path.Combine(_output, $"{index}.pptx"))).ToArray());
            quick.ShowEntry();
            hwnd = new WindowInteropHelper(quick).Handle;
            quick.UpdateLayout();
            if (centerOnly) { CheckTemporaryGeometry(); return; }
            TraceRailTouch(quick, Button(quick, "EdgeHandle"), hwnd);
            if (visibilityOnly) { CheckSidebarVisibility(); return; }
            Snapshot(quick, "00-compact-right.png");
            OpenFromSlide();
            Click(quick, "LayoutButton");
            PumpUntil(() => Button(quick, "LayoutRight").IsVisible, "the same panel did not display layout options");
            Snapshot(quick, "01-layout-wide.png");
            Click(quick, "LayoutBack");

            quick.SetDensity(.8);
            var shortBounds = CapPanelHeight();
            Checks.Add($"Short layout {shortBounds.Width:F0}×{shortBounds.Height:F0} px, {VisualTreeHelper.GetDpi(quick).PixelsPerInchX} DPI.");
            var ppt = Button(quick, "PauseButton");
            var pptPosition = ppt.PointToScreen(new Point());
            Click(quick, "LayoutButton");
            var left = Button(quick, "LayoutLeft");
            var right = Button(quick, "LayoutRight");
            var back = Button(quick, "LayoutBack");
            var layout = Control<FrameworkElement>("LayoutOptions");
            var panel = Control<FrameworkElement>("PanelSurface");
            quick.UpdateLayout();
            Assert(AutomationProperties.GetItemStatus(right) == "当前侧" &&
                layout.IsVisible && !ppt.IsVisible && new WindowInteropHelper(Window.GetWindow(left)).Handle == hwnd,
                "the subview lost the current-side indication or opened another window");
            var layoutBounds = RelativeBounds(layout, quick);
            foreach (var button in new[] { back, left, right, Button(quick, "LayoutShape"), Button(quick, "LayoutMove") })
            {
                var bounds = RelativeBounds(button, quick);
                Assert(button.IsVisible && bounds.Width >= 43.5 && bounds.Height >= 43.5 && layoutBounds.Contains(bounds),
                    "the short layout's touch target is clipped or undersized: " + button.Name);
            }
            Snapshot(quick, "02-layout-short.png");
            Tap(back);
            PumpUntil(() => !layout.IsVisible && ppt.IsVisible, "touch return did not restore the classroom page");
            Assert(ppt.PointToScreen(new Point()) == pptPosition && Button(quick, "LayoutButton").IsKeyboardFocused,
                "return moved the fixed PPT control or lost its navigation focus");

            Click(quick, "RailShortcuts");
            var shortcuts = Control<ScrollViewer>("ShortcutsPage");
            shortcuts.ScrollToVerticalOffset(300);
            PumpUntil(() => shortcuts.VerticalOffset > 100, "the shortcuts fixture did not scroll");
            double offset = shortcuts.VerticalOffset;
            Click(quick, "LayoutButton");
            Tap(back);
            PumpUntil(() => shortcuts.IsVisible, "touch return did not restore the shortcuts page");
            Assert(shortcuts.VerticalOffset == offset && !ppt.IsVisible, "return replaced the previous scroll position or tab");
            Checks.Add("The layout lives in one HWND. First-screen controls are at least 44 effective DIP. Touch Return restored both the fixed PPT position and the prior shortcut offset.");

            Click(quick, "LayoutButton");
            string before = File.ReadAllText(path);
            DateTime lastWrite = File.GetLastWriteTimeUtc(path);
            var contact = Hold(left);
            try
            {
                var outside = ScreenCenter(right);
                SendPacedTouchFrame(move, outside);
                contact = outside;
                Pause(28);
                var inside = ScreenCenter(left);
                SendPacedTouchFrame(move, inside);
                contact = inside;
                Pause(28);
            }
            finally { SendPacedTouchFrame(up, contact); }
            Pause(90);
            Assert(!quick.LeftSide && layout.IsVisible && File.ReadAllText(path) == before && File.GetLastWriteTimeUtc(path) == lastWrite,
                "a finger that left the left button changed placement, even after returning");
            contact = Hold(left);
            try { left.ReleaseAllTouchCaptures(); Pause(30); }
            finally { SendPacedTouchFrame(up, contact); }
            Pause(90);
            Tap(right);
            Assert(!quick.LeftSide && layout.IsVisible && File.ReadAllText(path) == before && File.GetLastWriteTimeUtc(path) == lastWrite,
                "capture loss or a tap on the current side wrote placement or closed the layout");
            Checks.Add("Native slide-out/re-entry, lost capture and the current-side tap made no placement write.");

            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Tap(left);
                PumpUntil(() => Control<TextBlock>("LayoutSaveError").IsVisible, "a locked file did not explain the save error");
                Assert(!quick.LeftSide && layout.IsVisible && File.ReadAllText(path) == before, "failed save moved the rail or changed the original");
            }
            Tap(left);
            PumpUntil(() => quick.LeftSide && !panel.IsVisible && QuickForeground() == slide, "tap did not snap left, collapse and restore PowerPoint");
            var turned = ReadPlacement();
            Assert(turned.Left && turned.Compact && turned.Display == display && turned.Height == initialHeight && slideNumber() == 2,
                "tap changed the monitor, height, shape or original slide");
            touchPage(2, 3, "switching the rail left");
            OpenFromSlide();
            Click(quick, "LayoutButton");
            CapPanelHeight();
            Assert(AutomationProperties.GetItemStatus(left) == "当前侧", "reopening did not mark the saved side");
            Snapshot(quick, "03-left-after-reopen.png");
            Checks.Add("A write failure left the old rail in place; a fresh touch rolled the rail left, kept display/height/compact shape, and returned focus to the real PowerPoint for the next slide.");

            Click(quick, "LayoutMove");
            var edge = Button(quick, "EdgeHandle");
            var hint = Control<FrameworkElement>("MoveHint");
            PumpUntil(() => hint.IsVisible, "the original fine drag no longer opened");
            before = File.ReadAllText(path);
            contact = Hold(edge);
            try
            {
                var destination = new CursorPoint { X = contact.X, Y = contact.Y - 54 };
                SendPacedTouchFrame(move, destination);
                contact = destination;
                Pause(34);
                Assert(File.ReadAllText(path) == before && hint.IsVisible, "fine drag wrote before release");
            }
            finally { SendPacedTouchFrame(up, contact); }
            PumpUntil(() => !hint.IsVisible && QuickForeground() == slide && File.ReadAllText(path) != before,
                "fine drag did not persist on release and return focus");
            var moved = ReadPlacement();
            Assert(moved.Left && moved.Compact && moved.Display == display && moved.Height < turned.Height,
                "fine drag stopped retaining side, screen or shape");
            OpenFromSlide();
            Click(quick, "LayoutButton");
            Click(quick, "LayoutMove");
            PumpUntil(() => hint.IsVisible, "could not reopen fine drag");
            before = File.ReadAllText(path);
            Tap(edge);
            PumpUntil(() => !hint.IsVisible && QuickForeground() == slide, "tap no longer cancels the original drag mode");
            Assert(File.ReadAllText(path) == before, "cancelled fine drag wrote placement");

            var savedPoint = edge.PointToScreen(new Point());
            quick.Shutdown();
            quick = MakeRail();
            quick.SetDensity(.8);
            quick.ShowEntry();
            hwnd = new WindowInteropHelper(quick).Handle;
            quick.UpdateLayout();
            var reopenedEdge = Button(quick, "EdgeHandle");
            TraceRailTouch(quick, reopenedEdge, hwnd);
            Assert(QuickForeground() == slide && quick.LeftSide && !Button(quick, "RailTools").IsVisible &&
                (reopenedEdge.PointToScreen(new Point()) - savedPoint).Length <= 2 && ReadPlacement() == moved,
                "a fresh window did not read the already saved side, height and shape");
            Pause(170);
            Tap(reopenedEdge);
            PumpUntil(() => Button(quick, "RailTools").IsVisible && !Control<FrameworkElement>("PanelSurface").IsVisible &&
                QuickForeground() == slide, "native touch did not reveal the saved left rail without taking focus");
            Tap(Button(quick, "RailTools"));
            PumpUntil(() => HasForeground(quick) && Control<FrameworkElement>("PanelSurface").IsVisible,
                "native touch on the recreated left rail did not open the classroom panel");
            Click(quick, "LayoutButton");
            quick.UpdateLayout();
            Tap(Button(quick, "LayoutRight"));
            PumpUntil(() => !quick.LeftSide && !Control<FrameworkElement>("PanelSurface").IsVisible && QuickForeground() == slide,
                "a native tap did not switch the recreated rail back to the right");
            var switchedBack = ReadPlacement();
            Assert(!switchedBack.Left && switchedBack.Height == moved.Height && switchedBack.Display == display && switchedBack.Compact,
                "returning to the right discarded the fine-tuned height, display or shape");
            Checks.Add("Native fine drag still saves on release and cancels by tap. A recreated rail reopens at its saved coordinates and switches back right without losing its tuned height.");

            quick.SetCompact(false);
            quick.SetDensity(.9);
            quick.UpdateClassroomMode(new("课堂模式 · 日常模式", "自动录课按原有计划判断。", "日常", false));
            quick.SetSecRandomQuickDrawAction(() => throw new InvalidOperationException("layout test should not send a draw"),
                () => Task.CompletedTask);
            OpenFromSlide();
            CheckFullRail();
            Snapshot(quick, "04-full-right-wide.png");

            quick.SetDensity(.8);
            CapPanelHeight();
            Tap(Button(quick, "RailShortcuts"));
            PumpUntil(() => Control<ScrollViewer>("ShortcutsPage").IsVisible, "the compact visual style blocked switching to shortcuts");
            CapPanelHeight();
            CheckFullRail();
            Snapshot(quick, "05-full-right-short.png");

            quick.SetSide(true);
            PumpUntil(() => quick.LeftSide && QuickForeground() == slide, "the full rail did not return to PowerPoint when moving left");
            Pause(180);
            Tap(Button(quick, "EdgeHandle"));
            PumpUntil(() => Control<FrameworkElement>("PanelSurface").IsVisible && HasForeground(quick),
                "the moved rail did not open from its new left-side handle");
            CapPanelHeight();
            CheckFullRail();
            Snapshot(quick, "06-full-left-short.png");

            Tap(Button(quick, "RailFold"));
            PumpUntil(() => ReadPlacement().Compact && !Button(quick, "RailFold").IsVisible && QuickForeground() == slide,
                "the bottom handle button did not fold the full rail and restore PowerPoint with one tap");
            CheckHandle();
            Snapshot(quick, "07-compact-left.png");
            Tap(Button(quick, "EdgeHandle"));
            PumpUntil(() => Button(quick, "RailTools").IsVisible && !Control<FrameworkElement>("PanelSurface").IsVisible &&
                QuickForeground() == slide, "one native tap did not reveal the compact toolbar without taking focus");
            Tap(Button(quick, "RailShortcuts"));
            PumpUntil(() => Control<ScrollViewer>("ShortcutsPage").IsVisible && Button(quick, "RailTools").IsVisible &&
                HasForeground(quick), "the visible shortcut entry did not open its panel beside the rail");
            quick.Collapse();
            PumpUntil(() => QuickForeground() == slide, "closing the compact panel did not return to the original slide");
            Checks.Add("Full and compact rails mirror their handle. All six full-rail buttons fit 44 effective DIP targets; the bottom handle control folds in one tap.");

            void CheckTemporaryGeometry()
            {
                foreach (bool isLeft in new[] { false, true })
                {
                    foreach (double height in new[] { 0d, .5, 1d })
                    {
                        quick.Shutdown();
                        File.WriteAllText(path, JsonSerializer.Serialize(new
                        {
                            LeftSide = isLeft, RelativeY = height, Display = display, Compact = true
                        }));
                        quick = MakeRail();
                        quick.SetDensity(.9);
                        quick.ShowEntry();
                        hwnd = new WindowInteropHelper(quick).Handle;
                        quick.UpdateLayout();
                        var handle = Button(quick, "EdgeHandle");
                        var handleBounds = ScreenBounds(handle);
                        var saved = File.ReadAllText(path);
                        Assert(ReadQuickTestRect(hwnd, out var surface), "the compact toolbar has no native bounds");

                        Point Center() => quick.PointToScreen(QuickHandleCenter(quick));
                        Point center = Center();
                        CheckHit(handle);
                        ClickFixturePoint(hwnd, center, slide, () => PumpUntil(() =>
                            Button(quick, "RailTools").IsVisible, "one real mouse click did not expand the toolbar"));
                        Pause(200);
                        quick.UpdateLayout();
                        var work = area.WorkingArea;
                        var workspace = new Rect(work.Left - 1, work.Top - 1, work.Width + 2, work.Height + 2);
                        var dpi = VisualTreeHelper.GetDpi(quick);
                        var viewport = Control<ScrollViewer>("RailToolsViewport");
                        var viewportBounds = ScreenBounds(viewport);
                        var names = new[] { "RailTools", "RailShortcuts", "RailSecRandom", "RailSettings" };
                        Assert((Center() - center).Length <= 2 && QuickForeground() == slide &&
                            !Control<FrameworkElement>("PanelSurface").IsVisible && !Button(quick, "RailFold").IsVisible &&
                            ReadQuickTestRect(hwnd, out var openSurface) && openSurface.Equals(surface),
                            "temporary expansion moved the physical handle or capture window, took focus, or opened details");
                        Assert(workspace.Contains(viewportBounds), "expanded tool viewport did not fit its monitor");
                        foreach (string name in names)
                        {
                            var button = Button(quick, name);
                            if (viewport.ScrollableHeight > 0)
                            {
                                button.BringIntoView();
                                quick.UpdateLayout();
                            }
                            var bounds = ScreenBounds(button);
                            Assert(button.IsVisible && workspace.Contains(bounds) && WindowFromPoint(ScreenCenter(button)) == hwnd &&
                                bounds.Width >= 43.5 * dpi.DpiScaleX && bounds.Height >= 43.5 * dpi.DpiScaleY,
                                "expanded tool could not be reached at its minimum touch target: " + name);
                        }
                        bool above = viewportBounds.Bottom <= handleBounds.Top + 1;
                        bool below = viewportBounds.Top >= handleBounds.Bottom - 1;
                        Assert((above || below) && (height != 0 || below) && (height != 1 || above),
                            "tools split across the handle, or failed to grow away from the nearest work-area edge");
                        string edgePosition = height == 0 ? "top" : height == 1 ? "bottom" : "middle";
                        Snapshot(quick, $"compact-expanded-{(isLeft ? "left" : "right")}-{edgePosition}.png");

                        ClickFixturePoint(hwnd, center, slide, () => PumpUntil(() =>
                            !Button(quick, "RailTools").IsVisible, "one mouse click did not fold the toolbar"));
                        quick.UpdateLayout();
                        Assert(!Control<FrameworkElement>("PanelSurface").IsVisible && !Button(quick, "RailTools").IsVisible &&
                            (Center() - center).Length <= 2 && QuickForeground() == slide &&
                            File.ReadAllText(path) == saved,
                            "folding did not keep the same center and the saved compact style");
                        Checks.Add($"Temporary rail at {edgePosition} on the {(isLeft ? "left" : "right")}: " +
                            $"{(above ? "above" : "below")} centered handle, fixed HWND, all four touch targets inside the work area.");
                    }
                }
            }

            static Rect ScreenBounds(FrameworkElement item) =>
                new(item.PointToScreen(new Point()), item.PointToScreen(new Point(item.ActualWidth, item.ActualHeight)));

            void CheckSidebarVisibility()
            {
                quick.SetDensity(.8);
                OpenFromSlide();
                Tap(Button(quick, "LayoutButton"));
                PumpUntil(() => Control<FrameworkElement>("LayoutOptions").IsVisible, "layout did not open for Hide");
                Snapshot(quick, "07-hide-action-wide.png");
                var visibilityBounds = CapPanelHeight();
                Checks.Add($"Sidebar visibility at {VisualTreeHelper.GetDpi(quick).PixelsPerInchX} DPI, " +
                    $"{visibilityBounds.Width:F0}×{visibilityBounds.Height:F0} px.");
                var hide = Button(quick, "HideSidebarLayout");
                var backButton = Button(quick, "LayoutBack");
                hide.BringIntoView();
                Pause(160);
                var hideBounds = RelativeBounds(hide, quick);
                Assert(hide.IsEnabled && hideBounds.Width >= 43.5 && hideBounds.Height >= 43.5 &&
                    RelativeBounds(backButton, quick).Bottom <= hideBounds.Top, "hide action overlaps Back or has a small target");
                Snapshot(quick, "08-hide-action-short.png");
                var visiblePlacement = ReadPlacement();
                string visibilityBefore = File.ReadAllText(path);
                var hideContact = Hold(hide);
                try
                {
                    hideContact = ScreenCenter(backButton);
                    SendPacedTouchFrame(move, hideContact);
                    Pause(30);
                    hideContact = ScreenCenter(hide);
                    SendPacedTouchFrame(move, hideContact);
                    Pause(30);
                }
                finally { SendPacedTouchFrame(up, hideContact); }
                Pause(120);
                Assert(quick.IsVisible && !quick.ManuallyHidden && File.ReadAllText(path) == visibilityBefore,
                    "a finger leaving Hide then returning still hid the entry");

                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Tap(hide);
                    PumpUntil(() => Control<TextBlock>("HideSidebarLayoutError").IsVisible, "a failed visibility save gave no feedback");
                    Assert(quick.IsVisible && !quick.ManuallyHidden && File.ReadAllText(path) == visibilityBefore,
                        "a failed visibility save hid the recovery surface");
                }
                Tap(hide);
                PumpUntil(() => !quick.IsVisible && quick.ManuallyHidden && QuickForeground() == slide,
                    "the native hide action left the handle or did not restore PowerPoint focus");
                Assert(ReadPlacement() == visiblePlacement, "hiding changed the saved placement");
                touchPage(2, 3, "hiding the rail");

                quick.SetAutoHidden(true);
                quick.SetAutoHidden(false);
                quick.ShowEntry();
                quick.OpenPanel();
                Assert(!quick.IsVisible && quick.ManuallyHidden, "the end of automatic avoidance reopened a manually hidden rail");
                quick.Shutdown();
                quick = MakeRail();
                quick.ShowEntry();
                Assert(!quick.IsVisible && quick.ManuallyHidden && ReadPlacement() == visiblePlacement,
                    "a new rail failed to read the saved manual preference and unchanged placement");

                // The Settings recovery route remains usable when no tray icon exists.
                var main = new MainWindow(pipe, null, initializeServices: false);
                try
                {
                    typeof(MainWindow).GetField("_quick", fields)!.SetValue(main, quick);
                    void RefreshSettings() => typeof(MainWindow).GetMethod("RefreshSidebarVisibility", fields)!.Invoke(main, null);
                    quick.EntryVisibilityChanged += RefreshSettings;
                    RefreshSettings();
                    main.Show();
                    Click(main, "SettingsNav");
                    Click(main, "GeneralSettingsTab");
                    var reveal = Button(main, "SidebarVisibilityButton");
                    main.UpdateLayout();
                    reveal.BringIntoView();
                    Pause(100);
                    bool trayAbsent = typeof(MainWindow).GetField("_tray", fields)!.GetValue(main) is null;
                    Assert(reveal.IsVisible && reveal.IsEnabled && Equals(reveal.Content, "显示屏边入口") && trayAbsent,
                        $"the no-tray settings did not offer recovery (visible {reveal.IsVisible}, enabled {reveal.IsEnabled}, action {reveal.Content}, no tray {trayAbsent})");
                    quick.SetAutoHidden(true);
                    Click(main, "SidebarVisibilityButton");
                    var visibilityHint = (TextBlock)main.FindName("SidebarVisibilityHint")!;
                    Assert(!quick.ManuallyHidden && !quick.IsVisible && visibilityHint.Text.Contains("结束后会显示"),
                        "restore during a presentation did not queue the entry or made it visible too early");
                    Snapshot(main, "09-sidebar-settings-avoidance.png");
                    quick.SetAutoHidden(false);
                    Assert(quick.IsVisible && !Button(quick, "RailTools").IsVisible && ReadPlacement() == visiblePlacement,
                        "ending avoidance did not restore the saved side, height and compact shape");
                    Click(main, "SidebarVisibilityButton");
                    Assert(!quick.IsVisible && quick.ManuallyHidden, "settings could not hide the sidebar again");

                    typeof(MainWindow).GetMethod("InitializeTray", fields)!.Invoke(main, null);
                    RefreshSettings();
                    var trayAction = (System.Windows.Forms.ToolStripMenuItem?)typeof(MainWindow).GetField("_trayShowSidebar", fields)!.GetValue(main);
                    Assert(trayAction is { Available: true }, "the notification-area menu did not expose a hidden entry");
                    trayAction!.PerformClick();
                    Assert(quick.IsVisible && !quick.ManuallyHidden && !trayAction.Available && ReadPlacement() == visiblePlacement,
                        "the tray did not restore the entry at the saved placement");
                    quick.OpenPanel();
                    hwnd = new WindowInteropHelper(quick).Handle;
                    TraceRailTouch(quick, Button(quick, "EdgeHandle"), hwnd);
                    Click(quick, "LayoutButton");
                    var hideFromLayout = Button(quick, "HideSidebarLayout");
                    quick.UpdateLayout();
                    hideFromLayout.BringIntoView();
                    Pause(160);
                    Tap(hideFromLayout);
                    PumpUntil(() => quick.ManuallyHidden && !quick.IsVisible, "the layout shortcut failed to hide the whole sidebar");
                }
                finally
                {
                    typeof(MainWindow).GetField("_quick", fields)!.SetValue(main, null);
                    main.Close();
                }
                quick.Shutdown();
                quick = MakeRail(canRecover: false);
                quick.ShowEntry();
                Assert(quick.IsVisible && !quick.ManuallyHidden && !Button(quick, "HideSidebarLayout").IsEnabled &&
                    !quick.SetManuallyHidden(true), "a startup with no recovery route hid the last usable handle");
                Checks.Add("Native touch slide-out cancelled hiding, a locked file preserved the entry, and a real PowerPoint show retained focus. Saved visibility survived reopening and auto-avoidance. Settings and the tray restored position and shape. Missing recovery kept the handle.");
            }

            void CheckFullRail()
            {
                var groups = new[] { "EdgeHandle", "RailTools", "RailShortcuts", "RailSecRandom", "RailSettings", "RailFold" };
                var railBounds = RelativeBounds(Control<Border>("Rail"), quick);
                double bottom = railBounds.Top;
                foreach (string name in groups)
                {
                    var button = Button(quick, name);
                    var bounds = RelativeBounds(button, quick);
                    Assert(button.IsVisible && bounds.Width >= 43.5 && bounds.Height >= 43.5 && railBounds.Contains(bounds) && bounds.Top >= bottom,
                        "the button is undersized, clipped, or out of the agreed order: " + name);
                    bottom = bounds.Bottom;
                }
                var tools = Button(quick, "RailTools");
                var shortcutsButton = Button(quick, "RailShortcuts");
                bool shortcutsOpen = Control<ScrollViewer>("ShortcutsPage").IsVisible;
                var selected = shortcutsOpen ? shortcutsButton : tools;
                var inactive = shortcutsOpen ? tools : shortcutsButton;
                var marker = (Border)selected.Template.FindName("ActiveBar", selected);
                var selectedBounds = RelativeBounds(selected, quick);
                var markerBounds = RelativeBounds(marker, quick);
                Assert(marker.IsVisible && ((Border)inactive.Template.FindName("ActiveBar", inactive)).Visibility == Visibility.Collapsed &&
                    (markerBounds.Left > selectedBounds.Left + selectedBounds.Width / 2) == quick.LeftSide,
                    "the active mark did not follow the open page and face the panel");
                CheckHandle();
            }

            void CheckHandle()
            {
                quick.UpdateLayout();
                var handle = RelativeBounds(Button(quick, "EdgeHandle"), quick);
                var arrow = RelativeBounds(Control<TextBlock>("HandleDirection"), quick);
                Assert(Math.Abs((arrow.Top + arrow.Bottom - handle.Top - handle.Bottom) / 2) <= 2 &&
                    (arrow.Left > handle.Left + handle.Width / 2) == quick.LeftSide,
                    "the handle arrow was not centered vertically or mirrored toward the panel");
            }

            T Control<T>(string name) where T : FrameworkElement => (T)quick.FindName(name);
            void OpenFromSlide()
            {
                // Exercise the same touch device when opening and when changing layout.
                var open = Button(quick, "EdgeHandle");
                if (ReadPlacement().Compact)
                {
                    var tools = Button(quick, "RailTools");
                    TapFromSlide(open);
                    PumpUntil(() => tools.IsVisible && QuickForeground() == slide,
                        "the test toolbar did not open over the foreground slide");
                    open = tools;
                }
                TapFromSlide(open);
                PumpUntil(() => HasForeground(quick) && Control<FrameworkElement>("PanelSurface").IsVisible,
                    "the classroom panel did not settle over PowerPoint");
                if (!Control<FrameworkElement>("ToolsPage").IsVisible) Tap(Button(quick, "RailTools"));
                PumpUntil(() => Control<FrameworkElement>("ToolsPage").IsVisible, "the classroom page did not settle");

                void TapFromSlide(Button button)
                {
                    Assert(QuickForeground() == slide, "the original PowerPoint was not in the foreground before opening the rail");
                    Tap(button);
                }
            }

            (bool Left, double Height, string? Display, bool Compact) ReadPlacement()
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                var root = document.RootElement;
                return (root.GetProperty("LeftSide").GetBoolean(), root.GetProperty("RelativeY").GetDouble(),
                    root.GetProperty("Display").GetString(), root.GetProperty("Compact").GetBoolean());
            }

            Rect CapPanelHeight()
            {
                var panel = Control<FrameworkElement>("PanelSurface");
                quick.UpdateLayout();
                Assert(ReadQuickTestRect(hwnd, out var bounds), "the rail has no native bounds");
                double screenHeight = ScreenBounds(panel).Height;
                Assert(panel.ActualHeight > 0 && screenHeight > 0, "the panel is not arranged");
                double height = Math.Min(600, screenHeight);
                // The native input receiver spans the work area. Only the panel
                // should be constrained, so WISP keeps the same coordinate origin.
                panel.VerticalAlignment = VerticalAlignment.Top;
                panel.MaxHeight = height * panel.ActualHeight / screenHeight;
                quick.UpdateLayout();
                var shortBounds = ScreenBounds(panel);
                Assert(Math.Abs(shortBounds.Height - height) <= 2 &&
                    ReadQuickTestRect(hwnd, out var native) && native.Equals(bounds),
                    "short panel relayout changed the touch receiver or failed to fit the fixture height");
                return shortBounds;
            }

            CursorPoint Hold(Button button)
            {
                var point = CheckHit(button);
                SendPacedTouchFrame(down, point);
                try
                {
                    for (int count = 0; count < 8 && !button.TouchesCaptured.Any(); count++)
                    {
                        Pause(24);
                        var nextPoint = new CursorPoint { X = point.X + (count % 2 == 0 ? 5 : -5), Y = point.Y };
                        SendPacedTouchFrame(move, nextPoint);
                        point = nextPoint;
                    }
                    PumpUntil(() => button.TouchesCaptured.Any(), "native touch did not capture " + button.Name);
                    return point;
                }
                catch { SendPacedTouchFrame(up, point); throw; }
            }

            void Tap(Button button)
            {
                var point = CheckHit(button);
                int presses = 0, releases = 0;
                EventHandler<TouchEventArgs> pressed = (_, _) => presses++;
                EventHandler<TouchEventArgs> released = (_, _) => releases++;
                button.AddHandler(UIElement.PreviewTouchDownEvent, pressed, handledEventsToo: true);
                button.AddHandler(UIElement.PreviewTouchUpEvent, released, handledEventsToo: true);
                try
                {
                    SendPacedTouchStroke(point, 0, 4);
                    PumpUntil(() => presses != 0 && releases != 0, "Windows did not deliver the native press and release to " + button.Name);
                    Pause(95);
                    Assert(presses == 1 && releases == 1, "the fixture delivered more than one touch to " + button.Name);
                }
                finally
                {
                    button.RemoveHandler(UIElement.PreviewTouchDownEvent, pressed);
                    button.RemoveHandler(UIElement.PreviewTouchUpEvent, released);
                }
            }

            CursorPoint CheckHit(Button button)
            {
                quick.UpdateLayout();
                // The comparison VM can have the installed rail running too. Raise
                // only this fixture at its current bounds without activating it.
                if (button.IsVisible && WindowFromPoint(ScreenCenter(button)) != hwnd)
                    Assert(ResizeQuickTestWindow(hwnd, new nint(-1), 0, 0, 0, 0, 0x13), "could not raise the isolated rail");
                PumpUntil(() => button.IsVisible && button.ActualHeight > 0 && WindowFromPoint(ScreenCenter(button)) == hwnd,
                    "native touch target did not settle: " + button.Name);
                var point = ScreenCenter(button);
                Assert(button.IsVisible && WindowFromPoint(point) == hwnd, "native touch would leave the isolated rail: " + button.Name);
                return point;
            }
        }
        finally
        {
            quick.Shutdown();
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
    }
}
