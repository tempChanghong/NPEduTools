using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace NPEduTools.Core;

// Only the elevated installer can publish a request in the registered, protected installation.
[SupportedOSPlatform("windows")]
public sealed class LocalUpgradeRequest
{
    public const string Capability = "software.update.local-handoff";
    private readonly string _directory;
    private readonly GuardProcess _installer;

    private LocalUpgradeRequest(string directory, Guid id, GuardProcess installer)
    { _directory = directory; Id = id; _installer = installer; }

    public Guid Id { get; }

    public static LocalUpgradeRequest? Read(string bundleDirectory)
    {
        try
        {
            string? root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(bundleDirectory)));
            if (root is null || !Path.GetFileName(Path.TrimEndingDirectorySeparator(bundleDirectory)).Equals("app", StringComparison.OrdinalIgnoreCase))
                return null;
            var directory = new DirectoryInfo(Path.Combine(root, "maintenance"));
            var marker = new FileInfo(Path.Combine(directory.FullName, "local-upgrade-request.txt"));
            if (!marker.Exists) return null;

            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var install = machine.OpenSubKey(@"SOFTWARE\NPEduTools\Installer");
            using var uninstall = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B76C0D58-1319-4D53-AC50-D607C7B578A8}_is1");
            if (install?.GetValue("LocalUpgradeProtocol") is not 1 ||
                uninstall?.GetValue("Publisher") is not "Novark Power" ||
                uninstall.GetValue("InstallLocation") is not string registered ||
                !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(registered)), root, StringComparison.OrdinalIgnoreCase))
                return null;
            for (DirectoryInfo? path = directory; path is not null; path = path.Parent)
            {
                if ((path.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !Protected(path.GetAccessControl(), path == directory)) return null;
            }

            if (ReadLines(marker, 2) is not [var nonce, var pid] ||
                !Guid.TryParseExact(nonce, "N", out var id) || id == Guid.Empty || nonce != id.ToString("N") ||
                !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out int processId) || processId <= 0)
                return null;
            var written = marker.LastWriteTimeUtc;
            var age = DateTime.UtcNow - written;
            if (age < TimeSpan.Zero || age > TimeSpan.FromMinutes(2)) return null;
            using var installer = Process.GetProcessById(processId);
            using var current = Process.GetCurrentProcess();
            var started = installer.StartTime.ToUniversalTime();
            if (installer.HasExited || installer.SessionId != current.SessionId || started > written)
                return null;
            return new(directory.FullName, id, new(processId, started.Ticks));
        }
        catch (Exception e) when (IsReadFailure(e)) { return null; }
    }

    public bool IsCurrent() => Read(Path.Combine(_directory, "..", "app")) is { } active &&
        active.Id == Id && active._installer == _installer;

    public bool IsCommitted()
    {
        try
        {
            return IsCurrent() && ReadLines(new(Path.Combine(_directory, "local-upgrade-commit.txt")), 1) is [var nonce] &&
                nonce == Id.ToString("N");
        }
        catch (Exception e) when (IsReadFailure(e)) { return false; }
    }

    public bool PublishState(string state, string? detail = null)
    {
        if (state is not ("READY" or "BUSY" or "POLICY" or "UNAVAILABLE") || !IsCurrent()) return false;
        // Old installers accept exactly two lines. Keep diagnostic hints separate and optional.
        if (state == "BUSY" && detail is ("DRAFT" or "WINDOW" or "RECORDING" or "STUDY" or "ACTIVITY"))
            WriteSignal("local-upgrade-detail.txt", detail);
        return WriteSignal("local-upgrade-ready.txt", state);
    }

    public void ReportMissingReply()
    {
        try
        {
            // The Host may already have supplied a more specific rejection.
            if (ReadLines(new(Path.Combine(_directory, "local-upgrade-ready.txt")), 2) is [var nonce, var state] &&
                nonce == Id.ToString("N") && state is ("BUSY" or "POLICY" or "UNAVAILABLE")) return;
            PublishState("UNAVAILABLE");
        }
        catch (Exception e) when (IsReadFailure(e)) { }
    }

    private bool WriteSignal(string name, string state)
    {
        string temporary = Path.Combine(_directory, "local-upgrade-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllLines(temporary, [Id.ToString("N"), state]);
            var file = new FileInfo(temporary);
            var security = file.GetAccessControl(AccessControlSections.Owner);
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            file.SetAccessControl(security);
            if (!IsCurrent()) return false;
            File.Move(temporary, Path.Combine(_directory, name), overwrite: true);
            return true;
        }
        catch (Exception e) when (IsReadFailure(e)) { return false; }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (IsReadFailure(e)) { }
        }
    }

    private static string[]? ReadLines(FileInfo file, int lineCount)
    {
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length is < 1 or > 128 ||
            !Protected(file.GetAccessControl(), true)) return null;
        string[] lines = File.ReadAllLines(file.FullName);
        return lines.Length == lineCount ? lines : null;
    }

    private static bool Protected(FileSystemSecurity security, bool checkWrite)
    {
        static bool Trusted(IdentityReference? sid) => sid?.Value is "S-1-5-18" or "S-1-5-32-544" or
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        if (!Trusted(security.GetOwner(typeof(SecurityIdentifier)))) return false;
        int denied = 0x100D0040;
        if (checkWrite) denied |= 0x40000116;
        return !security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 && ((int)rule.FileSystemRights & denied) != 0 &&
                !Trusted(rule.IdentityReference));
    }

    private static bool IsReadFailure(Exception e) => e is IOException or UnauthorizedAccessException or InvalidOperationException or
        ArgumentException or System.ComponentModel.Win32Exception or SecurityException;
}
