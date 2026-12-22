using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace SyncIt.Core.Helpers;

// Hold each directory against replacement until the write or rename finishes. Open one
// segment at a time so a redirected ancestor cannot cause even a new directory outside the tree.
internal sealed class PinnedDirectory : IDisposable
{
    private readonly List<SafeFileHandle> _handles = new();

    internal static PinnedDirectory Open(string path, CancellationToken ct = default)
    {
        var pinned = new PinnedDirectory();
        try
        {
            var full = Path.GetFullPath(path);
            var current = Path.GetPathRoot(full)!;
            foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (!Directory.Exists(current))
                {
                    ct.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(current);
                }
                const uint readAttributes = 0x80, openExisting = 3, backupSemantics = 0x02000000;
                var handle = VerifiedFileMove.CreateFileW(current, readAttributes, FileShare.ReadWrite,
                    IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
                pinned._handles.Add(handle);
                if (handle.IsInvalid || !VerifiedFileMove.MatchesPath(handle, current))
                    throw new IOException("Cannot verify destination directory. Check for links and folder permissions.");
            }
            return pinned;
        }
        catch
        {
            pinned.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var handle in _handles) handle.Dispose();
    }
}

internal static class VerifiedFileMove
{
    internal static string? ReadIdentity(string path)
    {
        const uint readAttributes = 0x80, openExisting = 3;
        using var handle = CreateFileW(path, readAttributes, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        return handle.IsInvalid || !MatchesPath(handle, path) ? null : ReadIdentity(handle);
    }

    private static string? ReadIdentity(SafeFileHandle handle)
    {
        // FILE_ID_INFO contains the volume serial and 128-bit file ID.
        const int fileIdInfo = 18;
        var info = new byte[24];
        return GetFileInformationByHandleEx(handle, fileIdInfo, info, info.Length)
            ? Convert.ToHexString(info) : null;
    }

    internal static bool ReadyForRefresh(string path, string expectedIdentity)
    {
        const uint read = 0x80000000, openExisting = 3;
        using var handle = CreateFileW(path, read, FileShare.Read, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        return !handle.IsInvalid && MatchesPath(handle, path) && ReadIdentity(handle) == expectedIdentity &&
            HasOnlyMainStream(handle);
    }

    private static bool HasOnlyMainStream(SafeFileHandle handle)
    {
        // FILE_STREAM_INFO: one entry, exactly the unnamed data stream. A short
        // buffer, unsupported filesystem or unreadable stream list is unverified.
        // A second hard link would leave another writable name after isolation.
        const int fileStandardInfo = 1, fileStreamInfo = 7;
        var standard = new byte[24];
        if (!GetFileInformationByHandleEx(handle, fileStandardInfo, standard, standard.Length) ||
            BitConverter.ToUInt32(standard, 16) != 1) return false;
        var info = new byte[64];
        return GetFileInformationByHandleEx(handle, fileStreamInfo, info, info.Length) &&
            BitConverter.ToUInt32(info, 0) == 0 && BitConverter.ToUInt32(info, 4) == 14 &&
            System.Text.Encoding.Unicode.GetString(info, 24, 14) == "::$DATA";
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int type, [Out] byte[] info, int size);

    // Hash and rename through one Windows handle. Deny writers and replacement throughout.
    // A sharing violation or cross-volume destination must never fall back to a path-based move.
    internal static async Task<string?> TryMoveAsync(string path, Func<string> destinationPath,
        string expectedHash, Action<Action> commit, CancellationToken ct, string? expectedIdentity = null,
        string? protectedPath = null, Func<Task<bool>>? beforeCommit = null)
    {
        const uint readAndDelete = 0x80000000 | 0x00010000;
        const uint openExisting = 3;
        using var handle = CreateFileW(path, readAndDelete, FileShare.Read, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        // A symlink or junction may resolve to an unrelated file. Check the actual open handle,
        // not a second path lookup. Normal Cloud Files placeholders resolve to their own path.
        if (!MatchesPath(handle, path) || (expectedIdentity is not null && ReadIdentity(handle) != expectedIdentity)) return null;
        using var file = new FileStream(handle, FileAccess.Read);
        var hash = await System.Security.Cryptography.MD5.HashDataAsync(file, ct);
        if (!string.Equals(Convert.ToHexString(hash), expectedHash, StringComparison.OrdinalIgnoreCase)) return null;

        var destination = Path.GetFullPath(destinationPath());
        using var parent = PinnedDirectory.Open(Path.GetDirectoryName(destination)!, ct);
        using var staging = protectedPath is null ? null : PinnedDirectory.Open(Path.GetDirectoryName(protectedPath)!, ct);
        // Verify remote state after hashing while still holding this exact file.
        if (beforeCommit != null && (!await beforeCommit() || !MatchesPath(handle, path))) return null;
        ct.ThrowIfCancellationRequested();
        try
        {
            commit(() =>
            {
                if (protectedPath is null)
                {
                    Rename(handle, destination);
                    return;
                }
                // Streams can be opened independently of the unnamed stream. Detach from
                // the live name first, then inspect this same handle outside retention.
                if (!HasOnlyMainStream(handle)) throw new UnverifiedFileException();
                Rename(handle, protectedPath);
                try
                {
                    if (!HasOnlyMainStream(handle)) throw new UnverifiedFileException();
                    Rename(handle, destination);
                }
                catch
                {
                    // Neither rollback nor publication can replace another writer's file.
                    try { Rename(handle, Path.GetFullPath(path)); }
                    catch (System.ComponentModel.Win32Exception ex)
                    {
                        throw new IOException($"Original preserved outside automatic cleanup: {protectedPath}", ex);
                    }
                    throw;
                }
            });
        }
        catch (UnverifiedFileException) { return null; }
        return destination;
    }

    private sealed class UnverifiedFileException : IOException;

    private static void Rename(SafeFileHandle handle, string destination)
    {
        // FILE_RENAME_INFO starts with flags, an aligned null root handle and a DWORD byte count.
        var name = System.Text.Encoding.Unicode.GetBytes(destination);
        int lengthOffset = 2 * IntPtr.Size;
        var info = new byte[lengthOffset + sizeof(int) + name.Length + sizeof(char)];
        BitConverter.GetBytes(name.Length).CopyTo(info, lengthOffset);
        name.CopyTo(info, lengthOffset + sizeof(int));
        const int fileRenameInfo = 3;
        if (!SetFileInformationByHandle(handle, fileRenameInfo, info, info.Length))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static bool MatchesPath(SafeFileHandle handle, string path)
    {
        var resolved = new System.Text.StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
        if (length == 0 || length >= resolved.Capacity) return false;
        var expected = Path.GetFullPath(path);
        if (!expected.StartsWith(@"\\?\", StringComparison.Ordinal))
            expected = expected.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + expected[2..] : @"\\?\" + expected;
        return string.Equals(resolved.ToString(), expected, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, System.Text.StringBuilder name, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int type, byte[] info, int size);
}
