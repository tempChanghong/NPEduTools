using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NPEduTools.App;

// A normal WPF Click only identifies the button. Its target can change while a key or finger is down.
public sealed class TargetedActionButton : Button
{
    private sealed record Press(object Target, Key Key, TouchDevice? Finger);
    private Press? _press;
    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(object), typeof(TargetedActionButton),
        new PropertyMetadata(null, (sender, change) =>
        {
            if (!Equals(change.OldValue, change.NewValue)) ((TargetedActionButton)sender).CancelPress();
        }));

    public object? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public TargetedActionButton()
    {
        IsVisibleChanged += (_, _) => CancelPress();
        IsEnabledChanged += (_, _) => CancelPress();
        LostKeyboardFocus += (_, _) => CancelPress();
        LostMouseCapture += (_, _) => { if (_press is { Key: Key.None, Finger: null }) CancelPress(); };
        LostTouchCapture += (_, e) => { if (_press?.Finger == e.TouchDevice) CancelPress(); };
    }

    internal object? SetTarget(object? target)
    {
        if (Equals(target, Target)) return null;
        var interrupted = _press?.Target;
        Target = target;
        return interrupted;
    }

    protected override void OnClick()
    {
        // Automation can invoke without down/up, but must not join an outstanding gesture.
        if (_press is null && Target is not null && IsEnabled && IsVisible) base.OnClick();
    }

    internal void CancelPress()
    {
        if (_press is not { } press) return;
        _press = null;
        IsPressed = false;
        if (press.Finger is { } finger) ReleaseTouchCapture(finger);
        else if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void BeginPress(Key key = Key.None, TouchDevice? finger = null)
    {
        if (_press is not null || Target is not { } target || !IsEnabled || !IsVisible) return;
        if (key == Key.None) Focus();
        if (!IsEnabled || !IsVisible || !Equals(target, Target)) return;
        _press = new(target, key, finger);
        if (key == Key.None && !(finger is null ? CaptureMouse() : CaptureTouch(finger)))
            CancelPress();
        IsPressed = _press is not null;
    }

    private void FinishPress()
    {
        var pressed = _press;
        CancelPress();
        // Recheck after releasing capture. Direct automation invokes the normal Button Click instead.
        if (pressed is not null && IsEnabled && IsVisible && Equals(pressed.Target, Target)) OnClick();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CancelPress();
        if (e.Key is not (Key.Space or Key.Enter)) { base.OnPreviewKeyDown(e); return; }
        e.Handled = true;
        if (!e.IsRepeat) BeginPress(e.Key);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)) { base.OnPreviewKeyUp(e); return; }
        e.Handled = true;
        if (_press?.Key == e.Key) FinishPress();
    }

    private bool Inside(Point point) => new Rect(RenderSize).Contains(point);

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.StylusDevice?.TabletDevice.Type != TabletDeviceType.Touch) BeginPress();
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        // CaptureMouse synchronously raises a move before the press is established.
        if (IsPressed && _press is { Key: Key.None, Finger: null } && !Inside(e.GetPosition(this))) CancelPress();
        base.OnPreviewMouseMove(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_press is not { Key: Key.None, Finger: null } || e.StylusDevice?.TabletDevice.Type == TabletDeviceType.Touch) return;
        if (Inside(e.GetPosition(this))) FinishPress(); else CancelPress();
    }

    protected override void OnPreviewTouchDown(TouchEventArgs e)
    {
        e.Handled = true;
        BeginPress(finger: e.TouchDevice);
    }

    protected override void OnPreviewTouchMove(TouchEventArgs e)
    {
        if (_press?.Finger != e.TouchDevice) return;
        e.Handled = true;
        if (!Inside(e.GetTouchPoint(this).Position)) CancelPress();
    }

    protected override void OnPreviewTouchUp(TouchEventArgs e)
    {
        e.Handled = true;
        if (_press?.Finger != e.TouchDevice) return;
        if (Inside(e.GetTouchPoint(this).Position)) FinishPress(); else CancelPress();
    }
}
