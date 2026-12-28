using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class StudySurface
{
    private Button? _holdOwner;
    private TouchDevice? _holdTouch;
    private bool _holdMouse;
    private Key? _holdKey;

    private bool CanHold(bool ending) => WaitingForSync ? !ending : !_busy && !_paused && !ReaderOpen && _timeline.Fresh &&
        (ending ? _timeline.State?.Phase == "Active" && _end is not null && EndButton.IsEnabled
            : StudyPresentationTiming.CanHideDisplay(_timeline.State));

    private bool TryBeginHold(bool ending)
    {
        if (_holdAt is not null || !CanHold(ending)) return false;
        // A second pointer/key must not adopt the first gesture's elapsed time or target.
        _holdOwner = ending ? EndButton : WaitingForSync ? ReconnectHold : HoldButton;
        _endHold = ending; _holdAt = _time.GetTimestamp();
        (ending ? EndText : WaitingForSync ? ReconnectHoldText : HoldText).Text = "继续按住…";
        var progress = ending ? EndHoldProgress : WaitingForSync ? ReconnectProgress : TemporaryHoldProgress;
        progress.Width = 0;
        progress.Visibility = Visibility.Visible;
        _holdTimer.Start();
        return true;
    }
    public void BeginHold() => TryBeginHold(false);
    public void CancelHold()
    {
        if (_holdAt is null) return;
        var owner = _holdOwner; var touch = _holdTouch; bool mouse = _holdMouse;
        // Clear ownership before capture release raises reentrant Lost*Capture events.
        _holdOwner = null; _holdTouch = null; _holdMouse = false; _holdKey = null;
        _endHold = false;
        _holdAt = null;
        _holdTimer.Stop();
        HoldText.Text = ReconnectHoldText.Text = "临时使用电脑";
        EndText.Text = "结束手动自习";
        TemporaryHoldProgress.Visibility = EndHoldProgress.Visibility = ReconnectProgress.Visibility = Visibility.Collapsed;
        if (owner is null) return;
        if (touch is not null && ReferenceEquals(touch.Captured, owner)) owner.ReleaseTouchCapture(touch);
        if (mouse && ReferenceEquals(Mouse.Captured, owner)) owner.ReleaseMouseCapture();
    }
    private void MouseHoldDown(MouseButtonEventArgs e, bool ending)
    {
        if (e.StylusDevice is not null) return;
        if (TryBeginHold(ending))
        {
            _holdMouse = true;
            if (!_holdOwner!.CaptureMouse()) CancelHold();
        }
        e.Handled = true;
    }
    private void MouseHoldUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice is null && _holdMouse && ReferenceEquals(sender, _holdOwner)) CancelHold();
        e.Handled = true;
    }
    private void TouchHoldDown(TouchEventArgs e, bool ending)
    {
        if (TryBeginHold(ending))
        {
            _holdTouch = e.TouchDevice;
            if (!_holdOwner!.CaptureTouch(e.TouchDevice)) CancelHold();
        }
        e.Handled = true;
    }
    private void TouchHoldUp(object sender, TouchEventArgs e)
    {
        if (ReferenceEquals(sender, _holdOwner) && ReferenceEquals(e.TouchDevice, _holdTouch)) CancelHold();
        e.Handled = true;
    }
    private void KeyHoldDown(KeyEventArgs e, bool ending)
    {
        if (e.Key is not (Key.Space or Key.Enter)) return;
        if (!e.IsRepeat && TryBeginHold(ending)) _holdKey = e.Key;
        e.Handled = true;
    }
    private void HoldKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)) return;
        if (ReferenceEquals(sender, _holdOwner) && _holdKey == e.Key) CancelHold();
        e.Handled = true;
    }
    private void HoldLost(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _holdOwner)) return;
        if (e is TouchEventArgs touch ? ReferenceEquals(touch.TouchDevice, _holdTouch) :
            e.RoutedEvent == Mouse.LostMouseCaptureEvent ? _holdMouse : _holdKey is not null) CancelHold();
    }
    private void HoldMouseDown(object sender, MouseButtonEventArgs e) => MouseHoldDown(e, false);
    private void EndMouseDown(object sender, MouseButtonEventArgs e) => MouseHoldDown(e, true);
    private void HoldMouseUp(object sender, MouseButtonEventArgs e) => MouseHoldUp(sender, e);
    private void EndMouseUp(object sender, MouseButtonEventArgs e) => MouseHoldUp(sender, e);
    private void HoldTouchDown(object sender, TouchEventArgs e) => TouchHoldDown(e, false);
    private void EndTouchDown(object sender, TouchEventArgs e) => TouchHoldDown(e, true);
    private void HoldTouchUp(object sender, TouchEventArgs e) => TouchHoldUp(sender, e);
    private void EndTouchUp(object sender, TouchEventArgs e) => TouchHoldUp(sender, e);
    private void HoldKeyDown(object sender, KeyEventArgs e) => KeyHoldDown(e, false);
    private void EndKeyDown(object sender, KeyEventArgs e) => KeyHoldDown(e, true);
}
