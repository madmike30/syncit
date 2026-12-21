using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;

namespace SyncIt.Core.Safety;

/// <summary>
/// Moves locally-deleted files to a trash folder instead of permanently deleting them.
/// This is the local equivalent of Drive's Trash.
///
/// Structure:
///   .syncit-trash\
///     {pairId}\
///       2026-02-23T14-30-00Z\
///         docs\report.docx
///         images\photo.jpg
///
/// Files in .syncit-trash are not synced (excluded by default glob pattern).
/// Auto-pruning removes entries older than RetentionDays (default 30).
/// </summary>
public sealed class LocalTrashManager
{
    public const int RetentionDays = 30;

    private readonly string _trashRoot;
    private readonly ILogger<LocalTrashManager> _logger;

    public LocalTrashManager(string trashRootPath, ILogger<LocalTrashManager> logger)
    {
        _trashRoot = PathHelper.Expand(trashRootPath);
        _logger    = logger;
    }

    /// <summary>
    /// Move a local file to the trash folder. Returns the trash destination path.
    /// </summary>
    public string MoveToTrash(string pairId, string localAbsolutePath, string relativePath)
    {
        var trashPath = PrepareDestination(pairId, relativePath);
        if (!File.Exists(localAbsolutePath)) return trashPath;
        File.Move(localAbsolutePath, trashPath, overwrite: false);
        _logger.LogInformation("Moved '{Source}' to trash at '{Dest}'", localAbsolutePath, trashPath);
        return trashPath;
    }

    internal Task<string?> MoveVerifiedAsync(string pairId, string path, string relativePath,
        string expectedHash, Action suppress, CancellationToken ct) =>
        VerifiedFileMove.TryMoveAsync(path, () => PrepareDestination(pairId, relativePath), expectedHash, suppress, ct);

    private string PrepareDestination(string pairId, string relativePath)
    {
        var timestamp   = DateTime.UtcNow.ToString("yyyy-MM-ddTHH-mm-ssZ");
        var trashFolder = Path.Combine(_trashRoot, pairId, timestamp);
        var trashPath   = Path.Combine(trashFolder, relativePath.Replace('/', Path.DirectorySeparatorChar));

        PathHelper.EnsureDirectory(Path.GetDirectoryName(trashPath)!);

        // Guard against collision (two deletions of the same relative path in the same second)
        if (File.Exists(trashPath))
        {
            var ext     = Path.GetExtension(trashPath);
            var noExt   = trashPath[..^ext.Length];
            int counter = 1;
            while (File.Exists(trashPath))
                trashPath = $"{noExt}.{counter++}{ext}";
        }

        return trashPath;
    }

    /// <summary>
    /// Prune trash entries older than RetentionDays. Call periodically (e.g. once daily).
    /// </summary>
    public void PruneOldEntries()
    {
        if (!Directory.Exists(_trashRoot)) return;

        var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);

        foreach (var pairDir in Directory.EnumerateDirectories(_trashRoot))
        {
            foreach (var timestampDir in Directory.EnumerateDirectories(pairDir))
            {
                var dirName = Path.GetFileName(timestampDir);
                if (DateTime.TryParseExact(
                    dirName,
                    "yyyy-MM-ddTHH-mm-ssZ",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var dirDate))
                {
                    if (dirDate < cutoff)
                    {
                        try
                        {
                            Directory.Delete(timestampDir, recursive: true);
                            _logger.LogInformation("Pruned old trash entry: {Dir}", timestampDir);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to prune trash entry: {Dir}", timestampDir);
                        }
                    }
                }
            }
        }
    }

    /// <summary>Returns the total size of the trash folder in bytes.</summary>
    public long GetTrashSizeBytes()
    {
        if (!Directory.Exists(_trashRoot)) return 0;
        return Directory.EnumerateFiles(_trashRoot, "*", SearchOption.AllDirectories)
            .Sum(f =>
            {
                try { return new FileInfo(f).Length; }
                catch { return 0L; }
            });
    }
}

internal static class VerifiedFileMove
{
    // Hash and rename through one Windows handle. Deny writers and replacement throughout.
    // A sharing violation or cross-volume destination must never fall back to a path-based move.
    internal static async Task<string?> TryMoveAsync(string path, Func<string> destinationPath,
        string expectedHash, Action suppress, CancellationToken ct)
    {
        const uint readAndDelete = 0x80000000 | 0x00010000;
        const uint openExisting = 3;
        using var handle = CreateFileW(path, readAndDelete, FileShare.Read, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        // A symlink or junction may resolve to an unrelated file. Check the actual open handle,
        // not a second path lookup. Normal Cloud Files placeholders resolve to their own path.
        var resolved = new System.Text.StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
        if (length == 0 || length >= resolved.Capacity) return null;
        var expected = Path.GetFullPath(path);
        if (!expected.StartsWith(@"\\?\", StringComparison.Ordinal))
            expected = expected.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + expected[2..] : @"\\?\" + expected;
        if (!string.Equals(resolved.ToString(), expected, StringComparison.OrdinalIgnoreCase)) return null;
        using var file = new FileStream(handle, FileAccess.Read);
        var hash = await System.Security.Cryptography.MD5.HashDataAsync(file, ct);
        if (!string.Equals(Convert.ToHexString(hash), expectedHash, StringComparison.OrdinalIgnoreCase)) return null;

        var destination = Path.GetFullPath(destinationPath());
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, System.Text.StringBuilder name, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int type, byte[] info, int size);
}
