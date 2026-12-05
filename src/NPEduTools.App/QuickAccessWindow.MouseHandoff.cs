using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace NPEduTools.App;

public partial class QuickAccessWindow
{
    private const int WmMouseMove = 0x200, WmLeftDown = 0x201, WmLeftUp = 0x202, WmLeftDoubleClick = 0x203;
    private const int WmCancelMode = 0x1f, WmCaptureChanged = 0x215;
    private sealed record MouseHandoff(Button Button, Point Start, SidebarInputContext Context, int Revision)
    {
        public bool Cancelled;
    }

    private MouseHandoff? _sidebarMouse;
    private DispatcherTimer? _mouseHandoffWatch;

    private bool HandleMouseHandoff(int message, nint wParam, nint lParam)
    {
        if (message is WmCancelMode or WmCaptureChanged && _sidebarMouse is { } interrupted)
        {
            CancelMouseHandoff(interrupted);
            return false;
        }
        if (message is not (WmLeftDown or WmLeftDoubleClick or WmLeftUp or WmMouseMove)) return false;
        if (_sidebarMouse is { } previous && message is WmLeftDown or WmLeftDoubleClick && IsNativeMouseMessage())
            CancelMouseHandoff(previous);
        if (_sidebarMouse is null)
        {
            // WISP can route the first real mouse press to the previous touch target,
            // or suppress it while the released touch is still in range.
            if (message is not (WmLeftDown or WmLeftDoubleClick) || !CanShowEntry || SidebarTouchOwner is not null ||
                _handlePressStart is not null || Mouse.Captured is not null ||
                Stylus.CurrentStylusDevice is not { InAir: true, TabletDevice.Type: TabletDeviceType.Touch } stylus ||
                !IsNativeMouseMessage() || !TryGetMouseScreenPoint(lParam, out var start)) return false;
            var target = ButtonAt(start);
            if (target is null || !target.IsEnabled || !CanUseMouseHandoff(target) ||
                !stylus.InRange && target == FindHitButton(Mouse.DirectlyOver)) return false;

            if (target == EdgeHandle) BeginHandlePress(start);
            else
            {
                CancelNavigationPress();
                CancelLayoutSidePress();
                _handleInputRevision++;
            }
            _sidebarMouse = new(target, start, CaptureSidebarInputContext(), _navigationRevision);
            SetCapture(_handle);
            if (GetCapture() != _handle)
            {
                if (_sidebarMouse is { } uncaptured) CancelMouseHandoff(uncaptured);
                return target != FindHitButton(Mouse.DirectlyOver);
            }
            WatchMouseHandoff();
            return true;
        }

        if (!IsNativeMouseMessage()) return false;
        if (message is not (WmMouseMove or WmLeftUp)) return true;
        var press = _sidebarMouse;
        bool isHandle = press.Button == EdgeHandle;
        if (!CanShowEntry || !IsSidebarInputContextCurrent(press.Context) || !TryGetMouseScreenPoint(lParam, out var point) ||
            message == WmMouseMove && (wParam.ToInt64() & 1) == 0)
        {
            CancelMouseHandoff(press);
            return true;
        }
        if (!isHandle) press.Cancelled |= ButtonAt(point) != press.Button || (point - press.Start).Length >= NavigationTouchSlop * Scale();
        if (message == WmMouseMove)
        {
            if (isHandle) TrackHandlePress(point);
            return true;
        }

        ReleaseMouseHandoff();
        if (isHandle) ReleaseHandle(point);
        else if (!press.Cancelled)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (press.Revision == _navigationRevision && CanInvokeNavigation(press.Button) &&
                    IsSidebarInputContextCurrent(press.Context))
                    press.Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, press.Button));
            });
        return true;
    }

    private void ReleaseMouseHandoff()
    {
        if (_sidebarMouse is null) return;
        _sidebarMouse = null;
        _mouseHandoffWatch?.Stop();
        if (GetCapture() == _handle) ReleaseCapture();
    }

    private void CancelMouseHandoff(MouseHandoff press)
    {
        ReleaseMouseHandoff();
        if (press.Button == EdgeHandle) CancelHandlePress(restoreFocus: false);
    }

    private void WatchMouseHandoff()
    {
        if (_mouseHandoffWatch is null)
        {
            _mouseHandoffWatch = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
            _mouseHandoffWatch.Tick += (_, _) =>
            {
                // A passive HWND may lose an outside release even while owning capture.
                if (_sidebarMouse is { } press && ((GetAsyncKeyState(1) & 0x8000) == 0 || GetCapture() != _handle))
                    CancelMouseHandoff(press);
            };
        }
        _mouseHandoffWatch.Start();
    }

    private bool CanUseMouseHandoff(Button button) => button == EdgeHandle ||
        (button == RailTools || button == RailShortcuts || button == CollapseButton) && CanInvokeNavigation(button);

    private Button? ButtonAt(Point point) => FindHitButton(InputHitTest(PointFromScreen(point)));

    private static Button? FindHitButton(IInputElement? element)
    {
        for (var current = element as Visual; current is not null; current = VisualTreeHelper.GetParent(current) as Visual)
            if (current is Button button) return button;
        return null;
    }

    private static bool IsNativeMouseMessage() =>
        (unchecked((uint)GetMessageExtraInfo().ToInt64()) & 0xffffff00) != 0xff515700 &&
        GetCurrentInputMessageSource(out var source) && source.DeviceType == 2 && source.Origin is 1 or 2;

    private bool TryGetMouseScreenPoint(nint lParam, out Point point)
    {
        long packed = lParam.ToInt64();
        var native = new MousePoint { X = unchecked((short)packed), Y = unchecked((short)(packed >> 16)) };
        bool converted = ClientToScreen(_handle, ref native);
        point = new(native.X, native.Y);
        return converted;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MousePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct InputMessageSource { public int DeviceType, Origin; }
    [DllImport("user32.dll")] private static extern bool GetCurrentInputMessageSource(out InputMessageSource source);
    [DllImport("user32.dll")] private static extern nint GetMessageExtraInfo();
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref MousePoint point);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint window);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
