using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using NPEduTools.App;
using NPEduTools.Contracts;
using NPEduTools.Host;

internal static partial class Program
{
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    private sealed class ProbeReceiptWriter(TextWriter stdout, TextWriter receipt) : TextWriter
    {
        public override Encoding Encoding => stdout.Encoding;
        public override void WriteLine(string? value)
        {
            stdout.WriteLine(value);
            receipt.WriteLine(value);
            receipt.Flush();
        }
        public override void Flush() => stdout.Flush();
    }

    private static int RunQuickPowerPointProbe(string receiptPath)
    {
        using var receipt = File.AppendText(receiptPath);
        Console.SetOut(new ProbeReceiptWriter(Console.Out, receipt));
        return NPEduTools.PowerPoint.Diagnostics.PowerPointTouchAssist.RunProbeWorker();
    }

    private static TouchAssistService CreateFixtureTouchAssist() => new(() =>
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            start.ArgumentList.Add("--quick-powerpoint-probe-worker");
            start.ArgumentList.Add(Path.Combine(_output, "powerpoint-probe.jsonl"));
            return start;
        });

    private static Task<HostResponse> EnableFixtureTouchAssist(TouchAssistService assist) =>
        assist.HandleAsync(new(Protocol.Version, Guid.NewGuid(), "presentation.touch.enable"), CancellationToken.None);

    private static bool FixtureTouchAssistEnabled(TouchAssistService assist) =>
        assist.State is { Running: true, Paused: false, AllowUnmarkedMouse: false, Error: null };

    private static bool FixtureTouchAssistReady(TouchAssistService assist) =>
        FixtureTouchAssistEnabled(assist) && assist.State.State == "轻点翻页已开启";

    private static void StopFixtureTouchAssist(TouchAssistService assist)
    {
        var stop = assist.DisposeAsync().AsTask();
        PumpUntil(() => stop.IsCompleted, "the owned touch assist did not stop");
        stop.GetAwaiter().GetResult();
    }

    private static void VerifyRailAndPowerPointTouchAssist(nint slide, uint processId, Func<int> currentPage)
    {
        var assist = CreateFixtureTouchAssist();
        Task<HostResponse>? enable = null;
        int enableRequests = 0;
        void Enable()
        {
            enableRequests++;
            enable = EnableFixtureTouchAssist(assist);
        }
        bool Enabled() => FixtureTouchAssistEnabled(assist);
        CursorPoint ShowCenter()
        {
            var screen = System.Windows.Forms.Screen.FromHandle(slide).Bounds;
            var point = new CursorPoint { X = screen.Left + screen.Width / 2, Y = screen.Top + screen.Height / 2 };
            GetWindowThreadProcessId(slide, out uint owner);
            var hit = GetAncestor(WindowFromPoint(point), 2); // GA_ROOT
            Assert(owner == processId && QuickForeground() == slide && hit == slide,
                $"the owned PowerPoint is not foreground or hit-test target: show={slide:X}, foreground={QuickForeground():X}, hit={hit:X}");
            return point;
        }
        void TouchPage(int before, int expected, string action)
        {
            Assert(currentPage() == before, $"the show had already changed before {action}");
            var point = ShowCenter();
            Checks.Add($"One native touch on ({point.X},{point.Y}) after {action}; PowerPoint show and hit target={slide:X}, page={before}, assist={assist.State.State}.");
            SendPacedTouchStroke(point, 0, 4);
            if (expected != before)
            {
                try { PumpUntil(() => currentPage() != before, "one native tap did not turn the slide"); }
                catch (InvalidOperationException)
                {
                    Checks.Add($"Tap did not advance: page={currentPage()}, foreground={QuickForeground():X}, assist={assist.State}.");
                    throw;
                }
            }
            Assert(currentPage() == expected, $"the tap did not land on slide {expected} after {action}");
            Pause(800); // Longer than the production assistant's pending-tap lifetime.
            Assert(currentPage() == expected && QuickForeground() == slide, $"a delayed second advance or focus change followed {action}");
            Checks.Add($"Real PowerPoint stayed on page {expected} after {action}; no keyboard input from the fixture.");
        }

        try
        {
            TouchPage(1, 1, "the disabled-assist control");
            VerifyPacedNativeRail(slide,
                () => { Assert(Enabled(), $"touch assist stopped after the saved drag: {assist.State}"); TouchPage(1, 2, "the saved drag"); },
                () => { Assert(Enabled(), $"touch assist stopped after rollback: {assist.State}"); TouchPage(2, 3, "the rolled-back drag"); },
                Enable, quick =>
                {
                    quick.Update(assist.State, assist.State.State, true, "", false);
                    quick.UpdateLayout();
                    var power = Button(quick, "PowerButton");
                    var point = ScreenCenter(power);
                    Assert(power.IsVisible && power.IsEnabled && WindowFromPoint(point) == new WindowInteropHelper(quick).Handle,
                        "the real sidebar enable button is not available for a native tap");
                    SendPacedTouchStroke(point, 0, 4);
                    PumpUntil(() => enable?.IsCompleted == true, "the sidebar enable button did not reach the real Host touch-assist service");
                    var response = enable!.GetAwaiter().GetResult();
                    Assert(response.Outcome == "Succeeded" && enableRequests == 1, $"sidebar enable did not succeed once: {response.Message}");
                    Assert(Enabled(), $"touch assist did not start in strict mode: {assist.State}");
                    quick.Update(assist.State, assist.State.State, true, "", false);
                    Checks.Add($"The real sidebar button enabled Host touch assist once: {assist.State}; foreground={QuickForeground():X}.");
                }, () =>
                {
                    try { PumpUntil(() => FixtureTouchAssistReady(assist), "PowerPoint did not become ready with strict touch assist enabled", 8); }
                    catch (InvalidOperationException)
                    {
                        Checks.Add($"Assist did not see the reopened foreground show: {assist.State}; foreground={QuickForeground():X}; show={slide:X}.");
                        throw;
                    }
                    Checks.Add($"Touch assist ready on the original show: {assist.State.State}; unmarked mouse compatibility off.");
                },
                turnPageWithTemporaryRail: () => TouchPage(3, 4, "expanding the passive full toolbar"));
        }
        finally { StopFixtureTouchAssist(assist); }
    }
}
