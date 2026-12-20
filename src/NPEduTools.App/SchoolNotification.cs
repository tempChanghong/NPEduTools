using System.Windows;
using System.Windows.Controls;

namespace NPEduTools.App;

public enum SchoolNotificationPriority { Minor, Normal, Important, Urgent }

// Presentation data only. Authorization and delivery receipts belong to the Host.
public sealed record SchoolNotification(string Title, string Body, string Source,
    DateTimeOffset PublishedAt, SchoolNotificationPriority Priority, bool IsPreview = false)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Priority) || string.IsNullOrWhiteSpace(Title) || Title.Length > 160 ||
            string.IsNullOrWhiteSpace(Body) || Body.Length > 8000 ||
            string.IsNullOrWhiteSpace(Source) || Source.Length > 120)
            throw new ArgumentException("通知内容不完整或超出显示长度限制。");
    }

    public static SchoolNotification Preview(SchoolNotificationPriority priority) => new(
        "学校通知样式预览",
        "这是一条示例通知，无需行动。",
        "NPEduTools · 本地预览", DateTimeOffset.Now, priority, true);
}

public sealed record SchoolNotificationStyle(string Label, string Background)
{
    public static SchoolNotificationStyle For(SchoolNotificationPriority priority) => priority switch
    {
        SchoolNotificationPriority.Minor => new("次要通知", "#087F5B"),
        SchoolNotificationPriority.Normal => new("普通通知", "#2157B8"),
        // Deep yellow preserves white text contrast, including the smaller labels.
        SchoolNotificationPriority.Important => new("重要通知", "#947000"),
        SchoolNotificationPriority.Urgent => new("紧急通知", "#C52B36"),
        _ => throw new ArgumentOutOfRangeException(nameof(priority))
    };
}

/// <summary>Shared plain-text rendering for verified messages and classroom projection.</summary>
public sealed class NotificationText : StackPanel
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(NotificationText), new PropertyMetadata("", OnTextChanged));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private static void OnTextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var body = (NotificationText)sender;
        body.Children.Clear();
        if (args.NewValue is not string { Length: > 0 } text) return;

        // Keep blank lines and literal markup. Bound the number of visuals for newline-heavy messages.
        var lines = text.ReplaceLineEndings("\n").Split('\n', 129);
        for (int i = 0; i < lines.Length; i++)
        {
            body.Children.Add(new TextBlock
            {
                Text = lines[i], TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, i > 0 && lines[i].Length > 0 && lines[i - 1].Length > 0 ? 8 : 0, 0, 0)
            });
        }
    }

    // Scroll position only. It does not grant a delivery or dismissal receipt.
    internal static void UpdateProgress(ScrollViewer scroll, TextBlock label, bool available)
    {
        bool show = available && scroll.ViewportHeight > 0 && scroll.ScrollableHeight > 1;
        label.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        int percent = !show ? 0 : scroll.ScrollableHeight - scroll.VerticalOffset <= .5 ? 100 :
            (int)Math.Floor(100 * scroll.VerticalOffset / scroll.ScrollableHeight);
        label.Text = show ? $"阅读进度  {percent}%" : "";
    }
}
