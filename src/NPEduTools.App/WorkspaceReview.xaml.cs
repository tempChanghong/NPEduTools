using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NPEduTools.App;

public partial class WorkspaceReview : UserControl
{
    internal sealed record Copy(string Heading, string Target, string Detail, string Notice, string Action, bool Destructive = false);
    private sealed record Pending(Button Source, FrameworkElement Overview, Func<bool> Current, Action Invalidated, Func<Task> Accept);
    private Pending? _pending;

    public WorkspaceReview()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Dismiss(); };
    }

    internal void UseCompactLayout()
    {
        Heading.FontSize = 19;
        CancelButton.MinWidth = 88;
        AcceptButton.MinWidth = 124;
        CancelButton.Padding = AcceptButton.Padding = new Thickness(8, 0, 8, 0);
    }

    internal void Open(Button source, FrameworkElement overview, Copy copy, Func<bool> current, Action invalidated, Func<Task> accept)
    {
        if (_pending is not null || !source.IsVisible || !source.IsEnabled) return;
        if (!current()) { invalidated(); return; }
        Heading.Text = copy.Heading;
        Target.Text = copy.Target;
        Detail.Text = copy.Detail;
        Notice.Text = copy.Notice;
        AcceptButton.Content = copy.Action;
        AcceptButton.SetResourceReference(StyleProperty, copy.Destructive ? "TeacherDanger" : "TeacherPrimary");
        _pending = new(source, overview, current, invalidated, accept);
        overview.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        // A collapsed ScrollViewer may not have created its content presenter on first use.
        if (!CancelButton.IsVisible) UpdateLayout();
        CancelButton.Focus();
        BringIntoView();
    }

    internal void Revalidate()
    {
        if (_pending is not { } pending || pending.Current()) return;
        Dismiss();
        pending.Invalidated();
    }

    internal void Dismiss(bool restoreFocus = false)
    {
        if (_pending is not { } pending) return;
        _pending = null;
        Visibility = Visibility.Collapsed;
        pending.Overview.Visibility = Visibility.Visible;
        if (!restoreFocus) return;
        pending.Source.Focus();
        pending.Source.BringIntoView();
    }

    private void ReviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Dismiss(restoreFocus: true);
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => Dismiss(restoreFocus: true);

    private async void AcceptClicked(object sender, RoutedEventArgs e)
    {
        if (!IsVisible) return;
        Revalidate();
        if (_pending is not { } pending) return;
        Dismiss();
        await pending.Accept();
    }
}
