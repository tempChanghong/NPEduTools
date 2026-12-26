using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NPEduTools.App;

public partial class AutoRecordingWindow
{
    // Keep the container and its buttons, but pass an immutable snapshot to each action.
    private sealed class HistoryItem(ExecutionRow row) : INotifyPropertyChanged
    {
        public ExecutionRow Display { get; private set; } = row;
        public Guid? Session => Display.Session;
        public override string ToString() => Display.ToString();
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(ExecutionRow next)
        {
            if (Display == next) return;
            Display = next;
            PropertyChanged?.Invoke(this, new(nameof(Display)));
        }
    }

    private readonly ObservableCollection<HistoryItem> _historyItems = [];

    private HistoryPosition? UpdateHistoryRows(ExecutionRow[] rows, bool polling)
    {
        RealEvents.ItemsSource ??= _historyItems;
        // Ambiguous identities must never inherit another lesson's button press or selection.
        static IEnumerable<Guid?> UniqueSessions(IEnumerable<Guid?> sessions) =>
            sessions.GroupBy(id => id).Where(g => g.Key is { } id && id != Guid.Empty && g.Count() == 1)
                .Select(g => g.Key);
        var retained = UniqueSessions(rows.Select(row => row.Session))
            .Intersect(UniqueSessions(_historyItems.Select(item => item.Session))).ToHashSet();
        var position = polling ? CaptureHistoryPosition(retained) : null;
        for (int i = _historyItems.Count - 1; i >= 0; i--)
            if (!retained.Contains(_historyItems[i].Session)) _historyItems.RemoveAt(i);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var item = retained.Contains(row.Session)
                ? _historyItems.First(candidate => candidate.Session == row.Session) : null;
            if (item is null) _historyItems.Insert(i, new(row));
            else
            {
                int index = _historyItems.IndexOf(item);
                if (index != i) _historyItems.Move(index, i);
                item.Update(row);
            }
        }
        return position;
    }

    private ScrollViewer? HistoryScroll => RealEvents.Template?.FindName("PART_ScrollViewer", RealEvents) as ScrollViewer;

    private sealed record HistoryPosition(ScrollViewer Scroll, HistoryItem Item, ListBoxItem Row, double Top,
        FrameworkElement? Focus = null, double FocusTop = 0);

    private HistoryPosition? CaptureHistoryPosition(HashSet<Guid?> retained)
    {
        // The Host returns at most 20 rows. The list scrolls in DIPs so variable heights are measurable.
        if (!RealEvents.IsVisible || _historyItems.Count == 0 || HistoryScroll is not { } scroll) return null;
        HistoryPosition? selected = null, first = null;
        foreach (var item in _historyItems)
        {
            if (!retained.Contains(item.Session) ||
                RealEvents.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem row ||
                !Visible(row, out double top)) continue;
            if (row.IsKeyboardFocusWithin && Keyboard.FocusedElement is FrameworkElement focus && Visible(focus, out double y))
                return new(scroll, item, row, top, focus, y);
            first ??= new(scroll, item, row, top);
            if (row.IsSelected) selected = new(scroll, item, row, top);
        }
        // At the top, follow new arrivals unless an actual control has focus.
        return scroll.VerticalOffset <= 0.5 ? null : selected ?? first;

        bool Visible(FrameworkElement element, out double y)
        {
            y = element.TranslatePoint(new Point(), scroll).Y;
            return y < scroll.ViewportHeight && y + element.ActualHeight > 0;
        }
    }

    private void RestoreHistoryPosition(HistoryPosition position)
    {
        var (scroll, item, row, top, focus, focusTop) = position;
        if (!_historyItems.Contains(item)) return;
        scroll.UpdateLayout();
        if (!row.IsVisible || !scroll.IsAncestorOf(row)) return;
        double shift = focus is { IsVisible: true } && row.IsAncestorOf(focus)
            ? focus.TranslatePoint(new Point(), scroll).Y - focusTop
            : row.TranslatePoint(new Point(), scroll).Y - top;
        if (Math.Abs(shift) <= 0.5) return;
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + shift);
        if (_historyContact is { } contact) _historyContact = contact with { Offset = contact.Offset + shift };
    }

    // Targeted buttons capture taps before ScrollViewer sees them. Transfer a vertical drag
    // to the list so the button loses capture and cannot click when the finger lifts.
    private sealed record HistoryContact(TouchDevice Finger, double Y, double Offset);
    private HistoryContact? _historyContact;

    private void HistoryGotCapture(object sender, TouchEventArgs e)
    {
        if (e.TouchDevice.Captured is TargetedActionButton && HistoryScroll is { ScrollableHeight: > 0 } scroll)
            _historyContact = new(e.TouchDevice, e.GetTouchPoint(RealEvents).Position.Y, scroll.VerticalOffset);
    }

    private void HistoryTouchMove(object sender, TouchEventArgs e)
    {
        if (_historyContact is not { } contact || contact.Finger != e.TouchDevice || HistoryScroll is not { } scroll) return;
        double delta = contact.Y - e.GetTouchPoint(RealEvents).Position.Y;
        if (contact.Finger.Captured != RealEvents)
        {
            if (Math.Abs(delta) < SystemParameters.MinimumVerticalDragDistance || !RealEvents.CaptureTouch(contact.Finger)) return;
            _historyContact = contact;
        }
        e.Handled = true;
        scroll.ScrollToVerticalOffset(contact.Offset + delta);
    }

    private void HistoryLostCapture(object sender, TouchEventArgs e)
    {
        if (_historyContact?.Finger == e.TouchDevice) _historyContact = null;
    }
}
