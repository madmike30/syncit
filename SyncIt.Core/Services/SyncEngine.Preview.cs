using Microsoft.Extensions.Logging;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace SyncIt.Core.Services;

public sealed partial class SyncEngine
{
    private async Task<Dictionary<string, DriveFile>> ScanRemoteAsync(
        SyncPair pair, IReadOnlyCollection<string> folders, CancellationToken ct, HashSet<string>? duplicates = null)
    {
        // Collect remote files into a dictionary for O(1) lookup
        var remoteFiles = new Dictionary<string, Google.Apis.Drive.v3.Data.File>(PathKey.Comparer);

        if (folders.Count > 0)
        {
            // Optimization: only list files from selected subfolders instead of entire Drive root.
            // Find the Drive ID of each selected subfolder, then list files from it.
            var topLevelFolders = await _driveService.ListSubfoldersAsync(pair.RemoteFolderId, "", maxDepth: 1, ct: ct);

            foreach (var topName in folders.Select(f => f.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var match = topLevelFolders.FirstOrDefault(f =>
                    f.Name.Equals(topName, StringComparison.OrdinalIgnoreCase));

                if (match is null)
                {
                    _logger.LogWarning("Selected subfolder '{Folder}' not found in Drive root — skipping.", topName);
                    continue;
                }

                // Add the top-level folder itself (ListFilesWithPathsAsync lists from inside it)
                if (_globFilter.IsIncluded(match.RelativePath, pair))
                {
                    remoteFiles[match.RelativePath] = new DriveFile
                    {
                        Id = match.DriveId, Name = match.Name,
                        MimeType = "application/vnd.google-apps.folder",
                    };
                }

                // List all files recursively with paths built during traversal (no extra API calls)
                await foreach (var (file, rel) in _driveService.ListFilesWithPathsAsync(match.DriveId, match.RelativePath, ct))
                {
                    var syncRel = GetRemoteSyncRelativePath(file, rel);
                    if (!pair.KeepsDriveItem(file.Id) && _globFilter.IsIncluded(syncRel, pair))
                        AddRemote(remoteFiles, syncRel, file, duplicates);
                }
            }
        }
        else
        {
            // No subfolder selection — list everything from the remote root
            await foreach (var (file, rel) in _driveService.ListFilesWithPathsAsync(pair.RemoteFolderId, "", ct))
            {
                var syncRel = GetRemoteSyncRelativePath(file, rel);
                if (!pair.KeepsDriveItem(file.Id) && _globFilter.IsIncluded(syncRel, pair))
                    AddRemote(remoteFiles, syncRel, file, duplicates);
            }
        }

        return remoteFiles;
    }

    // Metadata only. Never advance the change token or schedule transfers from a preview.
    public async Task<IReadOnlyList<string>> PreviewAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_pair.LocalPath)) throw new DirectoryNotFoundException("Sync root unavailable.");
        var duplicates = new HashSet<string>(PathKey.Comparer);
        var remote = await ScanRemoteAsync(_pair, _pair.SelectedSubfolders, ct, duplicates);
        var rows = new List<string>();
        var local = new HashSet<string>(PathKey.Comparer);
        var tracked = new HashSet<string>(PathKey.Comparer);
        await foreach (var record in _stateStore.StreamRecordsAsync(_pair.Id, SyncSide.Local, ct))
            if (!record.IsDeleted) tracked.Add(record.RelativePath);
        foreach (var path in Directory.EnumerateFiles(_pair.LocalPath, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = PathHelper.MakeRelative(_pair.LocalPath, path);
            if (!_globFilter.IsIncluded(rel, _pair)) continue;
            local.Add(rel);
            var info = new FileInfo(path);
            if (info.Length > _pair.MaxFileSizeBytes) rows.Add($"Above size limit    {rel}");
            else if (!remote.TryGetValue(rel, out var file))
                rows.Add(tracked.Contains(rel) ? $"Missing on Drive • review    {rel}" : $"Upload candidate    {rel}");
            else if (file.Size != info.Length || file.ModifiedTimeDateTimeOffset?.UtcDateTime != info.LastWriteTimeUtc)
                rows.Add($"Compare versions    {rel}");
        }
        foreach (var (rel, file) in remote)
        {
            if (file.MimeType == "application/vnd.google-apps.folder" || local.Contains(rel)) continue;
            rows.Add(tracked.Contains(rel) ? $"Missing on PC • review    {rel}" :
                SyncModePolicy.AllowsDownload(_pair) ? $"Download candidate    {rel}" : $"Drive only    {rel}");
        }
        foreach (var path in duplicates) rows.Insert(0, $"Duplicate name • review on Drive    {path}");
        rows.Insert(0, $"{local.Count:N0} local files • {remote.Count:N0} Drive entries • {duplicates.Count:N0} duplicate paths");
        return rows;
    }
}
