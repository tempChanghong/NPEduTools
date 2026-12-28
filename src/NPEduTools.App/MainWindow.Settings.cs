using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace NPEduTools.App;

public partial class MainWindow
{
    private ResourceDictionary? _settingsContrast;

    private void SettingsRowsLoaded(object sender, RoutedEventArgs e)
    {
        SetSettingsContrast(SystemParameters.HighContrast);
        SystemParameters.StaticPropertyChanged += SettingsSystemParametersChanged;
    }
    private void SettingsRowsUnloaded(object sender, RoutedEventArgs e) =>
        SystemParameters.StaticPropertyChanged -= SettingsSystemParametersChanged;

    private void SettingsSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) SetSettingsContrast(SystemParameters.HighContrast);
    }
    private void SetSettingsContrast(bool enabled)
    {
        if (enabled == (_settingsContrast is not null)) return;
        var dictionaries = DisplayOperationSettings.Resources.MergedDictionaries;
        if (enabled)
        {
            _settingsContrast = new ResourceDictionary { Source = new Uri("/NPEduTools.App;component/Resources/SettingsRows.HighContrast.xaml", UriKind.Relative) };
            dictionaries.Add(_settingsContrast);
        }
        else
        {
            dictionaries.Remove(_settingsContrast!);
            _settingsContrast = null;
        }
    }

    private void EntrySideKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Left or Key.Right)) return;
        var side = e.Key == Key.Left ? DockLeft : DockRight;
        side.Focus();
        side.IsChecked = true;
        e.Handled = true;
    }

    private void SettingsHeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool stacked = e.NewSize.Width < 626;
        System.Windows.Controls.Grid.SetRow(SettingsCategoryTabs, stacked ? 1 : 0);
        System.Windows.Controls.Grid.SetColumn(SettingsCategoryTabs, stacked ? 0 : 1);
        System.Windows.Controls.Grid.SetColumnSpan(SettingsCategoryTabs, stacked ? 2 : 1);
        SettingsCategoryTabs.Margin = new Thickness(0, stacked ? 10 : 0, 0, 0);
    }

    private void GeneralSettingsClicked(object sender, RoutedEventArgs e) => SelectSettingsCategory("General");
    private void TeachingSettingsClicked(object sender, RoutedEventArgs e) => SelectSettingsCategory("Teaching");
    private void ConnectionsSettingsClicked(object sender, RoutedEventArgs e) => ShowConnectionSettings();
    private void NpepSettingsClicked(object sender, RoutedEventArgs e) => ShowSettingsCategory("Npep");

    private void SelectSettingsCategory(string category) => SetSettingsCategory(category, refresh: true);

    private void SetSettingsCategory(string category, bool refresh)
    {
        HideNotificationWorkspace();
        GeneralSettingsPanel.Visibility = category == "General" ? Visibility.Visible : Visibility.Collapsed;
        TeachingSettingsPanel.Visibility = category == "Teaching" ? Visibility.Visible : Visibility.Collapsed;
        ConnectionsSettingsPanel.Visibility = category == "Connections" ? Visibility.Visible : Visibility.Collapsed;
        NpepSettingsPanel.Visibility = category == "Npep" ? Visibility.Visible : Visibility.Collapsed;
        GuardSettingsPanel.Visibility = category == "Guard" ? Visibility.Visible : Visibility.Collapsed;
        GeneralSettingsTab.Tag = category == "General" ? "active" : null;
        TeachingSettingsTab.Tag = category == "Teaching" ? "active" : null;
        ConnectionsSettingsTab.Tag = category == "Connections" ? "active" : null;
        UpdateSettingsNavigation();
        SettingsScroll.ScrollToTop();
        if (category == "Teaching") ReadManualStudyPreferences();
        if (category == "Connections") { _ = RefreshAdminAsync(); _ = RefreshClassIslandBridgeAsync(); }
        if (refresh && category == "Npep") _ = RefreshNpepAsync();
    }

    private void ShowSettingsCategory(string category)
    {
        SelectSettingsCategory(category);
        SelectPage(true);
        RestoreWindow();
        if (category is "Npep" or "Guard") SettingsHeading.Focus();
    }

    private void UpdateSettingsNavigation()
    {
        bool settingsVisible = SettingsPage.Visibility == Visibility.Visible;
        bool school = NpepSettingsPanel.Visibility == Visibility.Visible;
        bool guard = GuardSettingsPanel.Visibility == Visibility.Visible;
        bool notifications = school && NotificationWorkspace.Visibility == Visibility.Visible;
        ClassroomSettingsBack.Visibility = settingsVisible && ConnectionsSettingsPanel.Visibility == Visibility.Visible && _classroomSettingsReturn is not null
            ? Visibility.Visible : Visibility.Collapsed;
        SettingsCategoryTabs.Visibility = school || guard ? Visibility.Collapsed : Visibility.Visible;
        NotificationWorkspaceEntrySlot.Visibility = settingsVisible && school && !notifications ? Visibility.Visible : Visibility.Collapsed;
        SettingsHeading.Text = notifications ? "学校通知" : school ? "学校互联" : guard ? "课堂守护" : "设备与连接";
        NpepSettingsTab.Tag = settingsVisible && school ? "active" : null;
        GuardNav.Tag = settingsVisible && guard ? "active" : null;
        SettingsNav.Tag = settingsVisible && !school && !guard ? "active" : null;
        if (settingsVisible) PageBreadcrumb.Text = SettingsHeading.Text;
    }
    private void ShowConnectionSettings() => ShowSettingsCategory("Connections");

    private void ShowClassIslandPathSettings()
    {
        ShowConnectionSettings();
        _classIslandConfigurationPresented = true;
        ClassIslandConfiguration.IsExpanded = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            ExecutablePathBox.BringIntoView();
            ExecutablePathBox.Focus();
        });
    }
}
