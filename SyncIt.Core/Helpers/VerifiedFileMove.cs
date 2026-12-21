using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace SyncIt.Core.Helpers;

// Hold each directory against replacement until the write or rename finishes. Open one
// segment at a time so a redirected ancestor cannot cause even a new directory outside the tree.
internal sealed class PinnedDirectory : IDisposable
{
    private readonly List<SafeFileHandle> _handles = new();

    internal static PinnedDirectory Open(string path)
    {
        var pinned = new PinnedDirectory();
        try
        {
            var full = Path.GetFullPath(path);
            var current = Path.GetPathRoot(full)!;
            foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (!Directory.Exists(current)) Directory.CreateDirectory(current);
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
    // Hash and rename through one Windows handle. Deny writers and replacement throughout.
    // A sharing violation or cross-volume destination must never fall back to a path-based move.
    internal static async Task<string?> TryMoveAsync(string path, Func<string> destinationPath,
        string expectedHash, Action suppress, CancellationToken ct, bool copyToTrash = false)
    {
        const uint readAndDelete = 0x80000000 | 0x00010000;
        const uint openExisting = 3;
        using var handle = CreateFileW(path, readAndDelete, FileShare.Read, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        // A symlink or junction may resolve to an unrelated file. Check the actual open handle,
        // not a second path lookup. Normal Cloud Files placeholders resolve to their own path.
        if (!MatchesPath(handle, path)) return null;
        using var file = new FileStream(handle, FileAccess.Read);
        var hash = await System.Security.Cryptography.MD5.HashDataAsync(file, ct);
        if (!string.Equals(Convert.ToHexString(hash), expectedHash, StringComparison.OrdinalIgnoreCase)) return null;

        var destination = Path.GetFullPath(destinationPath());
        using var parent = PinnedDirectory.Open(Path.GetDirectoryName(destination)!);
        if (copyToTrash)
        {
            await CopyToTrashAsync(file, destination, hash, suppress, ct);
            return destination;
        }
        // FILE_RENAME_INFO starts with flags, an aligned null root handle and a DWORD byte count.
        var name = System.Text.Encoding.Unicode.GetBytes(destination);
        int lengthOffset = 2 * IntPtr.Size;
        var info = new byte[lengthOffset + sizeof(int) + name.Length + sizeof(char)];
        BitConverter.GetBytes(name.Length).CopyTo(info, lengthOffset);
        name.CopyTo(info, lengthOffset + sizeof(int));
        ct.ThrowIfCancellationRequested();
        suppress();
        const int fileRenameInfo = 3;
        if (!SetFileInformationByHandle(handle, fileRenameInfo, info, info.Length))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return destination;
    }

    // Copy across volumes only through locked handles. Retain the source on every
    // failure until the independent trash copy is flushed and verified on readback.
    private static async Task CopyToTrashAsync(FileStream source, string destination, byte[] hash,
        Action suppress, CancellationToken ct)
    {
        source.Position = 0;
        await using var saved = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        await source.CopyToAsync(saved, ct);
        saved.Flush(flushToDisk: true);
        saved.Position = 0;
        var check = await System.Security.Cryptography.MD5.HashDataAsync(saved, ct);
        if (saved.Length != source.Length || !hash.SequenceEqual(check))
            throw new IOException("Trash copy verification failed. Original retained.");
        ct.ThrowIfCancellationRequested();
        suppress();
        // FILE_DISPOSITION_INFO applies to the already verified file, never a replacement by name.
        const int fileDispositionInfo = 4;
        if (!SetFileInformationByHandle(source.SafeFileHandle, fileDispositionInfo, [1], 1))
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
