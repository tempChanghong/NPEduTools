using System.Windows;
using System.Windows.Media.Animation;

namespace NPEduTools.App;

/// <summary>Brief opacity feedback only. Layout, focus and hit testing switch immediately.</summary>
public static class WorkspaceMotion
{
    internal const int EntranceMilliseconds = 145;
    internal static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    public static readonly DependencyProperty RevealProperty = DependencyProperty.RegisterAttached(
        "Reveal", typeof(bool), typeof(WorkspaceMotion), new PropertyMetadata(false, RevealChanged));

    public static bool GetReveal(UIElement target) => (bool)target.GetValue(RevealProperty);
    public static void SetReveal(UIElement target, bool value) => target.SetValue(RevealProperty, value);

    private static void RevealChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var target = (UIElement)sender;
        if ((bool)args.NewValue) target.IsVisibleChanged += VisibilityChanged;
        else
        {
            target.IsVisibleChanged -= VisibilityChanged;
            target.BeginAnimation(UIElement.OpacityProperty, null);
        }
    }

    private static void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        var target = (UIElement)sender;
        // Re-read preferences on each transition. A hidden page must never retain a prior fade.
        if (!(bool)args.NewValue || !Enabled)
        {
            target.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }

        target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation
        {
            From = .78,
            Duration = TimeSpan.FromMilliseconds(EntranceMilliseconds),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }
}
