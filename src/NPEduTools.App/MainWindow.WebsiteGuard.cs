using System.Windows;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private WebsiteGuardPresentation _websiteView = WebsiteGuardPresentation.Describe(null);
    private DateTimeOffset? _websiteLastCheck;
    private long _websiteRead;
    private bool _websiteUnsupported;

    private void GuardSectionClicked(object sender, RoutedEventArgs e) => ShowGuardSection(sender == GuardWebsiteTab);

    private void ShowGuardSection(bool website)
    {
        GuardRuntimeTab.Tag = website ? null : "active";
        GuardWebsiteTab.Tag = website ? "active" : null;
        GuardRuntimeCard.Visibility = website ? Visibility.Collapsed : Visibility.Visible;
        GuardWebsitePanel.Visibility = website ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll.ScrollToTop();
        if (website) RenderWebsiteGuard();
    }

    private void ResetWebsiteGuard()
    {
        _websiteLastCheck = null;
        _websiteUnsupported = false;
        ClearWebsiteGuard();
    }

    private void ClearWebsiteGuard()
    {
        ++_websiteRead;
        _websiteView = WebsiteGuardPresentation.Describe(null, _websiteLastCheck);
        RenderWebsiteGuard();
    }

    private Task<HostResponse> RequestWebsiteSummaryAsync(CancellationToken token) =>
        HostClient.RequestAsync(_pipe, new HostRequest(Protocol.Version, Guid.NewGuid(), WebsitePolicySummary.Capability),
            token, StartupElevation.VerifyMaintenanceHost);

    internal async Task RefreshWebsiteGuardAsync(CancellationToken token,
        Func<CancellationToken, Task<HostResponse>>? read = null)
    {
        if (_websiteUnsupported || _model.HostConnected == false || token.IsCancellationRequested) return;
        long request = ++_websiteRead;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        WebsitePolicySummary? summary = null;
        bool unsupported = false;
        try
        {
            var reply = await (read ?? RequestWebsiteSummaryAsync)(deadline.Token);
            unsupported = reply is { Outcome: "Rejected", ErrorCode: "UnknownCapability" };
            if (reply.Outcome == "Succeeded" && !deadline.IsCancellationRequested) summary = reply.WebsiteSummary;
        }
        catch (Exception error) when (IsManagementError(error) || error is InvalidOperationException or
            System.ComponentModel.Win32Exception or ArgumentException or System.Security.SecurityException) { }
        // A pairing change, lost stream or newer response owns the page now.
        if (request != _websiteRead || token.IsCancellationRequested) return;
        _websiteUnsupported = unsupported;
        if (summary != null) _websiteLastCheck = summary.CheckedUtc;
        _websiteView = WebsiteGuardPresentation.Describe(summary, _websiteLastCheck);
        RenderWebsiteGuard();
    }

    private void RenderWebsiteGuard()
    {
        WebsiteSource.Text = _websiteView.Source;
        WebsitePeriod.Text = _websiteView.Period;
        WebsiteWrite.Text = _websiteView.Write;
        WebsiteWrite.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            _websiteView.Alert == null ? "SettingsSecondaryText" : "TeacherWarningBrush");
        WebsiteFeedback.Text = _websiteView.Feedback;
        WebsiteDetails.Text = _websiteView.Details;
        UpdateGuardAlert();
    }
}
