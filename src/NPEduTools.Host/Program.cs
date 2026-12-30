using System.Diagnostics;
using System.Reflection;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;
using NPEduTools.Integrations.ClassIsland;
using NPEduTools.Integrations.Npep;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("NPEduTools Host requires Windows.");
    return 1;
}

if (args.Contains("--help"))
{
    Console.WriteLine("NPEduTools.Host [--pipe NAME] [--classisland-pipe NAME]\nCtrl+C stops the host. Pipe overrides are for development/testing.");
    return 0;
}

if (args is ["--managed-uninstall", "initialize", "fresh" or "upgrade" or "legacy-upgrade"])
{
    try { return ManagedUninstall.Initialize(args[2]); }
    catch (Exception error) when (ManagedUninstall.CheckFailure(error)) { return 1; }
}
if (args is ["--managed-uninstall", "probe" or "consume", var uninstallAttempt])
{
    if (uninstallAttempt != "-" && !Guid.TryParseExact(uninstallAttempt, "D", out _)) return 1;
    try { return await ManagedUninstall.NativeGateAsync(args[1], uninstallAttempt == "-" ? null : Guid.Parse(uninstallAttempt)); }
    catch (Exception error) when (ManagedUninstall.CheckFailure(error)) { return 1; }
}

if (args.SequenceEqual(["--powerpoint-worker"]))
{
    var thread = new Thread(() => { if (OperatingSystem.IsWindows()) NPEduTools.PowerPoint.Diagnostics.PowerPointTouchAssist.RunProbeWorker(); });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start(); thread.Join();
    return 0;
}

bool workerMode = args.Length > 0 && args[0] == "--ipc-worker";
bool scheduleMode = args.Length > 0 && args[0] == "--schedule-worker";
bool monitorMode = args.Length > 0 && args[0] == "--monitor-worker";
bool bridgeMode = args.Length > 0 && args[0] == "--bridge-worker";
bool calendarMode = args.Length > 0 && args[0] == "--calendar-worker";
var options = new Dictionary<string, string>();
for (int i = workerMode || monitorMode || scheduleMode || bridgeMode || calendarMode ? 1 : 0; i < args.Length; i += 2)
{
    if (i + 1 >= args.Length || args[i] is not ("--pipe" or "--classisland-pipe" or "--observe-ms" or "--data-dir" or "--school-date") ||
        !options.TryAdd(args[i], args[i + 1]) || args[i + 1].Length is 0 or > 2048)
    {
        Console.Error.WriteLine("Invalid arguments. Use --help.");
        return 2;
    }
}
string pipeName = options.GetValueOrDefault("--pipe", PipeEndpoint.DefaultName);
string classIslandPipe = options.GetValueOrDefault("--classisland-pipe", ClassIslandProbe.DefaultPipeName);
if (pipeName.Length > 200 || classIslandPipe.Length > 200 || pipeName.IndexOfAny(['/', '\\', ':']) >= 0 || classIslandPipe.IndexOfAny(['/', '\\', ':']) >= 0)
{
    Console.Error.WriteLine("Invalid pipe name.");
    return 2;
}

if (monitorMode || bridgeMode)
{
    // A renewable stdin lease bounds orphan lifetime without periodically dropping a healthy IPC connection.
    long lastLease = Stopwatch.GetTimestamp();
    using var leaseTimer = new Timer(_ =>
    {
        if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastLease)) > TimeSpan.FromSeconds(8))
            Environment.Exit(124);
    }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    var leaseReader = new Thread(() =>
    {
        try
        {
            var input = Console.OpenStandardInput();
            while (input.ReadByte() != -1) Interlocked.Exchange(ref lastLease, Stopwatch.GetTimestamp());
        }
        catch (IOException) { }
        Environment.Exit(125); // The parent lease pipe closed, rather than timing out.
    }) { IsBackground = true, Name = "Host lease reader" };
    leaseReader.Start();
    var output = Console.OpenStandardOutput();
    Console.SetOut(Console.Error);
    if (bridgeMode)
        await ClassIslandSchoolClock.MonitorAsync(classIslandPipe,
            result => Protocol.WriteAsync(output, result, CancellationToken.None), CancellationToken.None);
    else
        await ClassIslandProbe.MonitorAsync(classIslandPipe,
            result => Protocol.WriteAsync(output, result, CancellationToken.None), CancellationToken.None);
    return 0;
}

if (workerMode || scheduleMode || calendarMode)
{
    if (!int.TryParse(options.GetValueOrDefault("--observe-ms", "0"), out int observeMs) || observeMs is < 0 or > 5000)
        return 2;
    // Bound orphan lifetime even if the Host itself crashes. The worker owns no external mutations.
    _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(20)); Environment.Exit(124); });
    var output = Console.OpenStandardOutput();
    Console.SetOut(Console.Error); // Third-party diagnostic output must not corrupt the binary frame.
    var result = calendarMode ? await ClassIslandCalendarProbe.ReadAsync(classIslandPipe, options.GetValueOrDefault("--school-date", "")) : scheduleMode ? await ClassIslandScheduleProbe.ReadAsync(classIslandPipe) : await ClassIslandProbe.ReadAsync(classIslandPipe, observeMs);
    await Protocol.WriteAsync(output, result, CancellationToken.None);
    return 0;
}

if (options.ContainsKey("--observe-ms") || options.ContainsKey("--school-date")) return 2;
var managedUninstall = ManagedUninstall.IsInstalled() ? new ManagedUninstall() : null;
if (managedUninstall is not null && (pipeName != PipeEndpoint.DefaultName || options.ContainsKey("--data-dir")))
{
    Console.Error.WriteLine("The installed Host requires its registered endpoint and policy location.");
    return 2;
}
FileStream? machinePolicyLease;
try { machinePolicyLease = managedUninstall?.AcquirePolicyLease(); }
catch (Exception error) when (ManagedUninstall.CheckFailure(error))
{
    Console.Error.WriteLine("The installed Host cannot open its protected policy store or another session owns it.");
    return 3;
}
using var heldMachinePolicy = machinePolicyLease;
bool verifySchoolPolicy = managedUninstall?.RequiresVerifiedPolicy() == true;
Func<string, bool>? canUseSchoolScope = managedUninstall is null ? null :
    scope => OperatingSystem.IsWindows() && managedUninstall.AllowsPolicyScope(scope);
string dataDirectory = options.GetValueOrDefault("--data-dir", GuardFiles.DataDirectory(pipeName));
HostCrashReport.Register(dataDirectory);
using var instance = new Mutex(false, $@"Local\{pipeName}.Host", out bool createdNew);
if (!createdNew)
{
    Console.Error.WriteLine("Host is already running for this pipe.");
    return 3;
}

using var shutdown = new CancellationTokenSource();
// Ctrl+C is a deliberate maintenance stop, not a crash.
ProcessStartInfo WorkerStart(bool monitor, int observeMs = 0, bool schedule = false, bool bridge = false, DateOnly? schoolDate = null)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = monitor
    };
    if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    start.ArgumentList.Add(schoolDate is not null ? "--calendar-worker" : bridge ? "--bridge-worker" : monitor ? "--monitor-worker" : schedule ? "--schedule-worker" : "--ipc-worker");
    start.ArgumentList.Add("--classisland-pipe");
    start.ArgumentList.Add(classIslandPipe);
    start.ArgumentList.Add("--observe-ms");
    start.ArgumentList.Add(observeMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
    if (schoolDate is { } date)
    {
        start.ArgumentList.Add("--school-date");
        start.ArgumentList.Add(date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }
    return start;
}
using var reader = new IsolatedStatusReader(query => WorkerStart(false, (int)query.ObservationWindow.TotalMilliseconds, query.IncludeSchedule, schoolDate: query.SchoolDate));
await using var monitor = new StatusMonitor(() => WorkerStart(true), Console.Error.WriteLine);
await using var schoolClock = new SchoolClockMonitor(() => WorkerStart(true, bridge: true), Console.Error.WriteLine);
var runtimeGate = new RuntimeOperationGate(coordinateDesktop: true);
await using var secRandom = new SecRandomService(dataDirectory, runtimeGate);
await using var launch = new LaunchService(dataDirectory, new ClassIslandLaunchTarget(), reader, runtimeGate: runtimeGate);
await using var touch = new TouchAssistService(() =>
{
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    start.ArgumentList.Add("--powerpoint-worker");
    return start;
});
var classroomStore = new ClassroomModeStore(dataDirectory);
// Load the independent N3 protection before the scheduler. No remote execute entry is exposed yet.
var remoteExamStore = new RemoteExamStore(dataDirectory);
var noiseManagement = new NoiseManagementStore(dataDirectory, null, managedUninstall?.PolicyDirectory, verifySchoolPolicy, canUseSchoolScope);
NoiseService? meterNoise = null;
var soundMeter = new SoundMeterService(() => OperatingSystem.IsWindows() ? new WindowsSoundMeterHid() : throw new PlatformNotSupportedException(),
    secret => meterNoise is null ? "MANAGEMENT_NOT_CONFIGURED" : meterNoise.VerifyCalibrationSecret(secret), () => meterNoise?.MeterUnavailable == true);
await using var noise = new NoiseService(id => OperatingSystem.IsWindows()
    ? new WasapiNoiseCapture(id) : throw new PlatformNotSupportedException(), WasapiNoiseCapture.Enumerate, directory: dataDirectory,
    management: noiseManagement,
    referenceCreate: id => OperatingSystem.IsWindows() ? WasapiNoiseCapture.CreateReference(id) : throw new PlatformNotSupportedException(),
    referencePaused: () => classroomStore.State.AutomaticPaused || remoteExamStore.State.AutomaticPaused || runtimeGate.Switching || runtimeGate.ExamRequested,
    referenceMeterOpen: soundMeter.OpenReferenceAsync);
meterNoise = noise;
await using var recording = new RecordingService(pipeName, dataDirectory, schoolClock.Snapshot,
    () => classroomStore.State.AutomaticPaused, () => remoteExamStore.State.AutomaticPaused, runtimeGate, classroomActions: noise);
await using var examAware = new ExamAwareService(dataDirectory, new ExamAwareTarget(), runtimeGate);
await using var classroom = new ClassroomModeService(classroomStore, new ClassroomModeEffects(launch, examAware, recording, reader), runtimeGate);
var studyDevices = new StudyDeviceService(() => OperatingSystem.IsWindows()
    ? WindowsStudyCameras.Enumerate() : [], dataDirectory, () => noise.CaptureBusy);
var noiseTransport = new NoiseTransport(noise, Path.Combine(dataDirectory, "npep"));
var edgeWebsitePolicy = OperatingSystem.IsWindows() ? new EdgeWebsitePolicy(dataDirectory, () =>
    OperatingSystem.IsWindows() ? new EdgeWebsitePolicyStore() : throw new PlatformNotSupportedException(),
    monitor.WebsitePhase) : null;
bool ManagedStartupRegistered() => OperatingSystem.IsWindows() &&
    new GuardTasks(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")), pipeName,
        options.GetValueOrDefault("--classisland-pipe")).ManagedStartupRegistered();
var schoolManagement = new SchoolManagementService(noise, studyDevices, Path.Combine(dataDirectory, "npep"), edgeWebsitePolicy,
    managedUninstall?.PolicyDirectory, verifySchoolPolicy, canUseSchoolScope,
    managedUninstall is null ? null : (scope, origin) => OperatingSystem.IsWindows() && managedUninstall.AllowsPolicyScope(scope, origin),
    ManagedStartupRegistered, OperatingSystem.IsWindows() && managedUninstall?.HasManagedBackgroundBinding() == true);
var studyClock = new StudyModeClock(() => classroom.Snapshot.Mode, schoolClock.Snapshot);
Func<bool> studyPaused = () => classroom.Snapshot.Phase != "Idle" || runtimeGate.Switching || runtimeGate.ExamRequested;
Func<bool> projecting = () => StudyProjection.Active(examAware.Snapshot());
await using var noiseSchedules = new NoiseScheduleService(noise, studyClock.Snapshot, studyPaused,
    Path.Combine(dataDirectory, "npep"), bindReports: noiseTransport.Bind, statisticsReady: () => noiseTransport.Available, mode: () => studyClock.Mode, studySession: noiseTransport.OwnStudySession);
noiseTransport.ManagementWindow = noiseSchedules.ProtectionWindow;
await using var studySettings = new StudySettingsService(studyClock.Snapshot, studyPaused, capture: noiseSchedules, mode: () => studyClock.Mode);
var noiseDisplay = new NoiseDisplayService(() => {
    var (s, p) = noise.ManagementSnapshot();
    var w = p.Protected ? noiseSchedules.ProtectionWindow(s.SessionId) : null;
    return (s, w is null ? null : new SchoolNoiseWindow(
        DateTimeOffset.Parse(w["start"]!.GetValue<string>() + "Z"), DateTimeOffset.Parse(w["end"]!.GetValue<string>() + "Z")));
}, () => classroom.Snapshot.AutomaticPaused || remoteExamStore.State.AutomaticPaused || runtimeGate.Switching || runtimeGate.ExamRequested,
    Path.Combine(dataDirectory, "npep"));
noiseTransport.Display = noiseDisplay;
var desktopInactivity = new DesktopInactivity();
await using var manualStudy=new ManualStudyService(noise,studySettings.DisplaySnapshot,
    noiseSchedules.ScheduledDue,
    Path.Combine(dataDirectory,"manual-study"), projection: projecting,
    displayLeadSeconds: () => new ManualStudyPreferencesStore(ManualStudyPreferencesStore.PathFor(pipeName)).Read().DisplayLeadSeconds,
    inactivity: desktopInactivity.Read, reportScope: () => studySettings.ManualReportScope, classroomTransition: studyPaused);
studySettings.ManualHomeworkNow = manualStudy.HomeworkNow;
var studyDisplay = new StudyDisplayService(studySettings.DisplaySnapshot, thresholds: noise.StudyThresholds, directory: Path.Combine(dataDirectory, "npep"),
    calibratedThresholds: noise.ResolveCalibration, disciplineClaimed: noise.RecordStudyReminder, projection: projecting, inactivity: desktopInactivity.Read)
{
    BanjianAccess = noise
};
await using var studyCaptureJournal = new StudyCaptureJournal(Path.Combine(dataDirectory, "diagnostics"));
await using var studyReportCheckpoints = new StudyReportCheckpointStore(Path.Combine(dataDirectory, "diagnostics"));
await using var studyReport = new StudyReportService(studySettings.DisplaySnapshot, noise.StudyReportSnapshot,
    observePolicy: (scope, version, session, policy) => noise.StudyThresholds(session, noise.ResolveCalibration(scope, version, policy)), projection: projecting,
    finishedStatistics: noise.FinishedStudyReport)
{
    CaptureDiagnostics = new(studyCaptureJournal.Record, () => studyCaptureJournal.Recent, noise.ScheduledCaptureSamples),
    Checkpoints = studyReportCheckpoints,
    RecoverySnapshot = studySettings.ReportSnapshot
};
studySettings.PresentationObservation = studyDisplay.ObservePresentation;
await using var studyPhotos = new StudyPhotoService(()=>manualStudy.Status().State is "Starting" or "Active"?manualStudy.PhotoSource():studySettings.DisplaySnapshot(), noise, studyDevices, StudyPhotoProcess.CaptureAsync,
    new StudyPhotoJournal(Path.Combine(dataDirectory, "npep", "photos"), NpepPhotoProtection.Protect));
studySettings.Photos = studyPhotos;
await using var studyExit=new StudyExitService(studySettings.DisplaySnapshot,noise.ClassroomProtection,studyPhotos,
    new StudyExitJournal(Path.Combine(dataDirectory,"npep","exit-events"),NpepPhotoProtection.Protect),resume:studyDisplay.ResumeAfterExitWarning);
await using var studyRecovery=new StudyRecoveryService(new GuardFiles(Path.Combine(dataDirectory,"guard")),studySettings.DisplaySnapshot,studyPhotos,
    new StudyExitJournal(Path.Combine(dataDirectory,"npep","recovery-events"),NpepPhotoProtection.Protect),resume:studyDisplay.ResumeAfterExitWarning);
studySettings.ExitEvents=new StudyExitEvents(studyExit,studyRecovery);
await using var guard = new GuardHostSession(new GuardFiles(Path.Combine(dataDirectory, "guard")), () =>
{
    var (state, protection) = noise.ManagementSnapshot();
    var schedule = noiseSchedules.Observe();
    return protection.Protected && state.State is "Active" or "Starting" && noiseSchedules.ProtectionWindow(state.SessionId) is not null &&
        schedule["clockReady"]?.GetValue<bool>() == true && schedule["leaseRemainingSeconds"]?.GetValue<int>() > 0 &&
        schedule["owner"]?.GetValue<string>() == "Schedule" && schedule["reason"]?.GetValue<string>() == "WINDOW_ACTIVE" &&
        !studyPaused();
}, noiseSchedules.GuardPlan, () =>
{
    if (!OperatingSystem.IsWindows()) return;
    var tasks = new GuardTasks(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")), pipeName, options.GetValueOrDefault("--classisland-pipe"));
    if (!tasks.GuardRunning()) tasks.Run("Guard");
}, () => schoolManagement.ManagedBackground);
bool PrepareGuardStop()
{
    var current=noise.Snapshot();
    return guard.ExpectedStop(current.State is "Starting" or "Active" or "Stopping" && noiseSchedules.ProtectionWindow(current.SessionId) is not null,
        holdManagedPreparationWindow: schoolManagement.ManagedBackground);
}
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    if (!schoolManagement.ManagedBackground && PrepareGuardStop()) shutdown.Cancel();
};
var remoteExamActions = new RemoteExamActions(launch, examAware, recording, classroom, new WindowsRemoteExamPlatform());
var remoteExam = new RemoteExamExecutor(remoteExamStore, runtimeGate, remoteExamActions);
string npepVersion = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "unknown";
async Task<IDisposable?> ReserveUpdateAsync(CancellationToken token)
{
    var runtime = runtimeGate.TryReserveMaintenance();
    if (runtime is null) return null;
    IDisposable? recorder = null;
    bool manual = false, audio = false, mode = false, owned = false;
    void Release()
    {
        if (mode) classroom.AbortShutdown();
        if (audio) noise.AbortShutdown();
        if (manual) manualStudy.CancelUpdateReservation();
        recorder?.Dispose(); runtime.Dispose();
    }
    try
    {
        recorder = await recording.ReserveIdleForRuntimeAsync(token);
        if (!(manual = manualStudy.ReserveIdleForUpdate()) || !(audio = noise.ReserveIdleForUpdate()) ||
            !(mode = classroom.BeginShutdown())) return null;
        owned = true;
        return new SchoolUpdateMaintenance.Reservation(Release);
    }
    catch (RemoteExamException) { return null; }
    finally { if (!owned) Release(); }
}
string? UpdateDeferral()
{
    var calendar = schoolClock.Snapshot();
    var studyState = studySettings.Snapshot();
    if (calendar.SchoolNow is {} now && (studyState.Next is {} next && next.Start >= now && next.Start - now < TimeSpan.FromMinutes(10) ||
        recording.Automatic.Next is {} upcoming && upcoming.Start >= now && upcoming.Start - now < TimeSpan.FromMinutes(10))) return "UPCOMING_ACTIVITY";
    return SchoolUpdateMaintenance.Deferral(calendar, studyState, manualStudy.Status(), recording.State, noise.CaptureBusy,
        classroom.Snapshot.Phase != "Idle" || studyClock.Mode == "Exam" || runtimeGate.Switching || runtimeGate.ExamRequested);
}
bool DesktopRunning()
{
    if (!Mutex.TryOpenExisting($@"Local\{pipeName}.App", out var app)) return false;
    app.Dispose(); return true;
}
Func<NpepState>? updateConnection = null;
string? LocalUpdateBlock()
{
    if (recording.State is not { Active: false, Phase: "Idle" or "Saved" }) return "RECORDING";
    if (noise.CaptureBusy || manualStudy.Status().State is not ("Idle" or "Ended" or "Cancelled") ||
        SchoolUpdateMaintenance.LocalStudyBusy(studySettings.DisplaySnapshot(), schoolManagement.ManagedBackground, updateConnection?.Invoke()))
        return "STUDY";
    return studyClock.Mode == "Exam" || classroom.Snapshot.Phase != "Idle" || runtimeGate.Switching || runtimeGate.ExamRequested
        ? "ACTIVITY" : null;
}
var updates = pipeName == PipeEndpoint.DefaultName && !options.ContainsKey("--data-dir")
    ? new SchoolUpdateMaintenance(UpdateDeferral, ReserveUpdateAsync, DesktopRunning, () => guard.ExpectedStop(false),
        guard.CancelExpectedStop, shutdown.Cancel, LocalUpdateBlock)
    : null;
await using var npep = new NpepRuntime(Path.Combine(dataDirectory, "npep"), npepVersion,
    () => new(Protocol.Version, Guid.Empty, "Succeeded", null, "已有本地缓存", SchoolClock: schoolClock.PeekSnapshot(),
        Recording: recording.State, Automatic: recording.Automatic, ExamAware: examAware.Snapshot(), ClassroomMode: classroom.Snapshot),
    new RemoteExamTransport(remoteExam, remoteExamActions, recording, classroom),
    new ExamPlanTransport(examAware, recording, classroom, new WindowsRemoteExamPlatform()), noiseTransport, noiseSchedules, studySettings,schoolManagement, updates,
    managedUninstall is null ? null : managedUninstall.ObserveBinding);
updateConnection = npep.Snapshot;
async Task RecoverLegacyUninstall()
{
    if (managedUninstall is null || npep.LegacyUninstallFingerprint is null) return;
    using var retry = new PeriodicTimer(TimeSpan.FromSeconds(15));
    do
    {
        try { await managedUninstall.RecoverLegacyBindingAsync(npep, shutdown.Token); return; }
        catch (NpepException error) when (error.Code is "UNINSTALL_LEGACY_EVIDENCE_REQUIRED" or "UNINSTALL_BINDING_CHANGED") { return; }
        catch (Exception error) when (ManagedUninstall.CheckFailure(error)) { }
        try { if (!await retry.WaitForNextTickAsync(shutdown.Token)) return; }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
    } while (!shutdown.IsCancellationRequested);
}
var legacyRecovery = RecoverLegacyUninstall();
var seatingUploads = new StudySeatingUploadService(pipeName, () => studySettings.DisplaySnapshot().State, npep.PrepareSeatingUploadAsync,
    npep.PublishSeatingAsync, verifyBinding: npep.VerifySeatingBindingAsync);
var websiteClock = schoolManagement.RunWebsitePolicyClockAsync(shutdown.Token);
try
{
    var serving = new PipeServer(pipeName, reader, Console.Error.WriteLine, monitor, shutdown.Cancel, launch, touch, schoolClock, recording, examAware, classroom, npep,
        runtimeGate, remoteExam, noise, secRandom, noiseDisplay, PrepareGuardStop, studySettings, studyDisplay, studyDevices, soundMeter, studyPhotos, studyExit, studyReport, manualStudy,studyRecovery,seatingUploads,updates,schoolManagement,managedUninstall).RunAsync(shutdown.Token);
    // RunAsync binds the accept loops before yielding. Do not announce failed startup as ready.
    if (!serving.IsCompleted)
    {
        _ = PipeServer.ServeVersionAsync(pipeName, shutdown.Token);
        Console.WriteLine($"Host ready: {pipeName}");
    }
    await serving;
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Host transport failed: {ex.GetType().Name}");
    return 1;
}
finally
{
    await shutdown.CancelAsync();
    await websiteClock;
    await legacyRecovery;
}
