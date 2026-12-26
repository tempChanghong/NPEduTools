using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using NPEduTools.App;

internal static partial class Program
{
    private static void RunSetupWorkspaceChecks()
    {
        string pipe = "NPEduTools.Test.setup-workspace." + Guid.NewGuid().ToString("N");
        string path = OnboardingStore.PathFor(pipe);
        var main = IsolatedMainWindow(pipe);
        var setup = (ContentControl)main.FindName("OnboardingHost");
        var reader = (ContentControl)main.FindName("AgreementReaderHost");
        var resume = Button(main, "ResumeOnboarding");
        try
        {
            WorkspaceCall(main, "InitializeOnboarding");
            WorkspaceCall(main, "StartOnboarding", true);
            Assert(!main.IsVisible && setup.Content is null, "login opened the initial setup");
            WorkspaceCall(main, "StartOnboarding", false);
            SizeFixtureWindow(main, new Size(840, 600));
            nint hwnd = new WindowInteropHelper(main).Handle;
            void Embedded(ContentControl host)
            {
                main.UpdateLayout();
                var panel = (WorkspacePanel)host.Content;
                Assert(host.IsVisible && hwnd != 0 && new WindowInteropHelper(main).Handle == hwnd &&
                    new WindowInteropHelper(panel.Controller).Handle == 0 && Window.GetWindow(panel) == main &&
                    !Application.Current.Windows.OfType<Window>().Any(w => w != main && w.IsVisible),
                    "setup or the read-only agreement opened a separate native window");
            }
            void Open(string id)
            {
                main.UpdateLayout();
                Button(main, id, true).BringIntoView();
                main.UpdateLayout();
                Click(main, id, true);
                main.UpdateLayout();
            }
            Embedded(setup);
            var wizard = WorkspaceField<OnboardingWindow>(main, "_onboardingWindow");
            var choice = Check(wizard, "UseRecording");
            choice.IsChecked = true;
            Assert(((ItemsControl)wizard.FindName("StepList")).Items.Count == 4, "embedded selection did not refresh preparation stages");
            Reachable(main, Button(wizard, "NextButton"));
            Snapshot(main, "setup-purpose-840-600.png");
            Open("OobeAgreements");
            Embedded(reader);
            var agreements = WorkspaceField<AgreementsWindow>(main, "_agreementReader");
            Assert(!Button(agreements, "ContinueButton").IsVisible && !Check(agreements, "AcceptApp").IsEnabled &&
                !setup.IsVisible, "read-only agreement offered a consent action or covered an active page");
            foreach (string id in new[] { "ReadNpepService", "ReadNpepPrivacy", "ReadGplLicense" }) Open(id);
            Assert(((TextBlock)agreements.FindName("DocumentVersion")).Text.Contains("GPL") &&
                !File.Exists(AgreementAcceptanceStore.PathFor(pipe)), "reading the license changed confirmation data or selected the wrong document");
            Snapshot(main, "setup-license-840-600.png");
            Open("AgreementBack");
            Embedded(setup);
            Assert(choice.IsChecked == true && !reader.IsVisible && !resume.IsVisible, "reading agreements reset the selected purposes");
            choice.IsChecked = false;
            Open("OobeNext");
            Open("OobePreferences");
            Assert(resume.IsVisible && !setup.IsVisible && ((FrameworkElement)main.FindName("GeneralSettingsPanel")).IsVisible,
                "preferences did not keep a return path to setup");
            Reachable(main, resume);
            CheckCaptionHitTargets(main, hwnd);
            Assert(CaptionHitAt(hwnd, resume.PointToScreen(new(resume.ActualWidth / 2, resume.ActualHeight / 2))) == 1,
                "native drag handling blocks the setup return button");
            Snapshot(main, "setup-return-840-600.png");
            Open("ResumeOnboarding");
            Embedded(setup);
            Assert(((FrameworkElement)wizard.FindName("PreferencesPage")).IsVisible, "return restarted setup");
            Open("OobeLater");
            Assert(!setup.IsVisible && setup.Content is null && !resume.IsVisible &&
                new OnboardingStore(path).Read() is { Deferred: true, Step: "preferences" }, "later did not persist and release the setup page");
            Click(main, "SettingsNav");
            Open("OpenOnboarding");
            Embedded(setup);
            Open("OobeNext");
            Open("OobeNext");
            Assert(!setup.IsVisible && !resume.IsVisible && new OnboardingStore(path).Read() is { Completed: true },
                "completion did not release the embedded wizard");
            Click(main, "AboutNav");
            Open("AboutAgreements");
            Embedded(reader);
            Open("AgreementBack");
            Assert(((FrameworkElement)main.FindName("AboutPageView")).IsVisible && !reader.IsVisible, "reader did not return to About");
            WorkspaceCall(main, "ShowWorkspaceCalibration");
            var calibration = (ContentControl)main.FindName("WorkspaceCalibrationHost");
            var original = calibration.Content;
            WorkspaceCall(main, "ShowOnboarding");
            Open("OobeAgreements");
            Open("AgreementBack");
            Open("OobeLater");
            Assert(calibration.IsVisible && original is WorkspacePanel && ReferenceEquals(calibration.Content, original),
                "reading agreements from setup discarded the original calibration panel");
            Click(main, "SettingsNav");
            Open("OpenOnboarding");
            Embedded(setup);
            Check(WorkspaceField<OnboardingWindow>(main, "_onboardingWindow"), "UseRecording").IsChecked = true;
            main.Close();
            Assert(new OnboardingStore(path).Read() is { Deferred: true } saved && saved.Features.HasFlag(OnboardingFeatures.Recording),
                "closing the main window lost the unfinished setup choices");
            Checks.Add("One main HWND for setup, agreements and settings. Reading keeps selections, later resumes the saved step, completion returns home and About retains its own reader return.");
        }
        finally
        {
            main.Close();
            File.Delete(path);
        }
    }
}
