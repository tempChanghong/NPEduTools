using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NPEduTools.App;

internal static partial class Program
{
    private static Color InkColor(Brush value) => ((SolidColorBrush)value).Color;

    // Exercise the actual overlay and dynamic resources on an existing visual tree.
    // Override system resource keys in the isolated test process only.
    private static void ContrastCycle(Window window, string name, Action<Color, Color> verify)
    {
        var resources = Application.Current.Resources;
        var palette = new ResourceDictionary();
        resources.MergedDictionaries.Add(palette);
        try
        {
            foreach (bool dark in new[] { true, false })
            {
                var paper = dark ? Colors.Black : Colors.White;
                var ink = dark ? Colors.White : Colors.Black;
                palette[SystemColors.WindowColorKey] = paper;
                palette[SystemColors.WindowTextColorKey] = ink;
                palette[SystemColors.ControlTextColorKey] = ink;
                palette[SystemColors.HighlightColorKey] = dark ? Colors.Yellow : Colors.Navy;
                palette[SystemColors.HighlightTextColorKey] = paper;
                palette[SystemColors.GrayTextColorKey] = dark ? Colors.LightGray : Colors.DimGray;
                App.SetTeacherContrast(resources, true);
                window.UpdateLayout();
                verify(paper, ink);
                Snapshot(window, $"{name}-{(dark ? "dark" : "light")}.png");
            }
        }
        finally
        {
            App.SetTeacherContrast(resources, false);
            resources.MergedDictionaries.Remove(palette);
            window.UpdateLayout();
        }
        Checks.Add($"{name}: dark and light in-process system palettes on the same WPF tree");
    }

    private static void CheckHomeContrast()
    {
        var main = IsolatedMainWindow("NPEduTools.Test.contrast." + Guid.NewGuid().ToString("N"));
        main.MinWidth = 760;
        main.Width = 760;
        main.Height = 780;
        Exercise(main, owner =>
        {
            var expander = Descendants<Expander>(main).Single(e => e.Header as string == "设备准备与课堂辅助");
            expander.IsExpanded = true;
            ShowTouch(main, new(true, false, false, "辅助已开启"));
            owner.UpdateLayout();
            expander.BringIntoView();
            owner.UpdateLayout();
            var cards = Descendants<Border>(expander).Where(b => b.Style == main.FindResource("Surface")).ToArray();
            Assert(cards.Length == 3, $"Expected three home surfaces, got {cards.Length}");
            foreach (int width in new[] { 760, 840 })
            {
                owner.Width = width;
                owner.UpdateLayout();
                var rows = Descendants<WrapPanel>(expander).ToArray();
                Assert(rows.Length == 2, "missing touch or connection actions");
                foreach (var row in rows)
                {
                    var a = (Button)row.Children[0];
                    var b = (Button)row.Children[1];
                    var delta = b.TranslatePoint(new Point(), a);
                    Assert(a.IsVisible && b.IsVisible && (delta.Y >= a.ActualHeight + 5 || delta.X >= a.ActualWidth + 5),
                        $"Home actions overlap at {width}: {delta}");
                }
            }
            ContrastCycle(main, "home-cards", (paper, ink) =>
            {
                foreach (var card in cards)
                    Assert(InkColor(card.Background) == paper && InkColor(card.BorderBrush) == ink &&
                        Descendants<TextBlock>(card).Where(t => t.Parent is StackPanel or Grid).All(t => InkColor(t.Foreground) == ink),
                        "Home status text/line does not match the high-contrast surface");
                ShowTouch(main, new(false, false, false, "后台未连接", "设备不可用"));
                Assert(InkColor(main.TouchStatusDot.Fill) != paper, "Lost unavailable indicator");
                ShowTouch(main, new(true, false, false, "辅助已开启"));
                Assert(InkColor(main.TouchStatusDot.Fill) != paper, "Lost reconnected indicator");
            });
            Assert(cards.All(b => InkColor(b.Background) == Colors.White) &&
                InkColor(main.TouchStatusText.Foreground) == Color.FromRgb(82, 99, 90), "home palette not restored");
            owner.Close();
        });
    }

    private static void CheckFieldContrast()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/NPEduTools.App;component/Resources/ManualStudyControls.xaml", UriKind.Relative)
        });
        var anchor = new Button { Content = "返回" };
        panel.Children.Add(anchor);
        Control[] fields = [new TextBox { Text = "教室" }, new TextBox { Text = "课程", Style = (Style)panel.FindResource("TeacherInput") },
            new PasswordBox { Password = "sample" }, new TextBox { Text = "09", Style = (Style)panel.FindResource("ManualTimeEditor") },
            new DatePicker(), new DatePicker { Style = (Style)panel.FindResource("ManualStudyDate") }];
        foreach (var field in fields) { field.Margin = new Thickness(2); panel.Children.Add(field); }
        var window = new Window { Content = panel, Width = 720, Height = 960 };
        window.SetResourceReference(Control.BackgroundProperty, "TeacherPageBrush");
        Exercise(window, owner =>
        {
            static Border Surface(Control c) => (Border)c.Template.FindName("InputSurface", c);
            foreach (double scale in new[] { 1, 1.5, 2 })
            {
                panel.LayoutTransform = new ScaleTransform(scale, scale);
                foreach (var field in fields)
                {
                    anchor.Focus();
                    owner.UpdateLayout();
                    var surface = Surface(field);
                    Assert(InkColor(surface.BorderBrush) == Color.FromRgb(117, 135, 126), $"{field.GetType()} idle boundary");
                    var host = (FrameworkElement)field.Template.FindName(field is DatePicker ? "PART_TextBox" : "PART_ContentHost", field);
                    Point at = host.TranslatePoint(new Point(), owner);
                    (field is DatePicker ? host : field).Focus();
                    owner.UpdateLayout();
                    Assert(surface.BorderThickness.Left == 2 && host.TranslatePoint(new Point(), owner) == at,
                        $"{field.GetType()} missing or moving focus ring at {scale}");
                }
            }
            anchor.Focus();
            var fieldText = (TextBox)fields[0];
            fieldText.IsReadOnly = true;
            Assert(InkColor(Surface(fieldText).BorderBrush) == InkColor((Brush)owner.FindResource("TeacherControlLineBrush")),
                "Read-only value looks editable");
            fieldText.IsReadOnly = false;
            var binding = fieldText.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding
                { Source = "未填写", Mode = System.Windows.Data.BindingMode.OneWay });
            Validation.MarkInvalid(binding, new ValidationError(new ExceptionValidationRule(), binding));
            Assert(Validation.GetErrorTemplate(fieldText) is null && Surface(fieldText).BorderThickness.Left == 2 &&
                InkColor(Surface(fieldText).BorderBrush) == InkColor((Brush)owner.FindResource("TeacherErrorBrush")),
                "Validation did not override idle boundary");
            fields[1].IsEnabled = false;
            Assert(InkColor(Surface(fields[1]).BorderBrush) == InkColor((Brush)owner.FindResource("TeacherDisabledBrush")), "Disabled input boundary");
            Snapshot(window, "fields-default.png");
            Validation.ClearInvalid(binding);
            ContrastCycle(window, "fields", (_, ink) =>
                Assert(fields.Where(f => f.IsEnabled).All(f => InkColor(Surface(f).BorderBrush) == ink), "system input boundary"));
            owner.Close();
        });
        Checks.Add("Six field styles: idle boundaries and unchanged content origins on keyboard focus at 100/150/200% layout scale");
    }
}
