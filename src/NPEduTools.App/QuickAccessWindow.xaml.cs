using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NPEduTools.Contracts;
using Forms = System.Windows.Forms;

namespace NPEduTools.App;

public partial class QuickAccessWindow : Window
{
    private Action? _examAware;
    private Action? _secRandom;
    public void SetSecRandomAction(Action action) => _secRandom = action;
    private void SecRandomClicked(object sender, RoutedEventArgs e) => _secRandom?.Invoke();
    private Action? _classroomMode;
    public void SetClassroomModeAction(Action action) => _classroomMode = action;
    private void ClassroomModeClicked(object sender, RoutedEventArgs e) => _classroomMode?.Invoke();
    public void UpdateClassroomMode(ClassroomModePresentation view)
    {
        ClassroomModeTitle.Text = view.Title;
        ClassroomModeDetail.Text = view.Detail;
        RailModeText.Text = view.RailLabel;
        _handleStatus = view.Title + "\n" + view.Detail;
        RefreshHandleLabel();
        ClassroomModeTitle.SetResourceReference(TextBlock.ForegroundProperty, view.Attention ? "TeacherWarningBrush" : "TeacherTextBrush");
    }
    public void SetExamAwareAction(Action action) => _examAware = action;
    private void ExamAwareClicked(object sender, RoutedEventArgs e) => _examAware?.Invoke();
    private const double RailWidth = 80, RailHeight = 390, CompactHeight = 94, PanelWidth = 470, PanelHeight = 620;
    private const double MinimumTouchTarget = 44, RailButtonSize = 52, MoveHintWidth = 202;
    private const double HandleDragThreshold = 12, HandleVerticalBias = 1.5;
    private sealed record Placement(bool LeftSide = false, double RelativeY = 0.78, string? Display = null,
        bool Compact = false, bool ManuallyHidden = false);
    private readonly string _settingsPath;
    private readonly bool _canRestoreHiddenSidebar;
    private readonly Action _power, _pause, _startClassIsland, _settings;
    private readonly Action<ShortcutEntry> _openShortcut;
    private readonly Action _manageShortcuts, _repairShortcut;
    internal Action? AddShortcut { get; init; }
    private Placement _placement = new();
    private nint _handle, _previous, _lastExternalForeground, _foregroundHook;
    private readonly ForegroundCallback _foregroundChanged;
    private bool _autoHidden;
    private bool _expanded, _dragging, _closing, _positioning, _shortcutsSelected;
    private bool _transientRailExpanded;
    private bool FullRailVisible => !_placement.Compact || _transientRailExpanded || _expanded;
    internal long ShortcutViewRevision { get; private set; }
    private bool _tapCancelled, _dragCancelled, _directMove, _onboardingPending;
    private string? _handleStatus;
    private Placement? _moveOrigin;
    private nint _moveReturnFocus;
    private Point? _handlePressStart;
    private SidebarInputContext _handleInputContext;
    private TouchDevice? _handleTouch;
    private TouchDevice? SidebarTouchOwner => _handleTouch ?? _navigationPress?.Finger ?? _drawTouch ?? _pptTouch ?? RecordingTouch ?? _layoutTouch;
    private int _handleInputRevision;
    private double _dragOffsetY;
    private double _gestureScale = 1;
    private long _handleActivity = Stopwatch.GetTimestamp();
    private long? _placementFailureAt;
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _studyTask, _recordingTask, _taskOrderDirty;
    private bool _recordingControlSlot, _studyNextSlot;
    private Action? _study;
    private string _studyStatus = "等待连接后台";
    private Action? _openRecording, _openRecordingPlan;
    private Func<Guid, Task>? _skipAutomaticToday;
    private bool _skipPending, _canSkipDay;
    private Guid _automaticOwner;
    private RecordingState? _currentRecording;

    public QuickAccessWindow(string endpoint, Action power, Action pause, Action startClassIsland, Action settings,
        Action<ShortcutEntry> openShortcut, Action manageShortcuts, Action repairShortcut, bool canRestoreHiddenSidebar = false)
        : this(endpoint, power, pause, startClassIsland, settings, openShortcut, manageShortcuts, repairShortcut, canRestoreHiddenSidebar, null) { }

    internal QuickAccessWindow(string endpoint, Action power, Action pause, Action startClassIsland, Action settings,
        Action<ShortcutEntry> openShortcut, Action manageShortcuts, Action repairShortcut, bool canRestoreHiddenSidebar, string? placementPath)
    {
        _canRestoreHiddenSidebar = canRestoreHiddenSidebar;
        _power = power; _pause = pause; _startClassIsland = startClassIsland; _settings = settings;
        _openShortcut = openShortcut; _manageShortcuts = manageShortcuts; _repairShortcut = repairShortcut;
        _settingsPath = placementPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NPEduTools", "ui",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)))[..24] + ".json");
        try
        {
            if (File.Exists(_settingsPath) && new FileInfo(_settingsPath).Length < 4096)
            {
                var saved = JsonSerializer.Deserialize<Placement>(File.ReadAllText(_settingsPath));
                if (saved is not null && double.IsFinite(saved.RelativeY)) _placement = saved with { RelativeY = Math.Clamp(saved.RelativeY, 0, 1) };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        try { _densityPreference = DesktopDensity.Read(endpoint); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
        InitializeComponent();
        // Keep placement based on the regular rail, independent of short-frame spacing.
        _handleHeight = RailControlHeight(EdgeHandle) + Rail.Padding.Top + Rail.Padding.Bottom +
            Rail.BorderThickness.Top + Rail.BorderThickness.Bottom;
        _toolsHeight = RailControlHeight(RailTools) + RailControlHeight(RailShortcuts) +
            RailControlHeight(RailSecRandom) + RailControlHeight(RailSeparator) + RailControlHeight(RailSettings);
        SidebarContent.SizeChanged += (_, _) => FitRail();
        WireDrawTouch();
        InitializePptStrip();
        InitializeRecordingControls();
        AutomaticReview.UseCompactLayout();
        InitializeLayoutOptions();
        InitializeNavigationTouch();
        HideSidebarLayout.IsEnabled = CanHideManually;
        if (!CanHideManually)
        {
            HideUnavailable.Visibility = Visibility.Visible;
            HideSidebarLayout.ToolTip = HideUnavailable.Text;
            AutomationProperties.SetHelpText(HideSidebarLayout, HideUnavailable.Text);
        }
        SelectShortcutPage(false); RefreshCompact();
        _foregroundChanged = (_, _, window, _, _, _, eventTime) => ObserveForeground(window, eventTime);
        _idleTimer.Tick += (_, _) =>
        {
            ExpireQuickActions();
            if (_handleResultAt is { } resultAt && Stopwatch.GetElapsedTime(resultAt).TotalSeconds >= 5)
                ClearHandleRecording();
            if (_placementFailureAt is { } failureAt && Stopwatch.GetElapsedTime(failureAt).TotalSeconds >= 4)
                ClearPlacementFailure();
            RefreshHandleOpacity();
            CheckEntryZOrder();
        };
        _idleTimer.Start();
        EdgeHandle.MouseEnter += (_, _) => HandleActivity();
        EdgeHandle.MouseLeave += (_, _) => HandleActivity();
        EdgeHandle.GotKeyboardFocus += (_, _) => HandleActivity();
        SystemParameters.StaticPropertyChanged += SidebarMotionPreferenceChanged;
        ShortcutItems.SizeChanged += (_, _) => RefreshShortcutColumns();
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(_handle)?.AddHook(WindowHook);
            _observedForeground = GetForegroundWindow();
            RememberExternalForeground(_observedForeground);
            const uint foregroundEvent = 3; // EVENT_SYSTEM_FOREGROUND, delivered on this UI thread.
            _foregroundHook = SetWinEventHook(foregroundEvent, foregroundEvent, 0, _foregroundChanged, 0, 0, 0);
            Position();
        };
        Deactivated += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            // Activation can briefly change while touch capture is being released. Check the
            // current foreground after that input transaction, not the earlier notification.
            if ((_expanded || _moveOrigin is not null) && !IsActive && GetForegroundWindow() != _handle)
                Collapse(false);
        });
        Closing += (_, e) => { if (!_closing) { e.Cancel = true; Collapse(); } };
        DpiChanged += (_, _) =>
        {
            // Invalidate inputs at the DPI notification. Deferring this with the
            // new bounds would also cancel a fresh press begun during that delay.
            CancelSidebarGeometryGestures(reposition: false);
            Dispatcher.BeginInvoke(Position);
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
        Closed += (_, _) =>
        {
            _closing = true;
            _idleTimer.Stop();
            SystemParameters.StaticPropertyChanged -= SidebarMotionPreferenceChanged;
            if (_foregroundHook != 0) UnhookWinEvent(_foregroundHook);
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        };
        EdgeHandle.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (CanShowEntry && !IsPromotedTouch(e) && SidebarTouchOwner is null && _handlePressStart is null)
            { BeginHandlePress(PointToScreen(e.GetPosition(this))); if (!EdgeHandle.CaptureMouse()) CancelHandlePress(); }
            e.Handled = true;
        };
        EdgeHandle.PreviewMouseMove += (_, e) =>
        { if (!IsPromotedTouch(e) && _handleTouch is null && e.LeftButton == MouseButtonState.Pressed && _handlePressStart is not null) TrackHandlePress(PointToScreen(e.GetPosition(this))); };
        EdgeHandle.PreviewMouseLeftButtonUp += (_, e) =>
        { if (!IsPromotedTouch(e) && _handleTouch is null) ReleaseHandle(PointToScreen(e.GetPosition(this))); e.Handled = true; };
        EdgeHandle.PreviewTouchDown += (_, e) =>
        {
            if (CanShowEntry && SidebarTouchOwner is null && _handlePressStart is null)
            { _handleTouch = e.TouchDevice; BeginHandlePress(PointToScreen(e.GetTouchPoint(this).Position)); if (!EdgeHandle.CaptureTouch(e.TouchDevice)) { _handleTouch = null; CancelHandlePress(); } }
            e.Handled = true;
        };
        EdgeHandle.PreviewTouchMove += (_, e) =>
        { if (_handleTouch == e.TouchDevice && _handlePressStart is not null) TrackHandlePress(PointToScreen(e.GetTouchPoint(this).Position)); e.Handled = true; };
        EdgeHandle.PreviewTouchUp += (_, e) => { if (_handleTouch == e.TouchDevice) ReleaseHandle(PointToScreen(e.GetTouchPoint(this).Position)); e.Handled = true; };
        EdgeHandle.LostMouseCapture += (_, _) => { if (_handleTouch is null) CancelHandlePress(); };
        EdgeHandle.LostTouchCapture += (_, e) => { if (_handleTouch == e.TouchDevice) { _handleTouch = null; CancelHandlePress(); } };
        PreviewTouchDown += (_, e) =>
        {
            if (_sidebarMouse is not null || SidebarTouchOwner is { } active && active != e.TouchDevice) e.Handled = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Tab && SwitchPanelPage(Keyboard.Modifiers, e.IsRepeat))
            {
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Escape) return;
            CancelNavigationPress();
            if (IsLayoutOpen)
            {
                AbortHandleGesture();
                CloseLayoutOptions(refocus: true);
            }
            else if (AutomaticReview.IsVisible) AutomaticReview.Dismiss(restoreFocus: true);
            else if (!DismissRecordingConfirmation(refocus: true)) Collapse();
            e.Handled = true;
        };
    }

    // A real pen uses mouse promotion too, but has no TouchDown/TouchUp counterpart.
    // Ignore only touch promotion so pen users can still operate/drag the handle.
    private static bool IsPromotedTouch(MouseEventArgs e) => e.StylusDevice?.TabletDevice.Type == TabletDeviceType.Touch;

    private nint WindowHook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (HandleMouseHandoff(message, wParam, lParam))
        {
            handled = true;
            return 0;
        }
        // A rail without an open panel must leave the slide show in the foreground.
        if (!_expanded && message is 0x21 or 0x24B) // WM_MOUSEACTIVATE / WM_POINTERACTIVATE
        {
            RememberExternalForeground(GetForegroundWindow());
            handled = true;
            return 3; // MA_NOACTIVATE
        }
        // WPF can activate a button while processing a real pointer down. By release the
        // foreground may already be this rail; WM_ACTIVATE still identifies its predecessor.
        if (!_expanded && message == 0x06 && (wParam.ToInt64() & 0xffff) != 0)
            RememberExternalForeground(lParam);
        return 0;
    }

    private void RememberExternalForeground(nint window)
    {
        if (window != 0 && window != _handle) _lastExternalForeground = window;
    }

    private void DisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (_moveOrigin is not null) Collapse();
        else
        {
            CancelSidebarGeometryGestures();
            Position();
        }
    });

    private void CancelSidebarGeometryGestures(bool reposition = true)
    {
        CancelNavigationPress();
        CancelLayoutSidePress();
        AbortHandleGesture();
        EndMove(save: false, restoreFocus: true, reposition);
    }
    private Forms.Screen Screen => Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == _placement.Display)
        ?? Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0];

    private double Scale()
    {
        uint dpi = GetDpiForWindow(_handle);
        return dpi > 0 ? dpi / 96.0 : 1;
    }

    private readonly double _handleHeight, _toolsHeight;
    private double _railBottomGap;
    private double _densityPreference;
    private System.Drawing.Rectangle _desktopSurface;

    private void PanelSurfaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Height <= 0) return;
        // Reserve room for both rows of the recording card before the first tap.
        // The PPT strip stays pinned and the stop / return buttons share the same slot.
        // Choose spacing from the panel height so status changes cannot move the controls.
        bool tight = e.NewSize.Height < 410;
        // Trim side margins before shrinking any of the three shortcut header targets.
        double inset = Math.Clamp(Math.Floor((e.NewSize.Width - 2 - 3 * LayoutButton.MinWidth) / 2), 4, 12);
        PanelSurface.Padding = new Thickness(inset, tight ? 4 : 12, inset, tight ? 4 : 12);
        PanelHeader.Margin = new Thickness(0, 0, 0, tight ? 4 : 8);
        PptQuickStrip.Margin = new Thickness(0, 0, 6, tight ? 4 : 8);
        PptQuickStrip.Padding = new Thickness(12, tight ? 3 : 10, 12, tight ? 3 : 10);
        StudyCard.Padding = RecordingCard.Padding = new Thickness(12, tight ? 4 : 10, 12, tight ? 4 : 10);
        RecordingActionSlot.Margin = new Thickness(0, tight ? 4 : 8, 0, 0);
    }

    public void SetDensity(double preference)
    {
        if (_densityPreference != preference) CancelSidebarGeometryGestures();
        _densityPreference = preference;
        Position();
    }
    private double AnchorHeight => _placement.Compact ? CompactHeight : RailHeight;
    private double Density(Forms.Screen screen, double dpi) =>
        DesktopDensity.Resolve(_densityPreference, screen.WorkingArea.Width / dpi, screen.WorkingArea.Height / dpi);
    private static double RailDensity(double density) => Math.Max(density, MinimumTouchTarget / RailButtonSize);
    private double AnchorTravel(Forms.Screen screen, double dpi) =>
        Math.Max(0, screen.WorkingArea.Height - AnchorHeight * dpi * RailDensity(Density(screen, dpi)));

    private void Position()
    {
        if (_handle == 0 || _closing || _positioning) return;
        _positioning = true;
        try
        {
            // WPF handles WM_DPICHANGED; its DpiChanged event reapplies bounds on the new monitor.
            var screen = Screen; var area = screen.WorkingArea; double dpi = Scale();
            double density = Density(screen, dpi);
            var content = SidebarContent;
            double target = DesktopDensity.TouchSize(density, dpi);
            if (content.LayoutTransform is not ScaleTransform transform || transform.ScaleX != density || PauseButton.MinHeight != target)
            {
                content.LayoutTransform = new ScaleTransform(density, density);
                foreach (var button in new[] { ManageShortcutsButton, LayoutButton, LayoutBack, LayoutLeft, LayoutRight, LayoutShape, LayoutMove, HideSidebarLayout,
                    CollapseButton, PowerButton, PauseButton })
                {
                    button.MinWidth = target;
                    button.MinHeight = target;
                }
                foreach (var button in new[] { StudyButton, RecordingButton, RecordingPause, RecordingStop, RecordingConfirmStop,
                    RecordingCancelStop, AutomaticSkipDay, AutomaticResumeDay, AutomaticSkipNext, UndoUpcoming, StudyReturn })
                    button.MinHeight = target;
                CancelRecordingPress();
                CancelLayoutSidePress();
                ArrangePptActions();
            }
            // Shrink the panel with the user's density, but keep the rail and
            // the controls used to open, close, or switch pages usable by touch.
            double railRatio = RailDensity(density) / density;
            if (Rail.LayoutTransform is not ScaleTransform railTransform || railTransform.ScaleX != railRatio)
                Rail.LayoutTransform = new ScaleTransform(railRatio, railRatio);
            if (MoveHint.LayoutTransform is not ScaleTransform hintTransform || hintTransform.ScaleX != railRatio)
                MoveHint.LayoutTransform = new ScaleTransform(railRatio, railRatio);
            if (DrawReceiptCard.LayoutTransform is not ScaleTransform receiptTransform || receiptTransform.ScaleX != railRatio)
                DrawReceiptCard.LayoutTransform = new ScaleTransform(railRatio, railRatio);
            double scale = dpi * density;
            double railScale = railRatio * scale;
            int railPixels = (int)Math.Round((RailWidth - 12) * railScale);
            int gutterPixels = (int)Math.Round(6 * scale);
            double anchorHeight = AnchorHeight * railScale;
            double insideWidth = _expanded ? PanelWidth - RailWidth :
                MoveHint.Visibility == Visibility.Visible ? MoveHintWidth * railRatio :
                DrawReceiptCard.Visibility == Visibility.Visible ? DrawReceiptWidth * railRatio : 0;
            // Round the fixed rail separately from the inside panel so a new card
            // cannot move the rail by a physical pixel when it changes the window width.
            int width = Math.Min(railPixels + 2 * gutterPixels + (int)Math.Round(insideWidth * scale), area.Width);
            double anchor = area.Top + Math.Max(0, area.Height - anchorHeight) * _placement.RelativeY;
            double anchorEnd = anchor + anchorHeight;
            int panelHeight = Math.Min((int)Math.Round(Math.Max(anchorHeight, _expanded ? PanelHeight * scale : 0)), area.Height);
            int panelY = (int)Math.Clamp(anchorEnd - panelHeight, area.Top, area.Bottom - panelHeight);
            double padding = 6 * scale;
            bool temporaryRail = _placement.Compact && FullRailVisible;
            double railBottom = anchorEnd - padding;
            double railHeight = _handleHeight;
            double toolsHeight = FullRailVisible ? _toolsHeight + (_placement.Compact ? 0 : RailControlHeight(RailFold)) : 0;
            double above = Math.Max(0, railBottom - railHeight * railScale - (area.Top + padding));
            double below = Math.Max(0, area.Bottom - padding - railBottom);
            double requested = toolsHeight * railScale;
            // Keep the compact handle at the same screen coordinate. Arrange the
            // whole tool group on one side, with a small tie band around the middle.
            bool opensUp = temporaryRail && (below < requested ? above > below : above >= requested && above - below > 16 * railScale);
            double toolSpace = temporaryRail && !opensUp ? below : above;
            double extension = Math.Min(requested, toolSpace);
            if (temporaryRail && !opensUp) railBottom += extension;
            double railTop = railBottom - (railHeight * railScale + extension);
            int y = Math.Max(area.Top, Math.Min(panelY, (int)Math.Floor(railTop - padding)));
            int bottom = Math.Min(area.Bottom, Math.Max(panelY + panelHeight, (int)Math.Ceiling(railBottom + padding)));
            int height = bottom - y;
            // WISP projects queued touch packets through the HWND's current position.
            // Move the visible frame inside a stationary transparent window instead.
            int surfaceWidth = Math.Min(railPixels + 2 * gutterPixels + (int)Math.Round((PanelWidth - RailWidth) * scale), area.Width);
            var surface = new System.Drawing.Rectangle(_placement.LeftSide ? area.Left : area.Right - surfaceWidth,
                area.Top, surfaceWidth, area.Height);
            SidebarFrame.Width = width / dpi;
            SidebarFrame.Height = height / dpi;
            SidebarOffset.X = _placement.LeftSide ? 0 : (surfaceWidth - width) / dpi;
            SidebarOffset.Y = (y - area.Top) / dpi;
            content.Margin = new Thickness(gutterPixels / scale, 6, gutterPixels / scale, 6);
            var rail = new GridLength(railPixels / scale);
            var panel = new GridLength(Math.Max(0, width - railPixels - 2 * gutterPixels) / scale);
            LeftColumn.Width = _placement.LeftSide ? rail : panel;
            RightColumn.Width = _placement.LeftSide ? panel : rail;
            Grid.SetColumn(Rail, _placement.LeftSide ? 0 : 1);
            Grid.SetColumn(PanelSurface, _placement.LeftSide ? 1 : 0);
            Grid.SetColumn(MoveHint, _placement.LeftSide ? 1 : 0);
            Grid.SetColumn(DrawReceiptCard, _placement.LeftSide ? 1 : 0);
            Rail.MaxHeight = Math.Min(railHeight + extension / railScale, Math.Max(0, (railBottom - (area.Top + padding)) / railScale));
            _railBottomGap = Math.Max(0, (bottom - padding - railBottom) / scale);
            FitRail();
            if (DockPanel.GetDock(EdgeHandle) != (opensUp ? Dock.Bottom : Dock.Top))
                DockPanel.SetDock(EdgeHandle, opensUp ? Dock.Bottom : Dock.Top);
            UpdateTransientRailEntrance(temporaryRail);
            double panelLeft = _placement.LeftSide ? 8 : 0;
            double panelRight = _placement.LeftSide ? 0 : 8;
            PanelSurface.Margin = new Thickness(panelLeft, (panelY - y) / scale, panelRight, (bottom - panelY - panelHeight) / scale);
            MoveHint.Margin = new Thickness(panelLeft, 0, panelRight, 0);
            DrawReceiptCard.Margin = new Thickness(panelLeft, 0, panelRight, 42 * railRatio + Math.Max(0, (bottom - anchorEnd) / scale));
            // A touch on a passive rail must leave the actual foreground application in place.
            // The full panel intentionally takes focus once explicitly opened.
            const int extendedStyle = -20, noActivate = 0x08000000;
            int style = GetWindowLong(_handle, extendedStyle);
            int desiredStyle = _expanded ? style & ~noActivate : style | noActivate;
            if (style != desiredStyle) SetWindowLong(_handle, extendedStyle, desiredStyle);
            if (_desktopSurface != surface && SetWindowPos(_handle, new nint(-1), surface.X, surface.Y, surface.Width, surface.Height, 0x10)) // SWP_NOACTIVATE
                _desktopSurface = surface;
            CollapseButton.Content = _placement.LeftSide ? "‹" : "›";
        }
        finally { _positioning = false; }
    }

    private void FitRail()
    {
        // The overlay can be shorter than the monitor. Margins are in the parent
        // grid's units, while the rail has its own minimum touch scale.
        if (SidebarContent.ActualHeight <= 0 || Rail.LayoutTransform is not ScaleTransform scale) return;
        double available = SidebarContent.ActualHeight;
        double gap = Math.Min(_railBottomGap, Math.Max(0, available - Rail.MaxHeight * scale.ScaleY));
        Rail.Margin = new Thickness(0, 0, 0, gap);

        // Leave the handle docked. Only the tool list scrolls if the buttons
        // still don't fit after reclaiming the decorative spacing.
        double shortfall = _placement.Compact ? 0 :
            _handleHeight + _toolsHeight + RailControlHeight(RailFold) - available / scale.ScaleY;
        // Trim the four edges around the rail and separator first (up to 20 DIP).
        double trim = Math.Clamp(Math.Ceiling(shortfall / 4), 0, 5);
        Rail.Padding = new Thickness(6, 8 - trim, 6, 8 - trim);
        RailSeparator.Margin = new Thickness(10, 6 - trim, 10, 6 - trim);
        double spacing = shortfall > 20 ? 1 : 2;
        RailTools.Margin = RailShortcuts.Margin = RailSecRandom.Margin = RailSettings.Margin =
            new Thickness(0, spacing, 0, spacing);
    }

    private static double RailControlHeight(FrameworkElement control) => control.Height + control.Margin.Top + control.Margin.Bottom;

    public void OpenPanel()
    {
        if (!CanShowEntry) return;
        CancelNavigationPress();
        if (_moveOrigin is not null) Collapse();
        ClearPlacementFailure();
        DismissDrawReceipt();
        if (!_expanded)
        {
            RememberExternalForeground(GetForegroundWindow());
            _previous = _lastExternalForeground;
            BeginPanelEntrance();
        }
        ExpireQuickActions();
        RefreshTaskOrder(); _expanded = true; RefreshCompact();
        PanelSurface.Visibility = Visibility.Visible;
        SidebarHeaderError.Visibility = Visibility.Collapsed;
        RefreshRail();
        if (!IsVisible) Show();
        Position(); Activate();
    }

    public void Collapse(bool restoreFocus = true) => CollapseSidebar(restoreFocus, keepTransientRail: false);

    private void CollapseSidebar(bool restoreFocus, bool keepTransientRail)
    {
        if (_closing) return;
        AbortHandleGesture();
        EndMove(save: false, restoreFocus);
        ClearPlacementFailure(reposition: false);
        CollapsePanel(restoreFocus, keepTransientRail);
    }

    private void CollapsePanel(bool restoreFocus, bool keepTransientRail = false)
    {
        CancelNavigationPress();
        DismissDrawReceipt();
        InvalidatePptPress();
        CancelRecordingPress();
        DismissRecordingConfirmation(refocus: false);
        bool wasExpanded = _expanded;
        if (wasExpanded) ShortcutViewRevision++;
        _transientRailExpanded = keepTransientRail && _placement.Compact;
        _expanded = false; RefreshCompact(); RefreshTaskOrder(); RefreshRecordingControlSlot(); RefreshStudyNextSlot();
        CloseLayoutOptions();
        PanelSurface.Visibility = Visibility.Collapsed;
        ResetPanelEntrance();
        RefreshRail();
        Position();
        if (restoreFocus && wasExpanded && GetForegroundWindow() == _handle && _previous != 0 && IsWindow(_previous)) SetForegroundWindow(_previous);
        if (wasExpanded) _previous = 0;
    }

    public bool LeftSide => _placement.LeftSide;
    internal event Action<bool>? SideChanged;

    private Action? _onboarding;
    public void SetOnboardingAction(Action action, bool pending)
    {
        _onboarding = action;
        _onboardingPending = pending;
        OnboardingEntry.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        RefreshHandleLabel();
    }
    private void OnboardingClicked(object sender, RoutedEventArgs e) { Collapse(false); _onboarding?.Invoke(); }

    public void SetSide(bool leftSide)
    {
        if (_closing) return;
        var current = _moveOrigin ?? _placement;
        if (current.LeftSide == leftSide) return;
        var next = current with { LeftSide = leftSide };
        if (!TrySavePlacement(next))
        {
            if (IsLayoutOpen) LayoutSaveError.Visibility = Visibility.Visible;
            SideChanged?.Invoke(current.LeftSide);
            return;
        }
        Collapse();
        _placement = next;
        HandleActivity(); RefreshHandleLabel(); Position();
        SideChanged?.Invoke(leftSide);
    }

    public void Shutdown() { Collapse(); _closing = true; _idleTimer.Stop(); Close(); }

    private void AbortHandleGesture()
    {
        ReleaseMouseHandoff();
        _handlePressStart = null; _dragging = false; _handleTouch = null;
        _handleInputRevision++;
        EdgeHandle.ClearValue(BorderBrushProperty);
        EdgeHandle.ReleaseAllTouchCaptures(); EdgeHandle.ReleaseMouseCapture();
    }

    private void BeginHandlePress(Point point)
    {
        CancelNavigationPress();
        CancelLayoutSidePress();
        HandleActivity();
        ClearPlacementFailure();
        _handleInputRevision++; // A second gesture supersedes an earlier queued click.
        _handlePressStart = point; _dragging = false; _tapCancelled = false; _dragCancelled = false;
        _handleInputContext = CaptureSidebarInputContext();
        _gestureScale = Scale();
        var screen = Screen;
        // The top of an expanded window is not the handle's anchor.
        _dragOffsetY = point.Y - screen.WorkingArea.Top - AnchorTravel(screen, _gestureScale) * _placement.RelativeY;
        EdgeHandle.SetResourceReference(BorderBrushProperty, "TeacherAccentBrush");
    }

    private void CancelHandlePress(bool restoreFocus = true)
    {
        // Normal release clears the press before giving up capture.
        if (_handlePressStart is null) return;
        AbortHandleGesture();
        EndMove(save: false, restoreFocus);
        HandleActivity();
    }

    private void TrackHandlePress(Point point)
    {
        if (_handlePressStart is not { } start) return;
        if (!IsSidebarInputContextCurrent(_handleInputContext)) { CancelHandlePress(restoreFocus: false); return; }
        Vector delta = point - start;
        double threshold = HandleDragThreshold * _gestureScale;
        if (_moveOrigin is null)
        {
            _tapCancelled |= !HandleContains(point) || delta.Length >= threshold;
            if (_dragCancelled) return;
            double horizontal = Math.Abs(delta.X), vertical = Math.Abs(delta.Y);
            if (vertical >= threshold && vertical >= horizontal * HandleVerticalBias)
            {
                BeginDirectMove();
                if (_handlePressStart is null || _moveOrigin is null) return;
            }
            else
            {
                _dragCancelled = horizontal >= threshold * HandleVerticalBias;
                return;
            }
        }
        if (!_dragging && delta.Length < threshold) return;
        _dragging = true;
        var screen = _directMove ? Screen : Forms.Screen.FromPoint(new System.Drawing.Point((int)point.X, (int)point.Y));
        double available = AnchorTravel(screen, Scale());
        double ratio = available <= 0 ? 0 : (point.Y - screen.WorkingArea.Top - _dragOffsetY) / available;
        _placement = _placement with { RelativeY = Math.Clamp(ratio, 0, 1), Display = screen.DeviceName };
        Position();
    }

    private void ReleaseHandle(Point point)
    {
        if (_handlePressStart is null) return;
        if (!IsSidebarInputContextCurrent(_handleInputContext)) { CancelHandlePress(restoreFocus: false); return; }
        // WPF can report a stale touch-up point after the captured HWND moves.
        // A tracked touch drag commits its last visible position. A release-only
        // gesture and mouse/pen can still supply a final coalesced move.
        if (_handleTouch is null || !_dragging) TrackHandlePress(point);
        if (_moveOrigin is not null && !_dragging) _tapCancelled = !HandleContains(point);
        FinishHandlePress();
    }

    private bool HandleContains(Point screenPoint) =>
        new Rect(EdgeHandle.RenderSize).Contains(EdgeHandle.PointFromScreen(screenPoint));

    private void FinishHandlePress()
    {
        if (_handlePressStart is null) return;
        bool dragged = _dragging;
        bool tap = !_tapCancelled;
        var context = _handleInputContext;
        HandleActivity();
        // Release capture BEFORE resizing/activating the window. Otherwise WPF/Windows can
        // cancel the same touch during expansion and immediately deactivate/collapse it.
        AbortHandleGesture();
        if (_moveOrigin is not null)
        {
            if (dragged || tap) EndMove(save: dragged, restoreFocus: true);
        }
        else if (tap)
        {
            int revision = ++_handleInputRevision;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (revision == _handleInputRevision && CanShowEntry && IsSidebarInputContextCurrent(context))
                    ToggleHandle();
            });
        }
    }

    private bool TrySavePlacement(Placement placement)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(_settingsPath + ".tmp", JsonSerializer.Serialize(placement));
            File.Move(_settingsPath + ".tmp", _settingsPath, true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Update(TouchAssistState? state, string status, bool available, string classIslandStatus, bool canStart, string startLabel = "启动")
    {
        UpdatePptStrip(state, status, available);
        ClassIslandStatus.Text = classIslandStatus; ClassIslandButton.IsEnabled = canStart;
        ClassIslandButton.Content = startLabel;
        RailStatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            state?.Error is not null ? "TeacherErrorBrush" : state?.Running != true ? "TeacherMutedBrush" : state.Paused ? "TeacherWarningBrush" : "TeacherSuccessBrush");
        RailStatusDot.ToolTip = "PPT 辅助 · " + status;
    }

    private void HandleClicked(object sender, RoutedEventArgs e) => ToggleHandle();
    private void ToggleHandle()
    {
        if (!CanShowEntry) return;
        if (_moveOrigin is not null || _expanded || _transientRailExpanded)
        {
            Collapse();
            return;
        }
        if (!_placement.Compact)
        {
            OpenPanel();
            return;
        }
        ClearPlacementFailure(reposition: false);
        _transientRailExpanded = true;
        HandleActivity();
        RefreshCompact();
        Position();
    }

    private void LayoutShapeClicked(object sender, RoutedEventArgs e) => SetCompact(!_placement.Compact);

    private void BeginDirectMove()
    {
        _directMove = true;
        _moveOrigin = _placement;
        _moveReturnFocus = _expanded ? _previous : _lastExternalForeground;
        ShowMoveHint("上下拖动 · 松手保存", _expanded ? "Esc 取消" : null);
        if (_expanded || _transientRailExpanded)
            CollapsePanel(restoreFocus: false); // The same handle retains mouse or touch capture.
        else
            DismissDrawReceipt();
    }

    private void LayoutMoveClicked(object sender, RoutedEventArgs e)
    {
        if (!_expanded || _autoHidden) return;
        var returnFocus = _previous;
        Collapse(restoreFocus: false);
        _moveOrigin = _placement;
        _moveReturnFocus = returnFocus;
        ShowMoveHint("上下拖动 · 松手保存", "轻点把手或 Esc 取消");
        HandleActivity();
        RefreshHandleLabel();
        Position();
        EdgeHandle.Focus();
    }

    private void EndMove(bool save, bool restoreFocus, bool reposition = true)
    {
        if (_moveOrigin is not { } origin) return;
        _moveOrigin = null;
        _directMove = false;
        var returnFocus = _moveReturnFocus;
        _moveReturnFocus = 0;
        bool failed = save && !TrySavePlacement(_placement);
        if (!save || failed) _placement = origin;
        if (failed) ShowPlacementFailure("位置未保存", "已回到原位，请重试。");
        else MoveHint.Visibility = Visibility.Collapsed;
        HandleActivity();
        RefreshHandleLabel();
        if (reposition) Position();
        if (restoreFocus && GetForegroundWindow() == _handle && returnFocus != 0 && IsWindow(returnFocus))
            SetForegroundWindow(returnFocus);
    }

    private void ShowMoveHint(string title, string? detail)
    {
        MoveHintTitle.Text = title;
        MoveHintDetail.Text = detail;
        MoveHintDetail.Visibility = detail is null ? Visibility.Collapsed : Visibility.Visible;
        MoveHint.Visibility = Visibility.Visible;
    }

    private void ShowPlacementFailure(string title, string detail)
    {
        _placementFailureAt = Stopwatch.GetTimestamp();
        ShowMoveHint(title, detail);
    }

    private void ClearPlacementFailure(bool reposition = true)
    {
        if (_placementFailureAt is null) return;
        _placementFailureAt = null;
        MoveHint.Visibility = Visibility.Collapsed;
        if (reposition) Position();
    }

    public void SetCompact(bool compact)
    {
        if (!CanShowEntry || _moveOrigin is not null || _handlePressStart is not null || _placement.Compact == compact) return;
        var next = _placement with { Compact = compact };
        if (!TrySavePlacement(next))
        {
            if (_expanded)
            {
                var feedback = IsLayoutOpen ? LayoutShapeError : SidebarHeaderError;
                feedback.Text = "侧边栏样式未保存，仍使用原样式。";
                feedback.Visibility = Visibility.Visible;
                if (IsLayoutOpen) feedback.BringIntoView();
            }
            else
            {
                DismissDrawReceipt();
                ShowPlacementFailure("侧边栏样式未保存", "仍使用原样式。");
                HandleActivity();
                Position();
            }
            return;
        }
        _placement = next;
        HandleActivity();
        LayoutShapeError.Visibility = SidebarHeaderError.Visibility = Visibility.Collapsed;
        Collapse();
    }

    private void FoldClicked(object sender, RoutedEventArgs e) => SetCompact(true);
    private void RefreshCompact()
    {
        var toolVisibility = FullRailVisible ? Visibility.Visible : Visibility.Collapsed;
        RailToolsViewport.Visibility = toolVisibility;
        RailTools.Visibility = RailShortcuts.Visibility = RailSecRandom.Visibility = RailSettings.Visibility = toolVisibility;
        RailSeparator.Visibility = toolVisibility;
        RailFold.Visibility = _placement.Compact ? Visibility.Collapsed : Visibility.Visible;
        LayoutShape.Content = _placement.Compact ? "常驻完整栏" : "缩成把手";
        RefreshHandleLabel();
        RefreshHandleOpacity();
    }
    private void HandleActivity() { _handleActivity = Stopwatch.GetTimestamp(); SetRailDimmed(false); }
    private void RefreshHandleOpacity()
    {
        SetRailDimmed(_handleRecording is null && !FullRailVisible && !_autoHidden && _moveOrigin is null && _handlePressStart is null && _placementFailureAt is null &&
            !EdgeHandle.IsMouseOver && !EdgeHandle.IsKeyboardFocusWithin && Stopwatch.GetElapsedTime(_handleActivity).TotalSeconds >= 3);
    }
    private void RefreshShortcutColumns()
    {
        if (System.Windows.Media.VisualTreeHelper.GetChildrenCount(ShortcutItems) == 0) return;
        void Visit(DependencyObject node)
        {
            if (node is System.Windows.Controls.Primitives.UniformGrid grid) { grid.Columns = ShortcutItems.ActualWidth < 290 ? 1 : 2; return; }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Visit(VisualTreeHelper.GetChild(node, i));
        }
        Visit(ShortcutItems);
    }
    public void SetStudyAction(Action action) => _study = action;
    private void StudyClicked(object sender, RoutedEventArgs e) { Collapse(false); _study?.Invoke(); }
    public void UpdateStudy(string title, string status, string next, string action, bool active)
    {
        StudyTitle.Text = title; _studyStatus = status; StudyNext.Text = next; StudyButton.Content = action;
        StudyTitle.ToolTip = title; StudyStatus.ToolTip = status; StudyNext.ToolTip = next;
        RefreshStudyNextSlot();
        if (_studyTask != active)
        {
            _studyTask = active;
            StudyLiveMark.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            _taskOrderDirty = true;
        }
        RefreshTaskOrder();
    }
    private void RefreshStudyNextSlot()
    {
        StudyStatus.Text = _studyReturn is null ? _studyStatus :
            _studyReturn.Study.UntilStart ? "开始时自动返回" : "自习展示已收起";
        bool hasNext = !string.IsNullOrWhiteSpace(StudyNext.Text);
        if (!_expanded) _studyNextSlot = hasNext && _studyReturn is null;
        StudyNext.Visibility = !_studyNextSlot || _studyReturn is not null ? Visibility.Collapsed : hasNext ? Visibility.Visible : Visibility.Hidden;
    }
    private void RefreshTaskOrder()
    {
        // Do not move controls beneath a finger or keyboard focus in an open panel.
        if (_expanded || !_taskOrderDirty) return;
        bool recordingFirst = _recordingNeedsReview || _recordingTask && !_studyTask;
        var first = recordingFirst ? RecordingCard : StudyCard;
        if (TaskStack.Children[0] != first)
        {
            TaskStack.Children.Remove(first);
            TaskStack.Children.Insert(0, first);
            first.BorderThickness = new Thickness();
            (recordingFirst ? StudyCard : RecordingCard).BorderThickness = new Thickness(0, 1, 0, 0);
        }
        _taskOrderDirty = false;
    }
    public bool CanHideManually => _canRestoreHiddenSidebar;
    public bool ManuallyHidden => CanHideManually && _placement.ManuallyHidden;
    public bool IsAutoHidden => _autoHidden;
    public bool CanShowEntry => !_closing && !_autoHidden && !ManuallyHidden;
    internal event Action? EntryVisibilityChanged;

    public bool SetManuallyHidden(bool hidden)
    {
        if (_closing || hidden && !CanHideManually) return false;
        if (hidden == _placement.ManuallyHidden) return true;
        // Cancel a pending move so the visibility change cannot also commit its coordinates.
        EndMove(save: false, restoreFocus: false);
        var next = _placement with { ManuallyHidden = hidden };
        if (!TrySavePlacement(next)) return false;
        _placement = next;
        UpdateEntryVisibility(restoreFocus: hidden);
        return true;
    }

    public void SetAutoHidden(bool hidden)
    {
        if (_closing || _autoHidden == hidden) return;
        _autoHidden = hidden;
        UpdateEntryVisibility(restoreFocus: false);
    }

    private void UpdateEntryVisibility(bool restoreFocus)
    {
        if (CanShowEntry) { HandleActivity(); ShowEntry(); }
        else if (IsVisible) { Collapse(restoreFocus); Hide(); }
        EntryVisibilityChanged?.Invoke();
    }

    public void ShowEntry()
    {
        if (!CanShowEntry) return;
        if (!IsVisible) Show();
        Position();
        QueueEntryZOrderCheck();
    }

    private bool _entryZOrderCheckQueued;

    private void QueueEntryZOrderCheck()
    {
        if (_entryZOrderCheckQueued || !CanShowEntry || !IsVisible) return;
        _entryZOrderCheckQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _entryZOrderCheckQueued = false;
            CheckEntryZOrder();
        });
    }

    private void CheckEntryZOrder()
    {
        if (!CanShowEntry || _expanded || _moveOrigin is not null || _handlePressStart is not null ||
            SidebarTouchOwner is not null || _sidebarMouse is not null || _handle == 0 ||
            !IsVisible || !IsEnabled || WindowState == WindowState.Minimized ||
            !EdgeHandle.IsVisible || EdgeHandle.ActualWidth <= 0 || EdgeHandle.ActualHeight <= 0) return;

        // The HWND spans a transparent strip. Probe the actual handle, including its drag grip.
        // Another topmost window can cover it without changing our style, bounds or foreground.
        nint Hit(double fraction)
        {
            var point = EdgeHandle.PointToScreen(new Point(EdgeHandle.ActualWidth * fraction, EdgeHandle.ActualHeight * fraction));
            return WindowFromPoint(new MousePoint { X = (int)Math.Round(point.X), Y = (int)Math.Round(point.Y) });
        }

        const int extendedStyle = -20, topmost = 0x08;
        var hit = Hit(.5);
        if (hit == _handle && (GetWindowLong(_handle, extendedStyle) & topmost) != 0)
        {
            hit = Hit(.25);
            if (hit == _handle) hit = Hit(.75);
            if (hit == _handle) return;
        }
        // Leave our own transient WPF menus and tooltips alone.
        if (hit == 0) return;
        if (hit != _handle && HwndSource.FromHwnd(hit) is { } source &&
            source.CheckAccess() && source.RootVisual is not Window) return;

        const uint noSize = 0x01, noMove = 0x02, noActivate = 0x10, noOwnerZOrder = 0x200;
        SetWindowPos(_handle, new nint(-1), 0, 0, 0, 0, noSize | noMove | noActivate | noOwnerZOrder);
    }
    public void SetRecordingActions(Action open, Action<string, RecorderControl, string> command, Action plan, Func<Guid, Task> skipToday)
    { _openRecording = open; _recordingAction = command; _openRecordingPlan = plan; _skipAutomaticToday = skipToday; }
    public void UpdateAutomaticRecording(AutomaticRecordingState state, bool stateAvailable)
    {
        if (stateAvailable && (state.SkipDate != _automaticSnapshot?.SkipDate || state.ClientId != _automaticOwner ||
            state.NextState == "SkippedToday" && _automaticSnapshot?.NextState != "SkippedToday")) SkipFeedback(null);
        _automaticSnapshot = stateAvailable ? state : null;
        AutomaticStatus.Text = state.Message;
        _automaticOwner = state.ClientId;
        UpdateUpcoming(state, stateAvailable);
        _canSkipDay = stateAvailable && state.Enabled && state.NextState != "SkippedToday" &&
            !(state.SuspendedByMode && state.SkipDate is not null);
        RefreshSkipDay();
    }

    private void RefreshSkipDay()
    {
        RefreshUpcoming();
        bool resume = ResumeDay is not null && _automaticSnapshot is
            { Enabled: true, SuspendedByMode: false, NextState: "SkippedToday", SkipDate: not null };
        AutomaticResumeDay.Visibility = resume ? Visibility.Visible : Visibility.Collapsed;
        AutomaticResumeDay.IsEnabled = resume && !_skipPending && _currentRecording is not null;
        AutomaticSkipDay.Content = AutomaticRecordingReview.SkipDayLabel(_currentRecording);
        AutomaticSkipDay.IsEnabled = _canSkipDay && !_skipPending && !SkipCoolingDown && _currentRecording is not null;
        AutomaticReview.Revalidate();
        AutomaticSkipDay.Visibility = _canSkipDay
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SkipFeedback(string? text)
    {
        AutomaticFeedback.Text = text ?? "";
        AutomaticFeedback.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AutomaticResumeDayClicked(object sender, RoutedEventArgs e)
    {
        if (!AutomaticResumeDay.IsEnabled || _automaticSnapshot?.SkipDate is not { } date || ResumeDay is not { } resume) return;
        var owner = _automaticOwner;
        SkipFeedback(null);
        DismissRecordingConfirmation(refocus: false);
        if (_automaticSnapshot.Resume is not { } preview)
        {
            SkipFeedback(_automaticSnapshot.Error ?? "暂时无法核对今天的安排，请稍后重试或更新录课后台。");
            return;
        }
        AutomaticRecordingReview.ResumeDay(AutomaticReview, AutomaticResumeDay, ToolsPage, date, preview,
            () => _expanded && !_closing && !_shortcutsSelected && _moveOrigin is null &&
                AutomaticResumeDay.IsEnabled && owner == _automaticOwner && _automaticSnapshot?.SkipDate == date && _automaticSnapshot.Resume == preview,
            SkipFeedback, async () =>
            {
                _skipPending = true;
                RefreshSkipDay();
                try { await resume(date, preview.Target); }
                catch (Exception error) when (error is not OutOfMemoryException) { SkipFeedback(error.Message); }
                finally { _skipPending = false; RefreshSkipDay(); }
            });
    }

    private async void AutomaticSkipDayClicked(object sender, RoutedEventArgs e)
    {
        if (!AutomaticSkipDay.IsVisible || !AutomaticSkipDay.IsEnabled || _currentRecording is null) return;
        var owner = _automaticOwner;
        SkipFeedback(null);
        DismissRecordingConfirmation(refocus: false);
        await AutomaticRecordingReview.RequestAsync(AutomaticReview, AutomaticSkipDay, ToolsPage, "skip-day",
            _currentRecording, () => _expanded && !_closing && !_shortcutsSelected && _moveOrigin is null &&
                AutomaticSkipDay.IsEnabled && owner == _automaticOwner,
            () => _currentRecording, SkipFeedback, SkipDayAsync);
    }

    private async Task SkipDayAsync(Guid session)
    {
        if (_skipPending || _skipAutomaticToday is null) return;
        _skipPending = true;
        RefreshSkipDay();
        SkipFeedback("正在提交跳过请求…");
        try { await _skipAutomaticToday(session); SkipFeedback(null); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SkipFeedback(error.Message);
        }
        finally { _skipPending = false; RefreshSkipDay(); }
    }
    private void RecordingClicked(object sender, RoutedEventArgs e) => RecordingButtonAction(sender);
    private void RecordingPlanClicked(object sender, RoutedEventArgs e) { Collapse(false); _openRecordingPlan?.Invoke(); }
    private void RailToolsClicked(object sender, RoutedEventArgs e) { SelectShortcutPage(false); OpenPanel(); }
    private void RailShortcutsClicked(object sender, RoutedEventArgs e) { SelectShortcutPage(true); OpenPanel(); }
    private void PowerClicked(object sender, RoutedEventArgs e) => PptActionClicked(sender, e);
    private void PauseClicked(object sender, RoutedEventArgs e) => PptActionClicked(sender, e);
    private void ClassIslandClicked(object sender, RoutedEventArgs e) => _startClassIsland();
    private void SettingsClicked(object sender, RoutedEventArgs e) { Collapse(false); _settings(); }
    public void SetShortcuts(ShortcutEntry[] items)
    {
        ShortcutItems.ItemsSource = items;
        ShortcutsEmpty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RefreshShortcutColumns);
    }

    private Action? _retryShortcut;

    private void ShortcutRetryClicked(object sender, RoutedEventArgs e) => _retryShortcut?.Invoke();

    public void SetShortcutStatus(string message, bool available, ShortcutEntry? repair, bool error = false,
        bool editable = true, Action? retry = null, bool waiting = false)
    {
        ShortcutEmptyGlyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty,
            !available ? "SymbolWarning" : "SymbolShortcut");
        ShortcutEmptyGlyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
            available ? "TeacherAccentBrush" : "TeacherWarningBrush");
        ShortcutEmptyTitle.Text = available ? "还没有快捷项" : "无法读取快捷项";
        ShortcutEmptyHint.Text = available ? "添加后，可以从主页和屏边打开。" : "原文件已保留。修复配置后，在快捷启动中重新读取。";
        QuickAddShortcut.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available)
        {
            // A catalog read failure cannot be fixed by editing a single target.
            repair = null;
            message = "";
        }

        string file = repair is { Kind: "file" } && retry is not null ? Path.GetFileName(repair.Target) : "";
        bool fileError = file.Length > 0;
        string description = fileError ? $"{message} · {repair!.Name} · {file}" : message;
        // Keep the end of a scrolled list anchored during a retry, including a slow Shell handoff.
        ShortcutsPanelFooter.MinHeight = waiting && ShortcutsPanelFooter.IsVisible ? ShortcutsPanelFooter.ActualHeight : 0;
        ShortcutStatus.Text = message;
        ShortcutStatus.ToolTip = description;
        AutomationProperties.SetName(ShortcutStatus, description);
        ShortcutStatus.SetResourceReference(TextBlock.ForegroundProperty, error || repair is not null ? "TeacherErrorBrush" : "TeacherMutedBrush");
        ShortcutWarning.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        ShortcutFile.Visibility = fileError ? Visibility.Visible : Visibility.Collapsed;
        ShortcutFile.ToolTip = file;
        // Keep the lesson number and extension together even when the middle is elided.
        var stem = Path.GetFileNameWithoutExtension(file);
        var characters = System.Globalization.StringInfo.ParseCombiningCharacters(stem);
        int split = characters.Length > 6 ? characters[^3] : stem.Length;
        ShortcutFileStem.Text = stem[..split];
        ShortcutFileTail.Text = file[split..];

        ShortcutItems.IsEnabled = available;
        _retryShortcut = fileError && editable ? retry : null;
        ShortcutRetry.Visibility = fileError ? Visibility.Visible : Visibility.Collapsed;
        ShortcutRetry.IsEnabled = _retryShortcut is not null;
        ShortcutRepair.IsEnabled = available && editable;
        ShortcutRepair.Visibility = ShortcutRecoveryActions.Visibility = repair is not null ? Visibility.Visible : Visibility.Collapsed;
        ShortcutRepair.Content = fileError ? "修改位置" : "编辑此项";
        ShortcutRepair.ToolTip = fileError ? "在主窗口修改文件位置" : "在主窗口编辑快捷项";
        Grid.SetColumnSpan(ShortcutRepair, fileError ? 1 : 3);
        RefreshShortcutFooter();
    }

    private void QuickContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        RefreshPanelTitle();
        ShortcutRepair.FontSize = e.NewSize.Width < 155 ? 13 : 15;
        ArrangeTaskActions(e.NewSize.Width);
    }

    private void ArrangeTaskActions(double width)
    {
        bool narrow = width < 310;
        Grid.SetColumnSpan(UpcomingLesson, narrow ? 2 : 1);
        Grid.SetRow(AutomaticSkipNext, narrow ? 1 : 0);
        Grid.SetColumn(AutomaticSkipNext, narrow ? 0 : 1);
        Grid.SetColumnSpan(AutomaticSkipNext, narrow ? 2 : 1);
        UpcomingLesson.Margin = narrow ? new Thickness(0, 0, 0, 6) : new Thickness(0, 0, 8, 0);
        bool stacked = width < 260;
        DockPanel.SetDock(StudyButton, stacked ? Dock.Bottom : Dock.Right);
        DockPanel.SetDock(RecordingButton, stacked ? Dock.Bottom : Dock.Right);
        // Keep Cancel in the same slot as Stop, including when the rows stack.
        ArrangePair(RecordingPause, RecordingStop);
        ArrangePair(RecordingConfirmStop, RecordingCancelStop);
        void ArrangePair(Button first, Button second)
        {
            Grid.SetColumnSpan(first, stacked ? 3 : 1);
            Grid.SetRow(second, stacked ? 1 : 0);
            Grid.SetColumn(second, stacked ? 0 : 2);
            Grid.SetColumnSpan(second, stacked ? 3 : 1);
            second.Margin = stacked ? new Thickness(0, 6, 0, 0) : new Thickness();
        }
    }

    private void RefreshPanelTitle()
    {
        double width = QuickPanelContent.ActualWidth;
        bool shortTitle = width < (_shortcutsSelected ? 270 : 230);
        // At minimum density three 44-DIP targets use 165 layout units. Let
        // the active rail label identify this page before clipping an action.
        bool compact = _shortcutsSelected && width < 215;
        PanelTitle.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        PanelTitle.FontSize = shortTitle ? 17 : 21;
        PanelTitle.Text = _shortcutsSelected ? (shortTitle ? "快捷" : "我的快捷") : (shortTitle ? "课堂" : "课堂工具");
        ManageShortcutsButton.Visibility = _shortcutsSelected ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(ManageShortcutsButton, compact ? 0 : 1);
    }

    private void RefreshShortcutFooter() =>
        ShortcutsPanelFooter.Visibility = _shortcutsSelected && ShortcutStatus.Text.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;

    internal void CompleteShortcutHandoff(long view)
    {
        if (_expanded && _shortcutsSelected && ShortcutViewRevision == view) Collapse();
    }

    private bool SwitchPanelPage(ModifierKeys modifiers, bool repeat)
    {
        if (!_expanded || IsLayoutOpen || (modifiers & ~ModifierKeys.Shift) != ModifierKeys.Control) return false;
        if (repeat || SidebarTouchOwner is not null || _handlePressStart is not null || _sidebarMouse is not null) return true;
        SelectShortcutPage(!_shortcutsSelected);
        var selected = _shortcutsSelected ? RailShortcuts : RailTools;
        selected.BringIntoView();
        selected.Focus();
        return true;
    }

    private void SelectShortcutPage(bool shortcuts)
    {
        CancelNavigationPress();
        AutomaticReview.Dismiss();
        CloseLayoutOptions();
        if (_shortcutsSelected != shortcuts)
        {
            ShortcutViewRevision++;
            InvalidatePptPress();
            CancelRecordingPress();
            DismissRecordingConfirmation(refocus: false);
        }
        _shortcutsSelected = shortcuts;
        ToolsPage.Visibility = PptQuickStrip.Visibility = shortcuts ? Visibility.Collapsed : Visibility.Visible;
        ShortcutsPage.Visibility = shortcuts ? Visibility.Visible : Visibility.Collapsed;
        RefreshShortcutFooter();
        RefreshPanelTitle();
        RefreshRail();
    }
    private void RefreshRail()
    {
        EdgeHandle.SetResourceReference(Button.BackgroundProperty, _expanded ? "TeacherPageBrush" : "TeacherSelectedBrush");
        string activeTag = _placement.LeftSide ? "active-right" : "active-left";
        RailTools.Tag = _expanded && !_shortcutsSelected ? activeTag : null;
        RailShortcuts.Tag = _expanded && _shortcutsSelected ? activeTag : null;
        AutomationProperties.SetItemStatus(RailTools, RailTools.Tag is null ? "" : "当前页");
        AutomationProperties.SetItemStatus(RailShortcuts, RailShortcuts.Tag is null ? "" : "当前页");
        RefreshHandleLabel();
    }

    private void RefreshHandleLabel()
    {
        bool closingPopup = _expanded || _transientRailExpanded;
        string action = _moveOrigin is not null ? "拖动调整位置"
            : _placement.Compact ? (closingPopup ? "收起侧边栏" : "展开侧边栏")
            : (closingPopup ? "收起快捷面板" : "展开快捷面板");
        HandleDirection.Text = _moveOrigin is not null ? "↕" : _placement.LeftSide == closingPopup ? "‹" : "›";
        HandleDirection.HorizontalAlignment = _placement.LeftSide ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        HandleDirection.Margin = _placement.LeftSide ? new Thickness(0, 0, 5, 0) : new Thickness(5, 0, 0, 0);
        string? status = _onboardingPending ? "初始设置待完成" : _handleStatus;
        string hint = _moveOrigin is not null ? action : $"轻点{action} · 上下拖动调整位置";
        if (_handleRecording is { } recording)
        {
            string summary = $"录课 · {recording.Text}";
            status = status is null ? summary : $"{summary}\n{status}";
        }
        EdgeHandle.ToolTip = status is null ? hint : $"{hint}\n{status}";
        AutomationProperties.SetHelpText(EdgeHandle, (string)EdgeHandle.ToolTip);
        AutomationProperties.SetName(EdgeHandle, action);
        AutomationProperties.SetItemStatus(EdgeHandle, _handleRecording is { } item ? $"录课 · {item.Text}" : "");
    }
    private void ShortcutClicked(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { DataContext: ShortcutEntry entry }) _openShortcut(entry); }
    private void AddShortcutClicked(object sender, RoutedEventArgs e)
    {
        if (!QuickAddShortcut.IsVisible || !ShortcutItems.IsEnabled) return;
        Collapse(false);
        (AddShortcut ?? _manageShortcuts)();
    }
    private void ManageShortcutsClicked(object sender, RoutedEventArgs e)
    {
        if (!ManageShortcutsButton.IsVisible || !_expanded || !CanShowEntry) return;
        Collapse(false);
        _manageShortcuts();
    }
    private void RepairShortcutClicked(object sender, RoutedEventArgs e) { Collapse(false); _repairShortcut(); }
    private void CollapseClicked(object sender, RoutedEventArgs e) => Collapse();

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(MousePoint point);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    private delegate void ForegroundCallback(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint first, uint last, nint module,
        ForegroundCallback callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
}
