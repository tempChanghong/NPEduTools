using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NPEduTools.App;

internal static partial class Program
{
    private static IEnumerable<GlyphRun> BrandGlyphs(Drawing? drawing)
    {
        if (drawing is GlyphRunDrawing glyph) yield return glyph.GlyphRun;
        if (drawing is DrawingGroup group)
            foreach (var child in group.Children)
                foreach (var run in BrandGlyphs(child)) yield return run;
    }

    private static void RunBrandScaleChecks()
    {
        // Detached WPF roots exercise different rendering DPIs without changing Windows display settings.
        foreach (int percent in new[] { 100, 125, 150, 175, 200 })
        {
            double scale = percent / 100d;
            void Render(FrameworkElement root, string name, int width, int height)
            {
                VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
                var size = new Size(width, height);
                root.Measure(size); root.Arrange(new Rect(size)); root.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(height * scale),
                    96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bitmap.Render(root);
                Assert(VisualTreeHelper.GetDpi(root).DpiScaleX == scale, "incorrect WPF scale");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(_output, $"brand-{name}-{percent}.png"));
                encoder.Save(stream);
            }

            var page = new AboutPage { Background = Brushes.White, UseLayoutRounding = true };
            Render(page, "about", 560, 500);
            var badge = (TextBlock)page.FindName("VersionBadge");
            var copy = FlowElements<Button>(page).Single(b => Equals(b.Content, "复制版本信息"));
            var feedback = FlowElements<Button>(page).Single(b => b.Tag is string link && link.EndsWith("/issues"));
            Assert(RelativeBounds(badge, page).Right <= 560 && RelativeBounds(copy, page).Bottom <= 500 &&
                !RelativeBounds(copy, page).IntersectsWith(RelativeBounds(feedback, page)) &&
                Math.Min(copy.ActualHeight, feedback.ActualHeight) >= 43, "version or feedback actions clipped");
            var settings = PreparationWindow("NPEduTools.Test.brand." + Guid.NewGuid().ToString("N"),
                new(Features: (OnboardingFeatures)255), _ => { });
            try
            {
                var view = (Grid)settings.Content;
                settings.Content = null;
                var holder = new Border { Child = view, Resources = settings.Resources, Background = settings.Background, UseLayoutRounding = true };
                System.Windows.Documents.TextElement.SetFontFamily(holder, settings.FontFamily);
                System.Windows.Documents.TextElement.SetForeground(holder, settings.Foreground);
                Render(holder, "setup", 520, 440);
                var heading = (TextBlock)settings.FindName("SetupHeading");
                var steps = (TextBlock)settings.FindName("ProgressText");
                var next = (Button)settings.FindName("NextButton");
                Assert(!RelativeBounds(heading, holder).IntersectsWith(RelativeBounds(steps, holder)) &&
                    RelativeBounds(next, holder).Bottom <= 440 && next.ActualHeight >= 55 &&
                    ((ScrollViewer)settings.FindName("PageScroll")).ScrollableHeight > 0, "compact onboarding lost navigation");
            }
            finally { settings.Close(); }

            var mixed = new TextBlock { Text = "课堂工具  NPEduTools  2026", FontSize = 22,
                FontFamily = (FontFamily)Application.Current.FindResource("TeacherFont") };
            var digits = new TextBlock { Text = "19:30:00", FontSize = 42, FontWeight = FontWeights.Bold,
                FontFamily = (FontFamily)Application.Current.FindResource("DisplayDigits") };
            var calendar = new DatePicker { SelectedDate = new DateTime(2026, 10, 12), Margin = new Thickness(0, 4, 0, 8) };
            var choice = new ComboBox { ItemsSource = new[] { "课堂模式", "考试模式" }, SelectedIndex = 0 };
            var sample = new Border { Padding = new Thickness(20), Background = Brushes.White, UseLayoutRounding = true,
                Child = new StackPanel { Children = { mixed, digits, calendar, choice } } };
            Render(sample, "controls", 400, 260);
            string Faces(TextBlock block) => string.Join(", ", BrandGlyphs(VisualTreeHelper.GetDrawing(block))
                .Select(g => Path.GetFileName(g.GlyphTypeface.FontUri.LocalPath)).Distinct());
            string fonts = Faces(mixed), clock = Faces(digits);
            Assert(fonts.Contains("Inter", StringComparison.OrdinalIgnoreCase) && fonts.Contains("MiSans", StringComparison.OrdinalIgnoreCase) &&
                clock.Contains("TCloud", StringComparison.OrdinalIgnoreCase), $"font fallback at {percent}%: {fonts} / {clock}");
            Assert(RelativeBounds(choice, sample).Bottom <= 260 && calendar.ActualHeight >= 44 && choice.ActualHeight >= 43,
                "date or choice target clipped");
            Checks.Add($"WPF root {percent}%: compact setup, About actions and inputs. Glyph runs {fonts} / {clock}");
        }
    }
}
