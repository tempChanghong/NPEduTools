using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NPEduTools.Contracts;

namespace NPEduTools.App;

public partial class RemoteExamHistoryView : UserControl
{
    private readonly ObservableCollection<Row> _rows = [];
    private (string? Binding, string? Scope, Guid? Consent) _owner;

    public RemoteExamHistoryView()
    {
        InitializeComponent();
        HistoryItems.ItemsSource = _rows;
    }

    internal void ShowStatus(RemoteExamStatus? state) =>
        ShowHistory(state is { StorageError: null, Policy.Error: null } ? state.History : null, state?.Policy);

    public void ShowHistory(RemoteExamHistory[]? history) => ShowHistory(history, null);

    private void ShowHistory(RemoteExamHistory[]? history, RemoteExamPolicy? policy)
    {
        var owner = (policy?.Binding, policy?.Scope, policy?.ConsentId);
        if (_owner != owner) _rows.Clear();
        _owner = owner;
        var ids = new HashSet<Guid>();
        if (history is null || history.Length == 0 ||
            history.Any(entry => entry is null || entry.OperationId == Guid.Empty || !ids.Add(entry.OperationId)))
        {
            if (_rows.Count != 0) _rows.Clear();
            EmptyHistory.Text = history is { Length: 0 } ? "暂无记录。" : "暂时无法确认历史记录。";
            EmptyHistory.Visibility = Visibility.Visible;
            return;
        }
        if (_rows.Select(row => row.Entry).SequenceEqual(history)) return;

        var anchor = ReadingPosition(ids);
        EmptyHistory.Visibility = Visibility.Collapsed;
        for (int i = _rows.Count - 1; i >= 0; i--)
            if (!ids.Contains(_rows[i].Entry.OperationId)) _rows.RemoveAt(i);
        for (int i = 0; i < history.Length; i++)
        {
            var entry = history[i];
            var row = _rows.FirstOrDefault(item => item.Entry.OperationId == entry.OperationId);
            if (row is null) _rows.Insert(i, new Row(entry));
            else
            {
                int index = _rows.IndexOf(row);
                if (index != i) _rows.Move(index, i);
                row.Update(entry);
            }
        }

        if (anchor is not { } position) return;
        var (scroll, element, top) = position;
        scroll.UpdateLayout();
        if (!scroll.IsAncestorOf(element)) return;
        double shift = element.TranslatePoint(new Point(), scroll).Y - top;
        if (Math.Abs(shift) > 0.5) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + shift);
    }

    // Follow visible content, never an off-screen selection the teacher already scrolled past.
    private (ScrollViewer Scroll, FrameworkElement Element, double Top)? ReadingPosition(HashSet<Guid> retained)
    {
        if (!IsVisible || _rows.Count == 0) return null;
        DependencyObject? parent = VisualTreeHelper.GetParent(this);
        while (parent is not null and not ScrollViewer) parent = VisualTreeHelper.GetParent(parent);
        if (parent is not ScrollViewer scroll) return null;

        (ScrollViewer, FrameworkElement, double)? expanded = null, clipped = null;
        foreach (var row in _rows)
        {
            if (!retained.Contains(row.Entry.OperationId) ||
                HistoryItems.ItemContainerGenerator.ContainerFromItem(row) is not ContentPresenter { IsLoaded: true } container) continue;
            if (container.IsKeyboardFocusWithin && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused &&
                VisibleTop(focused) is double focusTop) return (scroll, focused, focusTop);
            if (HistoryItems.ItemTemplate.FindName("Disclosure", container) is Expander { IsExpanded: true, Content: TextBox box } &&
                VisibleTop(box) is double boxTop) expanded ??= (scroll, box, boxTop);
            if (VisibleTop(container) is double top && top < 0) clipped ??= (scroll, container, top);
        }
        return expanded ?? clipped;

        double? VisibleTop(FrameworkElement element)
        {
            double top = element.TranslatePoint(new Point(), scroll).Y;
            return top < scroll.ViewportHeight && top + element.ActualHeight > 0 ? top : null;
        }
    }

    private void DetailsChanged(object sender, TextChangedEventArgs e) => ((TextBox)sender).Select(0, 0);

    private sealed class Row(RemoteExamHistory entry) : INotifyPropertyChanged
    {
        public RemoteExamHistory Entry { get; private set; } = entry;
        public RemoteExamHistoryItem Summary { get; private set; } = RemoteExamPresentation.History(entry);
        public string Details => Summary.Details;
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(RemoteExamHistory next)
        {
            if (Entry == next) return;
            Entry = next;
            var previous = Summary;
            Summary = RemoteExamPresentation.History(next);
            if (previous == Summary) return;
            PropertyChanged?.Invoke(this, new(nameof(Summary)));
            // A new timestamp or local pause notice does not change the text being copied.
            if (previous.Details != Details) PropertyChanged?.Invoke(this, new(nameof(Details)));
        }
    }
}
