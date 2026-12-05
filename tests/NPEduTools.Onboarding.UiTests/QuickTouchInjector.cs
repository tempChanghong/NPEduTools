using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

internal static partial class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SyntheticTouchPointer { public uint Type; public TouchContact Contact; }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateSyntheticPointerDevice(uint pointerType, uint maxCount, uint feedback);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectSyntheticPointerInput(nint device, in SyntheticTouchPointer pointer, uint count);
    [DllImport("user32.dll")]
    private static extern void DestroySyntheticPointerDevice(nint device);
    private static Process? _touchInjector;
    private static long _touchTraceStarted;

    private static void StartTouchInjector()
    {
        var launch = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        launch.ArgumentList.Add("--quick-touch-injector");
        _touchInjector = Process.Start(launch) ?? throw new InvalidOperationException("could not start the isolated touch injector");
        var ready = _touchInjector.StandardOutput.ReadLineAsync();
        PumpUntil(() => ready.IsCompleted, "the isolated injector did not initialize");
        Assert(ready.GetAwaiter().GetResult() == "OK", "the isolated injector could not create a Windows touch pointer");
        _touchTraceStarted = Stopwatch.GetTimestamp();
    }

    private static void StopTouchInjector()
    {
        if (_touchInjector is not { } injector) return;
        _touchInjector = null;
        using (injector)
        {
            injector.StandardInput.Close();
            if (!injector.WaitForExit(3000)) { injector.Kill(); injector.WaitForExit(3000); }
        }
    }

    private static void TraceTouch(string message) =>
        Checks.Add($"Touch {Stopwatch.GetElapsedTime(_touchTraceStarted).TotalMilliseconds:F0} ms {message}");

    private static void SendPacedTouchStroke(CursorPoint start, int verticalPixels, int steps)
    {
        TraceTouch($"start paced stroke ({start.X},{start.Y}), vertical={verticalPixels}, steps={steps}");
        var result = SendTouchInjectorCommand(FormattableString.Invariant($"stroke {start.X} {start.Y} {verticalPixels} {steps}"));
        TraceTouch($"paced stroke receipt: {result}");
        Assert(result?.StartsWith("OK ", StringComparison.Ordinal) == true, $"Windows rejected a paced touch stroke: {result}");
    }

    private static void SendPacedTouchFrame(uint flags, CursorPoint point)
    {
        var result = SendTouchInjectorCommand(FormattableString.Invariant($"frame {point.X} {point.Y} {flags}"));
        Assert(result == "OK", $"Windows rejected touch frame {flags:X} at ({point.X},{point.Y}): {result}");
    }

    private static string? SendTouchInjectorCommand(string command)
    {
        var injector = _touchInjector ?? throw new InvalidOperationException("the isolated Windows injector is not running");
        injector.StandardInput.WriteLine(command);
        injector.StandardInput.Flush();
        var reply = injector.StandardOutput.ReadLineAsync();
        PumpUntil(() => reply.IsCompleted, "the isolated Windows injector did not finish the requested input");
        return reply.GetAwaiter().GetResult();
    }

    private static int RunTouchInjector()
    {
        nint device = CreateSyntheticPointerDevice(2, 1, 3);
        if (device == 0)
        {
            Console.WriteLine(Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture));
            return 1;
        }
        try
        {
            Console.WriteLine("OK");
            while (Console.ReadLine() is { } line)
            {
                var fields = line.Split(' ');
                if (fields is ["frame", var x, var y, var state] &&
                    int.TryParse(x, CultureInfo.InvariantCulture, out int frameX) &&
                    int.TryParse(y, CultureInfo.InvariantCulture, out int frameY) &&
                    uint.TryParse(state, CultureInfo.InvariantCulture, out uint flags) && flags is 0x10006 or 0x20006 or 0x40000)
                {
                    // Windows requires separate frames to be paced as well as whole strokes.
                    Thread.Sleep(16);
                    int error = Inject(device, flags, new CursorPoint { X = frameX, Y = frameY },
                        System.Windows.Forms.SystemInformation.VirtualScreen.Location);
                    Console.WriteLine(error == 0 ? "OK" : $"error {error}");
                    continue;
                }
                if (fields is ["stroke", var left, var top, var vertical, var samples] &&
                    int.TryParse(left, CultureInfo.InvariantCulture, out int x0) &&
                    int.TryParse(top, CultureInfo.InvariantCulture, out int y0) &&
                    int.TryParse(vertical, CultureInfo.InvariantCulture, out int travel) &&
                    int.TryParse(samples, CultureInfo.InvariantCulture, out int count) && count is >= 2 and <= 40)
                {
                    var clock = Stopwatch.StartNew();
                    long previous = 0, maxGap = 0;
                    var point = new CursorPoint { X = x0, Y = y0 };
                    var origin = System.Windows.Forms.SystemInformation.VirtualScreen.Location;
                    int error = Inject(device, 0x10006, point, origin);
                    if (error == 0)
                    {
                        for (int i = 1; i <= count; i++)
                        {
                            Thread.Sleep(16);
                            point.Y = y0 + travel * i / count;
                            long now = clock.ElapsedMilliseconds;
                            maxGap = Math.Max(maxGap, now - previous);
                            previous = now;
                            error = Inject(device, 0x20006, point, origin);
                            if (error != 0) break;
                        }
                        Thread.Sleep(16);
                        int upError = Inject(device, 0x40000, point, origin);
                        if (error == 0) error = upError;
                    }
                    Console.WriteLine(error == 0 ? $"OK {count} updates, max gap={maxGap}ms, elapsed={clock.ElapsedMilliseconds}ms" : $"error {error}");
                    continue;
                }
                return 2;
            }
            return 0;
        }
        finally { DestroySyntheticPointerDevice(device); }
    }

    private static int Inject(nint device, uint flags, CursorPoint point, System.Drawing.Point origin)
    {
        point.X -= origin.X;
        point.Y -= origin.Y;
        var pointer = new SyntheticTouchPointer
        {
            Type = 2,
            Contact = new()
            {
                Pointer = new() { Type = 2, Flags = flags, Pixel = point },
                Mask = 7, Orientation = 90, Pressure = 512,
                Left = point.X - 2, Top = point.Y - 2, Right = point.X + 2, Bottom = point.Y + 2
            }
        };
        return InjectSyntheticPointerInput(device, in pointer, 1) ? 0 : Marshal.GetLastWin32Error();
    }
}
