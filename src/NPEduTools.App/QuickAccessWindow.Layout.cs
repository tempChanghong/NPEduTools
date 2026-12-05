using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace NPEduTools.App;

public partial class QuickAccessWindow
{
    private Button? _pressedLayoutSide;
    private TouchDevice? _layoutTouch;
    private bool _layoutTouchExited;
    private int _layoutSideRevision;
    private SidebarInputContext _layoutInputContext;

    private bool IsLayoutOpen => LayoutOptions.Visibility == Visibility.Visible;

    private void InitializeLayoutOptions()
    {
        foreach (var button in new[] { LayoutLeft, LayoutRight, HideSidebarHeader, HideSidebarLayout })
        {
            button.PreviewTouchDown += (_, e) =>
            {
                e.Handled = true;
                if (SidebarTouchOwner is not null || _handlePressStart is not null || !CanInvokeLayoutControl(button)) return;
                var context = CaptureSidebarInputContext();
                if (context.Foreground != _handle) return;
                CancelNavigationPress();
                _handleInputRevision++;
                _layoutSideRevision++;
                _pressedLayoutSide = button;
                _layoutTouch = e.TouchDevice;
                _layoutInputContext = context;
                _layoutTouchExited = false;
                button.Opacity = .72;
                if (!button.CaptureTouch(e.TouchDevice)) CancelLayoutSidePress();
            };
            button.PreviewTouchMove += (_, e) =>
            {
                e.Handled = true;
                if (e.TouchDevice != _layoutTouch || button != _pressedLayoutSide || ButtonContainsTouchPoint(button, e)) return;
                _layoutTouchExited = true;
                button.ClearValue(OpacityProperty);
            };
            button.PreviewTouchUp += (_, e) =>
            {
                e.Handled = true;
                if (e.TouchDevice != _layoutTouch || button != _pressedLayoutSide) return;
                var context = _layoutInputContext;
                bool invoke = !_layoutTouchExited && ButtonContainsTouchPoint(button, e) && IsSidebarInputContextCurrent(context);
                CancelLayoutSidePress();
                if (!invoke) return;
                // Finish dispatching the original contact before repositioning its HWND.
                int revision = _layoutSideRevision;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (revision != _layoutSideRevision || !IsSidebarInputContextCurrent(context) || !CanInvokeLayoutControl(button)) return;
                    if (button == HideSidebarHeader || button == HideSidebarLayout) HideFromSidebar(button);
                    else SelectLayoutSide(button);
                });
            };
            button.LostTouchCapture += (_, e) =>
            {
                if (e.TouchDevice == _layoutTouch) CancelLayoutSidePress();
            };
            button.PreviewMouseLeftButtonDown += (_, e) => { if (IsPromotedTouch(e)) e.Handled = true; };
            button.PreviewMouseLeftButtonUp += (_, e) => { if (IsPromotedTouch(e)) e.Handled = true; };
        }
    }

    private void CancelLayoutSidePress()
    {
        _layoutSideRevision++;
        var button = _pressedLayoutSide;
        var finger = _layoutTouch;
        _pressedLayoutSide = null;
        _layoutTouch = null;
        button?.ClearValue(OpacityProperty);
        if (finger is not null) button?.ReleaseTouchCapture(finger);
    }

    private bool CanInvokeLayoutControl(Button button) =>
        _expanded && CanShowEntry && button.IsVisible && button.IsEnabled &&
        (button == HideSidebarHeader ? !IsLayoutOpen : IsLayoutOpen);

    private void HideSidebarClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && CanInvokeLayoutControl(button)) HideFromSidebar(button);
    }

    private void HideFromSidebar(Button button)
    {
        if (SetManuallyHidden(true)) return;
        var feedback = button == HideSidebarHeader ? SidebarHeaderError : HideSidebarLayoutError;
        feedback.Text = "未能保存侧边栏显示设置，请重试。";
        feedback.Visibility = Visibility.Visible;
        Position();
    }

    private void LayoutSideClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button button) SelectLayoutSide(button);
    }

    private void SelectLayoutSide(Button button)
    {
        if (CanInvokeLayoutControl(button)) SetSide(button == LayoutLeft);
    }

    private void LayoutClicked(object sender, RoutedEventArgs e)
    {
        if (!_expanded || _autoHidden || IsLayoutOpen) return;
        CancelNavigationPress();
        ClearPlacementFailure();
        InvalidatePptPress();
        CancelRecordingPress();
        DismissRecordingConfirmation(refocus: false);
        ShortcutViewRevision++;
        SidebarHeaderError.Visibility = Visibility.Collapsed;
        LayoutSaveError.Visibility = Visibility.Collapsed;
        LayoutShapeError.Visibility = Visibility.Collapsed;
        HideSidebarLayoutError.Visibility = Visibility.Collapsed;
        LayoutLeft.Tag = LeftSide ? "active" : null;
        LayoutRight.Tag = LeftSide ? null : "active";
        AutomationProperties.SetItemStatus(LayoutLeft, LeftSide ? "当前侧" : "");
        AutomationProperties.SetItemStatus(LayoutRight, LeftSide ? "" : "当前侧");
        QuickPanelContent.Visibility = Visibility.Hidden;
        LayoutOptions.Visibility = Visibility.Visible;
        LayoutBack.Focus();
    }

    private void LayoutBackClicked(object sender, RoutedEventArgs e) => CloseLayoutOptions(refocus: true);

    private void CloseLayoutOptions(bool refocus = false)
    {
        CancelLayoutSidePress();
        if (!IsLayoutOpen) return;
        CancelNavigationPress();
        LayoutOptions.Visibility = Visibility.Collapsed;
        QuickPanelContent.Visibility = Visibility.Visible;
        if (refocus) LayoutButton.Focus();
    }
}
