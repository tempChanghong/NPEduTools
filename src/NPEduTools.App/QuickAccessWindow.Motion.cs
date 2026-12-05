using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;

namespace NPEduTools.App;

public partial class QuickAccessWindow
{
    private const double PanelEntranceOpacity = .56, RailIdleOpacity = .6;
    private bool _railDimmed;
    private bool _transientRailShown;

    private static bool MotionEnabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    private void BeginPanelEntrance()
    {
        ResetPanelEntrance();
        if (MotionEnabled)
        {
            // Set the starting value before the panel is visible or the HWND is resized.
            PanelSurface.Opacity = PanelEntranceOpacity;
            FadeOpacity(PanelSurface, 1, 145, EasingMode.EaseOut);
        }
    }

    private void ResetPanelEntrance() => SetOpacity(PanelSurface, 1);

    private void UpdateTransientRailEntrance(bool shown)
    {
        if (_transientRailShown == shown) return;
        _transientRailShown = shown;
        SetOpacity(RailToolStack, 1);
        if (!shown) return;
        RailToolsViewport.ScrollToTop();
        if (!MotionEnabled) return;

        // Visible controls keep their final hit rectangles throughout the fade.
        RailToolStack.Opacity = .55;
        FadeOpacity(RailToolStack, 1, 145, EasingMode.EaseOut);
    }

    private void SetRailDimmed(bool idle)
    {
        bool dimmed = idle && !SystemParameters.HighContrast;
        if (_railDimmed == dimmed) return;
        _railDimmed = dimmed;
        if (dimmed && MotionEnabled)
            FadeOpacity(Rail, RailIdleOpacity, 210, EasingMode.EaseInOut);
        else
            SetOpacity(Rail, dimmed ? RailIdleOpacity : 1);
    }

    private void SidebarMotionPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast)))
            return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_closing || MotionEnabled) return;
            ResetPanelEntrance();
            SetOpacity(RailToolStack, 1);
            SetRailDimmed(_railDimmed);
            SetOpacity(Rail, _railDimmed ? RailIdleOpacity : 1);
        });
    }

    private static void FadeOpacity(UIElement element, double opacity, int milliseconds, EasingMode easing)
    {
        var transition = new DoubleAnimation(element.Opacity, opacity, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new QuadraticEase { EasingMode = easing }
        };
        // The filled value remains until the next input or dismissal clears the animation.
        element.BeginAnimation(OpacityProperty, transition);
    }

    private static void SetOpacity(UIElement element, double opacity)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = opacity;
    }
}
