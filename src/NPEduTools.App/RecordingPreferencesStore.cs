using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using NPEduTools.Contracts;

namespace NPEduTools.App;

internal static class RecordingPreferencesStore
{
    private const int MaximumLength = 16384;
    private sealed record Document(int Version, RecordingOptions Options);
    internal sealed record DamageStamp(long Length, DateTime Created, DateTime LastWrite, string? Digest);
    internal sealed record Snapshot(RecordingOptions? Options, DamageStamp? Damage = null);

    internal static Snapshot Read(string path)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return new(null); }
        catch (DirectoryNotFoundException) { return new(null); }
        using (stream) return Read(stream);
    }

    private static Snapshot Read(FileStream stream)
    {
        long length = stream.Length;
        byte[]? content = null;
        if (length <= MaximumLength)
        {
            content = new byte[length];
            stream.ReadExactly(content);
            using var reader = new StreamReader(new MemoryStream(content, writable: false));
            try
            {
                var document = JsonSerializer.Deserialize<Document>(reader.ReadToEnd());
                if (document is { Version: 1, Options: not null } && RecordingContract.Validate(document.Options) is null)
                    return new(document.Options);
            }
            catch (JsonException) { }
        }
        return new(null, new(length, File.GetCreationTimeUtc(stream.SafeFileHandle),
            File.GetLastWriteTimeUtc(stream.SafeFileHandle), content is null ? null : Convert.ToHexString(SHA256.HashData(content))));
    }

    internal static void Save(string path, RecordingOptions options, bool replaceExisting)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Document(1, options)));
            File.Move(temporary, path, replaceExisting);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static (Snapshot Current, string? Backup) BackUpDamage(string path, DamageStamp expected)
    {
        // Retain the opened file's identity from validation through rename. Denying write
        // and delete sharing also keeps another program from changing it in between.
        const uint readAndDelete = 0x80010000;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        using var handle = CreateFileW(path, readAndDelete, FileShare.Read, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 2 or 3) return (new(null), null);
            throw new IOException("无法打开录课偏好进行备份。", new Win32Exception(error));
        }
        if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("录课偏好位于链接文件，无法就地备份。");

        using var stream = new FileStream(handle, FileAccess.Read);
        var current = Read(stream);
        if (current.Damage != expected) return (current, null);

        string backup = path + ".damaged." + Guid.NewGuid().ToString("N") + ".bak";
        RenameOpenFile(handle, backup);
        return (new(null), backup);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfo
    {
        public uint Flags;
        public IntPtr RootDirectory;
        public uint FileNameLength;
        public ushort FirstCharacter;
    }

    private static void RenameOpenFile(SafeFileHandle handle, string backup)
    {
        byte[] fileName = Encoding.Unicode.GetBytes(backup);
        int lengthOffset = Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FileNameLength)).ToInt32();
        int nameOffset = Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FirstCharacter)).ToInt32();
        // Use the zeroed default of FileRenameInfo: no replacement and an absolute name.
        byte[] info = new byte[nameOffset + fileName.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(lengthOffset), (uint)fileName.Length);
        fileName.CopyTo(info, nameOffset);
        const int renameInfoClass = 3;
        if (!SetFileInformationByHandle(handle, renameInfoClass, info, (uint)info.Length))
            throw new IOException("无法备份原录课偏好。", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr attributes,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, byte[] information, uint size);
}
