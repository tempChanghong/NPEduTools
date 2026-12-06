using System.Windows;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void RunStudyPreemptionChecks()
    {
        string pipe = "NPEduTools.Test.study-preemption." + Guid.NewGuid().ToString("N");
        var protection = new NoiseProtectionState(
            Protected: true,
            Configured: true,
            InstanceId: Guid.NewGuid(),
            SessionId: null);

        StudyWindow? scheduled = null;
        StudyWindow? manual = null;
        NoiseManagementDialog? scheduledDialog = null;
        NoiseManagementDialog? manualDialog = null;
        NoiseManagementDialog? otherDialog = null;

        try
        {
            scheduled = new StudyWindow(pipe, () => { }, muted: true, manual: false)
            {
                ShowActivated = false,
                Width = 320,
                Height = 200
            };
            manual = new StudyWindow(pipe, () => { }, muted: true, manual: true)
            {
                ShowActivated = false,
                Width = 320,
                Height = 200
            };

            scheduledDialog = new NoiseManagementDialog(
                scheduled,
                pipe,
                protection,
                new HostRequest(Protocol.Version, Guid.NewGuid(), "study.banjian"))
            {
                ShowActivated = false
            };
            manualDialog = new NoiseManagementDialog(
                manual,
                pipe,
                protection,
                new HostRequest(Protocol.Version, Guid.NewGuid(), "manual.study.banjian"))
            {
                ShowActivated = false
            };
            otherDialog = new NoiseManagementDialog(
                scheduled,
                pipe,
                protection,
                new HostRequest(Protocol.Version, Guid.NewGuid(), "classroom.set",
                    ClassroomMode: new ClassroomModeCommand("Exam")))
            {
                ShowActivated = false
            };

            Assert(scheduledDialog.IsStudyBanjianAuthorizationFor(scheduled),
                "scheduled study window must match its own study.banjian dialog");
            Assert(!scheduledDialog.IsStudyBanjianAuthorizationFor(manual),
                "manual study window must not treat scheduled study.banjian dialog as its own");
            Assert(!scheduledDialog.IsStudyBanjianAuthorizationFor(null),
                "null target must not exempt a study.banjian dialog");

            Assert(manualDialog.IsStudyBanjianAuthorizationFor(manual),
                "manual study window must match its own manual.study.banjian dialog");
            Assert(!manualDialog.IsStudyBanjianAuthorizationFor(scheduled),
                "scheduled study window must not treat manual.study.banjian dialog as its own");

            Assert(!otherDialog.IsStudyBanjianAuthorizationFor(scheduled),
                "non-banjian NoiseManagementDialog must never be exempted");

            // Simulate repeated 500ms polling cycles while the user enters the password on the study window.
            for (int cycle = 0; cycle < 5; cycle++)
            {
                Assert(!MainWindow.ShouldBlockStudyPresentation(
                        commonBlocked: false,
                        [(true, scheduledDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                    $"scheduled study polling must stay unblocked during own banjian dialog (cycle {cycle})");

                Assert(!MainWindow.ShouldBlockStudyPresentation(
                        commonBlocked: false,
                        [(true, manualDialog.IsStudyBanjianAuthorizationFor(manual))]),
                    $"manual study polling must stay unblocked during own banjian dialog (cycle {cycle})");
            }

            // Cross-window, non-banjian, and higher-priority preemption rules must still block.
            Assert(MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: false,
                    [(true, manualDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                "sibling study window's banjian dialog must still block the other study window");
            Assert(MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: false,
                    [(true, scheduledDialog.IsStudyBanjianAuthorizationFor(manual))]),
                "scheduled study window's banjian dialog must still block manual study window");
            Assert(MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: false,
                    [(true, otherDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                "visible non-banjian NoiseManagementDialog must still block study presentation");
            Assert(MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: true,
                    [(true, scheduledDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                "notifications, exit, onboarding, and priority flags must override own banjian dialog");
            Assert(!MainWindow.ShouldBlockStudyPresentation(
                    commonBlocked: false,
                    [(false, otherDialog.IsStudyBanjianAuthorizationFor(scheduled))]),
                "hidden non-banjian dialog must not block study presentation");
        }
        finally
        {
            otherDialog?.Close();
            manualDialog?.Close();
            scheduledDialog?.Close();
            manual?.Shutdown();
            scheduled?.Shutdown();
        }
    }
}
