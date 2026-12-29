using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunAboutVersionChecks()
    {
        Exercise(new AgreementsWindow("NPEduTools.Test.read." + Guid.NewGuid().ToString("N")) { Width = 760, Height = 620 }, agreements =>
        {
            var documents = ((Panel)agreements.FindName("DocumentList")).Children.OfType<Button>().Where(b => b.Tag is string).ToArray();
            Button Current() => documents.Single(b => System.Windows.Automation.AutomationProperties.GetItemStatus(b) == "正在阅读");
            Assert(Equals(Current().Tag, "npedutools-service"), "missing initial document marker");
            Click(agreements, "ReadGplLicense", true);
            Assert(Equals(Current().Tag, "gpl-3.0") && !Button(agreements, "ContinueButton").IsEnabled,
                "viewing the license did not move the marker or counted as consent");
            Snapshot(agreements, "agreement-license.png");
            agreements.Close();
        });
        var about = new AboutPage();
        var window = new Window { Content = about, Width = 980, Height = 660 };
        try
        {
            Exercise(window, owner =>
            {
                string version = typeof(App).Assembly.GetName().Version!.ToString(3);
                string info = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
                var badge = (TextBlock)about.FindName("VersionBadge");
                Assert(badge.Text == "当前版本 " + info.Split('+', 2)[0] &&
                    badge.Text == $"当前版本 27H1Pv2 · Shinji（碇真嗣） · v{version}-p.2",
                    "about page lost the preview version or codename");
                Checks.Add("About badge uses the compiled Shinji preview version without the source hash");
                Assert(!badge.Text.Contains("正式版"), "a local build is labelled as a confirmed public release");
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(owner);
                Checks.Add($"Native WPF DPI {dpi.PixelsPerInchX} with work area {SystemParameters.WorkArea.Size}");
                Snapshot(owner, "about-current-source.png");
                var notice = (TextBlock)about.FindName("FontNotice");
                Assert(notice.IsVisible && notice.Text.Contains("MiSans"), "missing MiSans credit");
                notice.BringIntoView();
                owner.UpdateLayout();
                Snapshot(owner, "about-fonts.png");
                Checks.Add("About identifies MiSans in the application’s license section.");
                owner.Close();
                Checks.Add("A semantic version does not claim public release status");
            });
        }
        finally { window.Close(); }
        RunBrandScaleChecks();
    }
}
