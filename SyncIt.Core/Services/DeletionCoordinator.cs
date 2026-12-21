using Microsoft.Extensions.Logging;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;
using SyncIt.Core.Safety;

namespace SyncIt.Core.Services;

/// <summary>
/// Orchestrates all file deletions through the full safety pipeline.
/// This is the single gateway — nothing gets deleted without going through here.
/// </summary>
public sealed class DeletionCoordinator : IDeletionCoordinator
{
    private readonly SyncConfig _config;
    private readonly DeletionSafetyValidator _validator;
    private readonly DeletionJournal _journal;
    private readonly LocalTrashManager _trashManager;
    private readonly IGoogleDriveService _driveService;
    private readonly IFileStateStore _stateStore;
    private readonly AtomicFileWriter _atomicWriter;
    private readonly IActivityLog? _activityLog;
    private readonly ILogger<DeletionCoordinator> _logger;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly GlobFilter _filter = new();
    private volatile int _frozenCount;
    public int FrozenCount => _frozenCount;

    public event Action<string, IReadOnlyList<DeletionRecord>>? DeletionFreezeTriggered;

    public DeletionCoordinator(
        SyncConfig config,
        DeletionSafetyValidator validator,
        DeletionJournal journal,
        LocalTrashManager trashManager,
        IGoogleDriveService driveService,
        IFileStateStore stateStore,
        AtomicFileWriter atomicWriter,
        ILogger<DeletionCoordinator> logger,
        IActivityLog? activityLog = null)
    {
        _config       = config;
        _validator    = validator;
        _journal      = journal;
        _trashManager = trashManager;
        _driveService = driveService;
        _stateStore   = stateStore;
        _atomicWriter = atomicWriter;
        _activityLog  = activityLog;
        _logger       = logger;
    }

    public async Task<bool> SubmitAsync(
        SyncPair pair,
        IReadOnlyList<DeletionRecord> pendingDeletions,
        CancellationToken ct = default)
    {
        if (pendingDeletions.Count == 0) return false;

        await _gate.WaitAsync(ct);
        bool frozen;
        try
        {
            if (pendingDeletions.Any(d => d.TriggerReason == "MissingAtStartup"))
                await _journal.FreezeAllPendingAsync(pair.Id, ct);
            var active = await _journal.ActivePathsAsync(pair.Id, ct);
            var fresh = pendingDeletions.Where(d => d.SyncPairId == pair.Id &&
                _filter.IsIncluded(d.RelativePath, pair) && active.Add($"{(int)d.Side}:{d.RelativePath}")).ToArray();
            frozen = fresh.Length == 0
                ? await _journal.CountPendingAsync(pair.Id, ct) > await _journal.CountActivePendingAsync(pair.Id, ct)
                : await QueueAsync(pair, fresh, ct);
        }
        finally { _gate.Release(); }
        if (frozen) await RenotifyFrozenAsync(pair.Id, ct);
        return frozen;
    }

    private async Task<bool> QueueAsync(SyncPair pair, DeletionRecord[] pendingDeletions, CancellationToken ct)
    {
        var validation = await _validator.ValidateAsync(pair, pendingDeletions, ct);

        if (validation.ShouldFreeze || FrozenCount > 0 ||
            validation.ApprovedDeletions.Any(d => d.TriggerReason is "MissingAtStartup" or "FolderDeletedLocally" or "RemovedFromDriveView"))
        {
            // Freeze pending deletions without an explicit decision for this pair
            var retroFrozen = await _journal.FreezeAllPendingAsync(pair.Id, ct);
            if (retroFrozen > 0)
                _logger.LogWarning("Retroactively froze {Count} existing pending deletions for pair {PairId}.", retroFrozen, pair.Id);

            await _journal.RecordBatchAsync(validation.ApprovedDeletions.Select(del =>
                del with { Status = DeletionStatus.Frozen }), ct);
            _frozenCount = await _journal.CountPendingAsync(pair.Id, ct) - await _journal.CountActivePendingAsync(pair.Id, ct);
            _logger.LogWarning("Deletion freeze for pair {PairId}: {Count} new files frozen.", pair.Id, validation.ApprovedDeletions.Count);
            return true;
        }

        // Record with grace period
        foreach (var del in validation.ApprovedDeletions)
        {
            var withGrace = del with
            {
                Status               = DeletionStatus.Pending,
                GraceCyclesRemaining = _config.DeletionGraceCycles,
            };
            await _journal.RecordAsync(withGrace, ct);
            _logger.LogInformation(
                "Deletion queued: '{Path}' (side={Side}, reason={Reason}) — will execute in {Cycles} poll cycle(s).",
                del.RelativePath, del.Side, del.TriggerReason, _config.DeletionGraceCycles);
        }

        return false;
    }

    public async Task ExecuteApprovedAsync(SyncPair pair, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (await _journal.CountPendingAsync(pair.Id, ct) != await _journal.CountActivePendingAsync(pair.Id, ct))
                return;
            await ExecuteReadyAsync(pair, ct);
        }
        finally { _gate.Release(); }
    }

    private async Task ExecuteReadyAsync(SyncPair pair, CancellationToken ct)
    {
        // Tick grace cycles for all pending deletions — items reaching 0 execute below
        await _journal.DecrementAllPendingGraceCyclesAsync(pair.Id, ct);

        // Buffer ready items into a list first — this closes the SQLite reader before
        // we start writing, avoiding "table is locked" errors from Cache=Shared connections.
        var ready = new List<DeletionRecord>();
        await foreach (var del in _journal.GetReadyToExecuteAsync(pair.Id, ct))
            ready.Add(del);

        // An approved child must be processed before rechecking whether its parent is empty.
        foreach (var del in ready.OrderByDescending(r => r.RelativePath.Count(c => c is '/' or '\\')))
        {
            var record = del; // local var so ExecuteSingleDeletionAsync can update TrashPath
            try
            {
                if (!_filter.IsIncluded(del.RelativePath, pair) ||
                    (del.Side == SyncSide.Remote && !await StillMissingAsync(del, pair, ct)) ||
                    (del.Side == SyncSide.Local && !await SafeToTrashLocalAsync(del, pair, ct)))
                {
                    await _journal.UpdateStatusAsync(del.Id, DeletionStatus.Cancelled, ct: ct);
                    continue;
                }
                record = await ExecuteSingleDeletionAsync(record, pair, ct);
                await _journal.UpdateStatusAsync(record.Id, DeletionStatus.Executed, DateTime.UtcNow, record.TrashPath, ct: ct);
                await _stateStore.MarkDeletedAsync(record.SyncPairId, record.Side, record.RelativePath);

                _ = _activityLog?.RecordAsync(new ActivityRecord
                {
                    SyncPairId   = record.SyncPairId,
                    Type         = ActivityType.Deleted,
                    RelativePath = record.RelativePath,
                    SizeBytes    = record.SizeBytes,
                    Details      = $"{record.Side}: {record.TriggerReason}",
                });

                _logger.LogInformation(
                    "Executed deletion: '{Path}' (side={Side}, trigger={Reason})",
                    record.RelativePath, record.Side, record.TriggerReason);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var attempts = await _journal.RecordFailureAsync(del.Id, ct);
                if (attempts >= 3)
                {
                    _logger.LogError(ex,
                        "Deletion of '{Path}' failed 3 times — cancelling permanently.",
                        record.RelativePath);
                    await _journal.UpdateStatusAsync(record.Id, DeletionStatus.Cancelled, ct: ct);
                }
                else
                {
                    _logger.LogWarning(ex,
                        "Failed to execute deletion of '{Path}' (attempt {N}/3). Will retry next cycle.",
                        record.RelativePath, attempts);
                }
            }
        }
    }

    private async Task<bool> SafeToTrashLocalAsync(DeletionRecord del, SyncPair pair, CancellationToken ct)
    {
        if (!SyncModePolicy.AllowsLocalDeleteFromRemote(pair) || string.IsNullOrEmpty(del.DriveFileId)) return false;
        var remote = await _driveService.GetFileAsync(del.DriveFileId, ct);
        // A removal could be lost access. Only a reviewed removal may proceed on a 404.
        if (remote is null ? del.TriggerReason != "RemovedFromDriveView" :
            remote.Trashed != true || remote.Id != del.DriveFileId) return false;
        var source = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, del.RelativePath);
        if (source?.DriveFileId != del.DriveFileId || source.ModifiedUtc != del.ModifiedUtc) return false;
        var baseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, del.RelativePath);
        if (baseline is null || baseline.IsDeleted) return false;
        var path = PathHelper.ToAbsolute(pair.LocalPath, del.RelativePath);
        var change = FastChangeDetector.CheckLocalFile(path, baseline);
        if (change is not (ChangeResult.Unchanged or ChangeResult.NeedsHash)) return false;
        if (string.IsNullOrEmpty(baseline.ContentHash)) return change == ChangeResult.Unchanged;
        var hash = await HashHelper.ComputeMd5Async(path, ct);
        return string.Equals(hash, baseline.ContentHash, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> StillMissingAsync(DeletionRecord del, SyncPair pair, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(del.DriveFileId) || !Directory.Exists(pair.LocalPath) ||
            !SyncModePolicy.PropagatesLocalDeletes(pair)) return false;
        var path = PathHelper.ToAbsolute(pair.LocalPath, del.RelativePath);
        try { File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        var remote = await _driveService.GetFileAsync(del.DriveFileId, ct);
        if (remote is null || remote.Trashed == true || remote.Id != del.DriveFileId) return false;
        var relative = await _driveService.GetRelativePathAsync(del.DriveFileId, pair.RemoteFolderId, ct);
        if (relative is null || !PathKey.Comparer.Equals(
            GoogleDocExportMap.LocalPathFor(remote.MimeType, pair, relative), del.RelativePath)) return false;
        if (remote.MimeType == "application/vnd.google-apps.folder")
        {
            // Check even after explicit approval. Children can arrive while a review is open.
            await foreach (var child in _driveService.ListFilesAsync(del.DriveFileId, ct))
                return false;
            if (del.TriggerReason == "FolderDeletedLocally") return true;
            if (del.TriggerReason != "MissingAtStartup") return false;
        }
        else if (del.TriggerReason == "FolderDeletedLocally") return false;
        // File decisions have to match the reviewed baseline.
        var baseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, del.RelativePath);
        return baseline is { IsDeleted: false } && baseline.DriveFileId == del.DriveFileId &&
            baseline.ModifiedUtc == del.ModifiedUtc && remote.ModifiedTimeDateTimeOffset?.UtcDateTime == del.ModifiedUtc;
    }

    public async Task ResolveAsync(string pairId, IReadOnlyCollection<string> ids, bool approve, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await _journal.ResolveAsync(pairId, ids, approve, ct);
            _frozenCount = await _journal.CountPendingAsync(pairId, ct) - await _journal.CountActivePendingAsync(pairId, ct);
        }
        finally { _gate.Release(); }
    }

    public async Task RenotifyFrozenAsync(string syncPairId, CancellationToken ct = default)
    {
        var frozen = new List<DeletionRecord>();
        await _gate.WaitAsync(ct);
        try
        {
            await foreach (var del in _journal.GetFrozenAsync(syncPairId, ct))
                frozen.Add(del);
            _frozenCount = frozen.Count;
        }
        finally { _gate.Release(); }
        if (frozen.Count > 0)
        {
            _logger.LogWarning("Re-notifying about {Count} frozen deletions from previous session for pair {PairId}.", frozen.Count, syncPairId);
            DeletionFreezeTriggered?.Invoke(syncPairId, frozen);
        }
    }

    // -------------------------------------------------------------------------
    // Private execution
    // -------------------------------------------------------------------------

    private async Task<DeletionRecord> ExecuteSingleDeletionAsync(DeletionRecord del, SyncPair pair, CancellationToken ct)
    {
        if (del.Side == SyncSide.Remote)
        {
            await _driveService.TrashFileAsync(del.DriveFileId!, ct);
        }
        else
        {
            // Remote file was deleted → move local copy to .syncit-trash
            var localPath = PathHelper.ToAbsolute(pair.LocalPath, del.RelativePath);
            if (File.Exists(localPath))
            {
                // Suppress FSW event for the file disappearing — we're moving it, not the user
                _atomicWriter.SuppressPath(localPath);
                var trashPath = _trashManager.MoveToTrash(pair.Id, localPath, del.RelativePath);
                del = del with { TrashPath = trashPath };
            }
            else
            {
                _logger.LogDebug("Local file '{Path}' already gone — no trash move needed.", localPath);
            }
        }

        return del;
    }

}
