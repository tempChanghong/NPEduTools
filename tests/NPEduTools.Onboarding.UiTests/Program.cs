using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static readonly List<string> Checks = [];
    private static string _output = "";
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--banjian-exit-fixture", var fixtureState])
        {
            if (fixtureState == "early") return 1;
            Console.In.ReadToEnd();
            if (fixtureState == "timeout") Thread.Sleep(15000);
            if (fixtureState == "write-failed") return 0; // older clients close even when flushing fails
            if (fixtureState == "normal") Console.WriteLine("fixture flushed");
            return 0;
        }
        if (args is ["--quick-touch-injector"]) return RunTouchInjector();
        if (args is ["--quick-powerpoint-probe-worker", var receipt]) return RunQuickPowerPointProbe(receipt);
        if (args is ["--quick-direct-handle-focus-fixture"]) return RunQuickDirectHandleFocusFixture();
        if (args is [_, "--study-banjian"] or [_, "--study-banjian-lease"] or [_, "--study-banjian-policy"] or [_, "--study-banjian-policy", _]
            or [_, "--study-banjian-live", _, _])
        {
            _output = Path.GetFullPath(args[0]);
            Directory.CreateDirectory(_output);
            LoadUiResources();
            try
            {
                StudyBanjianLiveRun? live = args.Length == 4 ? StudyBanjianLiveRun.Load(args[2], args[3]) : null;
                RunStudyBanjianAcceptance(args[1] is "--study-banjian-policy" or "--study-banjian-lease",
                    args.Length == 3 ? args[2] : null, live, args[1] == "--study-banjian-lease");
                WriteResult("PASSED", null); return 0;
            }
            catch (Exception error) { WriteResult("FAILED", error.ToString()); return 1; }
        }
        if (args is [var photoOutput, "--live-school-study-photo", var photoFixture])
        {
            _output = Path.GetFullPath(photoOutput);
            Directory.CreateDirectory(_output);
            try { RunSchoolStudyPhotoAcceptance(photoFixture).GetAwaiter().GetResult(); WriteResult("PASSED", null); return 0; }
            catch (Exception error) { WriteResult("FAILED", error.ToString()); return 1; }
        }
        if (args is [var focusedOutput, "--managed-login-startup" or "--managed-login-copy" or "--study-photo-storage-status" or "--secrandom-page-receipt" or "--recording-bitrate-settings" or "--study-preemption" or "--banjian-exit"])
        {
            _output = Path.GetFullPath(focusedOutput);
            Directory.CreateDirectory(_output);
            LoadUiResources();
            try
            {
                if (args[1] == "--managed-login-startup") RunManagedLoginTaskChecks();
                else if (args[1] == "--managed-login-copy") RunManagedLoginCopyChecks();
                else if (args[1] == "--study-photo-storage-status") RunStudyPhotoStorageStatusChecks();
                else if (args[1] == "--recording-bitrate-settings") RunRecordingBitrateSettingsChecks();
                else if (args[1] == "--banjian-exit") RunBanjianExitChecks();
                else if (args[1] == "--study-preemption") RunStudyPreemptionChecks();
                else RunSecRandomPageReceiptChecks();
                WriteResult("PASSED", null); return 0;
            }
            catch (Exception error) { WriteResult("FAILED", error.ToString()); return 1; }
        }
        bool aboutVersionOnly = args.Length == 2 && args[1] == "--about-version";
        bool quickBoundariesOnly = args.Length == 2 && args[1] is "--quick-boundaries" or "--quick-direct-handle" or "--quick-mixed-input" or
            "--quick-powerpoint-native-touch" or "--quick-powerpoint-touch-assist" or "--quick-slideshow" or "--secrandom-sidebar-receipt" or "--quick-classroom-tools" or
            "--quick-recording-controls" or "--quick-recording-state" or "--quick-layout-side" or "--quick-sidebar-visibility" or "--quick-rail-center";
        bool quickWorkspaceOnly = args.Length == 2 && args[1] is "--quick-workspace" or "--quick-workspace-layout" or "--quick-motion";
        bool homeWorkspaceOnly = args.Length == 2 && args[1] == "--home-workspace";
        bool connectionWorkspaceOnly = args.Length == 2 && args[1] == "--connection-workspace";
        bool recordingWorkspaceOnly = args.Length == 2 && args[1] == "--recording-workspace";
        bool workspaceRacesOnly = args.Length == 2 && args[1] == "--study-workspace-races";
        bool workspaceOnly = args.Length == 2 && args[1] is "--exit-workspace" or "--management-workspace" or "--study-workspace" or "--study-seating-workspace" or
            "--manual-reference-workspace" or "--quick-calibration-workspace" or "--usb-calibration-workspace" or
            "--study-device-workspace" or "--workspace-sidebar";
        bool manualStudyOnly = args.Length == 2 && args[1] == "--manual-study";
        bool examOnly = args.Length == 2 && args[1] == "--remote-exam";
        bool connectionOnly = args.Length == 2 && args[1] == "--school-connection";
        bool noiseOnly = args.Length == 2 && args[1] == "--noise-status";
        bool recordingOnly = args.Length == 2 && args[1] == "--automatic-recording";
        bool manualOnly = args.Length == 2 && args[1] is "--manual-recording" or "--manual-recording-start-policy";
        bool secRandomOnly = args.Length == 2 && args[1] == "--secrandom-status";
        bool examAwareOnly = args.Length == 2 && args[1] is "--examaware-status" or "--examaware-plan-recovery";
        bool classroomOnly = args.Length == 2 && args[1] is "--classroom-status" or "--classroom-hot-switch" or "--classroom-workspace";
        bool studyMemoryOnly = args.Length == 2 && args[1] == "--study-display-memory";
        bool studySoakOnly = args.Length == 2 && args[1] is "--study-display-soak" or "--study-display-soak-probe";
        bool studyReportOnly = args.Length == 2 && args[1] == "--study-report";
        bool studyExitOnly = args.Length == 2 && args[1] is "--study-exit" or "--scheduled-stop";
        bool schoolStudySeating = args.Length == 3 && args[1] == "--live-school-study-seating";
        bool studyDisplayOnly = args.Length == 2 && args[1] == "--study-display";
        bool studyReliabilityOnly = args.Length == 2 && args[1] == "--study-reliability";
        bool studyDevicesOnly = args.Length == 2 && args[1] == "--study-devices";
        bool calibrationOnly = args.Length == 2 && args[1] == "--noise-calibration";
        bool meterOnly = args.Length == 2 && args[1] is "--sound-meter-beta" or "--usb-reference";
        bool usbReferenceOnly = args.Length == 2 && args[1] == "--usb-reference";
        bool readingLayoutOnly = args.Length == 2 && args[1] == "--homework-reading-layout";
        bool inputsOnly = args.Length == 2 && args[1] is "--input-controls" or "--desktop-density" or "--desktop-window-bounds" or "--classisland-clock";
        bool scheduledDisplayOnly = args.Length == 2 && args[1] == "--scheduled-display";
        bool preparationOnly = args.Length == 2 && args[1] == "--onboarding-preparation";
        bool touchOnly = args.Length == 2 && args[1] == "--touch-status";
        bool adminOnly = args.Length == 2 && args[1] == "--admin-status";
        bool launchConfigOnly = args.Length == 2 && args[1] == "--launch-configuration";
        bool launchOnly = args.Length == 2 && args[1] == "--classisland-launch";
        bool planSaveOnly = args.Length == 2 && args[1] == "--recording-plan-save";
        bool automaticRecoveryOnly = args.Length == 2 && args[1] == "--automatic-recovery";
        bool automaticRecordingNoticeOnly = args.Length == 2 && args[1] == "--automatic-recording-notice";
        bool recordingHistoryDiagnosticsOnly = args.Length == 2 && args[1] == "--recording-history-diagnostics";
        bool inboxOnly = args.Length == 2 && args[1] is "--notification-inbox" or "--notification-workspace";
        bool shortcutsOnly = args.Length == 2 && args[1] is "--shortcut-recovery" or "--quick-shortcuts";
        bool desktopRailRepairOnly = args.Length == 2 && args[1] is "--quick-avoidance-feedback" or "--quick-shape-save" or "--quick-shape-save-window" or "--shortcut-concurrency";
        if (args.Length != 1 && !desktopRailRepairOnly && !schoolStudySeating && !aboutVersionOnly && !quickBoundariesOnly && !quickWorkspaceOnly && !connectionWorkspaceOnly && !homeWorkspaceOnly && !recordingWorkspaceOnly && !workspaceRacesOnly && !workspaceOnly && !manualStudyOnly && !readingLayoutOnly && !inputsOnly && !studyReportOnly && !studyExitOnly && !meterOnly && !calibrationOnly && !examOnly && !connectionOnly && !noiseOnly && !recordingOnly && !manualOnly && !secRandomOnly && !examAwareOnly && !classroomOnly && !scheduledDisplayOnly && !studyDisplayOnly && !studyReliabilityOnly && !studyDevicesOnly && !studyMemoryOnly && !studySoakOnly && !preparationOnly && !touchOnly && !adminOnly && !launchConfigOnly && !launchOnly && !planSaveOnly && !automaticRecoveryOnly && !automaticRecordingNoticeOnly && !recordingHistoryDiagnosticsOnly && !inboxOnly && !shortcutsOnly) throw new ArgumentException("Usage: UiTests <output-directory> [--about-version|--quick-boundaries|--quick-direct-handle|--quick-slideshow|--quick-sidebar-visibility|--quick-workspace|--quick-workspace-layout|--connection-workspace|--home-workspace|--recording-workspace|--exit-workspace|--management-workspace|--study-workspace|--study-exit|--scheduled-stop|--sound-meter-beta|--noise-calibration|--remote-exam|--school-connection|--noise-status|--automatic-recording|--manual-recording|--secrandom-status|--examaware-status|--examaware-plan-recovery|--classroom-status|--classroom-workspace|--classroom-hot-switch|--scheduled-display|--study-display|--homework-reading-layout|--study-reliability|--study-devices|--study-display-memory|--study-display-soak|--study-display-soak-probe|--onboarding-preparation|--touch-status|--admin-status|--launch-configuration|--classisland-launch|--recording-plan-save|--automatic-recovery|--automatic-recording-notice|--recording-history-diagnostics|--notification-inbox|--notification-workspace|--shortcut-recovery|--quick-avoidance-feedback|--quick-shape-save|--quick-shape-save-window|--shortcut-concurrency]");
        _output = Path.GetFullPath(args[0]); Directory.CreateDirectory(_output);
        var application = LoadUiResources();
        string pipe = "NPEduTools.Test.legal-ui." + Guid.NewGuid().ToString("N");
        string path = AgreementAcceptanceStore.PathFor(pipe);
        try
        {
            if (desktopRailRepairOnly)
            {
                if (args[1] == "--quick-avoidance-feedback") RunQuickAvoidanceFeedbackChecks();
                else if (args[1] == "--shortcut-concurrency") RunShortcutConcurrencyChecks();
                else RunQuickShapeSaveChecks(visible: args[1] == "--quick-shape-save-window");
                WriteResult("PASSED", null); return 0;
            }
            if (shortcutsOnly && args[1] == "--quick-shortcuts")
            { RunQuickShortcutChecks(); WriteResult("PASSED", null); return 0; }
            if (schoolStudySeating) { RunSchoolStudySeatingAcceptance(args[2]); WriteResult("PASSED", null); return 0; }
            if (studyReliabilityOnly) { RunStudyReliabilityChecks(); WriteResult("PASSED", null); return 0; }
            if (aboutVersionOnly) { RunAboutVersionChecks(); WriteResult("PASSED", null); return 0; }
            if (quickBoundariesOnly)
            {
                if (args[1] == "--quick-boundaries") RunQuickBoundaryChecks();
                else if (args[1] == "--quick-direct-handle") RunQuickDirectHandleChecks();
                else if (args[1] == "--quick-recording-state") RunQuickRecordingControlChecks(0);
                else RunQuickSlideShowChecks(drawReceipt: args[1] == "--secrandom-sidebar-receipt",
                    classroomTools: args[1] == "--quick-classroom-tools", recordingControls: args[1] == "--quick-recording-controls",
                    layoutSide: args[1] == "--quick-layout-side", sidebarVisibility: args[1] == "--quick-sidebar-visibility",
                    nativeTouch: args[1] == "--quick-powerpoint-native-touch", touchAssist: args[1] == "--quick-powerpoint-touch-assist",
                    railCenter: args[1] == "--quick-rail-center", mixedInput: args[1] == "--quick-mixed-input");
                WriteResult("PASSED", null); return 0;
            }
            if (quickWorkspaceOnly)
            {
                if (args[1] == "--quick-motion") RunQuickMotionChecks();
                else
                {
                    if (args[1] == "--quick-workspace") RunQuickPointerChecks();
                    RunQuickWorkspaceLayoutChecks();
                }
                WriteResult("PASSED", null); return 0;
            }
            if (connectionWorkspaceOnly) { RunConnectionWorkspaceChecks(); WriteResult("PASSED", null); return 0; }
            if (homeWorkspaceOnly) { RunHomeWorkspaceChecks(); WriteResult("PASSED", null); return 0; }
            if (recordingWorkspaceOnly) { RunRecordingWorkspaceChecks(); WriteResult("PASSED", null); return 0; }
            if (workspaceRacesOnly) { RunWorkspaceRaceChecks(); WriteResult("PASSED", null); return 0; }
            if (workspaceOnly)
            {
                if (args[1] == "--exit-workspace") RunExitWorkspaceChecks();
                else if (args[1] == "--management-workspace") RunManagementWorkspaceChecks();
                else if (args[1] == "--workspace-sidebar") RunWorkspaceSidebarChecks();
                else if (args[1] == "--manual-reference-workspace") RunManualReferenceWorkspaceChecks();
                else if (args[1] == "--quick-calibration-workspace") RunQuickCalibrationWorkspaceChecks();
                else if (args[1] == "--usb-calibration-workspace") RunUsbCalibrationWorkspaceChecks();
                else if (args[1] == "--study-device-workspace") RunStudyDeviceWorkspaceChecks();
                else if (args[1] == "--study-seating-workspace") { RunSeatingLifecycleChecks(); RunStudySeatingWorkspaceChecks(); }
                else RunStudyWorkspaceChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (manualStudyOnly) { RunManualStudyChecks(); WriteResult("PASSED", null); return 0; }
            if (readingLayoutOnly) { RunHomeworkReadingLayoutChecks(); WriteResult("PASSED", null); return 0; }
            if (inputsOnly) { if (args[1] == "--classisland-clock") RunClassIslandClockChecks(); else if (args[1] == "--desktop-window-bounds") RunDesktopWindowBoundsChecks(); else if (args[1] == "--desktop-density") RunDesktopDensityChecks(); else RunInputControlChecks(); WriteResult("PASSED", null); return 0; }
            if (studyReportOnly) { RunStudyReportChecks(); WriteResult("PASSED", null); return 0; }
            if (studyExitOnly)
            {
                if (args[1] == "--scheduled-stop") RunScheduledStopSafetyChecks();
                else RunStudyExitChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (usbReferenceOnly) { RunUsbReferenceChecks(); WriteResult("PASSED", null); return 0; }
            if (meterOnly) { RunSoundMeterChecks(); WriteResult("PASSED", null); return 0; }
            if (calibrationOnly)
            { RunNoiseCalibrationChecks(); WriteResult("PASSED", null); return 0; }
            if (studySoakOnly)
            {
                RunStudySoakChecks(args[1] == "--study-display-soak-probe"); WriteResult("PASSED", null); return 0;
            }
            if (studyMemoryOnly)
            {
                RunStudyMemoryChecks(); WriteResult("PASSED", null); return 0;
            }
            if (studyDisplayOnly)
            {
                RunStudyDisplayChecks(); WriteResult("PASSED", null); return 0;
            }
            if (studyDevicesOnly)
            {
                RunStudyDeviceChecks(); WriteResult("PASSED", null); return 0;
            }
            if (shortcutsOnly)
            {
                RunShortcutRecoveryChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (inboxOnly)
            {
                if (args[1] == "--notification-workspace") RunNotificationWorkspaceChecks();
                else RunNotificationInboxChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (recordingHistoryDiagnosticsOnly)
            {
                RunRecordingHistoryDiagnosticsChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (automaticRecordingNoticeOnly)
            {
                RunAutomaticRecordingNoticeChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (automaticRecoveryOnly)
            {
                RunAutomaticRecoveryChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (planSaveOnly)
            {
                RunRecordingPlanSaveChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (examOnly)
            {
                RunRemoteExamChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (connectionOnly)
            {
                RunSchoolConnectionChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (noiseOnly)
            {
                RunNoiseStatusChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (recordingOnly)
            {
                RunAutomaticRecordingChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (manualOnly)
            {
                if (args[1] == "--manual-recording-start-policy") { RunManualRecordingStartPolicyChecks(); WriteResult("PASSED", null); return 0; }
                RunManualRecordingChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (secRandomOnly)
            {
                RunSecRandomStatusChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (examAwareOnly)
            {
                RunExamAwareStatusChecks(plansOnly: args[1] == "--examaware-plan-recovery");
                WriteResult("PASSED", null); return 0;
            }
            if (classroomOnly)
            {
                if (args[1] == "--classroom-hot-switch") RunClassroomHotSwitchCheck();
                else RunClassroomStatusChecks(workspaceOnly: args[1] == "--classroom-workspace");
                WriteResult("PASSED", null); return 0;
            }
            if (scheduledDisplayOnly)
            {
                RunScheduledDisplayChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (preparationOnly)
            {
                RunOnboardingPreparationChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (touchOnly)
            {
                RunTouchStatusChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (adminOnly)
            {
                RunAdminStatusChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (launchConfigOnly)
            {
                RunLaunchConfigurationChecks();
                WriteResult("PASSED", null); return 0;
            }
            if (launchOnly)
            {
                RunClassIslandLaunchChecks();
                WriteResult("PASSED", null); return 0;
            }
            RunShortcutRecoveryChecks();
            Exercise(new AgreementsWindow(pipe), window =>
            {
                Assert(!Check(window, "AcceptApp").IsChecked.GetValueOrDefault(), "first consent preselected");
                Assert(!Button(window, "ContinueButton").IsEnabled, "empty consent allowed");
                foreach (string document in new[] { "ReadAppAgreement", "ReadNpepService", "ReadNpepPrivacy" })
                {
                    Click(window, document, true);
                    string label = ((TextBlock)window.FindName("DocumentVersion")).Text;
                    Assert(label.Contains("协议版本 " + AgreementDefinition.Version) &&
                        label.Contains(DateOnly.ParseExact(AgreementDefinition.EffectiveDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                            .ToString("yyyy年M月d日", System.Globalization.CultureInfo.InvariantCulture)),
                        "agreement viewer metadata differs from the accepted version/date: " + document);
                }
                Click(window, "ReadNpepPrivacy", true);
                var viewer = (FlowDocumentScrollViewer)window.FindName("DocumentViewer");
                Assert(new TextRange(viewer.Document.ContentStart, viewer.Document.ContentEnd).Text.Contains("原音频"), "privacy missing");
                Assert(viewer.Document.Blocks.OfType<Table>().Any(), "privacy tables missing");
                Click(window, "ReadGplLicense", true);
                Assert(new TextRange(viewer.Document.ContentStart, viewer.Document.ContentEnd).Text.Contains("GNU GENERAL PUBLIC LICENSE"), "GPL missing");
                Check(window, "AcceptApp").IsChecked = true; Check(window, "AcceptService").IsChecked = true;
                Assert(!Button(window, "ContinueButton").IsEnabled, "two consents allowed");
                Check(window, "AcceptPrivacy").IsChecked = true;
                Assert(Button(window, "ContinueButton").IsEnabled, "three confirmations blocked");
                Check(window, "AcceptPrivacy").IsChecked = false;
                Assert(!Button(window, "ContinueButton").IsEnabled, "unchecking did not block");
                Snapshot(window, "agreements.png"); window.Close();
            });
            Assert(!File.Exists(path), "closing saved implicit consent"); Checks.Add("Fresh/partial/unchecked/closed consent blocks; three separate checkboxes; offline privacy tables and GPL");
            Exercise(new AgreementsWindow(pipe) { Width = 760, Height = 620 }, window =>
            {
                Click(window, "ReadNpepPrivacy", true); Snapshot(window, "agreements-minimum.png");
                Assert(Button(window, "ContinueButton").ActualHeight > 0, "minimum layout loses confirmation"); window.Close();
            });

            Exercise(new AgreementsWindow(pipe), window =>
            {
                Check(window, "AcceptApp").IsChecked = Check(window, "AcceptService").IsChecked = Check(window, "AcceptPrivacy").IsChecked = true;
                Click(window, "ContinueButton");
            });
            Assert(new AgreementAcceptanceStore(path).Read()!.IsCurrent(AgreementCatalog.Load()), "consent not persisted");
            Exercise(new AgreementsWindow(pipe, false), window =>
            {
                Assert(Check(window, "AcceptApp").IsChecked == true && !Check(window, "AcceptApp").IsEnabled, "saved evidence not read-only");
                Assert(Button(window, "ContinueButton").Visibility == Visibility.Collapsed, "read-only window rewrites evidence");
                window.Close();
            });
            Checks.Add("Explicit confirmation persists and read-only viewer displays saved consent without rewriting");

            File.WriteAllText(path, "{\"SchemaVersion\":1,\"Agreements\":[]}");
            Exercise(new AgreementsWindow(pipe), window =>
            {
                using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Check(window, "AcceptApp").IsChecked = Check(window, "AcceptService").IsChecked = Check(window, "AcceptPrivacy").IsChecked = true;
                Click(window, "ContinueButton");
                Assert(((TextBlock)window.FindName("ErrorText")).Text.Contains("未保存"), "write failure was accepted");
                Assert(window.DialogResult != true, "write failure closed successfully"); window.Close();
            });
            Checks.Add("Write failure leaves the required dialog open with no acceptance");

            int opened = 0;
            var state = new OnboardingState(Features: OnboardingFeatures.SecRandom);
            var actionsType = typeof(OnboardingWindow).Assembly.GetType("NPEduTools.App.OnboardingActions")!;
            Action nothing = () => { };
            var actions = Activator.CreateInstance(actionsType, Enumerable.Repeat<object>(nothing, 8).Append((Action)(() => opened++)).ToArray())!;
            var session = new NpepConnectionSession((_, _) => Task.FromException<HostResponse>(new IOException("isolated fixture")));
            var constructor = typeof(OnboardingWindow).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            var wizard = (OnboardingWindow)constructor.Invoke([pipe, state, (Action<OnboardingState>)(_ => { }), session, actions, (Action<bool>)(_ => { }), null]);
            Exercise(wizard, window =>
            {
                Check(window, "UseSecRandom").IsChecked = true;
                Assert(((TextBlock)window.FindName("ProgressText")).Text.Contains("/ 4"), "SecRandom conditional step missing");
                Snapshot(window, "purposes.png");
                window.Close();
            });
            var pointWizard = (OnboardingWindow)constructor.Invoke([pipe, state with { Step = "secrandom" }, (Action<OnboardingState>)(_ => { }), session, actions, (Action<bool>)(_ => { }), null]);
            Exercise(pointWizard, window =>
            {
                Button(window, "OobeSecRandomSettings", true).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(opened == 1, "SecRandom configuration action not connected");
                Snapshot(window, "secrandom.png"); window.Close();
            });
            Checks.Add("SecRandom conditional purpose and existing configuration action; no actual draw, Host or hardware");
            WriteResult("PASSED", null); return 0;
        }
        catch (Exception error) { WriteResult("FAILED", error.ToString()); return 1; }
        finally { if (File.Exists(path)) File.Delete(path); application.Shutdown(); }
    }
    private static Application LoadUiResources()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // Load the product styling without invoking App.OnStartup or a real Host.
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "AppResources.xaml")).Root!
            .Element(presentation + "Application.Resources")!.Element(presentation + "ResourceDictionary")!;
        resources.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        foreach (var source in resources.Descendants().Attributes("Source"))
            source.Value = "/NPEduTools.App;component/" + source.Value;
        application.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
        return application;
    }

    private static void Exercise(Window window, Action<Window> test)
    {
        Exception? failure = null;
        window.Loaded += (_, _) =>
        {
            try { test(window); }
            catch (Exception error)
            {
                failure = error;
                // These controllers normally turn Close into Hide. A failing fixture
                // must release its modal frame and emit the original assertion.
                if (window is StudyWindow study) study.Shutdown();
                else if (window is NoiseWindow signal) signal.Shutdown();
                else if (window is AutoRecordingWindow automatic) automatic.Shutdown();
                else if (window is RecordingWindow recording) recording.Shutdown();
                else if (window is ExamAwareWindow examAware) examAware.Shutdown();
                else if (window is SecRandomWindow secRandom) secRandom.Shutdown();
                else if (window is ClassroomModeWindow classroom) classroom.Shutdown();
                else window.Close();
            }
        };
        window.ShowDialog();
        if (failure is not null) throw failure;
    }
    private static CheckBox Check(Window window, string name) => (CheckBox)window.FindName(name);
    private static Button Button(Window window, string name, bool automation = false) => (Button)(automation ? Find(window, name) : window.FindName(name));
    private static void Click(Window window, string name, bool automation = false) => Button(window, name, automation).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private static DependencyObject Find(DependencyObject root, string id)
    {
        if (System.Windows.Automation.AutomationProperties.GetAutomationId(root) == id) return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        { try { return Find(VisualTreeHelper.GetChild(root, i), id); } catch (InvalidOperationException) { } }
        throw new InvalidOperationException("Control missing: " + id);
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void CheckButtonCenters(Window main, params Button[] buttons)
    {
        main.UpdateLayout();
        foreach (var button in buttons)
        {
            var at = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), main);
            var hit = main.InputHitTest(at);
            Assert(button.IsVisible && hit is DependencyObject visual && (ReferenceEquals(visual, button) || button.IsAncestorOf(visual)),
                $"{button.Name} centre hit {hit?.GetType().Name ?? "nothing"} {(hit as FrameworkElement)?.Name}");
        }
    }

    private static void PumpUntil(Func<bool> condition, string failure, double timeoutSeconds = 5)
    {
        var elapsed = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (condition() || elapsed.Elapsed > TimeSpan.FromSeconds(timeoutSeconds)) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert(condition(), failure);
    }
    private static void Snapshot(Window window, string file, FrameworkElement? region = null)
    {
        window.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(window);
        // The edge overlay spans the entire desktop. Render just the requested viewport.
        var bounds = region == null ? new Rect(window.RenderSize) : RelativeBounds(region, window);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width * dpi.DpiScaleX), (int)Math.Ceiling(bounds.Height * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        if (region == null) bitmap.Render(window);
        else
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                var brush = new VisualBrush((Visual)window.Content) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds };
                context.DrawRectangle(brush, null, new Rect(bounds.Size));
            }
            bitmap.Render(visual);
        }
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(_output, file)); encoder.Save(stream);
    }
    private static void WriteResult(string status, string? error) => File.WriteAllText(Path.Combine(_output, "result.json"), JsonSerializer.Serialize(new
    { status, checks = Checks, error, environment = "isolated-wpf-fixture", realDevices = false, production = false }, new JsonSerializerOptions { WriteIndented = true }));
}
