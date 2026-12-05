using System.Text.Json.Nodes;
using NPEduTools.Contracts;
using NPEduTools.Host;

namespace NPEduTools.Tests;

public sealed class StudyReportRestartRecoveryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 19, 0, 0, TimeSpan.Zero);
    private static readonly SchoolNoiseWindow Window = new(Start, Start.AddMinutes(90));
    private static readonly string Scope = new('A', 64);
    private static readonly StudyReportRecoveryKey Key = new(Scope, "Daily", Window);

    private sealed class Clock : TimeProvider
    {
        public int Minute { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Minute * 60;
        public override DateTimeOffset GetUtcNow() => Start.AddHours(-8).AddMinutes(Minute);
    }

    [Fact]
    public async Task RecoveryScopeStaysStableOnPolicyRefreshAndChangesWithClassOrDeviceBinding()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures/study-device-cases.json");
        var configuration = JsonNode.Parse(File.ReadAllText(path))![0]!["value"]!.AsObject();
        await using var settings = new StudySettingsService(() => SchoolClockFrame.Unavailable("fixture"),
            () => false, new Clock(), background: false);
        var binding = configuration["identity"]!.ToJsonString();
        settings.BindStudy(binding);
        settings.ApplyStudy(configuration);
        var original = Assert.IsType<string>(settings.ReportSnapshot().RecoveryScopeHash);
        configuration["version"] = new string('c', 64);
        settings.ApplyStudy(configuration);
        Assert.Equal(original, settings.ReportSnapshot().RecoveryScopeHash);

        foreach (string field in new[] { "schoolId", "termId", "classId" })
        {
            var changed = configuration.DeepClone().AsObject();
            changed["scope"]![field] = "other";
            settings.ApplyStudy(changed);
            Assert.NotEqual(original, settings.ReportSnapshot().RecoveryScopeHash);
        }

        foreach (string field in new[] { "deviceId", "bindingRevision", "deploymentEpoch" })
        {
            var changed = configuration.DeepClone().AsObject();
            changed["identity"]![field] = field == "bindingRevision" ? JsonValue.Create(2) : JsonValue.Create(Guid.NewGuid().ToString("D"));
            settings.BindStudy(changed["identity"]!.ToJsonString());
            Assert.Null(settings.ReportSnapshot().RecoveryScopeHash);
            settings.ApplyStudy(changed);
            Assert.NotEqual(original, settings.ReportSnapshot().RecoveryScopeHash);
        }
    }

    [Theory]
    [InlineData("same", 82)]
    [InlineData("binding", 37)]
    [InlineData("mode", 37)]
    [InlineData("window", 37)]
    [InlineData("duplicate", 37)]
    [InlineData("overlap", 37)]
    [InlineData("different-execution-window", 0)]
    [InlineData("no-new-samples", 0)]
    [InlineData("unwitnessed-window", 0)]
    public async Task RestartJoinsOnlyConfirmedSegmentsWithoutCountingTheGapOrDuplicate(string scenario, int expectedMinutes)
    {
        var clock = new Clock();
        var firstSession = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory("np-study-restart-");
        string checkpointPath = Path.Combine(directory.FullName, StudyReportCheckpointStore.FileName);
        try
        {
            await using (var original = new StudyReportCheckpointStore(directory.FullName, clock))
            {
                StudyHostState state = Active(firstSession, Window, 1, "Daily");
                StudySessionReport statistics = Report(firstSession, 1);
                await using var service = Create(original, clock, () => state, () => statistics, Scope);
                service.Snapshot();
                clock.Minute = 45;
                state = Active(firstSession, Window, 45, "Daily");
                statistics = Report(firstSession, 45);
                service.Snapshot();
            }
            Assert.True(File.Exists(checkpointPath));

            var window = scenario == "window" ? Window with { End = Window.End.AddMinutes(1) } : Window;
            var scope = scenario == "binding" ? new string('B', 64) : Scope;
            var mode = scenario == "mode" ? "Exam" : "Daily";
            var next = scenario == "duplicate" ? firstSession : Guid.NewGuid();
            int restartMinute = scenario == "overlap" ? 40 : 53;
            clock.Minute = 54;
            StudyHostState current = Active(next, window, restartMinute + 1, mode);
            if (scenario == "different-execution-window")
                current = current with { Execution = current.Execution! with { Window = StudySettingsService.ExecutionWindow(window with { Start = window.Start.AddMinutes(-1) }) } };
            StudySessionReport? report = scenario == "no-new-samples" ? null : Report(next, 1);
            await using var reopened = new StudyReportCheckpointStore(directory.FullName, clock);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!reopened.IsLoaded) await Task.Delay(10, timeout.Token);
            Assert.Equal(45 * 60, Assert.Single(reopened.Read(Key)).Report.Raw.SampledSeconds);

            await using var recovery = Create(reopened, clock, () => current, () => report, scope);
            if (scenario != "unwitnessed-window") Assert.Null(recovery.Snapshot().Data);
            clock.Minute = 91;
            current = current with { Phase = "Outside", Window = null, SchoolNow = window.End.AddSeconds(6), Execution = null };
            if (report is not null) report = Report(next, 37) with { Complete = true };

            var result = recovery.Snapshot();
            if (scenario == "unwitnessed-window")
            {
                Assert.False(result.Available);
                Assert.Null(result.Data);
                return;
            }

            var data = Assert.IsType<StudyReportData>(result.Data);
            Assert.True(result.Available);
            Assert.Equal(expectedMinutes * 60, data.SampledSeconds);
            Assert.Equal(expectedMinutes, data.Raw.Trend.Count);
            Assert.Equal(data.SampledSeconds, data.Raw.Trend.Sum(point => point.SampledSeconds));
            Assert.Equal(data.SampledSeconds, recovery.Snapshot().Data!.SampledSeconds);
            Assert.Equal(scenario == "overlap", data.Notes.Any(note => note.Contains("采集时间重叠")));
            if (scenario == "same")
            {
                Assert.True(data.Complete);
                Assert.Equal(82d / 90, data.Coverage, 8);
                Assert.Contains(data.Raw.Trend, point => point.Seconds == 44 * 60);
                Assert.DoesNotContain(data.Raw.Trend, point => point.Seconds >= 45 * 60 && point.Seconds < 53 * 60);
                Assert.Contains(data.Raw.Trend, point => point.Seconds == 53 * 60);
                Assert.Contains(data.Notes, note => note.Contains("45 分钟有效采样"));
                Assert.Contains(data.Notes, note => note.Contains("最后已保存"));
            }
        }
        finally
        {
            File.Delete(checkpointPath);
            directory.Delete();
        }
    }

    private static StudyReportService Create(StudyReportCheckpointStore store, Clock clock, Func<StudyHostState> state,
        Func<StudySessionReport?> statistics, string scope) =>
        new(() => ("registration", true, state()), statistics, clock, background: false)
        {
            Checkpoints = store,
            RecoverySnapshot = () => ("registration", true, state(), scope)
        };

    private static StudyHostState Active(Guid session, SchoolNoiseWindow window, int minute, string mode) =>
        new("v1", "APPLIED", "ACTIVE", "ACTIVE", "Active", "WINDOW_ACTIVE", true, Start.AddMinutes(minute),
            window, null, null, new("Schedule", "Active", session, "WINDOW_ACTIVE", true, null, StudySettingsService.ExecutionWindow(window), true, mode), Mode: mode);

    private static StudySessionReport Report(Guid id, int minutes)
    {
        int seconds = minutes * 60;
        var points = Enumerable.Range(0, minutes).Select(minute => new StudyReportPoint(minute * 60, 60, -40, -33)).ToArray();
        return new(id, false, seconds, 0, seconds * 10, 0,
            new("dBFS", seconds, -40, -33, 0, 0, 0, points), null, null);
    }
}
