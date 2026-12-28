using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class MainWindow
{
    private NpepConnectionSession? _schoolConnection;
    private NpepConnectionSession SchoolConnectionSession => _schoolConnection ??= new(
        (request, token) => HostClient.RequestAsync(_pipe, request, token), _lifetime.Token,
        AuthorizeSchoolActionAsync);

    private Task<HostRequest?> AuthorizeSchoolActionAsync(HostRequest request)
    {
        var view = SettingsSchoolConnection.IsVisible ? SettingsSchoolConnection : _onboardingWindow?.SchoolConnection;
        return view is { IsVisible: true } && ReferenceEquals(view.DataContext, _schoolConnection)
            ? view.AuthorizeActionAsync(_pipe, request, _lifetime.Token)
            : Task.FromResult<HostRequest?>(null);
    }

    private void InitializeNpepConnection()
    {
        SchoolConnectionSession.BindingChanged += ResetGuardContext;
        SettingsSchoolConnection.Bind(SchoolConnectionSession);
    }
    private Task RefreshNpepAsync() => SchoolConnectionSession.RefreshAsync();
    private async Task NpepPollAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            if (IsVisible && SettingsPage.Visibility == System.Windows.Visibility.Visible && NpepSettingsPanel.Visibility == System.Windows.Visibility.Visible)
                await RefreshRemoteExamAsync();
            if (HomePage.IsVisible || GuardSettingsPanel.IsVisible)
                await Task.WhenAll(RefreshWebsiteGuardAsync(_lifetime.Token), RefreshGuardPermissionsAsync(_lifetime.Token));
            // Pairing polling belongs to the visible shared connection control.
            try { await Task.Delay(1000, _lifetime.Token); } catch (OperationCanceledException) { break; }
        }
    }
}
