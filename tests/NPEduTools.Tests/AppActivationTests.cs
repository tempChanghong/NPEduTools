using System.Runtime.Versioning;
using NPEduTools.App;

namespace NPEduTools.Tests;

[SupportedOSPlatform("windows")]
public sealed class AppActivationTests
{
    [Fact]
    public void Interactive_relaunch_signals_only_the_existing_app_on_its_endpoint()
    {
        string pipe = TestPipe();
        using var unreachableHost = new Mutex(false, $@"Local\{pipe}.Host");
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, AppActivation.EventName(pipe));
        using var instance = new Mutex(false, AppActivation.InstanceName(pipe));
        using var anotherActivation = new EventWaitHandle(false, EventResetMode.AutoReset, AppActivation.EventName(pipe + ".other"));
        using var anotherInstance = new Mutex(false, AppActivation.InstanceName(pipe + ".other"));

        Assert.True(AppActivation.TryRestoreExisting(new(pipe, null, AtLogin: false)));
        Assert.True(activation.WaitOne(0));
        Assert.False(anotherActivation.WaitOne(0));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Quiet_start_and_external_debug_cannot_use_the_bootstrap_event(bool atLogin, bool debugExternalHost)
    {
        string pipe = TestPipe();
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, AppActivation.EventName(pipe));
        using var instance = new Mutex(false, AppActivation.InstanceName(pipe));

        Assert.False(AppActivation.TryRestoreExisting(new(pipe, null, atLogin, DebugExternalHost: debugExternalHost)));
        Assert.False(activation.WaitOne(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Single_kernel_object_cannot_report_a_successful_restore(bool mutexExists)
    {
        string pipe = TestPipe();
        using WaitHandle resource = mutexExists
            ? new Mutex(false, AppActivation.InstanceName(pipe))
            : new EventWaitHandle(false, EventResetMode.AutoReset, AppActivation.EventName(pipe));

        Assert.False(AppActivation.TryRestoreExisting(new(pipe, null, AtLogin: false)));
        if (!mutexExists) Assert.False(resource.WaitOne(0));
    }

    private static string TestPipe() => "NPEduTools.Test.T09." + Guid.NewGuid().ToString("N");
}
