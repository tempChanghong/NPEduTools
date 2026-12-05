using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace NPEduTools.App;

internal static partial class HomeRecordingPresentation
{
    public static void ShowMark(TextBlock marker, string mark, string brush)
    {
        marker.Text = mark;
        marker.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    public static void ShowNotice(Border surface, TextBlock title, TextBlock detail, AutomaticRecordingNotice? notice)
    {
        if (Equals(surface.Tag, notice)) return;
        bool wasShown = surface.Visibility == Visibility.Visible;
        surface.Tag = notice;
        surface.Visibility = notice is null ? Visibility.Collapsed : Visibility.Visible;
        if (notice is null) return;
        surface.SetResourceReference(Border.BorderBrushProperty, notice.Brush);
        bool titleChanged = title.Text != notice.Title;
        if (titleChanged) title.Text = notice.Title;
        if (detail.Text != notice.Detail) detail.Text = notice.Detail;
        title.SetResourceReference(TextBlock.ForegroundProperty, notice.Brush);
        if ((!wasShown || titleChanged) && title.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(title)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
