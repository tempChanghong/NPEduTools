using System.Windows;
using System.Windows.Automation;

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

    internal void SetBanjianEditMode(bool supportsEdit)
    {
        OpenBanjianText.Text = supportsEdit ? "编辑作业" : "打开班笺";
        AutomationProperties.SetName(OpenBanjianButton, supportsEdit ? "编辑作业" : "打开班笺");
        AutomationProperties.SetHelpText(OpenBanjianButton,
            supportsEdit ? "在班笺中录入或修改本场作业" : "在本场自习查看只读班笺");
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
