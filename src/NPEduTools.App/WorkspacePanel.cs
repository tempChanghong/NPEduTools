using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;

namespace NPEduTools.App;

// Hosts the existing dialog controller without creating a second native window.
// Its commands, revision fences and close/cancel path remain the same as the dialog.
internal sealed class WorkspacePanel : ContentControl
{
    internal Window Controller { get; }
    private bool _loaded;
    internal WorkspacePanel(Window controller, Window owner, Action<bool>? visibilityChanged = null)
    {
        Controller = controller;
        // Quiet login leaves MainWindow unshown. WPF rejects such an Owner
        // until it has a native source; create the handle without showing it.
        // Every embedded workspace uses this path, including quick-bar entries.
        new WindowInteropHelper(owner).EnsureHandle();
        controller.Owner = owner;
        var view = (FrameworkElement)controller.Content;
        // The detached view still uses ElementName bindings from its original window.
        // Keep that scope available when WPF resolves them again after navigation.
        if (NameScope.GetNameScope(controller) is { } scope) NameScope.SetNameScope(this, scope);
        controller.Content = null;
        Content = view;
        Resources = controller.Resources;
        SetBinding(FontFamilyProperty, new Binding(nameof(FontFamily)) { Source = controller });
        SetBinding(FontSizeProperty, new Binding(nameof(FontSize)) { Source = controller });
        SetBinding(ForegroundProperty, new Binding(nameof(Foreground)) { Source = controller });
        // Dialogs have their own outer margin; the workspace already provides one.
        var scroll = view as ScrollViewer ?? (view as Panel)?.Children.OfType<ScrollViewer>().FirstOrDefault();
        if (scroll?.Content is StackPanel body) body.Margin = new Thickness(4, 0, 4, 12);
        IsVisibleChanged += (_, _) => visibilityChanged?.Invoke(IsVisible);
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            controller.RaiseEvent(new RoutedEventArgs(LoadedEvent, controller));
        };
        controller.SetValue(ViewProperty, view);
    }
    private static readonly DependencyProperty ViewProperty = DependencyProperty.RegisterAttached(
        "View", typeof(FrameworkElement), typeof(WorkspacePanel));
    internal static FrameworkElement? View(Window controller) => controller.Content as FrameworkElement ??
        controller.GetValue(ViewProperty) as FrameworkElement;
    internal static bool Embedded(Window controller) => controller.GetValue(ViewProperty) is FrameworkElement;
    internal static bool Visible(Window controller) => controller.IsVisible ||
        controller.GetValue(ViewProperty) is FrameworkElement { IsVisible: true };
    internal static Window DialogOwner(Window controller) => Embedded(controller) && controller.Owner is { } owner ? owner : controller;
}
