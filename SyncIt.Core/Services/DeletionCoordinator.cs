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

    public event Action<DeletionCoordinator, IReadOnlyList<DeletionRecord>>? DeletionFreezeTriggered;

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
        // A Windows rename preserves the entire file. A cross-volume byte copy would
        // discard named streams, so leave that file in place for manual handling.
        if (!_trashManager.IsSameVolume(PathHelper.Expand(pair.LocalPath)))
            pendingDeletions = pendingDeletions.Select(d => d.Side == SyncSide.Local
                ? d with { TriggerReason = "OtherVolume:" + d.TriggerReason } : d).ToArray();
        // Bind the journal entry to this Windows file, even across a restart. Another
        // file with the same main stream may have different named streams or metadata.
        pendingDeletions = pendingDeletions.Select(d => d.Side == SyncSide.Local && !d.ManualOnly
            ? d with { LocalIdentity = VerifiedFileMove.ReadIdentity(PathHelper.ToAbsolute(pair.LocalPath, d.RelativePath)) }
            : d).ToArray();
        var validation = await _validator.ValidateAsync(pair, pendingDeletions, ct);

        if (validation.ShouldFreeze || FrozenCount > 0 ||
            validation.ApprovedDeletions.Any(d => d.ManualOnly || d.Side == SyncSide.Remote || d.TriggerReason is "MissingAtStartup" or "RemovedFromDriveView"))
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
        bool needsReview;
        await _gate.WaitAsync(ct);
        try
        {
            if (await _journal.CountPendingAsync(pair.Id, ct) != await _journal.CountActivePendingAsync(pair.Id, ct))
                return;
            needsReview = await ExecuteReadyAsync(pair, ct);
        }
        finally { _gate.Release(); }
        if (needsReview) await RenotifyFrozenAsync(pair.Id, ct);
    }

    private async Task<bool> ExecuteReadyAsync(SyncPair pair, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Tick grace cycles for all pending deletions — items reaching 0 execute below
        await _journal.DecrementAllPendingGraceCyclesAsync(pair.Id, ct);

        // Buffer ready items into a list first — this closes the SQLite reader before
        // we start writing, avoiding "table is locked" errors from Cache=Shared connections.
        var ready = new List<DeletionRecord>();
        await foreach (var del in _journal.GetReadyToExecuteAsync(pair.Id, ct))
            ready.Add(del);

        foreach (var del in ready)
        {
            var record = del;
            try
            {
                // Drive deletions are manual. Never execute a legacy or stale remote approval.
                var path = !del.ManualOnly && del.Side == SyncSide.Local && _filter.IsIncluded(del.RelativePath, pair)
                    ? await TrashUnchangedLocalAsync(del, pair, ct) : null;
                if (path is null)
                {
                    await _journal.UpdateStatusAsync(del.Id, DeletionStatus.Cancelled, ct: ct);
                    if (del.Side == SyncSide.Local)
                        LogKeptLocal(del);
                    continue;
                }
                record = del with { TrashPath = path };
                // Once the file is in trash, finish recording its recovery location even on pause.
                await _journal.UpdateStatusAsync(record.Id, DeletionStatus.Executed, DateTime.UtcNow, record.TrashPath, ct: CancellationToken.None);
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
                        "Deletion of '{Path}' failed 3 times — returning to review.",
                        record.RelativePath);
                    await _journal.UpdateStatusAsync(record.Id, DeletionStatus.Frozen, ct: ct);
                    return true;
                }
                else
                {
                    _logger.LogWarning(ex,
                        "Failed to execute deletion of '{Path}' (attempt {N}/3). Will retry next cycle.",
                        record.RelativePath, attempts);
                }
            }
        }
        return false;
    }

    private void LogKeptLocal(DeletionRecord del)
    {
        _logger.LogInformation("Skipped local trash for {Path}: removal could not be verified.", del.RelativePath);
        _ = _activityLog?.RecordAsync(new ActivityRecord
        {
            SyncPairId = del.SyncPairId, Type = ActivityType.Info, RelativePath = del.RelativePath,
            Details = "Local trash skipped. Review the file manually. Its identity, contents or Drive removal could not be verified."
        });
    }

    private async Task<string?> TrashUnchangedLocalAsync(DeletionRecord del, SyncPair pair, CancellationToken ct)
    {
        if (!SyncModePolicy.AllowsLocalDeleteFromRemote(pair) || string.IsNullOrEmpty(del.DriveFileId)) return null;
        async Task<bool> StillRemovedAsync()
        {
            var remote = await _driveService.GetFileAsync(del.DriveFileId, ct);
            // A removal could be lost access. Only a reviewed removal may proceed on a 404.
            return remote is null ? del.TriggerReason == "RemovedFromDriveView" :
                remote.Trashed == true && remote.Id == del.DriveFileId;
        }
        if (!await StillRemovedAsync()) return null;
        var source = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, del.RelativePath);
        if (ExportedFiles.IsExportOf(source) || source?.DriveFileId != del.DriveFileId || source.ModifiedUtc != del.ModifiedUtc) return null;
        var baseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, del.RelativePath);
        if (baseline is null || baseline.IsDeleted) return null;
        var path = PathHelper.ToAbsolute(pair.LocalPath, del.RelativePath);
        if (del.LocalIdentity is null || del.LocalIdentity != baseline.LocalIdentity || string.IsNullOrEmpty(baseline.ContentHash) || !File.Exists(path)) return null;
        return await _trashManager.MoveVerifiedAsync(pair.Id, path, del.RelativePath, baseline.ContentHash,
            move => _atomicWriter.CommitMove(path, null, move), ct, del.LocalIdentity, requireMainStreamOnly: true,
            beforeCommit: StillRemovedAsync);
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

    public bool MatchesScope(SyncPair? pair) => _journal.MatchesScope(pair);

    // The UI can outlive a reload or a previous decision. Check the entire selection
    // under the same gate as resolution, before committing any exclusions.
    public async Task KeepReviewedAsync(SyncPair pair, IReadOnlyList<DeletionRecord> selected,
        Func<Task> persist, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!MatchesScope(pair)) throw new InvalidOperationException("The reviewed folder changed.");
            var pairId = pair.Id;
            var remaining = selected.ToDictionary(r => r.Id);
            await foreach (var row in _journal.GetFrozenAsync(pairId, ct))
                if (remaining.TryGetValue(row.Id, out var shown) && row == shown && !row.ManualOnly)
                    remaining.Remove(row.Id);
            if (selected.Count == 0 || remaining.Count != 0)
                throw new InvalidOperationException("The selection changed. Reopen the review.");

            await persist();
            await _journal.ResolveAsync(pairId, selected.Select(r => r.Id).ToArray(), false, ct);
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
            DeletionFreezeTriggered?.Invoke(this, frozen);
        }
    }

}
