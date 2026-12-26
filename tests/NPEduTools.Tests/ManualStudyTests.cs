using System.Text.Json;
using NPEduTools.Contracts;
using NPEduTools.Core;
using NPEduTools.Host;
namespace NPEduTools.Tests;

public sealed partial class ManualStudyTests
{
    private sealed class Clock:TimeProvider
    {
        public long Ms;public DateTimeOffset Base=DateTimeOffset.Parse("2026-10-11T10:00:00Z");
        public override long TimestampFrequency=>1000;public override long GetTimestamp()=>Ms;public override DateTimeOffset GetUtcNow()=>Base.AddMilliseconds(Ms);
        public override ITimer CreateTimer(TimerCallback c,object? s,TimeSpan d,TimeSpan p)=>new Timer();
        private sealed class Timer:ITimer{public bool Change(TimeSpan d,TimeSpan p)=>true;public void Dispose(){}public ValueTask DisposeAsync()=>ValueTask.CompletedTask;}
    }
    private sealed class Capture:INoiseCapture
    {
        public string DeviceName=>"Synthetic; no microphone";public bool Disposed;
        public event Action<NoiseFrame>? Frame;public event Action<string>? Failed{add{}remove{}}
        public void Start(){}public void Dispose()=>Disposed=true;
        public void Sample()=>Frame?.Invoke(new(.1,.0001,.01,0,false));
    }
    private sealed class Fixture:IAsyncDisposable
    {
        public readonly Clock Time=new();public readonly List<Capture> Captures=[];
        public readonly string Folder=Path.Combine(Path.GetTempPath(),"manual-study-test-"+Guid.NewGuid());
        public bool Blocked=false;public bool Switching;public int Lead=120;public long LastInput;public Func<int>? ReadLead;public readonly NoiseService Noise;public readonly ManualStudyService Manual;
        public (string? Scope, bool Selected, StudyHostState State) School = (null, false,
            new(null,"UNAVAILABLE","","","Outside","",false,null,null,null,null));
        public Fixture(bool managed = false, Func<string?>? reportScope = null)
        {
            Noise=new(_=>{var c=new Capture();Captures.Add(c);return c;},()=>[new("mic","Synthetic")],Time,
                management: managed ? new NoiseManagementStore(Path.Combine(Folder,"management"), Time) : null);
            Manual=new(Noise,()=>School,()=>Blocked,Folder,Time,false,displayLeadSeconds:()=>ReadLead?.Invoke()??Lead,
                inactivity:()=>TimeSpan.FromMilliseconds(Time.Ms-LastInput), reportScope: reportScope, classroomTransition:()=>Switching);
        }
        public HostResponse Start(DateTimeOffset? start=null,DateTimeOffset? end=null,int? hide=600)
        {var s=Manual.Status();return Manual.Handle(new(1,Guid.NewGuid(),"manual.study.command",ManualStudy:new("start",s.InstanceId,s.Revision,DeviceId:"mic",StartUtc:start,EndUtc:end,HideSeconds:hide)));}
        public HostRequest End(ManualStudyState s)=>new(1,Guid.NewGuid(),"manual.study.command",ManualStudy:new("end",s.InstanceId,s.Revision,s.SessionId));
        public async Task Active(){for(int i=0;i<100;i++){Manual.Tick();if(Noise.Snapshot().State=="Active"){Captures.Last().Sample();Manual.Tick();return;}await Task.Delay(10);}Assert.Fail("Synthetic capture did not start");}
        public async Task Ended(){for(int i=0;i<100 && Manual.Status().State!="Ended";i++)await Task.Delay(10);Assert.Equal("Ended",Manual.Status().State);}
        public async ValueTask DisposeAsync(){await Noise.DisposeAsync();await Manual.DisposeAsync();if(Directory.Exists(Folder)){Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar),Path.GetDirectoryName(Path.GetFullPath(Folder)));Directory.Delete(Folder,true);}}
    }
    [Fact]
    public async Task Cancellation_in_flight_cannot_stop_the_same_session_after_it_starts()
    {
        await using var f = new Fixture();
        var start = f.Time.GetUtcNow().AddMinutes(1);
        Assert.Equal("Succeeded", f.Start(start, start.AddMinutes(30)).Outcome);
        var reservation = f.Manual.Status();
        Assert.Equal("Preparing", reservation.State);
        var cancel = f.End(reservation);

        // Arrival at the deadline must advance the phase before the version check.
        f.Time.Ms += 60000;
        var reply = f.Manual.Handle(cancel);
        Assert.Equal("Rejected", reply.Outcome);
        Assert.Equal("MANUAL_STATE_CHANGED", reply.ErrorCode);
        await f.Active();
        var running = f.Manual.Status();
        Assert.Equal(reservation.SessionId, running.SessionId);
        Assert.True(running.Revision > reservation.Revision);
        Assert.Equal("Active", running.State);
        Assert.Equal("Succeeded", f.Manual.Handle(f.End(running)).Outcome);
        await f.Ended();
    }

    [Fact]
    public async Task End_in_flight_cannot_stop_a_replacement_manual_study()
    {
        await using var f = new Fixture();
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        var first = f.Manual.Status();
        var delayed = f.End(first);
        Assert.Equal("Succeeded", f.Manual.Handle(f.End(first)).Outcome);
        await f.Ended();
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        var second = f.Manual.Status();
        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.Equal("MANUAL_STATE_CHANGED", f.Manual.Handle(delayed).ErrorCode);
        Assert.Equal(second, f.Manual.Status());
        Assert.Equal("Active", f.Noise.Snapshot().State);
        Assert.Equal("Succeeded", f.Manual.Handle(f.End(second)).Outcome);
        await f.Ended();
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Background_manual_study_counts_thresholds_without_display_or_photography(bool reserved)
    {
        await using var f = new Fixture();
        var policy = new StudyNoise(true, -45, -55, 600, 3);
        var settings = new StudySettings(new("Asia/Shanghai", "2026-10-01", null, [], []), new("StatusTrend", 600),
            new(false, "OwnClass", [], 60), policy, new(false, 3, 30, 30, true, false));
        f.School = ("synthetic-class", true, new("version-a", "APPLIED", "", "", "Outside", "OUTSIDE_WINDOW", true,
            null, null, null, settings));
        var start = f.Time.GetUtcNow().AddMinutes(reserved ? 5 : 0);
        Assert.Equal("Succeeded", f.Start(start, start.AddMinutes(1)).Outcome);
        if (reserved) { Assert.Empty(f.Captures); f.Time.Ms += 300000; }
        await f.Active();
        var before = f.Noise.StudyReportSnapshot()!;
        // Drive only Host ticks and synthetic frames; never read Display or use a photo observer.
        for (int i = 0; i < 50; i++) { f.Time.Ms += 100; f.Captures[0].Sample(); f.Manual.Tick(); }
        var after = f.Noise.StudyReportSnapshot()!;
        Assert.Equal(5, after.Raw.ThresholdSampledSeconds - before.Raw.ThresholdSampledSeconds, 6);
        Assert.Equal(5, after.Raw.HighSeconds - before.Raw.HighSeconds, 6);
        Assert.Equal(5, after.Raw.MediumSeconds - before.Raw.MediumSeconds, 6);
        f.School = f.School with { State = f.School.State with { Version = "version-b",
            Settings = settings with { Noise = policy with { RedLineDbfs = -30 } } } };
        f.Manual.Tick();
        for (int i = 0; i < 10; i++) { f.Time.Ms += 100; f.Captures[0].Sample(); f.Manual.Tick(); }
        var updated = f.Noise.StudyReportSnapshot()!;
        Assert.Equal(after.Raw.HighSeconds, updated.Raw.HighSeconds, 6);
        Assert.Equal(1, updated.Raw.MediumSeconds - after.Raw.MediumSeconds, 6);
        Assert.Single(f.Captures); Assert.Equal("Active", f.Noise.Snapshot().State);
        Assert.Equal("Succeeded", f.Manual.Handle(f.End(f.Manual.Status())).Outcome); await f.Ended();
        var report = f.Manual.Report().Data!;
        Assert.True(report.Complete); Assert.Equal("dBFS", report.Raw.Unit);
        Assert.Equal(after.Raw.HighSeconds, report.Raw.HighSeconds, 6);
    }

    [Fact]
    public async Task Consecutive_manual_reports_keep_Host_identity_but_have_distinct_session_versions()
    {
        await using var f = new Fixture();
        async Task<StudyReportState> Finish()
        {
            Assert.Equal("Succeeded", f.Start().Outcome); await f.Active();
            f.Time.Ms += 6000; f.Captures.Last().Sample(); f.Manual.Tick();
            Assert.Equal("Succeeded", f.Manual.Handle(f.End(f.Manual.Status())).Outcome); await f.Ended();
            f.Time.Ms += 5000;
            var report = f.Manual.Report(); Assert.True(report.Available); return report;
        }
        var first = await Finish(); var second = await Finish();
        Assert.Equal(first.InstanceId, second.InstanceId);
        Assert.NotEqual(first.Version, second.Version);
        Assert.NotEqual(first.Data!.Window, second.Data!.Window);
    }

    [Fact]
    public async Task Immediate_start_shares_noise_device_has_no_planned_progress_and_ends_with_a_saved_report()
    {
        await using var f=new Fixture();Assert.Equal("Succeeded",f.Start().Outcome);await f.Active();
        Assert.False(f.Noise.Protection().Protected);var state=f.Manual.Display.Snapshot();Assert.NotNull(state.Manual);Assert.False(state.Manual.HasPlannedEnd);Assert.Equal("Manual",state.Execution!.Owner);Assert.Null(state.Seating);
        f.Time.Ms=6000;f.Captures.Last().Sample();f.Manual.Tick();var end=f.End(f.Manual.Status());Assert.Null(Protocol.Validate(end));Assert.Equal("Succeeded",f.Manual.Handle(end).Outcome);await f.Ended();
        f.Time.Ms+=5000;Assert.True(f.Manual.Report().Available);Assert.True(f.Manual.Report().Data!.Complete);
        var file=Assert.Single(Directory.GetFiles(f.Folder,"*.json"));Assert.Contains("Manual",File.ReadAllText(file));Assert.Contains("dBFS",File.ReadAllText(file));
        f.Time.Ms+=300000;Assert.False(f.Manual.Report().Available);
    }
    [Fact]
    public async Task Future_reservation_prepares_two_minutes_before_start_and_does_not_open_microphone_early()
    {
        await using var f=new Fixture();var start=f.Time.GetUtcNow().AddMinutes(5);Assert.Equal("Succeeded",f.Start(start,start.AddMinutes(30)).Outcome);
        Assert.Equal("Waiting",f.Manual.Status().State);Assert.Empty(f.Captures);
        f.Time.Ms=180000;f.Manual.Tick();Assert.Equal("Preparing",f.Manual.Display.Snapshot().Phase);Assert.Empty(f.Captures);
        f.Time.Ms=300000;f.Manual.Tick();await f.Active();Assert.Single(f.Captures);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Earlier_lesson_or_mode_switch_yields_the_preview_without_losing_the_reservation(bool switching)
    {
        await using var f = new Fixture();
        var start = f.Time.GetUtcNow().AddHours(8);
        var reservation = f.Start(start, start.AddHours(2)).ManualStudy!;
        Assert.Equal("Waiting", reservation.State);
        void Occupied(bool occupied)
        {
            f.Switching = switching && occupied;
            f.Blocked = !switching && occupied;
            f.Manual.Tick();
        }
        f.Time.Ms = 3600000;
        Occupied(true);
        Assert.Equal(reservation, f.Manual.Status());
        f.Time.Ms = 7200000;
        Occupied(false);
        Assert.Equal(reservation, f.Manual.Status());

        f.Time.Ms = 8 * 3600000 - 120000;
        f.Manual.Tick();
        Assert.True(f.Manual.Display.Snapshot().Display!.Available);
        Occupied(true);
        Assert.Equal(reservation, f.Manual.Status());
        Assert.False(f.Manual.Display.Snapshot().Display!.Available);
        Assert.Null(f.Manual.HomeworkNow());
        f.Time.Ms += 60000;
        Occupied(false);
        Assert.Equal("Preparing", f.Manual.Status().State);
        Assert.True(f.Manual.Display.Snapshot().Display!.Available);
        Assert.Empty(f.Captures);
        f.Time.Ms += 60000;
        await f.Active();
        Assert.Equal(reservation.SessionId, f.Noise.Snapshot().SessionId);
        Assert.Single(f.Captures);
    }
    [Theory]
    [InlineData("Preparing")] [InlineData("Active")]
    public async Task School_display_can_take_priority_before_its_microphone_is_due(string phase)
    {
        await using var f = new Fixture();
        var reservation = f.Start(f.Time.GetUtcNow().AddMinutes(5)).ManualStudy!;
        f.School = (Scope, true, f.School.State with { PolicyState = "APPLIED", ClockReady = true, Phase = phase });
        f.Time.Ms = 180000;
        f.Manual.Tick();
        Assert.Equal(reservation, f.Manual.Status());
        Assert.False(f.Manual.Display.Snapshot().Display!.Available);
        Assert.Null(f.Manual.HomeworkNow());
        f.School = f.School with { State = f.School.State with { Phase = "Outside" } };
        f.Manual.Tick();
        Assert.True(f.Manual.Display.Snapshot().Display!.Available);
        Assert.Empty(f.Captures);
    }
    [Theory]
    [InlineData(false, "ScheduledTakeover")] [InlineData(true, "ClassroomTransition")]
    public async Task Conflict_at_start_cancels_once_with_the_correct_reason(bool switching, string reason)
    {
        await using var f = new Fixture();
        var reservation = f.Start(f.Time.GetUtcNow().AddMinutes(1)).ManualStudy!;
        f.Switching = switching;
        f.Blocked = !switching;
        f.Time.Ms = 60000;
        f.Manual.Tick();
        var cancelled = f.Manual.Status();
        Assert.Equal("Cancelled", cancelled.State);
        Assert.Equal(reason, cancelled.Reason);
        Assert.Equal(reservation.SessionId, cancelled.SessionId);
        Assert.True(cancelled.Revision > reservation.Revision);
        f.Switching = f.Blocked = false;
        f.Time.Ms += 1000;
        f.Manual.Tick();
        Assert.Equal(cancelled, f.Manual.Status());
        Assert.Empty(f.Captures);
    }
    [Fact]
    public async Task Mode_switch_interrupts_capture_without_showing_the_report_over_the_transition()
    {
        await using var f = new Fixture();
        Assert.Equal("Succeeded", f.Start().Outcome);
        await f.Active();
        f.Switching = true;
        f.Manual.Tick();
        await f.Ended();
        Assert.Equal("ClassroomTransition", f.Manual.Status().Reason);
        f.Time.Ms += 6000;
        var report = f.Manual.Report();
        Assert.False(report.Available);
        Assert.Contains(report.Data!.Notes, line => line.Contains("切换课堂模式"));
        Assert.True(Assert.Single(f.Captures).Disposed);
    }
    [Fact]
    public async Task Local_lead_is_frozen_per_reservation_and_only_presentation_starts_early()
    {
        await using var f=new Fixture();f.Lead=300;var start=f.Time.GetUtcNow().AddMinutes(8);f.Start(start,start.AddMinutes(30));f.Lead=0;
        f.Time.Ms=179999;f.Manual.Tick();Assert.Equal("Waiting",f.Manual.Status().State);
        f.Time.Ms=180000;f.Manual.Tick();Assert.Equal("Preparing",f.Manual.Status().State);Assert.Empty(f.Captures);Assert.Equal(300,f.Manual.Status().DisplayLeadSeconds);
        f.Time.Ms=480000;f.Manual.Tick();await f.Active();Assert.Single(f.Captures);
    }
    [Fact]
    public async Task Reservation_inside_lead_opens_immediately_with_short_preparation_but_no_early_sensor()
    {
        await using var f=new Fixture();var start=f.Time.GetUtcNow().AddSeconds(3);f.Start(start);Assert.Equal("Preparing",f.Manual.Status().State);
        Assert.Equal(3,f.Manual.Status().DisplayLeadSeconds);Assert.Empty(f.Captures);
        f.Time.Ms=3000;f.Manual.Tick();await f.Active();Assert.Single(f.Captures);
    }
    [Theory]
    [InlineData("range")][InlineData("version")][InlineData("size")][InlineData("json")]
    public async Task Invalid_local_preference_rejects_start_without_throwing_or_touching_device_and_preserves_file(string kind)
    {
        await using var f=new Fixture();Directory.CreateDirectory(f.Folder);
        string path=Path.Combine(f.Folder,"preferences.json");
        string content=kind switch {"range"=>"{\"Version\":1,\"DisplayLeadSeconds\":-1}","version"=>"{\"Version\":2,\"DisplayLeadSeconds\":120}","size"=>new string(' ',4097),_=>"{"};
        File.WriteAllText(path,content);f.ReadLead=()=>new ManualStudyPreferencesStore(path).Read().DisplayLeadSeconds;
        var reply=f.Start();Assert.Equal("Rejected",reply.Outcome);Assert.Equal("MANUAL_PREFERENCES_UNAVAILABLE",reply.ErrorCode);
        Assert.Equal("Idle",f.Manual.Status().State);Assert.Empty(f.Captures);Assert.Equal(content,File.ReadAllText(path));
        new ManualStudyPreferencesStore(path).Save(new(DisplayLeadSeconds:90));
        Assert.Equal("Succeeded",f.Start(f.Time.GetUtcNow().AddMinutes(5)).Outcome);Assert.Equal(90,f.Manual.Status().DisplayLeadSeconds);Assert.Empty(f.Captures);
    }
    [Theory]
    [InlineData(0)][InlineData(-1)][InlineData(181)]
    public async Task End_must_follow_start_and_arrangement_cannot_exceed_three_hours(int minutes)
    {await using var f=new Fixture();Assert.Equal("MANUAL_TIME_INVALID",f.Start(end:f.Time.GetUtcNow().AddMinutes(minutes)).ErrorCode);Assert.Empty(f.Captures);}
    [Theory]
    [InlineData(21, 0, false)] [InlineData(22, 0, false)] [InlineData(23, 59, false)]
    [InlineData(21, 0, true)] [InlineData(22, 0, true)] [InlineData(23, 59, true)]
    public async Task Far_future_start_is_rejected_before_computing_a_default_end_and_does_not_poison_retry(int hour, int minute, bool plannedEnd)
    {
        await using var f = new Fixture();
        var state = f.Manual.Status();
        var start = new DateTimeOffset(9999, 12, 31, hour, minute, 0, TimeSpan.Zero);
        var request = new HostRequest(1, Guid.NewGuid(), "manual.study.command", ManualStudy:
            new("start", state.InstanceId, state.Revision, DeviceId: "mic", StartUtc: start,
                EndUtc: plannedEnd ? start.AddSeconds(30) : null));
        Assert.Null(Protocol.Validate(request));
        var reply = f.Manual.Handle(request);
        Assert.Equal("Rejected", reply.Outcome); Assert.Equal("MANUAL_TIME_INVALID", reply.ErrorCode);
        Assert.Equal(state, f.Manual.Status()); Assert.Empty(f.Captures);
        Assert.Equal("Succeeded", f.Start(start: f.Time.GetUtcNow().AddMinutes(5)).Outcome);
        Assert.Equal("Waiting", f.Manual.Status().State); Assert.Empty(f.Captures);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Clock_near_maximum_date_rejects_unrepresentable_default_end_but_accepts_a_valid_explicit_reservation(bool plannedEnd)
    {
        await using var f = new Fixture();
        f.Time.Base = new DateTimeOffset(9999, 12, 31, 21, 0, 0, TimeSpan.Zero);
        var start = f.Time.GetUtcNow().AddMinutes(5);
        var reply = f.Start(start, plannedEnd ? start.AddMinutes(1) : null);
        Assert.Equal(plannedEnd ? "Succeeded" : "Rejected", reply.Outcome);
        Assert.Equal(plannedEnd ? null : "MANUAL_TIME_INVALID", reply.ErrorCode);
        Assert.Equal(plannedEnd ? "Waiting" : "Idle", f.Manual.Status().State);
        Assert.Empty(f.Captures);
    }
    [Fact]
    public async Task Blank_end_stops_at_three_hour_limit_using_monotonic_time()
    {
        await using var f=new Fixture();f.Start();await f.Active();f.Time.Ms=10800000;f.Manual.Tick();await f.Ended();Assert.Equal("ThreeHourLimit",f.Manual.Status().Reason);Assert.True(f.Captures[0].Disposed);
    }
    [Theory]
    [InlineData(600)][InlineData(null)]
    public async Task Hide_is_session_bound_and_keeps_capture_alive_without_renewing_on_duplicates(int? seconds)
    {
        await using var f=new Fixture();f.Start(hide:seconds);await f.Active();var s=f.Manual.Display.Snapshot();
        var request=new HostRequest(1,Guid.NewGuid(),"manual.study.hide",StudyHide:new(s.Display!.InstanceId,s.Version!,s.Window!));Assert.Null(Protocol.Validate(request));
        var hidden=f.Manual.Display.Handle(request with{Capability="study.hide"}).Study!;Assert.False(hidden.Display!.Available);Assert.Equal(seconds??10801,hidden.Display.HiddenRemainingSeconds);
        f.Time.Ms=1000;f.Captures.Last().Sample();var duplicate=f.Manual.Display.Handle(request with{Capability="study.hide"}).Study!;Assert.Equal(seconds is null?10801:599,duplicate.Display!.HiddenRemainingSeconds);
        Assert.Equal("Active",f.Noise.Snapshot().State);f.Time.Ms=601000;f.Captures.Last().Sample();Assert.Equal(seconds is not null,f.Manual.Display.Snapshot().Display!.Available);
    }
    private static HostRequest DisplayCommand(StudyHostState state, string capability = "study.hide") =>
        new(Protocol.Version, Guid.NewGuid(), capability, StudyHide: new(state.Display!.InstanceId, state.Version!, state.Window!));

    [Fact]
    public async Task Hide_acknowledges_the_checked_preview_even_if_next_sample_is_the_actual_start()
    {
        await using var f = new Fixture();
        var start = f.Time.GetUtcNow().AddMinutes(1);
        f.Start(start, start.AddHours(1), hide: 120);
        var planned = f.Manual.Source();
        f.Time.Ms = 60200;
        await f.Active();
        var started = f.Manual.Source();
        Assert.NotEqual(planned.State.Window, started.State.Window);

        int samples = 0;
        var display = new StudyDisplayService(() => ++samples <= 2 ? planned : started, f.Time);
        var preview = display.Snapshot();
        var response = display.Handle(DisplayCommand(preview));
        Assert.Equal("Succeeded", response.Outcome);
        Assert.Equal(preview.Window, response.Study!.Window);
        Assert.Equal(preview.Display!.InstanceId, response.Study.Display!.InstanceId);
        Assert.False(response.Study.Display.Available);
        Assert.Equal(120, response.Study.Display.HiddenRemainingSeconds);
        var active = display.Snapshot();
        Assert.Equal(started.State.Window, active.Window);
        Assert.False(active.Display!.Available);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Hide_cannot_take_effect_after_deselection_or_projection_takeover(bool selected, bool projecting)
    {
        await using var f = new Fixture();
        f.Start(f.Time.GetUtcNow().AddMinutes(1));
        var planned = f.Manual.Source();
        bool changed = false;
        var display = new StudyDisplayService(() => (planned.Scope, !changed || selected, planned.State),
            f.Time, projection: () => changed && projecting);
        var preview = display.Snapshot();
        changed = true;
        Assert.Equal("STUDY_STATE_CHANGED", display.Handle(DisplayCommand(preview)).ErrorCode);
        changed = false;
        Assert.True(display.Snapshot().Display!.Available);
        Assert.Empty(f.Captures);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(120)]
    public async Task Hidden_manual_preview_stays_hidden_when_capture_starts_one_tick_late_and_can_be_restored(int? seconds)
    {
        await using var f = new Fixture();
        var start = f.Time.GetUtcNow().AddMinutes(1);
        var reservation = f.Start(start, start.AddHours(1), hide: seconds).ManualStudy!;
        var preview = f.Manual.Display.Snapshot();
        Assert.Equal("Preparing", preview.Phase);
        Assert.True(preview.Display!.Available);
        var hide = DisplayCommand(preview);
        Assert.Null(Protocol.Validate(hide with { Capability = "manual.study.hide" }));
        var hidden = f.Manual.Display.Handle(hide);
        Assert.Equal("Succeeded", hidden.Outcome);
        Assert.False(hidden.Study!.Display!.Available);
        Assert.Equal(reservation, f.Manual.Status());
        Assert.Empty(f.Captures);

        // The Host replaces the planned start with the real start on its first due tick.
        f.Time.Ms = 60200;
        await f.Active();
        var active = f.Manual.Display.Snapshot();
        Assert.Equal(preview.Window!.Start.AddMilliseconds(200), active.Window!.Start);
        Assert.Equal(reservation.SessionId, active.Manual!.SessionId);
        Assert.Equal("Active", active.Manual.State);
        Assert.False(active.Display!.Available);
        Assert.Equal(seconds is null ? 10801d : 59.8, active.Display.HiddenRemainingSeconds, 6);

        var shown = f.Manual.Display.Handle(DisplayCommand(active, "study.show"));
        Assert.Equal("Succeeded", shown.Outcome);
        Assert.True(shown.Study!.Display!.Available);
        Assert.Equal(0, shown.Study.Display.HiddenRemainingSeconds);
        Assert.Equal(reservation.SessionId, f.Noise.Snapshot().SessionId);
        Assert.Equal("Active", f.Noise.Snapshot().State);
        Assert.False(Assert.Single(f.Captures).Disposed);
    }

    [Fact]
    public async Task New_reservation_for_the_same_times_does_not_inherit_a_hidden_preview()
    {
        await using var f = new Fixture();
        var start = f.Time.GetUtcNow().AddMinutes(1);
        var first = f.Start(start, hide: null).ManualStudy!;
        var preview = f.Manual.Display.Snapshot();
        Assert.Equal("Succeeded", f.Manual.Display.Handle(DisplayCommand(preview)).Outcome);
        Assert.False(f.Manual.Display.Snapshot().Display!.Available);
        Assert.Equal("Cancelled", f.Manual.Handle(f.End(first)).ManualStudy!.State);

        var second = f.Start(start, hide: null).ManualStudy!;
        var replacement = f.Manual.Display.Snapshot();
        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.Equal(preview.Window, replacement.Window);
        Assert.Equal("Preparing", replacement.Phase);
        Assert.True(replacement.Display!.Available);
        Assert.Equal(0, replacement.Display.HiddenRemainingSeconds);
        Assert.Equal("STUDY_STATE_CHANGED", f.Manual.Display.Handle(DisplayCommand(preview)).ErrorCode);
        Assert.True(f.Manual.Display.Snapshot().Display!.Available);
        Assert.Empty(f.Captures);
    }

    [Fact]
    public void School_preparation_still_rejects_temporary_hide()
    {
        var clock = new Clock();
        var now = clock.GetUtcNow();
        var school = new StudyHostState(Version, "APPLIED", "INTEGRATED", "WAITING", "Preparing", "PREPARING",
            true, now, new(now.AddMinutes(1), now.AddHours(1)), null, null);
        var display = new StudyDisplayService(() => (Scope, true, school), clock);
        var preview = display.Snapshot();
        Assert.True(preview.Display!.Available);
        Assert.Equal("STUDY_STATE_CHANGED", display.Handle(DisplayCommand(preview)).ErrorCode);
        Assert.True(display.Snapshot().Display!.Available);
    }

    private sealed class NoSchoolRead : ILessonStatusReader
    {
        public Task<StatusResult> ReadAsync(StatusQuery query, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No physical bridge allowed");
    }
    [Fact, System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Return_pipe_restores_manual_display_without_restarting_capture()
    {
        await using var f = new Fixture(); f.Start(hide: null); await f.Active();
        var session = f.Noise.Snapshot().SessionId;
        string pipe = "NPEduTools.Test.manual-return." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var serving = new PipeServer(pipe, new NoSchoolRead(), _ => { }, noise: f.Noise, manualStudy: f.Manual).RunAsync(stop.Token);
        try
        {
            var state = (await HostClient.RequestAsync(pipe, "manual.study.status", stop.Token)).Study!;
            var hide = new HostRequest(1, Guid.NewGuid(), "manual.study.hide", StudyHide: new(state.Display!.InstanceId, state.Version!, state.Window!));
            Assert.Equal("Succeeded", (await HostClient.RequestAsync(pipe, hide, stop.Token)).Outcome);
            var shown = await HostClient.RequestAsync(pipe, hide with { Capability = "manual.study.show", RequestId = Guid.NewGuid() }, stop.Token);
            Assert.Equal("Succeeded", shown.Outcome); Assert.True(shown.Study!.Display!.Available);
            Assert.Single(f.Captures); Assert.Equal(session, f.Noise.Snapshot().SessionId); Assert.Equal("Active", f.Noise.Snapshot().State);
        }
        finally { await stop.CancelAsync(); await serving; }
    }
    [Fact]
    public async Task Scheduled_takeover_saves_manual_report_and_old_end_cannot_stop_new_scheduled_capture()
    {
        await using var f=new Fixture();f.Start();await f.Active();var old=f.End(f.Manual.Status());
        f.Noise.SetScheduledPriority(true);await f.Ended();Assert.Equal("ScheduledTakeover",f.Manual.Status().Reason);Assert.False(f.Manual.Report().Available);
        for(int i=0;i<100 && f.Noise.CaptureBusy;i++)await Task.Delay(10);
        var scheduled=Guid.NewGuid();Assert.Equal("Accepted",f.Noise.StartScheduled(scheduled).Outcome);
        for(int i=0;i<100 && f.Noise.Snapshot().State!="Active";i++)await Task.Delay(10);
        Assert.Equal("MANUAL_STATE_CHANGED",f.Manual.Handle(old).ErrorCode);Assert.Equal(scheduled,f.Noise.Snapshot().SessionId);Assert.Equal("Active",f.Noise.Snapshot().State);
        Assert.Equal(2,f.Captures.Count);Assert.True(f.Captures[0].Disposed);Assert.False(f.Captures[1].Disposed);
    }
    [Theory]
    [InlineData(120)] [InlineData(600)] [InlineData(null)]
    public async Task Manual_desktop_activity_keeps_synthetic_capture_alive_and_delays_only_presentation(int? seconds)
    {
        await using var f=new Fixture();f.Start(hide:seconds);await f.Active();var state=f.Manual.Display.Snapshot();
        f.Manual.Display.Handle(new(1,Guid.NewGuid(),"study.hide",StudyHide:new(state.Display!.InstanceId,state.Version!,state.Window!)));
        f.Time.Ms=700000;f.LastInput=f.Time.Ms;f.Captures.Last().Sample();
        Assert.False(f.Manual.Display.Snapshot().Display!.Available);Assert.Equal("Active",f.Noise.Snapshot().State);
        f.Time.Ms+=(seconds??600)*1000L;f.Captures.Last().Sample();
        Assert.Equal(seconds is not null,f.Manual.Display.Snapshot().Display!.Available);
        Assert.Equal("Active",f.Noise.Snapshot().State);
    }
    [Fact]
    public async Task Command_retry_returns_fresh_noise_and_reusing_id_with_changed_body_is_rejected()
    {
        await using var f=new Fixture();var s=f.Manual.Status();var request=new HostRequest(1,Guid.NewGuid(),"manual.study.command",ManualStudy:new("start",s.InstanceId,s.Revision,DeviceId:"mic"));
        f.Manual.Handle(request);await f.Active();Assert.Equal("Active",f.Manual.Handle(request).Noise!.State);
        Assert.Equal("MANUAL_REQUEST_CONFLICT",f.Manual.Handle(request with{ManualStudy=request.ManualStudy! with{HideSeconds=null}}).ErrorCode);
        Assert.Single(f.Captures);
    }
    [Fact]
    public async Task Graceful_background_exit_saves_manual_report_and_never_restores_capture()
    {
        await using var f=new Fixture();f.Start();await f.Active();f.Time.Ms=6000;f.Captures.Last().Sample();
        await f.Manual.DisposeAsync();Assert.Equal("Ended",f.Manual.Status().State);Assert.Equal("BackgroundExit",f.Manual.Status().Reason);
        Assert.Contains("BackgroundExit",File.ReadAllText(Assert.Single(Directory.GetFiles(f.Folder,"*.json"))));
        Assert.Equal("Manual", f.Manual.Report().Data!.Mode);
        Assert.Equal("Windows", f.Manual.Report().Data!.ClockSource);
    }
    [Fact]
    public async Task Restart_does_not_restore_a_manual_reservation_or_capture()
    {
        await using var f=new Fixture();f.Start(f.Time.GetUtcNow().AddMinutes(5));await using var second=new ManualStudyService(f.Noise,()=>f.Manual.Source(),()=>false,f.Folder,f.Time,false);
        Assert.Equal("Idle",second.Status().State);Assert.Empty(f.Captures);
    }
}
