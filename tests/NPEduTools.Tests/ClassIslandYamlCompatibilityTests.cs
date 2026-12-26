using CsesSharp;

namespace NPEduTools.Tests;

public sealed class ClassIslandYamlCompatibilityTests
{
    [Fact]
    public void CsesSharpRoundTripsAClassWithTheResolvedYamlRuntime()
    {
        // CsesSharp supplies a custom day-of-week converter compiled against an older YamlDotNet.
        const string yaml = """
            version: 1
            subjects:
              - name: 数学
                simplified_name: 数
            schedules:
              - name: 周一
                enable_day: 1
                weeks: all
                classes:
                  - subject: 数学
                    start_time: '08:10:00'
                    end_time: '08:50:00'
            """;
        var profile = CsesLoader.LoadFromYamlString(yaml);
        var reloaded = CsesLoader.LoadFromYamlString(CsesLoader.SaveToYamlString(profile));
        var schedule = Assert.Single(reloaded.Schedules);
        Assert.Equal(DayOfWeek.Monday, schedule.EnableDay);
        var lesson = Assert.Single(schedule.Classes);
        Assert.Equal("数学", lesson.Subject);
        Assert.Equal(new TimeSpan(8, 10, 0), lesson.StartTime);
        Assert.Equal(new TimeSpan(8, 50, 0), lesson.EndTime);
    }
}
