using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace NPEduTools.App;

public partial class MainWindow
{
    // Local to the current selection. Never retain text, a visual or a TextPointer while offline.
    private readonly record struct ReadingPosition(int Block, double Fraction, double Top,
        int? Character = null, bool AtEnd = false);

    private ReadingPosition? _notificationPosition;
    private double? _restoringReaderOffset;

    private void ClearNotificationPosition()
    {
        _notificationPosition = null;
        _restoringReaderOffset = null;
    }

    private void NotificationReaderScrolled(object sender, ScrollChangedEventArgs e)
    {
        var scroll = NotificationReaderScroll;
        NotificationText.UpdateProgress(scroll, NotificationProgress, _notificationReaderNotice is not null);
        if (_notificationReaderNotice is null || !scroll.IsVisible || scroll.ViewportHeight <= 0) return;

        // ScrollChanged runs after arrangement. A reflow may also clamp VerticalOffset;
        // only a separate scroll should replace the last stable reading position.
        if (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0 || e.ExtentHeightChange != 0)
        {
            RestoreNotificationPosition();
            return;
        }
        var expected = _restoringReaderOffset;
        _restoringReaderOffset = null;
        if (e.VerticalChange == 0) return;
        if (expected is double y && Math.Abs(scroll.VerticalOffset - y) < 1) return;
        _notificationPosition = CaptureReadingPosition();
    }

    private ReadingPosition? CaptureReadingPosition()
    {
        var scroll = NotificationReaderScroll;
        if (scroll.VerticalOffset <= .5) return null;
        if (scroll.ScrollableHeight - scroll.VerticalOffset <= 1) return new(0, 0, 0, AtEnd: true);
        for (int i = 0; i < NotificationReaderBody.Children.Count; i++)
        {
            var block = (TextBlock)NotificationReaderBody.Children[i];
            // Measure from the content viewport, excluding the ScrollViewer's padded frame.
            double top = block.TranslatePoint(new Point(), NotificationReaderArticle).Y - scroll.VerticalOffset;
            if (block.ActualHeight <= 0 || top + block.ActualHeight <= 0) continue;
            if (top >= 0) return new(i, 0, top);
            double fraction = -top / block.ActualHeight;
            // The last visual can contain many lines after NotificationText's 128-line split.
            // A character offset also handles uneven wrapping in a single very long paragraph.
            if (block.ActualHeight > scroll.ViewportHeight && block.IsMeasureValid && block.IsArrangeValid &&
                block.GetPositionFromPoint(new Point(0, -top + block.FontSize / 2), true) is { } point)
            {
                var rect = point.GetCharacterRect(LogicalDirection.Forward);
                if (!rect.IsEmpty) return new(i, fraction, top + rect.Top, block.ContentStart.GetOffsetToPosition(point));
            }
            return new(i, fraction, 0);
        }
        return null;
    }

    private void RestoreNotificationPosition()
    {
        if (_notificationPosition is not { } position || _notificationReaderNotice is null) return;
        var scroll = NotificationReaderScroll;
        double offset = scroll.ScrollableHeight;
        if (!position.AtEnd)
        {
            if (position.Block >= NotificationReaderBody.Children.Count) return;
            var block = (TextBlock)NotificationReaderBody.Children[position.Block];
            double within = position.Fraction * block.ActualHeight;
            if (position.Character is int index && block.IsMeasureValid && block.IsArrangeValid &&
                block.ContentStart.GetPositionAtOffset(index)?.GetCharacterRect(LogicalDirection.Forward) is { IsEmpty: false } rect)
                within = rect.Top - position.Top;
            else if (position.Fraction == 0) within = -position.Top;
            offset = Math.Clamp(block.TranslatePoint(new Point(), NotificationReaderArticle).Y + within,
                0, scroll.ScrollableHeight);
        }
        _restoringReaderOffset = null;
        if (Math.Abs(offset - scroll.VerticalOffset) <= .5) return;
        _restoringReaderOffset = offset;
        scroll.ScrollToVerticalOffset(offset);
    }
}
