using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace NPEduTools.App;

public partial class QuickAccessWindow
{
    private const double NavigationTouchSlop = 10;

    private readonly record struct SidebarInputContext(nint Foreground, long Revision, uint StartedAt);

    private nint _observedForeground;
    private long _foregroundRevision;
    private uint _foregroundChangedAt;

    private sealed record NavigationPress(UIElement Owner, Button? Button, TouchDevice Finger, Point Start,
        ScrollViewer? Scroll, double StartOffset, double Slop, SidebarInputContext Context)
    {
        public bool Cancelled, Scrolling;
    }

    private NavigationPress? _navigationPress;
    private int _navigationRevision;

    private void ObserveForeground(nint window, uint eventTime)
    {
        if (window == 0 || window == _observedForeground) return;
        _observedForeground = window;
        _foregroundRevision++;
        _foregroundChangedAt = eventTime;
        if (GetForegroundWindow() != window) return;
        RememberExternalForeground(window);
        if (window != _handle) QueueEntryZOrderCheck();
        if (_sidebarMouse is { } mouse && mouse.Context.Foreground != window)
            ReleaseMouseHandoff();
        if (_handlePressStart is not null && _handleInputContext.Foreground != window)
            CancelHandlePress(restoreFocus: false);
        if (_navigationPress is { } press && press.Context.Foreground != window)
            CancelNavigationPress();
        if (_layoutTouch is not null && _layoutInputContext.Foreground != window)
            CancelLayoutSidePress();
    }

    private SidebarInputContext CaptureSidebarInputContext()
    {
        // Sample the foreground synchronously so a late notification for the window
        // already in front when the press starts cannot invalidate the new press.
        var window = GetForegroundWindow();
        _observedForeground = window;
        RememberExternalForeground(window);
        return new(window, _foregroundRevision, unchecked((uint)Environment.TickCount));
    }

    // Out-of-context notifications can arrive late and share a tick with a new
    // press. The current HWND covers an ongoing switch, and a later event covers
    // a detour that ended before the release. The subtraction handles tick wrap.
    private bool IsSidebarInputContextCurrent(SidebarInputContext context) =>
        GetForegroundWindow() == context.Foreground && (_foregroundRevision == context.Revision ||
            unchecked((int)(_foregroundChangedAt - context.StartedAt)) <= 0);

    private void InitializeNavigationTouch()
    {
        foreach (var button in new[] { RailTools, RailShortcuts, RailSecRandom, RailSettings, RailFold })
            WireNavigationButton(button, RailToolsViewport);
        foreach (var button in new[] { ManageShortcutsButton, LayoutButton, LayoutBack, CollapseButton })
            WireNavigationButton(button, null);

        // Dragging from Hide on a short layout page must scroll without hiding the rail.
        WireNavigationButton(HideSidebarLayout, LayoutScroll);

        // The buttons consume PreviewTouchDown. A touch in the space between
        // buttons can still scroll the same viewport when it overflows.
        RailToolsViewport.TouchDown += (_, e) =>
        {
            if (RailToolsViewport.ScrollableHeight <= 0) return;
            BeginNavigationPress(RailToolsViewport, null, RailToolsViewport, e);
        };
        WireNavigationContact(RailToolsViewport);
    }

    private void WireNavigationButton(Button button, ScrollViewer? viewport)
    {
        button.PreviewTouchDown += (_, e) => BeginNavigationPress(button, button, viewport, e);
        WireNavigationContact(button);
        button.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IsPromotedTouch(e) || _navigationPress is not null) e.Handled = true;
            else CancelNavigationPress();
        };
        button.PreviewMouseLeftButtonUp += (_, e) => { if (IsPromotedTouch(e)) e.Handled = true; };
    }

    private void WireNavigationContact(UIElement owner)
    {
        owner.PreviewTouchMove += (_, e) =>
        {
            if (_navigationPress is not { } press || press.Owner != owner || press.Finger != e.TouchDevice) return;
            e.Handled = true;
            if (!IsSidebarInputContextCurrent(press.Context)) { CancelNavigationPress(); return; }
            TrackNavigationPress(press, PointToScreen(e.GetTouchPoint(this).Position));
        };
        owner.PreviewTouchUp += (_, e) =>
        {
            if (_navigationPress is not { } press || press.Owner != owner || press.Finger != e.TouchDevice) return;
            e.Handled = true;
            if (!IsSidebarInputContextCurrent(press.Context)) { CancelNavigationPress(); return; }
            TrackNavigationPress(press, PointToScreen(e.GetTouchPoint(this).Position));
            CancelNavigationPress(); // Release capture before changing layout or foreground.
            if (press.Cancelled || press.Button is not { } button) return;
            int revision = _navigationRevision;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (revision == _navigationRevision && CanInvokeNavigation(button) &&
                    IsSidebarInputContextCurrent(press.Context))
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            });
        };
        owner.LostTouchCapture += (_, e) =>
        {
            if (_navigationPress is { } press && press.Owner == owner && press.Finger == e.TouchDevice)
                CancelNavigationPress();
        };
        owner.IsVisibleChanged += (_, _) =>
        {
            if (!owner.IsVisible && _navigationPress?.Owner == owner) CancelNavigationPress();
        };
        owner.IsEnabledChanged += (_, _) =>
        {
            if (!owner.IsEnabled && _navigationPress?.Owner == owner) CancelNavigationPress();
        };
    }

    private void BeginNavigationPress(UIElement owner, Button? button, ScrollViewer? viewport, TouchEventArgs e)
    {
        e.Handled = true;
        if (!CanShowEntry || _moveOrigin is not null || _handlePressStart is not null || SidebarTouchOwner is not null ||
            button is not null && !CanInvokeNavigation(button)) return;
        if (button == HideSidebarLayout && GetForegroundWindow() != _handle) return;
        var point = PointToScreen(e.GetTouchPoint(this).Position);
        if (button is not null && !NavigationContains(button, point) ||
            viewport is not null && !NavigationContains(viewport, point)) return;

        _navigationRevision++;
        _handleInputRevision++;
        CancelLayoutSidePress();
        _navigationPress = new(owner, button, e.TouchDevice, point, viewport, viewport?.VerticalOffset ?? 0,
            NavigationTouchSlop * Scale(), CaptureSidebarInputContext());
        if (button is not null) button.SetCurrentValue(OpacityProperty, .78);
        if (!owner.CaptureTouch(e.TouchDevice)) CancelNavigationPress();
    }

    private bool CanInvokeNavigation(Button button) =>
        CanShowEntry && _moveOrigin is null && button.IsVisible && button.IsEnabled && CanPressDrawButton(button);

    private static bool NavigationContains(UIElement element, Point screenPoint) =>
        new Rect(element.RenderSize).Contains(element.PointFromScreen(screenPoint));

    private void TrackNavigationPress(NavigationPress press, Point point)
    {
        Vector movement = point - press.Start;
        if (press.Scroll is { } viewport && viewport.ScrollableHeight > 0 &&
            (press.Scrolling || Math.Abs(movement.Y) >= press.Slop && Math.Abs(movement.Y) > Math.Abs(movement.X) * 1.2))
        {
            press.Scrolling = true;
            double offset = viewport.PointFromScreen(press.Start).Y - viewport.PointFromScreen(point).Y;
            viewport.ScrollToVerticalOffset(Math.Clamp(press.StartOffset + offset, 0, viewport.ScrollableHeight));
        }
        press.Cancelled |= press.Scrolling || movement.Length >= press.Slop ||
            press.Button is { } button && !NavigationContains(button, point) ||
            press.Scroll is { } scroll && !NavigationContains(scroll, point);
        if (press.Cancelled) press.Button?.ClearValue(OpacityProperty);
    }

    private void CancelNavigationPress()
    {
        _navigationRevision++;
        if (_navigationPress is not { } press) return;
        _navigationPress = null;
        press.Button?.ClearValue(OpacityProperty);
        if (press.Finger.Captured == press.Owner) press.Owner.ReleaseTouchCapture(press.Finger);
    }
}
