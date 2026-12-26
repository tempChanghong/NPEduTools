using System.Windows;
using NPEduTools.Contracts;
using NPEduTools.Core;

namespace NPEduTools.App;

public partial class App : Application
{
    private Mutex? _instance;
    private EventWaitHandle? _activation;
    private RegisteredWaitHandle? _activationWait;
    private DesktopWebsitePolicy? _websitePolicy;
    private static readonly Uri TeacherContrastSource = new("/NPEduTools.App;component/Resources/TeacherControls.HighContrast.xaml", UriKind.Relative);

    private void TeacherSystemSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(() => SetTeacherContrast(Resources, SystemParameters.HighContrast));
    }

    internal static void SetTeacherContrast(ResourceDictionary resources, bool enabled)
    {
        var overlay = resources.MergedDictionaries.FirstOrDefault(dictionary => dictionary.Source == TeacherContrastSource);
        if (!enabled)
        {
            if (overlay is not null) resources.MergedDictionaries.Remove(overlay);
            return;
        }

        // A different contrast palette can be selected while HighContrast stays true.
        // Replace cached brushes in place without rebuilding windows or changing lookup order.
        var current = new ResourceDictionary { Source = TeacherContrastSource };
        if (overlay is null) resources.MergedDictionaries.Add(current);
        else resources.MergedDictionaries[resources.MergedDictionaries.IndexOf(overlay)] = current;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length > 0 && e.Args[0] == SchoolAccessPreset.ProvisionArgument)
        {
            Shutdown(e.Args.Length == 2 ? SchoolAccessPreset.ProvisionMachine(e.Args[1]) : 2);
            return;
        }
        SetTeacherContrast(Resources, SystemParameters.HighContrast);
        SystemParameters.StaticPropertyChanged += TeacherSystemSettingsChanged;
        AppLaunchOptions options;
        try { options = AppLaunchOptions.Parse(e.Args, PipeEndpoint.DefaultName); }
        catch (ArgumentException error)
        {
            MessageBox.Show(error.Message, "NPEduTools");
            Shutdown(2);
            return;
        }
        string pipe = options.Pipe;
        var guardFiles = options.AtLogin ? GuardFiles.ForPipe(pipe) : null;
        bool AutomaticStartBlocked() => guardFiles is not null && options.IsAutomaticStartBlocked(AppContext.BaseDirectory, guardFiles);
        if (AutomaticStartBlocked()) { Shutdown(); return; }
        try
        {
            if (AppActivation.TryRestoreExisting(options)) { Shutdown(); return; }
            if (!StartupElevation.Ensure(e.Args, relaunch: !options.DebugExternalHost)) { Shutdown(); return; }
            _activation = new EventWaitHandle(false, EventResetMode.AutoReset, AppActivation.EventName(pipe));
            _instance = new Mutex(false, AppActivation.InstanceName(pipe), out bool created);
            if (!created) { if (!options.AtLogin) _activation.Set(); Shutdown(); return; }
            await StartupElevation.CheckExistingHostAsync(pipe);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or System.IO.IOException or
            UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or ArgumentException)
        {
            MessageBox.Show(error is OperationCanceledException ? "已有后台尚未就绪，请稍后重新启动。" : error.Message,
                "NPEduTools · 启动权限", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(3);
            return;
        }
        // Consent precedes MainWindow construction, Host startup, school polling and device features.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var agreements = AgreementCatalog.Load();
            AgreementAcceptanceRecord? accepted = null;
            try { accepted = new AgreementAcceptanceStore(AgreementAcceptanceStore.PathFor(pipe)).Read(); }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.IO.InvalidDataException) { }
            if (accepted?.IsCurrent(agreements) != true && new AgreementsWindow(pipe).ShowDialog() != true)
            { Shutdown(); return; }
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show("协议无法读取或确认，请使用完整程序包并检查配置目录权限。", "NPEduTools · 服务与隐私", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(4); return;
        }
        if (AutomaticStartBlocked()) { Shutdown(); return; }
        MainWindow = new MainWindow(pipe, options.Upstream);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        _activationWait = ThreadPool.RegisterWaitForSingleObject(_activation, (_, _) =>
            Dispatcher.BeginInvoke(() => ((MainWindow)MainWindow).RestoreWindow()), null, Timeout.Infinite, false);
        ((MainWindow)MainWindow).Start(options.AtLogin, options.GuardRecovery, options.DebugExternalHost,
            canRestoreWithLaunch: pipe == PipeEndpoint.DefaultName);
        _websitePolicy = new DesktopWebsitePolicy(pipe);
        _websitePolicy.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // App exit never stops the persistent guardian. Verified Host exit suppresses only this window.
        SystemParameters.StaticPropertyChanged -= TeacherSystemSettingsChanged;
        _websitePolicy?.Dispose();
        _activationWait?.Unregister(null); _activation?.Dispose(); _instance?.Dispose();
        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (MainWindow is MainWindow window)
        {
            var files = GuardFiles.ForPipe(window.PipeName);
            try
            {
                if (files.Read<GuardRegistration>("registration.json") is { } r && r.App == GuardProcess.Current()) files.SessionQuery(r.Generation, true);
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException) { }
        }
        base.OnSessionEnding(e);
        if (e.Cancel && MainWindow is MainWindow canceled)
        {
            var files = GuardFiles.ForPipe(canceled.PipeName);
            if (files.Read<GuardRegistration>("registration.json") is { } r)
                try { files.SessionQuery(r.Generation, false); } catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException) { }
        }
    }
}
