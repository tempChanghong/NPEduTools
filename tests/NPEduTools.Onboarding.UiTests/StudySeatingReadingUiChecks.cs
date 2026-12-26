using System.Windows;
using System.Windows.Media;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void CheckSeatingReading()
    {
        var clock = new StudyUiClock();
        var state = StudyFixture(seconds: 89);
        var bytes = SeatImage(Colors.White);
        var frame = SeatFrame(bytes);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var seat = new StudySeatingState("READY", state.Version, 1, hash, (bytes.Length + 16383) / 16384,
            bytes.Length, 800, 480, Guid.NewGuid());
        state = state with { Seating = seat };
        var surface = new StudySurface(() => Task.CompletedTask, () => { }, true, clock);
        var viewer = surface.SeatingViewer;
        var window = new Window { Content = surface, WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = 5000, Top = 5000, Width = 900, Height = 600 };

        void Apply(StudyHostState sample)
        {
            clock.Ms += 1000;
            surface.Apply(sample, null);
            window.UpdateLayout();
        }
        void At(int seconds)
        {
            state = state with { SchoolNow = state.Window!.Start.AddSeconds(seconds) };
            Apply(state);
        }
        void Open()
        {
            Press(surface.SeatingButton);
            window.UpdateLayout();
            Assert(viewer.IsVisible && !surface.SeatingDismissal.IsVisible, "manual view showed an automatic deadline");
        }
        void Close()
        {
            Press(surface.CloseSeating);
            window.UpdateLayout();
            Assert(!surface.SeatingOverlay.IsVisible && viewer.Map.Source is null, "closed view retained the map");
        }
        void Zoom()
        {
            Press(viewer.Larger);
            Press(viewer.Larger);
            window.UpdateLayout();
            Assert(viewer.ScaleLabel.Text == "200%", "expected a fitted map before zooming");
        }
        void CheckReset(string reason)
        {
            Open();
            Assert(viewer.ScaleLabel.Text == "100%" && viewer.Scroll.HorizontalOffset == 0 &&
                viewer.Scroll.VerticalOffset == 0, $"position survived {reason}");
        }
        try
        {
            Exercise(window, _ =>
            {
                Apply(state);
                surface.SeatingScope("class-a");
                surface.ApplySeating(hash, 1, frame);
                window.UpdateLayout();
                Assert(viewer.IsVisible && !surface.SeatingDismissal.IsVisible, "early seating deadline");
                At(90);
                Assert(surface.SeatingDismissal.IsVisible && surface.SeatingDismissal.Text == "19:02 收起座位表",
                    "missing school-time deadline");
                Zoom();
                viewer.Scroll.ScrollToHorizontalOffset(viewer.Scroll.ScrollableWidth * .82);
                viewer.Scroll.ScrollToVerticalOffset(viewer.Scroll.ScrollableHeight * .62);
                At(119);
                var read = viewer.CapturePosition();
                Assert(read.Centre.X > .6 && read.Centre.Y > .53 && surface.SeatingDismissal.IsVisible,
                    "seat did not pan before the automatic close");
                Snapshot(window, "seating-before-dismissal.png");
                At(120);
                Assert(!surface.SeatingOverlay.IsVisible && surface.SeatingDismissal.Text == "" &&
                    viewer.Map.Source is null, "seat missed the automatic close");
                At(121);
                Assert(!surface.SeatingOverlay.IsVisible, "seat reopened automatically");
                SizeFixtureWindow(window, new Size(540, 600));
                Open();
                void CheckResumed()
                {
                    var restored = viewer.CapturePosition();
                    Assert(restored.Scale == read.Scale && (restored.Centre - read.Centre).Length < .01,
                        $"restored {restored} instead of {read}");
                }
                CheckResumed();
                Snapshot(window, "seating-resumed.png");
                Close();
                Open();
                CheckResumed();
                Press(viewer.Fit);
                Close();
                CheckReset("fit");
                Checks.Add("Seats: last 30 seconds only, exact school deadline, manual resume across resize, fit clears position");

                void Invalidate(string reason, Action change)
                {
                    Zoom();
                    Close();
                    change();
                    Apply(state);
                    CheckReset(reason);
                }
                Invalidate("lost clock", () => Apply(state with { ClockReady = false, SchoolNow = null }));
                Invalidate("expired status", () => surface.Apply(state, null, TimeSpan.FromSeconds(2)));
                Invalidate("lost policy", () => Apply(state with { PolicyState = "WAITING" }));
                Invalidate("unknown epoch", () => Apply(state with { Seating = seat with { ObservationEpoch = null } }));
                Invalidate("rebinding", () => Apply(state with { Seating = seat with { ObservationEpoch = Guid.NewGuid() } }));
                Invalidate("different image", () => Apply(state with { Seating = seat with { Hash = new string('b', 64) } }));
                Invalidate("new display", () => Apply(state with { Display = state.Display! with { InstanceId = Guid.NewGuid() } }));
                Invalidate("withdrawal", () =>
                {
                    surface.ClearSeating();
                    surface.SeatingScope("class-a");
                    surface.ApplySeating(hash, 1, frame);
                });
                Invalidate("class change", () =>
                {
                    surface.SeatingScope("class-b");
                    surface.ApplySeating(hash, 1, frame);
                });
                Invalidate("session change", () => Apply(state with { Window = state.Window! with { End = state.Window.End.AddMinutes(1) } }));
                Zoom();
                state = state with { Seating = seat with { Revision = 2 } };
                Apply(state);
                surface.ApplySeating(hash, 2, frame);
                Assert(surface.SeatingRevision == 1 && viewer.ScaleLabel.Text == "200%", "new revision interrupted reading");
                Close();
                CheckReset("adoption of a pending revision with identical bytes");
                Assert(surface.SeatingRevision == 2, "pending revision was not adopted");
                Close();
                Checks.Add("Seats: no carryover after lost verification, rebinding, withdrawal, different display, session or revision");

                surface.ClearSeating();
                state = state with { Window = new(state.Window!.Start.AddDays(1), state.Window.End.AddDays(1)) };
                At(89);
                surface.SeatingScope("class-b");
                surface.ApplySeating(hash, 2, frame);
                At(100);
                Zoom();
                Close();
                At(101);
                Assert(!surface.SeatingOverlay.IsVisible, "early return was overridden");
                Open();
                At(120);
                Assert(viewer.IsVisible && viewer.ScaleLabel.Text == "200%" && !surface.SeatingDismissal.IsVisible,
                    "manual view was interrupted by automatic dismissal");
                Close();
                surface.ClearSeating();
                SizeFixtureWindow(window, new Size(480, 600));
                state = state with { Window = new(state.Window!.Start.AddDays(1), state.Window.End.AddDays(1)) };
                At(87);
                surface.SeatingScope("class-b");
                surface.ApplySeating(hash, 2, frame);
                state = state with { Seating = seat with { Revision = 1233 } };
                At(88);
                surface.ApplySeating(hash, 1233, frame);
                state = state with { Seating = seat with { Revision = 1234 } };
                surface.SetSeatingDownload("newer", 1234, failed: true);
                At(89);
                double height = viewer.ActualHeight;
                At(90);
                Assert(surface.SeatingDismissal.IsVisible && surface.RetrySeating.IsVisible && surface.ShowNewSeating.IsVisible,
                    "deadline displaced version actions");
                Snapshot(window, "seating-narrow-deadline.png");
                Assert(viewer.ActualHeight == height, $"deadline resized the map from {height} to {viewer.ActualHeight}");
                Zoom();
                Press(surface.ShowNewSeating);
                window.UpdateLayout();
                Assert(surface.SeatingRevision == 1233 && viewer.ScaleLabel.Text == "100%", "switch inherited old zoom");
                Apply(state with { ClockReady = false, SchoolNow = null });
                Assert(surface.SeatingDismissal.Text == "", "stale school deadline remained after clock loss");
                Checks.Add("Seats: compact deadline with retry and switch, early return, uninterrupted manual view and fitted new chart");
                window.Close();
            });
        }
        finally { surface.Stop(); window.Close(); }
    }
}
