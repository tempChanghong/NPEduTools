using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace NPEduTools.App;

public partial class MainWindow
{
    private OnboardingStore _onboardingStore = null!;
    private OnboardingState _onboarding = new();
    private OnboardingWindow? _onboardingWindow;
    private Action? _beforeOnboarding;
    private FrameworkElement? _setupEntry;
    private FrameworkElement? _resumeFocus;
    private AgreementsWindow? _agreementReader;
    private bool _onboardingReadable = true;
    private string? _onboardingError;

    private void InitializeOnboarding()
    {
        _onboardingStore = new(OnboardingStore.PathFor(_pipe));
        try
        {
            var saved = _onboardingStore.Read();
            _onboarding = saved ?? new(Deferred: OnboardingStore.HasExistingSettings(_pipe));
            // Establish the first-launch marker before other components can create settings.
            if (saved is null) _onboardingStore.Save(_onboarding);
        }
        catch (Exception error) when (IsStartupError(error))
        {
            _onboardingReadable = false;
            _onboarding = new(Deferred: true);
            _onboardingError = "初始设置进度无法读取或保存，原记录已保留。请检查配置目录权限后重新启动。";
            HomeMessage.Text = _onboardingError;
        }
    }

    private void StartOnboarding(bool atLogin)
    {
        UpdateOnboardingEntry();
        if (_onboardingReadable && _onboarding.ShouldShow(atLogin)) ShowOnboarding();
    }
    private void UpdateOnboardingEntry() => _quick?.SetOnboardingAction(ShowOnboarding, !_onboarding.Completed);
    private void OpenOnboardingClicked(object sender, RoutedEventArgs e) => ShowOnboarding();
    private void ShowOnboarding() =>
        NavigateFromCalibration("初始设置", null, EnterOnboardingWorkspace);

    private void EnterOnboardingWorkspace()
    {
        if (_lifetime.IsCancellationRequested) return;
        if (OnboardingHost.Visibility == Visibility.Visible) { RestoreWindow(); return; }
        if (_onboardingWindow is null)
        {
            _beforeOnboarding = CaptureWorkspaceOrigin();
            _setupEntry = Keyboard.FocusedElement as FrameworkElement;
            var wizard = new OnboardingWindow(_pipe, _onboarding, SaveOnboarding, SchoolConnectionSession,
                new(() => ShowSettingsCategory("General"), ShowClassIslandPathSettings, ShowRecordingSettings, ShowShortcutManager,
                    ShowClassroomMode, ShowExamAware, () => ShowSettingsCategory("Npep"),
                    () => OpenNoiseClicked(this, new RoutedEventArgs()), ShowSecRandom),
                automatic => { if (automatic) ShowRecordingPlan(); else { SelectPage(false); RestoreWindow(); } },
                _onboardingError);
            _onboardingWindow = wizard;
            wizard.Closed += (_, _) =>
            {
                bool returnToOrigin = OnboardingHost.IsVisible && !_lifetime.IsCancellationRequested && !wizard.Finished;
                var previous = _beforeOnboarding;
                var focus = _setupEntry;
                _beforeOnboarding = null;
                _setupEntry = _resumeFocus = null;
                _onboardingWindow = null;
                OnboardingHost.Visibility = ResumeOnboarding.Visibility = Visibility.Collapsed;
                OnboardingHost.Content = null;
                if (returnToOrigin) { previous?.Invoke(); RestoreSetupFocus(focus); }
            };
            OnboardingHost.Content = new WorkspacePanel(wizard, this, wizard.WorkspaceVisibilityChanged);
        }
        SelectPageCore(false, keepCalibration: _workspaceCalibrationController is not null);
        HomePage.Visibility = ResumeOnboarding.Visibility = Visibility.Collapsed;
        HomeNav.Tag = null;
        PageBreadcrumb.Text = "初始设置";
        OnboardingHost.Visibility = Visibility.Visible;
        RestoreWindow();
        RestoreSetupFocus(_resumeFocus ?? (_onboardingWindow.StepTitle.Visibility == Visibility.Visible
            ? _onboardingWindow.StepTitle : _onboardingWindow.UseNoise));
    }

    private void HideSetupPages()
    {
        if (OnboardingHost.IsKeyboardFocusWithin) _resumeFocus = Keyboard.FocusedElement as FrameworkElement;
        OnboardingHost.Visibility = Visibility.Collapsed;
        ResumeOnboarding.Visibility = _onboardingWindow is not null ? Visibility.Visible : Visibility.Collapsed;
        AgreementReaderHost.Visibility = Visibility.Collapsed;
        AgreementReaderHost.Content = null;
        _agreementReader?.Close();
        _agreementReader = null;
    }

    private void RestoreSetupFocus(FrameworkElement? target) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (!IsActive || target is not { IsVisible: true, IsEnabled: true }) return;
        target.BringIntoView();
        target.Focus();
    });

    internal void ShowAgreementReader(FrameworkElement? source)
    {
        bool fromSetup = OnboardingHost.Visibility == Visibility.Visible;
        var previous = CaptureWorkspaceOrigin();
        SelectPageCore(false, keepCalibration: fromSetup);
        HomePage.Visibility = Visibility.Collapsed;
        HomeNav.Tag = null;
        if (fromSetup) ResumeOnboarding.Visibility = Visibility.Collapsed;
        PageBreadcrumb.Text = "服务与隐私";
        var reader = new AgreementsWindow(_pipe, required: false);
        _agreementReader = reader;
        reader.SetWorkspaceReturn(fromSetup ? "返回初始设置" : "返回关于", () =>
        {
            previous();
            RestoreSetupFocus(source);
        });
        AgreementReaderHost.Content = new WorkspacePanel(reader, this);
        AgreementReaderHost.Visibility = Visibility.Visible;
        RestoreSetupFocus(reader.WorkspaceBack);
    }

    private void SaveOnboarding(OnboardingState state)
    {
        if (!_onboardingReadable) throw new IOException(_onboardingError);
        _onboardingStore.Save(state);
        _onboarding = state;
        UpdateOnboardingEntry();
    }
}
