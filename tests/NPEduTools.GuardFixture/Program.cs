using NPEduTools.Core;
using NPEduTools.Contracts;
using System.Text.Json;

// Synthetic recorder output: exercise Host framing without recording or using devices.
if (args is ["--probe"] or ["--probe-output", _])
{
    if (args is ["--probe-output", var directory] && File.Exists(Path.Combine(directory, "hold-probe")))
    {
        File.WriteAllText(Path.Combine(directory, "probe-entered"), "entered");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(directory, "release-probe")) && watch.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(20);
    }
    var environment = new RecordingEnvironment(true, null, [new("synthetic", "测试屏幕", 0, 0, 640, 480, true)], [], []);
    Console.WriteLine(JsonSerializer.Serialize(environment, RecordingContract.Json));
    return 0;
}
if (args is ["--fixture-window", var mode] && mode.StartsWith("recorder-handoff|", StringComparison.Ordinal))
    args[1] = File.Exists(Path.Combine(mode["recorder-handoff|".Length..], "release-handoff")) ? "recorder-ready-delayed" : "recorder-busy";
if (args.Length == 2 && args[0] == "--fixture-window" && args[1] is
    "recorder-null" or "recorder-oversized" or "recorder-malformed" or "recorder-empty" or
    "recorder-unknown" or "recorder-missing-message" or "recorder-owned-idle" or "recorder-saved" or
    "recorder-ready" or "recorder-failed" or "recorder-finalizing" or "recorder-active-eof" or "recorder-slow-saving" or
    "recorder-busy" or "recorder-busy-wrong-exit" or "recorder-exit-three" or "recorder-ready-delayed" or
    "recorder-invalid-phase" or "recorder-invalid-seconds" or "recorder-invalid-counter" or
    "recorder-outcome-lost" or "recorder-stale-after-saved" or "recorder-malformed-after-saved" or "recorder-incomplete-saved")
{
    string? outputDirectory = null;
    if (args[1] == "recorder-ready-delayed") await Task.Delay(TimeSpan.FromSeconds(4));
    Console.WriteLine(args[1] switch
    {
        "recorder-null" => "null",
        "recorder-oversized" => new string('x', 16385),
        "recorder-malformed" => "{broken",
        "recorder-empty" => "{}",
        "recorder-unknown" => "{\"phase\":\"Ready\",\"message\":\"unknown phase\"}",
        "recorder-missing-message" => "{\"phase\":\"Idle\"}",
        "recorder-owned-idle" => JsonSerializer.Serialize(new RecordingState("Idle", "已有其他会话",
            Control: new("Manual", Guid.NewGuid(), "", 0, 0)), RecordingContract.Json),
        "recorder-saved" => JsonSerializer.Serialize(new RecordingState("Saved", "旧会话已保存"), RecordingContract.Json),
        "recorder-failed" or "recorder-exit-three" => JsonSerializer.Serialize(new RecordingState("Failed", "组件不可用", Error: "fixture-startup-failed"), RecordingContract.Json),
        "recorder-busy" or "recorder-busy-wrong-exit" => JsonSerializer.Serialize(RecordingContract.RecorderBusyStartupState, RecordingContract.Json),
        _ => JsonSerializer.Serialize(new RecordingState("Idle", "准备录制"), RecordingContract.Json)
    });
    if (args[1] is "recorder-busy" or "recorder-exit-three") return RecordingContract.RecorderBusyExitCode;
    if (args[1] == "recorder-busy-wrong-exit") return 2;
    while (await Console.In.ReadLineAsync() is { } line)
    {
        if (args[1] is not ("recorder-ready" or "recorder-ready-delayed" or "recorder-finalizing" or "recorder-active-eof" or "recorder-slow-saving" or
            "recorder-invalid-phase" or "recorder-invalid-seconds" or "recorder-invalid-counter" or
            "recorder-outcome-lost" or "recorder-stale-after-saved" or "recorder-malformed-after-saved" or "recorder-incomplete-saved")) continue;
        var command = JsonSerializer.Deserialize<RecorderCommand>(line, RecordingContract.Json)!;
        if (command.Options is { } options) outputDirectory = options.OutputDirectory;
        if (args[1] == "recorder-ready-delayed" && command.Action == "start" && outputDirectory is not null)
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "start-command.json"), line);
        if (args[1] == "recorder-active-eof" && command.Action == "lease" && outputDirectory is not null)
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "leases-after-eof.txt"), "lease\n");
        if (args[1] == "recorder-outcome-lost" && command.Action == "start")
            return await FinishWithoutStatusAsync(command);
        if (command.Action is "start" or "stop")
        {
            if (args[1] == "recorder-slow-saving" && command.Action == "stop" && outputDirectory is not null)
            {
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "stop-commands.txt"), "stop\n");
                Console.WriteLine(JsonSerializer.Serialize(new RecordingState("Saving", "synthetic saving", Control: command.Control), RecordingContract.Json));
                var saving = System.Diagnostics.Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(outputDirectory, "release-saving")) && saving.Elapsed < TimeSpan.FromSeconds(30))
                    await Task.Delay(20);
            }
            var state = command.Action == "stop" && args[1] != "recorder-incomplete-saved" &&
                outputDirectory is not null && command.Control is { } owner
                ? SyntheticSaved(outputDirectory, owner)
                : new RecordingState(command.Action == "start" ? "Recording" : "Saved", command.Action, Control: command.Control);
            if (command.Action == "start") state = args[1] switch
            {
                "recorder-invalid-phase" => state with { Phase = "Unknown" },
                "recorder-invalid-seconds" => state with { Seconds = double.MaxValue },
                "recorder-invalid-counter" => state with { Frames = -1 },
                _ => state
            };
            Console.WriteLine(JsonSerializer.Serialize(state, RecordingContract.Json));
            if (command.Action == "stop" && args[1] is "recorder-stale-after-saved" or "recorder-malformed-after-saved")
            {
                Console.WriteLine(args[1] == "recorder-malformed-after-saved" ? "{broken" : JsonSerializer.Serialize(
                    state with { Phase = "Recording", Message = "late nonterminal receipt", Bytes = 0, OutputFile = null }, RecordingContract.Json));
                return 0;
            }
        }
        if (args[1] == "recorder-active-eof" && command.Action == "start")
        {
            // Close only this synthetic worker's redirected stdout handle. Keep
            // stdin open so the test can detect continued leases after status EOF.
            Console.Out.Flush();
            if (!FixtureStandardOutput.CloseHandle(FixtureStandardOutput.GetStdHandle(-11))) return 6;
            Console.SetOut(TextWriter.Null);
        }
    }
    if (args[1] == "recorder-finalizing" && outputDirectory is not null)
    {
        // Keep the synthetic worker alive after stdin EOF until the test releases it.
        // A bounded fallback prevents a failed test from leaving a permanent process.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(outputDirectory, "release-worker")) && watch.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(20);
    }
    return 0;
}

static RecordingState SyntheticSaved(string directory, RecorderControl control)
{
    string? session = control.Owner == "Automatic" ? RecordingSessionEvidence.GetAutomaticDirectory(directory, control.SessionId) : null;
    string output = session is null ? Path.Combine(directory, $"fixture-manual-{control.SessionId:N}.mp4") :
        RecordingSessionEvidence.GetExpectedOutput(session, control.SessionId)!;
    return new("Saved", "stop", 3, 24, 7, OutputFile: output, RecoveryDirectory: session, Control: control);
}

static async Task<int> FinishWithoutStatusAsync(RecorderCommand command)
{
    if (command.Options is not { } options || command.Control is not { Owner: "Automatic" } control) return 7;
    var saved = SyntheticSaved(options.OutputDirectory, control);
    string session = saved.RecoveryDirectory!;
    string output = saved.OutputFile!;
    string manifest = Path.Combine(session, "session.json");
    const string part = "part-0001.mkv";
    byte[] fixtureBytes = [1, 2, 3, 4, 5, 6, 7];
    Directory.CreateDirectory(session);
    await File.WriteAllBytesAsync(Path.Combine(session, part), fixtureBytes);
    var saving = saved with { Phase = "Saving", Message = "synthetic saving before status EOF", OutputFile = null };
    WriteManifest(saving);
    Console.WriteLine(JsonSerializer.Serialize(saving with { Phase = "Recording" }, RecordingContract.Json));
    Console.WriteLine(JsonSerializer.Serialize(saving, RecordingContract.Json));
    Console.Out.Flush();
    if (!FixtureStandardOutput.CloseHandle(FixtureStandardOutput.GetStdHandle(-11))) return 6;
    Console.SetOut(TextWriter.Null);

    // Expose unexpected renewals even when Host has already lost the status pipe.
    // Closing stdin does not prevent this fixture from completing the saved file.
    _ = Task.Run(async () =>
    {
        while (await Console.In.ReadLineAsync() is { } line)
            if (JsonSerializer.Deserialize<RecorderCommand>(line, RecordingContract.Json)?.Action == "lease")
                await File.AppendAllTextAsync(Path.Combine(options.OutputDirectory, "leases-after-eof.txt"), "lease\n");
    });
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    string release = Path.Combine(options.OutputDirectory, "release-outcome");
    while (!File.Exists(release) && elapsed.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20);
    if (!File.Exists(release)) return 8;
    await File.WriteAllBytesAsync(output + ".tmp", fixtureBytes);
    File.Move(output + ".tmp", output);
    WriteManifest(saved);
    return 0;

    void WriteManifest(RecordingState receipt)
    {
        using (var file = new FileStream(manifest + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None,
            4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(file, new { version = 1, options, width = 320, height = 240, output,
                parts = new[] { part }, state = receipt }, RecordingContract.Json);
            file.Flush(true);
        }
        File.Move(manifest + ".tmp", manifest, true);
    }
}

if (!OperatingSystem.IsWindows() || args.Length < 2 || args[0] != "--pipe" || !args[1].StartsWith("NPEduTools.Test.Guard.", StringComparison.Ordinal)) return 2;
var files = GuardFiles.ForPipe(args[1]);
if (Path.GetFileName(Environment.ProcessPath)!.Equals("NPEduTools.App.exe", StringComparison.OrdinalIgnoreCase))
{
    var r = files.Read<GuardRegistration>("registration.json") ?? new(Guid.NewGuid(), GuardProcess.Current(), null, Path.GetDirectoryName(Environment.ProcessPath!));
    files.Write("registration.json", r with { App = GuardProcess.Current() });
    files.Write("fixture-app-args.json", args);
    var tasks = new GuardTasks(Path.GetDirectoryName(Environment.ProcessPath!)!, args[1], null);
    while (true)
    {
        await Task.Delay(1000);
        if (!files.Stopped(r.Generation) && !files.SessionEnding(r.Generation) && !tasks.GuardRunning())
            try { tasks.Run("Guard"); } catch (Exception e) when (GuardTasks.StartupError(e)) { }
    }
}
else
{
    var tasks = new GuardTasks(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "..")), args[1], null);
    await using var host = new GuardHostSession(files, () => files.Read<string>("fixture-mode.json") != "Standby", ensureGuard: () =>
    { if (OperatingSystem.IsWindows() && !tasks.GuardRunning()) tasks.Run("Guard"); }); // Synthetic scheduled lease; no microphone or network.
    await Task.Delay(Timeout.Infinite);
}
return 0;

internal static class FixtureStandardOutput
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    internal static extern nint GetStdHandle(int handle);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static extern bool CloseHandle(nint handle);
}
