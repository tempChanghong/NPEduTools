using System.Runtime.Versioning;
using System.Security.AccessControl;

namespace NPEduTools.App;

[SupportedOSPlatform("windows")]
internal static class AppActivation
{
    public static string InstanceName(string pipe) => $@"Local\{pipe}.App";
    public static string EventName(string pipe) => InstanceName(pipe) + ".Activate";

    public static bool TryRestoreExisting(AppLaunchOptions options)
    {
        if (options.AtLogin || options.DebugExternalHost) return false;
        try
        {
            // The session-local objects retain their existing Windows access checks. The
            // bootstrap can only signal the UI event and does not connect to the Host.
            if (!MutexAcl.TryOpenExisting(InstanceName(options.Pipe), MutexRights.Synchronize, out var instance))
                return false;
            using (instance)
            {
                if (!EventWaitHandleAcl.TryOpenExisting(EventName(options.Pipe), EventWaitHandleRights.Modify, out var activation))
                    return false;
                using (activation) return activation.Set();
            }
        }
        catch (UnauthorizedAccessException) { return false; }
    }
}
