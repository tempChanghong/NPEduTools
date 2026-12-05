using System.Windows;

namespace NPEduTools.App;

public partial class StudySurface
{
    internal Func<Task>? OpenBanjian { get; set; }
    internal bool CanOpenBanjian => IsVisible && !_paused && !_busy && _timeline.Fresh &&
        _timeline.State?.Phase == "Active" && !ReaderOpen && !ReaderCovered;

    internal void FocusBanjianEntry()
    {
        if (OpenBanjianButton.IsEnabled && CanOpenBanjian) OpenBanjianButton.Focus();
    }

    internal void SetBanjianStatus(string? message)
    {
        BanjianStatus.Text = message ?? "";
        BanjianStatus.ToolTip = message;
        BanjianStatus.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OpenBanjianClicked(object sender, RoutedEventArgs e)
    {
        if (CanOpenBanjian && OpenBanjian is { } open) await open();
    }
}
