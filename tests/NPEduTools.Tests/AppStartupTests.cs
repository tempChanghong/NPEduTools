using System.Runtime.Versioning;
using Microsoft.Win32;
using NPEduTools.App;
using NPEduTools.Core;

namespace NPEduTools.Tests;

[SupportedOSPlatform("windows")]
public sealed class AppStartupTests
{
    [Fact]
    public void PreferencesDefaultToNoAutoTouchAndPersistIndependentlyOfPlacement()
    {
        string directory = Path.Combine(Path.GetTempPath(), "NPEduTools.Tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "startup.json");
        try
        {
            var store = new StartupPreferencesStore(path);
            Assert.Equal(new StartupPreferences(), store.Read());
            store.Save(new(EdgeOnlyAtLogin: false, EnableTouchOnLaunch: true));
            Assert.Equal(new StartupPreferences(EdgeOnlyAtLogin: false, EnableTouchOnLaunch: true), new StartupPreferencesStore(path).Read());
            File.WriteAllText(path, "{broken");
            Assert.Throws<System.Text.Json.JsonException>(() => store.Read());
            Assert.Equal("{broken", File.ReadAllText(path));
            File.WriteAllText(path, "{\"Version\":2,\"EnableTouchOnLaunch\":true}");
            Assert.Throws<InvalidDataException>(() => store.Read());
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void RegistrationRoundTripsAndRefusesOtherTargets()
    {
        string subkey = @"Software\NPEduTools.Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(subkey, true);
            var startup = new LoginStartup(key, @"D:\Classroom Tools\NPEduTools.App.exe");
            key.SetValue("Unrelated", "untouched");
            Assert.Equal("Missing", startup.ReadState());
            startup.SetEnabled(true);
            Assert.Equal("\"" + @"D:\Classroom Tools\NPEduTools.App.exe" + "\" --startup", key.GetValue(LoginStartup.ValueName));
            Assert.Equal("Registered", startup.ReadState());
            startup.SetEnabled(true);
            startup.SetEnabled(false);
            startup.SetEnabled(false);
            Assert.Equal("Missing", startup.ReadState());
            Assert.Equal("untouched", key.GetValue("Unrelated"));
            key.SetValue(LoginStartup.ValueName, "another program");
            Assert.Equal("Conflict", startup.ReadState());
            Assert.Throws<InvalidOperationException>(() => startup.SetEnabled(true));
            Assert.Throws<InvalidOperationException>(() => startup.SetEnabled(false));
            Assert.Equal("another program", key.GetValue(LoginStartup.ValueName));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(subkey, false); }
    }

    [Theory]
    [InlineData("relative\\NPEduTools.App.exe")]
    [InlineData("D:\\bad\"name\\NPEduTools.App.exe")]
    [InlineData("D:\\other.exe")]
    public void InvalidStartupTargetsAreRejected(string path) => Assert.Throws<InvalidDataException>(() => LoginStartup.BuildCommand(path));

    [Fact]
    public void LoginFlagCanBeCombinedWithIsolatedEndpoints()
    {
        Assert.Equal(new AppLaunchOptions("default", null, false), AppLaunchOptions.Parse([], "default"));
        Assert.Equal(new AppLaunchOptions("private", "peer", true),
            AppLaunchOptions.Parse(["--pipe", "private", "--startup", "--classisland-pipe", "peer"], "default"));
    }
    [Fact]
    public void Guard_recovery_is_explicit_and_quiet()
    {
        var options = AppLaunchOptions.Parse(["--pipe", "test", "--guard-recovery"], "default");
        Assert.True(options.AtLogin); Assert.True(options.GuardRecovery);
        Assert.False(AppLaunchOptions.Parse(["--startup"], "default").GuardRecovery);
    }

    [Theory]
    [InlineData("--startup")]
    [InlineData("--guard-recovery")]
    public void Automatic_start_preserves_explicit_maintenance(string argument)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("NPEduTools-Startup-");
        try
        {
            string bundle = folder.FullName;
            var files = new GuardFiles(Path.Combine(bundle, "guard"));
            var registration = new GuardRegistration(Guid.NewGuid(), GuardProcess.Current(), null, bundle);
            files.Write("registration.json", registration);
            var automatic = AppLaunchOptions.Parse([argument], "default");
            var manual = AppLaunchOptions.Parse([], "default");

            files.Stop(registration.Generation, "WindowsSessionEnding");
            Assert.False(automatic.IsAutomaticStartBlocked(bundle, files));
            files.Stop(registration.Generation, "Maintenance");
            Assert.True(automatic.IsAutomaticStartBlocked(bundle, files));
            Assert.False(manual.IsAutomaticStartBlocked(bundle, files));
            Assert.Equal("Maintenance", files.StopReason(registration.Generation));

            files.Stop(Guid.NewGuid(), "Maintenance");
            Assert.False(automatic.IsAutomaticStartBlocked(bundle, files));
            string stopPath = Path.Combine(bundle, "guard", "stop.json");
            File.WriteAllText(stopPath, "{truncated");
            Assert.True(automatic.IsAutomaticStartBlocked(bundle, files));
            Assert.False(manual.IsAutomaticStartBlocked(bundle, files));
            Assert.Equal("{truncated", File.ReadAllText(stopPath));
            File.Delete(stopPath);
            File.WriteAllText(Path.Combine(bundle, "guard-maintenance.json"), "{}");
            Assert.True(automatic.IsAutomaticStartBlocked(bundle, files));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Recovery_requires_the_current_bundle_and_endpoint_registration()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("NPEduTools-Startup-");
        try
        {
            string bundle = folder.FullName;
            var files = new GuardFiles(Path.Combine(bundle, "guard"));
            var recovery = AppLaunchOptions.Parse(["--guard-recovery"], "default");
            var personal = AppLaunchOptions.Parse(["--startup"], "default");
            Assert.True(recovery.IsAutomaticStartBlocked(bundle, files));
            Assert.False(personal.IsAutomaticStartBlocked(bundle, files));

            var registration = new GuardRegistration(Guid.NewGuid(), GuardProcess.Current(), null, Path.Combine(bundle, "other"));
            files.Write("registration.json", registration);
            Assert.True(recovery.IsAutomaticStartBlocked(bundle, files));
            files.Write("registration.json", registration with { BundleDirectory = bundle, Upstream = "old-upstream" });
            Assert.True(recovery.IsAutomaticStartBlocked(bundle, files));
            files.Write("registration.json", registration with { BundleDirectory = bundle });
            Assert.False(recovery.IsAutomaticStartBlocked(bundle + Path.DirectorySeparatorChar, files));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void External_host_debugging_requires_a_debug_build()
    {
        string[] args = ["--debug-external-host", "--pipe", "NPEduTools.Debug.App", "--classisland-pipe", "NPEduTools.Debug.Peer"];
#if DEBUG
        var options = AppLaunchOptions.Parse(args, "default");
        Assert.True(options.DebugExternalHost);
        Assert.Equal("NPEduTools.Debug.App", options.Pipe);
        Assert.Equal("NPEduTools.Debug.Peer", options.Upstream);
#else
        Assert.Throws<ArgumentException>(() => AppLaunchOptions.Parse(args, "default"));
#endif
    }

    [Theory]
    [InlineData("--startup --startup")]
    [InlineData("--pipe --startup")]
    [InlineData("--unknown")]
    [InlineData("--pipe invalid/name")]
    [InlineData("--pipe a --pipe b")]
    [InlineData("--debug-external-host --classisland-pipe NPEduTools.Debug.Peer")]
    [InlineData("--debug-external-host --pipe default --classisland-pipe NPEduTools.Debug.Peer")]
    [InlineData("--debug-external-host --pipe NPEduTools.Debug.App")]
    [InlineData("--debug-external-host --pipe NPEduTools.Debug.App --classisland-pipe ClassIsland.IPC.v2.Server")]
    [InlineData("--debug-external-host --pipe NPEduTools.Debug.Peer --classisland-pipe NPEduTools.Debug.peer")]
    [InlineData("--debug-external-host --pipe NPEduTools.Debug.App --classisland-pipe NPEduTools.Debug.Peer --startup")]
    [InlineData("--debug-external-host --pipe NPEduTools.Debug.App --classisland-pipe NPEduTools.Debug.Peer --guard-recovery")]
    public void MalformedArgumentsCannotStartAnotherEndpoint(string arguments) =>
        Assert.Throws<ArgumentException>(() => AppLaunchOptions.Parse(arguments.Split(' '), "default"));
}
