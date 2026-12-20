using System.Windows;
using System.Windows.Controls;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class RemoteExamHistoryView : UserControl
{
    private RemoteExamHistory[]? _displayed;

    public RemoteExamHistoryView() => InitializeComponent();

    public void ShowHistory(RemoteExamHistory[]? history)
    {
        // A status poll must not close a teacher's expanded details or reset a text selection.
        if (_displayed is not null && history is not null && _displayed.SequenceEqual(history)) return;
        _displayed = history?.ToArray();
        var items = history?.Select(RemoteExamPresentation.History).ToArray() ?? [];
        HistoryItems.ItemsSource = items;
        EmptyHistory.Text = history is null ? "后台状态未读取，暂时无法确认历史记录。" : "暂无记录。";
        EmptyHistory.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
