using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPEduTools.App;
using NPEduTools.Contracts;

internal static partial class Program
{
    private static void StudyDisplayClockCheck()
    {
        var time = new StudyUiClock();
        var surface = new StudySurface(() => Task.CompletedTask, () => { }, true, time);
        var window = new Window { Content = surface, Width = 1280, Height = 720, WindowStyle = WindowStyle.None };
        var midnight = new DateTimeOffset(2026, 10, 13, 0, 0, 0, TimeSpan.Zero);
        var state = StudyFixture() with
        {
            SchoolNow = midnight.AddMilliseconds(-750),
            Window = new(midnight.AddHours(-1), midnight.AddHours(1)),
            ClockSample = new(Guid.NewGuid(), Guid.NewGuid(), 1, 1, 250)
        };
        string Text(string name) => ((TextBlock)surface.FindName(name)).Text;
        var timer = (DispatcherTimer)typeof(StudySurface).GetField("_clockTimer", WorkspaceFlags)!.GetValue(surface)!;
        var refresh = (DispatcherTimer)typeof(StudySurface).GetField("_timer", WorkspaceFlags)!.GetValue(surface)!;
        try
        {
            Exercise(window, shown =>
            {
                surface.Apply(state, null);
                Assert(Text("Clock") == "23:59:59" && Text("Remaining") == "01:00:01" && timer.IsEnabled,
                    "the first display ignored sample age or the clock timer");
                refresh.Stop(); // Prove the second boundary does not rely on another status or the 200 ms redraw.
                time.Ms = 500;
                PumpUntil(() => Text("Clock") == "00:00:00" && Text("SeatingClock") == "00:00:00",
                    "the independent second tick did not update the clock and seating view");
                Assert(Text("DateSource").Contains("10月13日") && Text("NoticeTime") == Text("Clock") &&
                    Text("Remaining") == "01:00:00" && Text("ProgressPercent") == "50%" && surface.FreshRenderAgeMs == 500,
                    "the clock tick split the date or countdown, or renewed the presentation heartbeat");
                Snapshot(shown, "clock-midnight.png");

                time.Ms = 1250;
                surface.Apply(state, null);
                Assert(Text("Clock") == "--:--:--" && Text("Remaining") == "—" &&
                    Text("DateSource").Contains("等待") && !timer.IsEnabled, "stale sample renewed the clock");
                var nearEnd = state with { SchoolNow = midnight.AddMilliseconds(-200),
                    Window = new(midnight.AddHours(-1), midnight), ClockSample = state.ClockSample! with { Sequence = 2 } };
                surface.Apply(nearEnd, null);
                Assert(Text("Clock") == "00:00:00" && Text("Remaining") == "—" &&
                    Text("PhaseText") == "自习进行中" && Text("ProgressPercent") == "99%" && !((Border)surface.FindName("StageNotice")).IsVisible,
                    "the display estimate triggered an early end or continued counting");
                surface.Suspend();
                Assert(!timer.IsEnabled, "suspended surface left a clock timer running");

                var manual = state with { Manual = new(Guid.NewGuid(), 1, Guid.NewGuid(), "Active", null, null, null, false, 600),
                    SchoolNow = midnight.AddMilliseconds(900), ClockSample = null };
                surface.Apply(manual, null);
                time.Ms += 100;
                PumpUntil(() => Text("Remaining") == "01:00:01", "manual elapsed time did not advance");
                Assert(Text("Clock") == "00:00:01" && Text("RemainingLabel") == "已进行" &&
                    Text("DateSource").Contains("Windows"), "manual clock retained school timing");
                Snapshot(shown, "clock-manual.png");

                surface.Apply(state with { ClockSample = null }, null);
                time.Ms += 1000;
                surface.Apply(state with { ClockSample = null }, null);
                Assert(Text("Clock") == "23:59:59" && !timer.IsEnabled, "legacy school packet was extrapolated");
                shown.Close();
            });
        }
        finally { surface.Stop(); }
        Checks.Add("The independent clock tick updates the date, seating, stage text and countdown without extending render freshness");
        Checks.Add("Clock expiry, pending end, suspension, manual elapsed time and legacy fallback stay isolated from study decisions");
    }
}
