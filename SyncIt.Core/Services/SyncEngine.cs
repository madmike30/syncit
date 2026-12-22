using Google.Apis.Drive.v3.Data;
using Microsoft.Extensions.Logging;
using DriveFile = Google.Apis.Drive.v3.Data.File;
using IOFile = System.IO.File;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;
using SyncIt.Core.Safety;

namespace SyncIt.Core.Services;

/// <summary>
/// Core bidirectional sync engine for a single SyncPair.
///
/// Lifecycle per pair:
///   StartAsync() → startup validation → (initial sync if no baseline) →
///   FSW listening + poll loop → change queue processing → sync cycles
///
/// Change detection strategy:
///   Local: FileSystemWatcher → ChangeQueue (debounced 500ms)
///   Remote: Drive Changes API polling every N seconds
///   Both use the same ChangeQueue — processed by a single consumer loop
///
/// Delete safety: all deletes go through DeletionCoordinator, never directly.
/// </summary>
public sealed partial class SyncEngine : ISyncEngine
{
    private readonly SyncPair _pair;
    private readonly SyncConfig _config;
    private readonly IGoogleDriveService _driveService;
    private readonly IFileStateStore _stateStore;
    private readonly IConflictResolver _conflictResolver;
    private readonly IDeletionCoordinator _deletionCoordinator;
    private readonly IGlobFilter _globFilter;
    private readonly IChangeQueue _changeQueue;
    private readonly DeletionSafetyValidator _safetyValidator;
    private readonly AtomicFileWriter _atomicWriter;
    private readonly IOverlayStateStore? _overlayStore;
    private readonly IActivityLog? _activityLog;
    private readonly FailedOperationTracker? _retryTracker;
    private readonly SyncMetrics _metrics = new();
    private readonly ILogger<SyncEngine> _logger;

    private FileSystemWatcher? _fsw;
    private FileSystemEventHandler? _fswCreated, _fswChanged, _fswDeleted;
    private RenamedEventHandler? _fswRenamed;
    private ErrorEventHandler? _fswError;
    private CancellationTokenSource? _internalCts;
    private Task? _consumerTask;
    private Task? _pollTask;
    private Task _startupWork = Task.CompletedTask;
    private SyncState _state = SyncState.Idle;
    private int _paused; // 0 = running, 1 = paused (accessed via Interlocked/Volatile)
    private string? _lastError;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private int _consecutiveCycleFailures;

    /// <summary>Consecutive failed remote sync cycles (0 = healthy).</summary>
    public int ConsecutiveCycleFailures => Volatile.Read(ref _consecutiveCycleFailures);

    /// <summary>
    /// Cut the current poll/backoff wait short and run a sync cycle now. Called when the network
    /// comes back or the PC resumes from sleep.
    /// </summary>
    public void WakeUp()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Clock used for active hours (tests replace it).</summary>
    public Func<DateTime> LocalNow { get; set; } = () => DateTime.Now;

    private bool _outsideHoursReported;

    /// <summary>True while paused by the user or outside the configured active hours.</summary>
    /// <summary>Volume lookup (swappable in tests).</summary>
    public static IVolumeInfo Volumes { get; set; } = new WindowsVolumeInfo();
    private bool _diskMissingReported;

    private bool IsHeld() => RecoveryOnly || _deletionCoordinator.FrozenCount > 0 || IsPausedOrUnavailable();

    private bool IsPausedOrUnavailable()
    {
        if (Volatile.Read(ref _paused) == 1) return true;
        if (_localRootMissing) return true;
        if (!RemovableDrives.IsAvailable(_pair, Volumes))
        {
            if (!_diskMissingReported)
            {
                _diskMissingReported = true;
                _logger.LogInformation("Disk for pair {Id} is not connected (volume {Serial}) - sync waits for it.", _pair.Id, _pair.VolumeSerial);
                SetState(SyncState.Paused, "Disk not connected");
            }
            return true;
        }
        if (_diskMissingReported)
        {
            _diskMissingReported = false;
            _logger.LogInformation("Disk for pair {Id} connected - sync resumes.", _pair.Id);
            SetState(SyncState.Idle);
        }
        var active = SyncSchedule.IsActive(_config, LocalNow());
        if (!active && !_outsideHoursReported)
        {
            _outsideHoursReported = true;
            _logger.LogInformation("Outside active hours ({Hours}) - sync for pair {Id} waits.", SyncSchedule.Describe(_config), _pair.Id);
            SetState(SyncState.Paused, "Outside active hours");
        }
        else if (active && _outsideHoursReported)
        {
            _outsideHoursReported = false;
            _logger.LogInformation("Active hours started - sync for pair {Id} resumes.", _pair.Id);
            SetState(SyncState.Idle);
        }
        return !active;
    }

    private async Task WaitForNextCycleAsync(TimeSpan delay, CancellationToken ct)
    {
        // Returns after the delay or as soon as WakeUp() is called.
        await _wake.WaitAsync(delay, ct);
    }
    private int _filesUploaded, _filesDownloaded, _conflictsResolved, _errors;

    // Semaphore: max 3 concurrent transfers
    private volatile bool _starting;
    public bool StartupPending => _starting && !RecoveryOnly && !_stopping;
    private Task _startupRetry = Task.CompletedTask;
    private volatile bool _stopping;
    private long _interruptedTransfers;

    private bool TransferBlocked()
    {
        if (!_stopping && !IsHeld()) return false;
        // A hold can end before the caller reaches the checkpoint. Remember
        // actual skipped work independently of the current review count.
        Interlocked.Increment(ref _interruptedTransfers);
        return true;
    }
    // Recovery-only engines never start the polling CTS, but still accept explicit restores.
    private readonly CancellationTokenSource _restoreStop = new();
    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private readonly SemaphoreSlim _publicationLock = new(1, 1);
    private readonly SemaphoreSlim _transferSlim = new(3, 3);

    /// <summary>Per-file transfer progress tracker — subscribe for IPC push.</summary>
    public TransferTracker TransferTracker { get; } = new();

    /// <summary>Accumulated sync metrics for this engine.</summary>
    public SyncMetrics Metrics => _metrics;

    /// <summary>How long a changed file must be quiet before upload (shorter in tests).</summary>
    public TimeSpan SettleTime { get; init; } = FileLockHelper.SettleTime;

    public event Action<SyncPairStatus>? StatusChanged;

    public SyncEngine(
        SyncPair pair,
        SyncConfig config,
        IGoogleDriveService driveService,
        IFileStateStore stateStore,
        IConflictResolver conflictResolver,
        IDeletionCoordinator deletionCoordinator,
        IGlobFilter globFilter,
        IChangeQueue changeQueue,
        DeletionSafetyValidator safetyValidator,
        AtomicFileWriter atomicWriter,
        ILogger<SyncEngine> logger,
        IOverlayStateStore? overlayStore = null,
        IActivityLog? activityLog = null,
        FailedOperationTracker? retryTracker = null)
    {
        _pair                = pair;
        _config              = config;
        _driveService        = driveService;
        _stateStore          = stateStore;
        _conflictResolver    = conflictResolver;
        _deletionCoordinator = deletionCoordinator;
        _globFilter          = globFilter;
        _changeQueue         = changeQueue;
        _safetyValidator     = safetyValidator;
        _atomicWriter        = atomicWriter;
        _overlayStore        = overlayStore;
        _activityLog         = activityLog;
        _retryTracker        = retryTracker;
        _logger              = logger;
    }

    // -------------------------------------------------------------------------
    // Startup
    // -------------------------------------------------------------------------

    public async Task StartAsync(SyncPair pair, CancellationToken ct)
    {
        if (_internalCts is not null)
            throw new InvalidOperationException("Engine is already running. Call DisposeAsync first.");

        _logger.LogInformation("Starting sync engine for pair '{Id}': {Local} ↔ {Remote}",
            pair.Id, pair.LocalPath, pair.RemoteFolderName);

        _starting = true;
        _internalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _internalCts.Token;
        await TryStartAsync(pair, token);
        if (_starting && !RecoveryOnly)
            _startupRetry = RetryStartupAsync(pair, token);
    }

    // A failed access check or scan has no poller. Use the same wake signal for
    // connectivity changes and Sync Now, and never bypass startup validation.
    private async Task RetryStartupAsync(SyncPair pair, CancellationToken ct)
    {
        while (_starting && !RecoveryOnly)
        {
            await WaitForNextCycleAsync(TimeSpan.FromSeconds(30), ct);
            await _cycleLock.WaitAsync(ct);
            try
            {
                if (_stopping || IsHeld()) continue;
                await TryStartAsync(pair, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                StopFileSystemWatcher();
                _changeQueue.Clear();
                _logger.LogError(ex, "Startup retry failed for pair {Id}", pair.Id);
                SetState(SyncState.Error, ex.Message);
            }
            finally { _cycleLock.Release(); }
        }
    }

    private async Task TryStartAsync(SyncPair pair, CancellationToken ct)
    {
        // Settings can reach disk just before shutdown or a failed hot reload.
        await _stateStore.BindPairAsync(pair, ct);
        // Resume an interrupted Keep after the settings commit, before any scan.
        if (pair.CloudOnlyDriveIds.Length > 0) await RetireCloudOnlyAsync(ct);
        // Step 1: Startup safety validation
        SetState(SyncState.Syncing, "Validating...");
        var check = await _safetyValidator.CheckLocalFolderAsync(pair, ct);
        if (!check.IsOk)
        {
            RecoveryOnly = true;
            _lastError = check.ErrorMessage;
            SetState(SyncState.SafetyHalt, check.ErrorMessage);
            if (check.EmptyRoot)
                await ReconcileLocalChangesAsync(pair, ct, reviewOnly: true);
            else
                await _deletionCoordinator.RenotifyFrozenAsync(pair.Id, ct);
            _logger.LogError("Startup check failed for pair {Id}: {Msg}", pair.Id, check.ErrorMessage);
            return;
        }

        if (IsPausedOrUnavailable())
        {
            await _deletionCoordinator.RenotifyFrozenAsync(pair.Id, ct);
            return;
        }

        // Steps 2-3: Initialize polling and validate access. Local reviews remain available offline.
        try
        {
            await EnsurePageTokenAsync(pair, ct);
            var testFile = await _driveService.GetFileAsync(pair.RemoteFolderId, ct);
            if (testFile is null)
            {
                await _deletionCoordinator.RenotifyFrozenAsync(pair.Id, ct);
                SetState(SyncState.Error, $"Drive folder not accessible (ID: {pair.RemoteFolderId}). Check account and folder config.");
                _logger.LogError("Remote folder {FolderId} not accessible for pair {Id}. Possibly wrong account or deleted folder.", pair.RemoteFolderId, pair.Id);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await _deletionCoordinator.RenotifyFrozenAsync(pair.Id, ct);
            SetState(SyncState.Error, $"Cannot access Drive folder: {ex.Message}");
            _logger.LogError(ex, "Failed to access remote folder {FolderId} for pair {Id}", pair.RemoteFolderId, pair.Id);
            return;
        }

        ct.ThrowIfCancellationRequested();
        if (IsPausedOrUnavailable()) return;
        await RecoverPublicationsAsync(pair, ct);
        if (IsPausedOrUnavailable()) return;
        // Step 4: Watch only after access validation succeeds.
        SetupFileSystemWatcher(pair);

        // Step 5: Initial sync if no baseline exists, otherwise reconcile
        Func<CancellationToken, Task>? deferred = null;
        try
        {
            var baselineCount = await _stateStore.CountRecordsAsync(pair.Id, SyncSide.Local);
            if (baselineCount == 0 || await _stateStore.InventoryPendingAsync(pair.Id, ct))
            {
                SetState(SyncState.Syncing, "Initial sync...");
                // The initial Drive cursor predates this inventory. A partial set
                // of baselines must never count as a completed first scan.
                await _stateStore.SetInventoryPendingAsync(pair.Id, true, ct);
                if (baselineCount > 0) await ReconcileLocalChangesAsync(pair, ct, reviewOnly: true);
                else await _deletionCoordinator.RenotifyFrozenAsync(pair.Id, ct);
                async Task CompareInventoryAsync(CancellationToken token)
                {
                    var before = Interlocked.Read(ref _interruptedTransfers);
                    await InitialSyncAsync(pair, token);
                    if (!TransferBlocked() && before == Interlocked.Read(ref _interruptedTransfers))
                        await _stateStore.SetInventoryPendingAsync(pair.Id, false, token);
                }
                var interruptions = Interlocked.Read(ref _interruptedTransfers);
                if (!IsHeld()) await CompareInventoryAsync(ct);
                else deferred = CompareInventoryAsync;
                if (IsHeld() || interruptions != Interlocked.Read(ref _interruptedTransfers))
                    deferred = CompareInventoryAsync;
            }
            else
            {
                // Reconcile: detect local changes that happened while the engine was stopped.
                // FSW only catches live events — files created/modified/deleted while we were
                // down are invisible without this scan.
                SetState(SyncState.Syncing, "Reconciling...");
                var pending = await ReconcileLocalChangesAsync(pair, ct);
                if (pending.Count > 0)
                    deferred = token => ReconcileNewFilesViaInitialSyncAsync(pair, pending, token);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Initial sync/reconcile failed for pair {Id}", pair.Id);
            StopFileSystemWatcher();
            _changeQueue.Clear();
            SetState(SyncState.Error, $"Sync failed: {ex.Message}");
            return;
        }

        _lastError = null;
        SetState(Volatile.Read(ref _paused) == 1 ? SyncState.Paused : SyncState.Idle);

        // Step 6: Start the change consumer and poll loop concurrently
        var linkedCt = ct;
        if (deferred is not null)
            _startupWork = WaitForReviewAndCompareAsync(deferred, linkedCt);

        _starting = false;
        _consumerTask = Task.Run(async () =>
        {
            try
            {
                await _startupWork;
                await ConsumeChangesAsync(pair, linkedCt);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Consumer loop crashed for pair {Id}", pair.Id);
                SetState(SyncState.Error, ex.Message);
            }
        }, linkedCt);

        _pollTask = Task.Run(async () =>
        {
            try
            {
                await _startupWork;
                await PollRemoteLoopAsync(pair, linkedCt);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Poll loop crashed for pair {Id}", pair.Id);
                SetState(SyncState.Error, ex.Message);
            }
        }, linkedCt);

        _logger.LogInformation("Sync engine started for pair '{Id}'.", pair.Id);
    }

    private async Task WaitForReviewAndCompareAsync(Func<CancellationToken, Task> compare, CancellationToken ct)
    {
        var retrySeconds = 1;
        while (true)
        {
            while (IsHeld()) await Task.Delay(250, ct);
            ct.ThrowIfCancellationRequested();
            try
            {
                var before = Interlocked.Read(ref _interruptedTransfers);
                await compare(ct);
                if (_deletionCoordinator.FrozenCount > 0 || before != Interlocked.Read(ref _interruptedTransfers)) continue;
                SetState(SyncState.Idle);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Deferred comparison failed. Retrying in {Seconds}s", retrySeconds);
                SetState(SyncState.Error, $"Comparison failed. Retrying in {retrySeconds}s.");
                await Task.Delay(TimeSpan.FromSeconds(retrySeconds), ct);
                retrySeconds = Math.Min(60, retrySeconds * 2);
            }
        }
    }

    // Keep a missing Drive file by ID only. Local-only decisions and older
    // entries without an ID still need a literal path exclusion.
    public static IEnumerable<string> KeepPaths(IEnumerable<DeletionRecord> items) =>
        items.Where(item => item.Side != SyncSide.Remote || string.IsNullOrEmpty(item.DriveFileId))
            .Select(item => item.RelativePath);

    public Task RetireCloudOnlyAsync(CancellationToken ct) =>
        _stateStore.RetireCloudOnlyAsync(_pair.Id, _pair.CloudOnlyDriveIds, ct);

    private async Task ValidateReviewNameAsync(DeletionRecord item, DriveFile file, string remotePath, CancellationToken ct)
    {
        var currentPath = GetRemoteSyncRelativePath(file, remotePath);
        if (!PathKey.Comparer.Equals(currentPath, item.RelativePath))
        {
            // The watcher may have frozen polling before the Drive rename.
            // Offer the current name for a fresh decision rather than writing
            // to a location the user never saw in the review.
            if (_globFilter.IsIncluded(currentPath, _pair) &&
                !currentPath.Replace('\\', '/').StartsWith("My Drive/", StringComparison.OrdinalIgnoreCase) &&
                await HoldMissingTrackedAsync(file, currentPath, _pair, ct) &&
                await _stateStore.GetRecordAsync(_pair.Id, SyncSide.Remote, currentPath) is { IsDeleted: false } moved &&
                moved.DriveFileId == item.DriveFileId)
                await _deletionCoordinator.ResolveAsync(_pair.Id, [item.Id], false, CancellationToken.None);
            throw new InvalidOperationException("The Drive item moved. Review the current name before proceeding.");
        }
    }

    private async Task<DriveFile> ReviewedFileAsync(DeletionRecord item, CancellationToken ct)
    {
        if (item.ManualOnly || item.SyncPairId != _pair.Id || item.Side != SyncSide.Remote || item.DriveFileId is null ||
            item.TriggerReason == "FolderDeletedLocally" || !_globFilter.IsIncluded(item.RelativePath, _pair))
            throw new InvalidOperationException("This item cannot be restored automatically.");
        var file = await _driveService.GetFileAsync(item.DriveFileId, ct);
        if (file is null || file.Trashed == true || file.Id != item.DriveFileId ||
            _pair.KeepsDriveItem(file.Id) ||
            await _driveService.GetRelativePathAsync(item.DriveFileId, _pair.RemoteFolderId, ct) is not { } remotePath)
            throw new InvalidOperationException("The Drive item has changed. Review it again.");
        ct.ThrowIfCancellationRequested();
        await ValidateReviewNameAsync(item, file, remotePath, ct);
        return file;
    }

    public async Task RestoreMissingAsync(DeletionRecord item, CancellationToken ct)
    {
        // A config reload must join a restore before replacing this engine or its state.
        await _cycleLock.WaitAsync(ct);
        try
        {
            if (_stopping) throw new OperationCanceledException("The sync engine is stopping.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _restoreStop.Token);
            await RestoreMissingCoreAsync(item, linked.Token);
        }
        finally { _cycleLock.Release(); }
    }

    private async Task RestoreMissingCoreAsync(DeletionRecord item, CancellationToken ct)
    {
        var file = await ReviewedFileAsync(item, ct);
        ct.ThrowIfCancellationRequested();
        var path = PathHelper.ToAbsolute(_pair.LocalPath, item.RelativePath);
        var folder = file.MimeType == "application/vnd.google-apps.folder";
        if (IOFile.Exists(path) || (!folder && Directory.Exists(path)) || !Directory.Exists(_pair.LocalPath))
            throw new InvalidOperationException("The local location changed. Restore stopped.");
        // Recovery-only startup can reach explicit restore before normal reconciliation.
        if (!folder)
        {
            await _publicationLock.WaitAsync(ct);
            try
            {
                foreach (var pending in await _stateStore.PendingPublicationsAsync(_pair.Id, ct) ?? [])
                    if (pending.Remote.DriveFileId == item.DriveFileId && pending.Local.RelativePath == item.RelativePath &&
                        pending.Local.LocalIdentity != null && !Path.Exists(path))
                        await _stateStore.DiscardPublicationAsync(_pair.Id, item.RelativePath, pending.Local.LocalIdentity);
            }
            finally { _publicationLock.Release(); }
        }
        // A selected child may have created its parent during an earlier restore.
        if ((!folder || !Directory.Exists(path)) &&
            !await DownloadRemoteFileAsync(file, item.RelativePath, _pair, ct, restore: true, review: item))
            throw new IOException("Restore did not publish a file.");
        var restored = folder ? Directory.Exists(path) : IOFile.Exists(path);
        if (!restored) throw new IOException("Restore could not be verified.");
        // Finish each successful file before attempting the next or observing shutdown.
        await _deletionCoordinator.ResolveAsync(_pair.Id, [item.Id], false, CancellationToken.None);
    }

    private CancellationTokenSource? _activeCycle;

    public void Pause()
    {
        Interlocked.Exchange(ref _paused, 1);
        // Stop the current Drive page, including any final pre-trash verification.
        // Explicit restores have a separate lifetime and remain available.
        try { _ = Volatile.Read(ref _activeCycle)?.CancelAsync(); }
        catch (ObjectDisposedException) { } // The cycle just finished.
        SetState(SyncState.Paused);
    }
    public void Resume()
    {
        if (RecoveryOnly) return;
        Interlocked.Exchange(ref _paused, 0);
        SetState(SyncState.Idle);
        if (StartupPending) WakeUp();
    }

    public async Task TriggerSyncAsync(CancellationToken ct)
    {
        if (_stopping || ct.IsCancellationRequested || !_startupWork.IsCompletedSuccessfully || IsHeld()) return;
        if (_starting)
        {
            WakeUp();
            return;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _internalCts?.Token ?? default);
        await RunSyncCycleAsync(_pair, linked.Token);
    }

    /// <summary>ID of the pair this engine syncs.</summary>
    public string PairId => _pair.Id;

    // Partial config reloads can replace the settings object while retaining this engine.
    public void ApplyCloudExclusions(SyncPair saved)
    {
        if (saved.Id != PairId) throw new InvalidOperationException("Different sync pair.");
        _pair.CloudOnlyPaths = saved.CloudOnlyPaths;
        _pair.CloudOnlyDriveIds = saved.CloudOnlyDriveIds;
    }

    public bool RecoveryOnly { get; private set; }

    public SyncPairStatus GetStatus() => new()
    {
        SyncPairId         = _pair.Id,
        LocalPath          = _pair.LocalPath,
        RemoteFolderName   = _pair.RemoteFolderName,
        State              = _deletionCoordinator.FrozenCount > 0 ? SyncState.DeletionFrozen :
                             !RecoveryOnly && Volatile.Read(ref _paused) == 1 ? SyncState.Paused : _state,
        PendingDeletions   = _deletionCoordinator.FrozenCount,
        PendingChanges     = _changeQueue.ReadyCount + _changeQueue.PendingCount,
        FailedOperations   = _retryTracker?.FailedCount ?? 0,
        ExhaustedRetries   = _retryTracker?.ExhaustedCount ?? 0,
        LastError          = _lastError,
        SelectedSubfolders = _pair.SelectedSubfolders,
    };

    // -------------------------------------------------------------------------
    // FileSystemWatcher
    // -------------------------------------------------------------------------

    private void SetupFileSystemWatcher(SyncPair pair)
    {
        PathHelper.EnsureDirectory(pair.LocalPath);

        _fsw = new FileSystemWatcher(pair.LocalPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter          = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize    = 65536,
            EnableRaisingEvents   = true,
        };

        _fswCreated = (_, e) => OnLocalChange(pair, ChangeKind.Created,  e.FullPath);
        _fswChanged = (_, e) => OnLocalChange(pair, ChangeKind.Modified, e.FullPath);
        _fswDeleted = (_, e) => OnLocalChange(pair, ChangeKind.Deleted,  e.FullPath);
        _fswRenamed = (_, e) => OnLocalRename(pair, e.OldFullPath, e.FullPath);
        _fswError   = (_, e) => OnWatcherError(pair, e.GetException());

        _fsw.Created += _fswCreated;
        _fsw.Changed += _fswChanged;
        _fsw.Deleted += _fswDeleted;
        _fsw.Renamed += _fswRenamed;
        _fsw.Error   += _fswError;

        _logger.LogDebug("FileSystemWatcher set up for {Path}", pair.LocalPath);
    }

    private volatile bool _localRootMissing;

    /// <summary>True while the pair's local root folder does not exist (deleted, drive unplugged).</summary>
    public bool LocalRootMissing => _localRootMissing;

    private void OnWatcherError(SyncPair pair, Exception? ex)
    {
        if (!Directory.Exists(pair.LocalPath))
        {
            if (_localRootMissing) return; // already reported - no error spam
            _localRootMissing = true;
            try { if (_fsw is not null) _fsw.EnableRaisingEvents = false; } catch { }
            _lastError = "Local folder missing";
            _logger.LogWarning("Local folder for pair {Id} is missing ({Path}). Sync is on hold until it comes back.", pair.Id, pair.LocalPath);
            SetState(SyncState.Error);
            _ = Task.Run(() => WaitForLocalRootAsync(pair));
            return;
        }
        _logger.LogWarning(ex, "FSW error for pair {Id}", pair.Id);
    }

    /// <summary>Called by the watcher error path and by tests.</summary>
    internal void CheckLocalRoot() => OnWatcherError(_pair, null);

    private async Task WaitForLocalRootAsync(SyncPair pair)
    {
        while (_localRootMissing)
        {
            try { await Task.Delay(LocalRootRecheck, _restoreStop.Token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            if (_stopping) return;
            if (!Directory.Exists(pair.LocalPath)) continue;
            // A failed startup removed its watcher. Let the validated retry own its replacement.
            if (_starting && _fsw is null)
            {
                _localRootMissing = false;
                WakeUp();
                return;
            }
            _localRootMissing = false;
            _lastError = null;
            _logger.LogInformation("Local folder for pair {Id} is back; resuming.", pair.Id);
            try
            {
                StopFileSystemWatcher();
                SetupFileSystemWatcher(pair);
            }
            catch (Exception e) { _logger.LogWarning(e, "Could not restart the folder watcher for pair {Id}", pair.Id); }
            SetState(SyncState.Idle);
            WakeUp();
        }
    }

    /// <summary>How often a missing local root is re-checked (tests shorten it).</summary>
    public TimeSpan LocalRootRecheck { get; set; } = TimeSpan.FromSeconds(10);

    private void OnLocalChange(SyncPair pair, ChangeKind kind, string absolutePath)
    {
        if (kind == ChangeKind.Deleted && _atomicWriter.ConsumeMove(absolutePath, null)) return;
        // Skip if this write was triggered by us (atomic download)
        if (_atomicWriter.IsInProgress(absolutePath)) return;

        var relativePath = TryMakeRelative(pair.LocalPath, absolutePath);
        if (relativePath is null) return;

        if (!_globFilter.IsIncluded(relativePath, pair)) return;
        if (kind != ChangeKind.Deleted && !Directory.Exists(absolutePath))
        {
            try
            {
                var fi = new FileInfo(absolutePath);
                if (fi.Length > pair.MaxFileSizeBytes)
                {
                    _logger.LogWarning("Skipping oversized file: {Path} ({Size:N0} bytes)", relativePath, fi.Length);
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
            {
                _logger.LogDebug(ex, "Cannot stat file '{Path}' in FSW handler — skipping event.", relativePath);
                return;
            }
        }

        // Mark file as pending in overlay (fire-and-forget; FSW callback must not block)
        if (_overlayStore is not null)
            _ = SetOverlayAsync(relativePath, OverlaySyncState.Pending);

        _changeQueue.Enqueue(new ChangeEvent
        {
            SyncPairId   = pair.Id,
            Side         = SyncSide.Local,
            Kind         = kind,
            RelativePath = relativePath,
        });
    }

    private void OnLocalRename(SyncPair pair, string oldAbsolutePath, string newAbsolutePath)
    {
        // A create-only download deliberately leaves the destination unsuppressed until it wins
        // the move. Match the writer's unique source as well, including delayed FSW callbacks.
        var prefix = newAbsolutePath + ".syncit-tmp-";
        if (oldAbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(oldAbsolutePath.AsSpan(prefix.Length), "N", out _)) return;
        if (_atomicWriter.ConsumeMove(oldAbsolutePath, newAbsolutePath)) return;

        var oldRel = TryMakeRelative(pair.LocalPath, oldAbsolutePath);
        var newRel = TryMakeRelative(pair.LocalPath, newAbsolutePath);
        if (oldRel is null || newRel is null) return;

        _changeQueue.Enqueue(new ChangeEvent
        {
            SyncPairId      = pair.Id,
            Side            = SyncSide.Local,
            Kind            = ChangeKind.Renamed,
            RelativePath    = newRel,
            OldRelativePath = oldRel,
        });
    }

    // -------------------------------------------------------------------------
    // Remote polling
    // -------------------------------------------------------------------------

    private async Task PollRemoteLoopAsync(SyncPair pair, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var delay = RecoveryBackoff.Next(ConsecutiveCycleFailures, _config.PollIntervalSeconds,
                    Math.Max(_config.RetryMaxDelaySeconds, 60));
                await WaitForNextCycleAsync(delay, ct);

                if (IsHeld()) continue;

                var ok = await RunSyncCycleAsync(pair, ct);

                // After a successful sync cycle, re-enqueue any retryable failed operations
                if (ok && _retryTracker is not null)
                {
                    var retryable = _retryTracker.GetRetryableEvents();
                    foreach (var ev in retryable)
                    {
                        _logger.LogDebug("Retrying failed operation: {Kind} '{Path}'", ev.Kind, ev.RelativePath);
                        _changeQueue.Enqueue(ev);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Never let the loop die: any unexpected error just counts as a failed cycle.
                Interlocked.Increment(ref _consecutiveCycleFailures);
                _logger.LogError(ex, "Error in poll loop for pair {Id}; will retry.", pair.Id);
                _lastError = ex.Message;
                SetState(SyncState.Error);
            }
        }
    }
    // -------------------------------------------------------------------------
    // Change consumer
    // -------------------------------------------------------------------------

    private async Task ConsumeChangesAsync(SyncPair pair, CancellationToken ct)
    {
        await foreach (var change in _changeQueue.ReadAllAsync(ct))
        {
            // While paused, wait instead of dropping events
            while (IsHeld() && !ct.IsCancellationRequested)
                await Task.Delay(500, ct);

            try
            {
                // Skip changes for files outside the current SelectedSubfolders filter
                if (change.Side == SyncSide.Local && !_globFilter.IsIncluded(change.RelativePath, pair))
                    continue;

                SetState(SyncState.Syncing, $"{change.Kind}: {change.RelativePath}");

                if (change.Kind == ChangeKind.Deleted)
                {
                    _keptNameCollisions.TryRemove(change.RelativePath, out _);
                    await HandleLocalDeleteAsync(change, pair, ct);
                }
                else
                {
                    if (change.OldRelativePath is { } oldPath) _keptNameCollisions.TryRemove(oldPath, out _);
                    await HandleLocalChangeAsync(change, pair, ct);
                }

                // Clear from retry tracker on success
                if (!_keptNameCollisions.ContainsKey(change.RelativePath))
                    _retryTracker?.MarkSuccess(change);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _logger.LogDebug("Change processing cancelled for '{Path}' (shutdown).", change.RelativePath);
                break;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errors);
                _metrics.RecordError();
                _lastError = ex.Message;
                LogActivity(ActivityType.Error, change.RelativePath, details: ex.Message);
                _logger.LogError(ex, "Error processing change {Kind} '{Path}'", change.Kind, change.RelativePath);

                // Record failure for retry (if tracker available and not exhausted)
                if (_retryTracker is not null && !_retryTracker.IsExhausted(change))
                    _retryTracker.RecordFailure(change, ex.Message);

                SetState(SyncState.Error);
            }
            finally
            {
                SetState(SyncState.Idle);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Sync cycle (called by poll loop and TriggerSyncAsync)
    // -------------------------------------------------------------------------

    /// <returns>true when the cycle reached Drive and finished; false when it failed.</returns>
    private async Task<bool> RunSyncCycleAsync(SyncPair pair, CancellationToken ct)
    {
        // Poll and Sync Now must read, apply and commit Drive pages in order.
        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _cycleLock.WaitAsync(ct);
        try
        {
            Volatile.Write(ref _activeCycle, cycle);
            if (_stopping || IsHeld()) return false;
            return await ApplySyncCycleAsync(pair, cycle.Token);
        }
        finally
        {
            Volatile.Write(ref _activeCycle, null);
            _cycleLock.Release();
        }
    }

    private async Task<bool> ApplySyncCycleAsync(SyncPair pair, CancellationToken ct)
    {
        SetState(SyncState.Syncing, "Checking for remote changes...");
        _metrics.StartCycle();

        try
        {
            var initialInterruptions = Interlocked.Read(ref _interruptedTransfers);
            await RecoverPublicationsAsync(pair, ct);
            var pageToken = await _stateStore.GetPageTokenAsync(pair.Id);
            if (pageToken is null) return true; // not initialized yet

            IReadOnlyList<Change> changes;
            string newToken;
            try
            {
                (changes, newToken) = await _driveService.ListChangesAsync(pageToken, ct);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (DriveErrors.IsExpiredPageToken(ex))
            {
                // The saved change token expired (e.g. the PC was off for a long time). Changes
                // since then are unknown, so take a fresh token and rescan both sides. The rescan
                // matches existing files and never deletes.
                _logger.LogWarning("Drive change token expired for pair {Id}; running a full rescan.", pair.Id);
                var freshToken = await _driveService.GetStartPageTokenAsync(ct);
                SetState(SyncState.Syncing, "Rescanning...");
                // Discover missing tracked files before any parallel transfer, not
                // halfway through the remote-only batch. An interrupted scan must
                // keep its old token so the entire inventory is retried on resume.
                if (await _stateStore.CountRecordsAsync(pair.Id, SyncSide.Local) > 0)
                    await ReconcileLocalChangesAsync(pair, ct, reviewOnly: true);
                if (IsHeld()) return false;
                var listedIds = new HashSet<string>(StringComparer.Ordinal);
                await InitialSyncAsync(pair, ct, listedIds);
                if (IsHeld() || initialInterruptions != Interlocked.Read(ref _interruptedTransfers))
                {
                    _metrics.EndCycle();
                    return false;
                }
                await JournalMissingDriveItemsAsync(pair, listedIds, ct);
                ct.ThrowIfCancellationRequested();
                await _stateStore.SavePageTokenAsync(pair.Id, freshToken);
                LogActivity(ActivityType.Info, "", details: "Full rescan after Drive change history expired");
                await _stateStore.SetLastSyncTimeAsync(pair.Id, DateTime.UtcNow);
                _metrics.EndCycle();
                MarkCycleSucceeded(pair);
                return true;
            }

            var deferred = await _stateStore.DeferredDownloadsAsync(pair.Id, ct);
            var publishing = await _stateStore.PendingPublicationsAsync(pair.Id, ct) ?? [];
            var removals = new List<DeletionRecord>();
            foreach (var change in changes)
            {
                ct.ThrowIfCancellationRequested();
                if (IsHeld())
                {
                    _metrics.EndCycle();
                    return false;
                }
                if (pair.KeepsDriveItem(change.FileId))
                {
                    Interlocked.Increment(ref _keptChangeVersion);
                    foreach (var (path, id) in _keptNameCollisions)
                    {
                        if (id == change.FileId && _globFilter.IsIncluded(path, pair))
                            RetryOccupiedName(pair, path);
                    }
                    continue;
                }
                // Handle deletions: file trashed on Drive, permanently deleted, or removed from our view
                if (change.File is null || change.File.Trashed == true || change.Removed == true)
                {
                    if (change.FileId is not null)
                    {
                        await _stateStore.ForgetDownloadAsync(pair.Id, change.FileId, ct);
                        await HandleRemoteDeleteAsync(change.FileId, change.File?.Trashed == true, pair, removals, ct);
                    }
                    continue;
                }

                var relativePath = await _driveService.GetRelativePathAsync(change.FileId!, pair.RemoteFolderId, ct);
                ct.ThrowIfCancellationRequested();
                if (relativePath is null) continue;
                relativePath = GetRemoteSyncRelativePath(change.File, relativePath);

                // Safety: reject paths that include Google Drive's virtual root name
                // (indicates GetRelativePathAsync walked past the sync root folder)
                if (relativePath.StartsWith("My Drive/", StringComparison.OrdinalIgnoreCase) ||
                    relativePath.StartsWith("My Drive\\", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("Rejected path '{Path}' for change {FileId} — path resolution walked past sync root.", relativePath, change.FileId);
                    continue;
                }

                if (!_globFilter.IsIncluded(relativePath, pair)) continue;

                var recovering = publishing.FirstOrDefault(x => x.Remote.DriveFileId == change.FileId);
                if (recovering != null && change.FileId != null)
                {
                    if (relativePath != recovering.Local.RelativePath || string.IsNullOrEmpty(change.File.HeadRevisionId) ||
                        change.File.HeadRevisionId != recovering.Remote.DriveRevisionId)
                        await _stateStore.DeferDownloadAsync(pair.Id, new(change.FileId, recovering.Local.RelativePath), ct);
                    continue;
                }

                // A move can be undone without changing the Drive revision. Resolve
                // only the observed hold, even when the change is an upload echo.
                var held = deferred.FirstOrDefault(x => x.NewDestination && x.DriveId == change.FileId);
                if (held != null) await ReleaseRevertedMoveAsync(pair, held, relativePath, ct);
                await HandleRemoteChangeAsync(change.File, relativePath, pair, ct);
            }

            ct.ThrowIfCancellationRequested();
            if (initialInterruptions != Interlocked.Read(ref _interruptedTransfers))
            {
                _metrics.EndCycle();
                return false;
            }

            // Journal the entire page before advancing its checkpoint, with only one review.
            if (removals.Count > 0) await _deletionCoordinator.SubmitAsync(pair, removals, ct);
            ct.ThrowIfCancellationRequested();
            await _stateStore.SavePageTokenAsync(pair.Id, newToken);
            if (deferred.Count > 0 && SyncModePolicy.AllowsDownload(pair))
                await RetryDeferredAsync(pair, deferred, changes, ct);

            ct.ThrowIfCancellationRequested();
            // Execute any approved deletions
            await _deletionCoordinator.ExecuteApprovedAsync(pair, ct);

            await _stateStore.SetLastSyncTimeAsync(pair.Id, DateTime.UtcNow);
            _metrics.EndCycle();
            MarkCycleSucceeded(pair);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _metrics.EndCycle();
            _logger.LogInformation("Sync cycle cancelled for pair {Id}.", pair.Id);
            return false;
        }
        catch (Exception ex)
        {
            _metrics.EndCycle();
            Interlocked.Increment(ref _errors);
            _metrics.RecordError();
            _lastError = ex.Message;
            LogActivity(ActivityType.Error, "", details: $"Sync cycle failed: {ex.Message}");
            var failures = Interlocked.Increment(ref _consecutiveCycleFailures);
            if (NetworkErrors.IsNetworkError(ex))
            {
                _lastError = "Offline - retrying automatically";
                var next = RecoveryBackoff.Next(failures, _config.PollIntervalSeconds, Math.Max(_config.RetryMaxDelaySeconds, 60));
                _logger.LogWarning("Google Drive unreachable for pair {Id} (failure {N}): {Msg}. Next retry in {Sec:0}s or when the network comes back.",
                    pair.Id, failures, ex.Message, next.TotalSeconds);
                SetState(SyncState.Offline);
            }
            else
            {
                _logger.LogError(ex, "Sync cycle failed for pair {Id}", pair.Id);
                SetState(SyncState.Error);
            }
            return false;
        }
    }

    private void MarkCycleSucceeded(SyncPair pair)
    {
        var previous = Interlocked.Exchange(ref _consecutiveCycleFailures, 0);
        if (previous > 0)
        {
            _lastError = null;
            _logger.LogInformation("Connection to Google Drive restored for pair {Id} after {N} failed cycle(s).", pair.Id, previous);
            LogActivity(ActivityType.Info, "", details: "Back online - sync resumed");
        }
        SetState(SyncState.Idle);
    }

    // -------------------------------------------------------------------------
    // Initial sync
    // -------------------------------------------------------------------------

    // A folder marker is path history only. It never authorizes a file
    // operation or competes with the Drive ID of a moved item.
    private async Task RememberFolderAsync(SyncPair pair, string path)
    {
        if (await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, path) is { IsDeleted: false }) return;
        await _stateStore.UpsertRecordAsync(new FileRecord
        {
            SyncPairId = pair.Id, Side = SyncSide.Remote, RelativePath = path,
            MimeType = "application/vnd.google-apps.folder", ModifiedUtc = DateTime.UtcNow
        });
    }

    // An expired cursor loses both explicit trash events and loss-of-access
    // notifications. Absence from a listing alone never authorizes local trash.
    private async Task JournalMissingDriveItemsAsync(SyncPair pair, HashSet<string> listedIds, CancellationToken ct)
    {
        if (!SyncModePolicy.AllowsLocalDeleteFromRemote(pair) ||
            await _stateStore.CountRecordsAsync(pair.Id, SyncSide.Remote) == 0) return;
        var candidates = new List<FileRecord>();
        await foreach (var record in _stateStore.StreamRecordsAsync(pair.Id, SyncSide.Remote, ct))
        {
            if (record.IsDeleted || record.DriveFileId is not { } id || pair.KeepsDriveItem(id) || listedIds.Contains(id) ||
                record.MimeType == "application/vnd.google-apps.folder" || ExportedFiles.IsExportOf(record) ||
                !_globFilter.IsIncluded(record.RelativePath, pair) ||
                !IOFile.Exists(PathHelper.ToAbsolute(pair.LocalPath, record.RelativePath))) continue;
            candidates.Add(record);
        }

        var removals = new List<DeletionRecord>();
        foreach (var record in candidates)
        {
            var id = record.DriveFileId!;
            if (await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, record.RelativePath) is not { IsDeleted: false }) continue;
            var live = await _driveService.GetFileAsync(id, ct);
            if (live != null && (live.Id != id || live.Trashed != true)) continue;
            removals.Add(new DeletionRecord
            {
                SyncPairId = pair.Id, Side = SyncSide.Local, RelativePath = record.RelativePath,
                DriveFileId = id, SizeBytes = record.SizeBytes, ModifiedUtc = record.ModifiedUtc,
                TriggerReason = live is null ? "RemovedFromDriveView" : "DeletedRemotely"
            });
        }
        if (removals.Count > 0) await _deletionCoordinator.SubmitAsync(pair, removals, ct);
    }

    private async Task InitialSyncAsync(SyncPair pair, CancellationToken ct, HashSet<string>? listedIds = null)
    {
        _logger.LogInformation("Running initial sync for pair '{Id}'...", pair.Id);
        const int maxConcurrency = 8;

        var remoteFiles = await ScanRemoteAsync(pair, pair.SelectedSubfolders, ct);
        if (listedIds != null)
            foreach (var item in remoteFiles.Values)
                if (item.Id is { } id) listedIds.Add(id);
        var remoteNames = new HashSet<string>(remoteFiles.Keys, PathKey.Comparer);
        _logger.LogInformation("Initial sync: found {Remote} remote files for pair '{Id}'.", remoteFiles.Count, pair.Id);

        if (TransferBlocked()) return;
        // A resumed or expired inventory can omit tracked files after Drive
        // trash or a move. Preserve their IDs for change processing.
        var tracked = new HashSet<string>(PathKey.Comparer);
        var previousPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        // Old local copies retained after a cloud move may have no remote
        // row. Their parent directories are not new local folders either.
        foreach (var side in new[] { SyncSide.Local, SyncSide.Remote })
        {
            if (await _stateStore.CountRecordsAsync(pair.Id, side) == 0) continue;
            await foreach (var record in _stateStore.StreamRecordsAsync(pair.Id, side, ct))
            {
                if (record.IsDeleted) continue;
                if (side == SyncSide.Remote && record.DriveFileId is { } id)
                    previousPaths[id] = record.RelativePath;
                var path = record.RelativePath;
                while (tracked.Add(path))
                {
                    var slash = path.LastIndexOf('/');
                    if (slash < 0) break;
                    path = path[..slash];
                }
            }
        }

        // Collect local files and categorize them
        var localFiles = new HashSet<string>(PathKey.Comparer);
        var toUpload = new List<(string absPath, string rel)>();
        var toBothExist = new List<(string absPath, string rel, Google.Apis.Drive.v3.Data.File remoteFile)>();

        foreach (var absPath in Directory.EnumerateFiles(pair.LocalPath, "*", SearchOption.AllDirectories))
        {
            var rel = TryMakeRelative(pair.LocalPath, absPath);
            if (rel is null || !_globFilter.IsIncluded(rel, pair)) continue;
            if (new FileInfo(absPath).Length > pair.MaxFileSizeBytes) continue;
            localFiles.Add(rel);

            if (remoteNames.TryGetValue(rel, out var drivePath))
            {
                var file = remoteFiles[drivePath];
                // Snapshot both sides before parallel moves can remove old rows.
                // A retained path and a new Drive ID are unrelated even when
                // one side would win under the configured conflict policy.
                if (tracked.Contains(rel) && (file.Id is null ||
                    !previousPaths.TryGetValue(file.Id, out var original) || !PathKey.Comparer.Equals(original, rel)))
                {
                    if (file.Id is not null)
                        await _stateStore.DeferDownloadAsync(pair.Id, new(file.Id, drivePath, NewDestination: true), ct);
                    await ReportCollisionAsync(pair, drivePath,
                        "Another Drive item uses a tracked local name. Review both copies and rename the Drive item to retry.");
                    continue;
                }
                toBothExist.Add((absPath, drivePath, file));
            }
            else if (!tracked.Contains(rel))
                toUpload.Add((absPath, rel));
        }

        // Process local directories — only create on Drive if they don't already exist remotely.
        // Also add the top-level selected subfolders themselves to remoteFiles (they aren't yielded
        // by ListFilesWithPathsAsync since it lists from inside them).
        foreach (var absDir in Directory.EnumerateDirectories(pair.LocalPath, "*", SearchOption.AllDirectories))
        {
            var rel = TryMakeRelative(pair.LocalPath, absDir);
            if (rel is null || !_globFilter.IsIncluded(rel, pair)) continue;

            // Skip directories not under any selected subfolder
            if (pair.SelectedSubfolders.Count > 0 && !pair.SelectedSubfolders.Any(sf =>
                rel.Equals(sf, StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith(sf + "/", StringComparison.OrdinalIgnoreCase) ||
                sf.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase)))
                continue;

            localFiles.Add(rel);

            if (TransferBlocked()) return;
            if (remoteFiles.TryGetValue(rel, out var existing))
            {
                if (existing.MimeType == "application/vnd.google-apps.folder")
                    await RememberFolderAsync(pair, rel);
            }
            else if (!tracked.Contains(rel))
            {
                if (await EnsureDriveFolderAsync(pair, rel, null, ct) is null) return;
                await RememberFolderAsync(pair, rel);
                LogActivity(ActivityType.FolderCreated, rel, details: "Folder synced to Drive");
                _logger.LogInformation("Folder created on Drive: {Path}", rel);
            }
        }

        // Process "both exist" — hash comparison, mostly no transfer (parallel)
        _logger.LogInformation("Initial sync: {Both} files exist on both sides, {Upload} local-only, {Download} remote-only.",
            toBothExist.Count, toUpload.Count, remoteFiles.Count(r => !localFiles.Contains(r.Key)));

        await Parallel.ForEachAsync(toBothExist, new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
            async (item, token) => { if (!TransferBlocked()) await HandleBothExistAsync(item.rel, item.absPath, item.remoteFile, pair, token); });

        // Upload local-only files (parallel, bounded concurrency)
        await Parallel.ForEachAsync(toUpload, new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
            async (item, token) => { if (!TransferBlocked()) await UploadLocalFileAsync(item.absPath, item.rel, pair, token); });

        // Download remote-only files (parallel, bounded concurrency)
        var toDownload = remoteFiles.Where(r => !localFiles.Contains(r.Key)).ToList();
        await Parallel.ForEachAsync(toDownload, new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
            async (item, token) =>
            {
                if (TransferBlocked()) return;
                if (item.Value.Id is { } id && previousPaths.TryGetValue(id, out var oldPath) &&
                    !PathKey.Comparer.Equals(oldPath, item.Key) && item.Value.MimeType != "application/vnd.google-apps.folder")
                    await HandleRemoteChangeAsync(item.Value, item.Key, pair, token);
                else
                    await DownloadNewRemoteItemAsync(item.Value, item.Key, pair, token);
            });

        if (TransferBlocked()) return;
        // Batch-set all synced files and folders to Synced overlay state (background: thousands of files
        // must not delay "engine started")
        if (_overlayStore is not null)
            _ = Task.Run(async () =>
        {
            try
            {
                var overlayItems = new List<(string, OverlaySyncState)>();
                foreach (var absDir in Directory.EnumerateDirectories(pair.LocalPath, "*", SearchOption.AllDirectories))
                {
                    var rel = TryMakeRelative(pair.LocalPath, absDir);
                    if (rel is not null && _globFilter.IsIncluded(rel, pair))
                        overlayItems.Add((absDir, OverlaySyncState.Synced));
                }
                foreach (var absPath in Directory.EnumerateFiles(pair.LocalPath, "*", SearchOption.AllDirectories))
                {
                    var rel = TryMakeRelative(pair.LocalPath, absPath);
                    if (rel is not null && _globFilter.IsIncluded(rel, pair))
                        overlayItems.Add((absPath, _keptNameCollisions.ContainsKey(rel) ? OverlaySyncState.Error : OverlaySyncState.Synced));
                }
                if (overlayItems.Count > 0)
                    await _overlayStore.SetBatchAsync(overlayItems, ct);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to set initial overlay state for pair {Id}", pair.Id);
            }
        }, ct);

        _logger.LogInformation("Initial sync complete for pair '{Id}'.", pair.Id);
    }

    /// <summary>
    /// Detects local changes that happened while the engine was stopped.
    /// Compares baseline records against actual filesystem state and enqueues
    /// synthetic events for any discrepancies.
    /// </summary>
    private async Task<List<(string absPath, string rel)>> ReconcileLocalChangesAsync(SyncPair pair, CancellationToken ct, bool reviewOnly = false)
    {
        _logger.LogInformation("Reconciling local changes for pair '{Id}'...", pair.Id);
        int deleted = 0, modified = 0;
        var missing = new List<DeletionRecord>();

        // 1. Check baseline records against actual files — detect deletes and modifications
        var baselinePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var rec in _stateStore.StreamRecordsAsync(pair.Id, SyncSide.Local, ct))
        {
            if (rec.IsDeleted) continue;

            // Skip baselines for files outside the current SelectedSubfolders filter
            if (!_globFilter.IsIncluded(rec.RelativePath, pair)) continue;

            baselinePaths.Add(rec.RelativePath);

            var absPath = PathHelper.ToAbsolute(pair.LocalPath, rec.RelativePath);

            if (!IOFile.Exists(absPath) && !Directory.Exists(absPath))
            {
                // An absent path after downtime is ambiguous. Never queue a synthetic live delete.
                if (SyncModePolicy.PropagatesLocalDeletes(pair))
                {
                    var remote = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, rec.RelativePath);
                    if (remote is { IsDeleted: false, DriveFileId: not null } && !pair.KeepsDriveItem(remote.DriveFileId) &&
                        remote.MimeType != "application/vnd.google-apps.folder")
                        missing.Add(new DeletionRecord
                        {
                            SyncPairId = pair.Id, Side = SyncSide.Remote, RelativePath = rec.RelativePath,
                            DriveFileId = remote.DriveFileId, SizeBytes = remote.SizeBytes,
                            ModifiedUtc = remote.ModifiedUtc, TriggerReason = "MissingAtStartup"
                        });
                }
                deleted++;
            }
            else
            {
                // File exists — check if modified since baseline
                if (reviewOnly) continue;
                var detectResult = FastChangeDetector.CheckLocalFile(absPath, rec);
                if (detectResult == ChangeResult.NeedsHash)
                {
                    _changeQueue.Enqueue(new ChangeEvent
                    {
                        SyncPairId   = pair.Id,
                        Side         = SyncSide.Local,
                        Kind         = ChangeKind.Modified,
                        RelativePath = rec.RelativePath,
                    });
                    modified++;
                }
            }
        }

        if (missing.Count > 0)
            await _deletionCoordinator.SubmitAsync(pair, missing, ct);
        else
            await _deletionCoordinator.RenotifyFrozenAsync(pair.Id, ct);
        if (reviewOnly) return [];
        // Keep the inventory intact across a hold so new files still get a remote comparison.
        // 2. Check for new local files not in baseline.
        // Instead of blindly uploading, run through initial-sync logic (check Drive first)
        // to avoid re-uploading files that already exist remotely (e.g. newly added subfolder).
        var newLocalFiles = new List<(string absPath, string rel)>();
        if (Directory.Exists(pair.LocalPath))
        {
            foreach (var absPath in Directory.EnumerateFiles(pair.LocalPath, "*", SearchOption.AllDirectories))
            {
                var rel = TryMakeRelative(pair.LocalPath, absPath);
                if (rel is null || !_globFilter.IsIncluded(rel, pair)) continue;
                if (baselinePaths.Contains(rel)) continue;

                try
                {
                    var fi = new FileInfo(absPath);
                    if (fi.Length > pair.MaxFileSizeBytes) continue;
                }
                catch { continue; }

                newLocalFiles.Add((absPath, rel));
            }
        }

        if (deleted + modified > 0)
            _logger.LogInformation(
                "Reconciliation found {Del} deleted, {Mod} modified for pair '{Id}'.",
                deleted, modified, pair.Id);

        if (newLocalFiles.Count > 0)
        {
            // Run a mini initial sync for these files: list remote counterparts,
            // hash-compare if both exist, only upload truly new files.
            _logger.LogInformation(
                "Reconciliation found {New} new local files for pair '{Id}' — running initial sync for them.",
                newLocalFiles.Count, pair.Id);
            if (_deletionCoordinator.FrozenCount > 0) return newLocalFiles;
            var before = Interlocked.Read(ref _interruptedTransfers);
            await ReconcileNewFilesViaInitialSyncAsync(pair, newLocalFiles, ct);
            if (before != Interlocked.Read(ref _interruptedTransfers)) return newLocalFiles;
        }
        else if (deleted + modified == 0)
        {
            _logger.LogDebug("Reconciliation: no local changes detected for pair '{Id}'.", pair.Id);
        }
        return [];
    }

    /// <summary>
    /// For files found locally with no baseline, check Drive before uploading.
    /// This handles the case where a new subfolder is added to SelectedSubfolders —
    /// files exist on both sides but have no baselines yet.
    /// </summary>
    private async Task ReconcileNewFilesViaInitialSyncAsync(
        SyncPair pair,
        List<(string absPath, string rel)> newLocalFiles,
        CancellationToken ct)
    {
        const int maxConcurrency = 8;

        // Determine which subfolders contain new files and list remote files for them
        newLocalFiles.RemoveAll(f => !IOFile.Exists(f.absPath) || !_globFilter.IsIncluded(f.rel, pair));
        if (newLocalFiles.Count == 0) return;
        var folders = newLocalFiles.Any(f => !f.rel.Contains('/'))
            ? Array.Empty<string>()
            : newLocalFiles.Select(f => f.rel.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var remoteFiles = await ScanRemoteAsync(pair, folders, ct);
        var remoteNames = new HashSet<string>(remoteFiles.Keys, PathKey.Comparer);
        _logger.LogInformation("Reconciliation: found {Remote} remote files for comparison.", remoteFiles.Count);

        // Categorize: both-exist vs upload-only
        var toBothExist = new List<(string absPath, string rel, DriveFile remoteFile)>();
        var toUpload = new List<(string absPath, string rel)>();

        foreach (var (absPath, rel) in newLocalFiles)
        {
            if (remoteNames.TryGetValue(rel, out var drivePath))
                toBothExist.Add((absPath, drivePath, remoteFiles[drivePath]));
            else
                toUpload.Add((absPath, rel));
        }

        _logger.LogInformation("Reconciliation: {Both} files exist on both sides, {Upload} local-only.",
            toBothExist.Count, toUpload.Count);

        // Process both-exist (hash compare, parallel)
        await Parallel.ForEachAsync(toBothExist,
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
            async (item, token) => { if (!TransferBlocked()) await HandleBothExistAsync(item.rel, item.absPath, item.remoteFile, pair, token); });

        // Upload truly new files (parallel)
        await Parallel.ForEachAsync(toUpload,
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
            async (item, token) => { if (!TransferBlocked()) await UploadLocalFileAsync(item.absPath, item.rel, pair, token); });

        // Download remote-only files (files on Drive but not locally)
        var localRels = new HashSet<string>(newLocalFiles.Select(f => f.rel), PathKey.Comparer);
        var toDownload = remoteFiles.Where(r => !localRels.Contains(r.Key)).ToList();

        // Only download files that also have no baseline (truly new remote files)
        var toDownloadNew = new List<KeyValuePair<string, DriveFile>>();
        foreach (var item in toDownload)
        {
            var existing = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, item.Key);
            if (existing is null)
                toDownloadNew.Add(item);
        }

        if (toDownloadNew.Count > 0)
        {
            _logger.LogInformation("Reconciliation: {Download} remote-only files to download.", toDownloadNew.Count);
            await Parallel.ForEachAsync(toDownloadNew,
                new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
                async (item, token) => { if (!TransferBlocked()) await DownloadNewRemoteItemAsync(item.Value, item.Key, pair, token); });
        }
    }

    // -------------------------------------------------------------------------
    // Local change handlers
    // -------------------------------------------------------------------------

    private async Task HandleLocalChangeAsync(ChangeEvent ev, SyncPair pair, CancellationToken ct)
    {
        var absolutePath = PathHelper.ToAbsolute(pair.LocalPath, ev.RelativePath);

        // Directory events: create the folder on Drive, log, and return
        if (Directory.Exists(absolutePath) && ev.Kind != ChangeKind.Deleted)
        {
            if (ev.Kind == ChangeKind.Created)
            {
                if (await EnsureDriveFolderAsync(pair, ev.RelativePath, ev, ct) is null) return;
                await SetOverlayAsync(ev.RelativePath, OverlaySyncState.Synced, ct);
                await RememberFolderAsync(pair, ev.RelativePath);
                LogActivity(ActivityType.FolderCreated, ev.RelativePath);
                _logger.LogInformation("Folder created: {Path}", ev.RelativePath);
            }
            else if (ev.Kind == ChangeKind.Renamed && ev.OldRelativePath is not null)
            {
                if (await EnsureDriveFolderAsync(pair, ev.RelativePath, ev, ct) is null) return;
                await SetOverlayAsync(ev.RelativePath, OverlaySyncState.Synced, ct);
                await RememberFolderAsync(pair, ev.RelativePath);
                LogActivity(ActivityType.Renamed, ev.RelativePath, details: $"Folder renamed from {ev.OldRelativePath}");
                _logger.LogInformation("Folder renamed: '{Old}' → '{New}'", ev.OldRelativePath, ev.RelativePath);

                // FSW does not fire events for files inside a renamed folder on Windows.
                // Include empty subfolders and files even when the source was excluded.
                // Enqueue each item at the new path as Created so it gets uploaded under
                // the new Drive folder. Old-path baselines will be detected as missing
                // locally on the next reconciliation and cleaned up via the deletion pipeline.
                foreach (var absFile in Directory.EnumerateFileSystemEntries(absolutePath, "*", new EnumerationOptions
                    { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    var rel = TryMakeRelative(pair.LocalPath, absFile);
                    if (rel is not null && _globFilter.IsIncluded(rel, pair))
                        _changeQueue.Enqueue(new ChangeEvent
                        {
                            SyncPairId   = pair.Id,
                            Side         = SyncSide.Local,
                            Kind         = ChangeKind.Created,
                            RelativePath = rel,
                        });
                }
            }
            return;
        }

        if (ev.Kind == ChangeKind.Renamed && ev.OldRelativePath is { } old &&
            !_globFilter.IsIncluded(old, pair))
        {
            // Moving out of an exclusion must not move the cloud-only source.
            ev = ev with { Kind = ChangeKind.Created, OldRelativePath = null };
        }

        // If file was deleted while we were waiting, treat as a delete
        if (!IOFile.Exists(absolutePath) && !Directory.Exists(absolutePath) && ev.Kind != ChangeKind.Deleted)
        {
            _logger.LogDebug("File vanished before processing: {Path} — treating as delete.", ev.RelativePath);
            await HandleLocalDeleteAsync(ev with { Kind = ChangeKind.Deleted }, pair, ct);
            return;
        }

        // Wait until the file is readable and has stopped changing (apps write in bursts;
        // uploading mid-save sends a half-written file).
        if (IOFile.Exists(absolutePath) && !FileLockHelper.IsSettled(absolutePath, SettleTime) && ev.RetryCount < FileLockHelper.MaxRetries)
        {
            _logger.LogDebug("File busy or still changing: {Path} — requeueing (attempt {N})", ev.RelativePath, ev.RetryCount + 1);
            await Task.Delay(FileLockHelper.RetryDelay(ev.RetryCount), ct);
            _changeQueue.Enqueue(ev with { RetryCount = ev.RetryCount + 1 });
            return;
        }

        var baseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, ev.RelativePath);

        if (await IsBlockedMoveAsync(pair, ev.RelativePath, baseline?.DriveFileId, ct)) return;

        // Exported Google Docs/Sheets/Slides are copies of a Google file: never upload them back
        // (that would create a duplicate next to the real Google file). Edit them in Google instead.
        if (ExportedFiles.IsExportOf(baseline) && ev.Kind != ChangeKind.Renamed)
        {
            _logger.LogInformation("Not uploading '{Path}': it is an exported copy of a Google file (edit it in Google Drive).", ev.RelativePath);
            return;
        }

        if (ev.Kind == ChangeKind.Renamed && ev.OldRelativePath is not null
            && await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, ev.OldRelativePath) is { DriveFileId: not null } movedBaseline)
        {
            if (await IsBlockedMoveAsync(pair, ev.OldRelativePath, movedBaseline.DriveFileId, ct)) return;
            // The Drive round trip may outlive the watcher event. Keep the same file
            // and parent chain stable through the optional content update and re-key.
            using var renameParent = PinnedDirectory.Open(Path.GetDirectoryName(absolutePath)!, ct);
            using var renameFile = IOFile.OpenHandle(absolutePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var source = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, ev.OldRelativePath);
            if (movedBaseline.IsDeleted || ExportedFiles.IsExportOf(movedBaseline) ||
                source is not { IsDeleted: false, LocalIdentity: not null } ||
                source.LocalIdentity == FileRecord.LegacyIdentity ||
                source.LocalIdentity != VerifiedFileMove.ReadIdentity(absolutePath) ||
                (baseline != null && baseline.DriveFileId != movedBaseline.DriveFileId))
            {
                await ReportCollisionAsync(pair, ev.RelativePath,
                    "Local rename could not be verified. Drive was not changed. Review both names in Drive.");
                return;
            }

            // Rename/move the Drive file in place: no re-upload, keeps its ID, history and sharing.
            // Also covers case-only renames ("report.pdf" -> "Report.pdf").
            var newName   = Path.GetFileName(ev.RelativePath);
            var newParent = Path.GetDirectoryName(ev.RelativePath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
            var newParentId = newParent.Length > 0
                ? await EnsureDriveFolderAsync(pair, newParent, ev, ct)
                : pair.RemoteFolderId;
            if (newParentId is null) return;
            var moved = await DriveWriteGuard.RunAsync(() => DelayWrite(ev), () =>
                _driveService.MoveFileAsync(movedBaseline.DriveFileId, newName, newParentId, ct));
            if (moved is null) return;

            // Re-key baselines: remove the old path first (matters for case-only renames).
            await _stateStore.RemoveRecordAsync(pair.Id, SyncSide.Remote, ev.OldRelativePath);
            await _stateStore.RemoveRecordAsync(pair.Id, SyncSide.Local, ev.OldRelativePath);
            var movedLocal = await BuildLocalRecordAsync(pair.Id, ev.RelativePath, absolutePath);
            if (moved.Md5Checksum is { Length: > 0 } remoteHash &&
                !string.Equals(remoteHash, movedBaseline.ContentHash, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(remoteHash, movedLocal?.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                // A rename is not consent to overwrite an edit made on Drive.
                // Keep the actual common ancestor for the subsequent comparison.
                source.RelativePath = movedBaseline.RelativePath = ev.RelativePath;
                await _stateStore.UpsertRecordAsync(source);
                await _stateStore.UpsertRecordAsync(movedBaseline);
                await _stateStore.DeferDownloadAsync(pair.Id, new(movedBaseline.DriveFileId, ev.RelativePath), ct);
                if (!string.Equals(source.ContentHash, movedLocal?.ContentHash, StringComparison.OrdinalIgnoreCase))
                    await ReportCollisionAsync(pair, ev.RelativePath, "Both copies changed during rename. Review both files manually.");
                return;
            }
            // A deferred upload must still compare both sides against the last shared content.
            source.RelativePath = ev.RelativePath;
            var unchanged = movedLocal is not null && string.Equals(movedLocal.ContentHash,
                moved.Md5Checksum ?? movedBaseline.ContentHash, StringComparison.OrdinalIgnoreCase);
            await _stateStore.UpsertRecordAsync(unchanged ? movedLocal! : source);
            await _stateStore.UpsertRecordAsync(BuildRemoteRecord(pair.Id, ev.RelativePath, moved));
            if (movedLocal is not null && !unchanged)
                await UploadLocalFileAsync(absolutePath, ev.RelativePath, pair, ct, moved.Id, watcher: ev with { Kind = ChangeKind.Modified });
            await SetOverlayAsync(ev.RelativePath, OverlaySyncState.Synced, ct);
            LogActivity(ActivityType.Renamed, ev.RelativePath, details: $"Renamed from {ev.OldRelativePath}");
            _logger.LogInformation("Renamed on Drive: '{Old}' → '{New}'", ev.OldRelativePath, ev.RelativePath);
        }
        else if (ev.Kind == ChangeKind.Renamed && ev.OldRelativePath is not null)
        {
            // No known Drive identity at the old name. Never infer a delete from a later lookup.
            if (!await UploadLocalFileAsync(absolutePath, ev.RelativePath, pair, ct, watcher: ev)) return;
            await _stateStore.RemoveRecordAsync(pair.Id, SyncSide.Remote, ev.OldRelativePath);
            await _stateStore.RemoveRecordAsync(pair.Id, SyncSide.Local, ev.OldRelativePath);
            LogActivity(ActivityType.Renamed, ev.RelativePath, details: $"Renamed from {ev.OldRelativePath}");
        }
        else if (baseline?.DriveFileId is not null)
        {
            // Existing Drive file — check for conflict
            var localRecord = await BuildLocalRecordAsync(pair.Id, ev.RelativePath, absolutePath);
            if (localRecord is null) return;

            // A watcher replay can outlive an edit (including undo during a frozen rename).
            // With no local delta, leave any newer Drive revision for the normal poll.
            var localBaseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, ev.RelativePath);
            if (localRecord.ContentHash is { Length: > 0 } hash &&
                (hash.Equals(baseline.ContentHash, StringComparison.OrdinalIgnoreCase) ||
                 hash.Equals(localBaseline?.ContentHash, StringComparison.OrdinalIgnoreCase)))
            {
                await SetOverlayAsync(ev.RelativePath, OverlaySyncState.Synced, ct);
                return;
            }

            if (baseline.DriveRevisionId is not null || baseline.ContentHash is not null)
            {
                var remoteFile = await _driveService.GetFileAsync(baseline.DriveFileId, ct);
                if (remoteFile is null || remoteFile.Trashed == true || remoteFile.Id != baseline.DriveFileId)
                {
                    await ReportCollisionAsync(pair, ev.RelativePath, "Drive file unavailable. Local copy kept for review.");
                    return;
                }
                if ((baseline.DriveRevisionId is not null && remoteFile.HeadRevisionId != baseline.DriveRevisionId) ||
                    (baseline.ContentHash is not null && !string.Equals(remoteFile.Md5Checksum, baseline.ContentHash, StringComparison.OrdinalIgnoreCase)))
                {
                    await ResolveConflictAsync(localRecord, remoteFile, ev.RelativePath, pair, ct, ev);
                    return;
                }
            }

            // Existing files use the same guarded transfer slot as new files.
            await UploadLocalFileAsync(absolutePath, ev.RelativePath, pair, ct, baseline.DriveFileId, watcher: ev);
        }
        else
        {
            await UploadLocalFileAsync(absolutePath, ev.RelativePath, pair, ct, watcher: ev);
        }
    }

    private Task<string?> EnsureDriveFolderAsync(SyncPair pair, string path, ChangeEvent? watcher, CancellationToken ct) =>
        DriveWriteGuard.RunAsync(() => DelayWrite(watcher), () =>
            _driveService.EnsureFolderPathAsync(pair.RemoteFolderId, path.Replace('/', Path.DirectorySeparatorChar), ct));

    private bool DelayWrite(ChangeEvent? watcher)
    {
        if (!TransferBlocked()) return false;
        // Inventory and poll work retain their checkpoints. A watcher event
        // has already left the queue, so replay it after the hold instead.
        if (watcher != null) _changeQueue.Enqueue(watcher);
        return true;
    }

    private async Task HandleLocalDeleteAsync(ChangeEvent ev, SyncPair pair, CancellationToken ct)
    {
        if (!SyncModePolicy.PropagatesLocalDeletes(pair))
        {
            _logger.LogDebug("Backup mode: local delete of '{Path}' is kept on Drive.", ev.RelativePath);
            return;
        }
        var baseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, ev.RelativePath);
        // A directory move out of the watched tree may produce only one event. Group
        // missing tracked children, never the container or a similarly named sibling.
        var missing = new List<DeletionRecord>();
        void Add(FileRecord remote)
        {
            if (remote.IsDeleted || remote.DriveFileId is null || pair.KeepsDriveItem(remote.DriveFileId) || remote.MimeType == "application/vnd.google-apps.folder" ||
                !_globFilter.IsIncluded(remote.RelativePath, pair) ||
                Path.Exists(PathHelper.ToAbsolute(pair.LocalPath, remote.RelativePath))) return;
            missing.Add(new DeletionRecord
            {
                SyncPairId = pair.Id, RelativePath = remote.RelativePath, Side = SyncSide.Remote,
                DriveFileId = remote.DriveFileId, SizeBytes = remote.SizeBytes,
                ModifiedUtc = remote.ModifiedUtc, TriggerReason = "DeletedLocally"
            });
        }

        if (baseline is not null && baseline.MimeType != "application/vnd.google-apps.folder")
            Add(baseline);
        else
        {
            var prefix = PathHelper.Normalize(ev.RelativePath).TrimEnd('/') + "/";
            var children = new List<string>();
            await foreach (var local in _stateStore.StreamRecordsAsync(pair.Id, SyncSide.Local, ct))
                if (!local.IsDeleted && PathHelper.Normalize(local.RelativePath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    children.Add(local.RelativePath);
            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                if (await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, child) is { } remote)
                    Add(remote);
            }
        }
        if (missing.Count > 0) await _deletionCoordinator.SubmitAsync(pair, missing, ct);

        // Remove overlay state for deleted file
        if (_overlayStore is not null)
        {
            try
            {
                var absPath = PathHelper.ToAbsolute(pair.LocalPath, ev.RelativePath);
                await _overlayStore.RemoveAsync(absPath, ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to remove overlay state for deleted '{Path}'", ev.RelativePath);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Remote change handlers
    // -------------------------------------------------------------------------

    private async Task<bool> HoldMissingTrackedAsync(DriveFile file, string path, SyncPair pair, CancellationToken ct)
    {
        if (file.Id is null || file.MimeType == "application/vnd.google-apps.folder" ||
            Path.Exists(PathHelper.ToAbsolute(pair.LocalPath, path))) return false;
        var tracked = await _stateStore.GetRecordByDriveFileIdAsync(pair.Id, SyncSide.Remote, file.Id);
        if (tracked is not { IsDeleted: false } || !_globFilter.IsIncluded(tracked.RelativePath, pair) ||
            Path.Exists(PathHelper.ToAbsolute(pair.LocalPath, tracked.RelativePath)) ||
            await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, tracked.RelativePath) is not { IsDeleted: false })
            return false;

        var reviewPath = tracked.RelativePath;
        if (!PathKey.Comparer.Equals(reviewPath, path))
        {
            // The watcher may still be debouncing deletion of the old name.
            // Bind the decision to the current Drive name for Restore and Keep.
            if (!await _stateStore.RelocateMissingAsync(pair.Id, reviewPath, path, file.Id, ct))
            {
                await _stateStore.DeferDownloadAsync(pair.Id, new(file.Id, path, NewDestination: true), ct);
                await ReportCollisionAsync(pair, path, "The new Drive name has separate history. Review both names before restoring.");
                return true;
            }
            reviewPath = path;
        }

        // A poll or rescan can race ahead of the debounced watcher. Use the same
        // review path, and leave the newest Drive version for an explicit Restore.
        await HandleLocalDeleteAsync(new ChangeEvent { SyncPairId = pair.Id, Kind = ChangeKind.Deleted,
            Side = SyncSide.Local, RelativePath = reviewPath }, pair, ct);
        return true;
    }

    private async Task HandleRemoteChangeAsync(
        Google.Apis.Drive.v3.Data.File file,
        string relativePath,
        SyncPair pair,
        CancellationToken ct)
    {
        if (!SyncModePolicy.AllowsDownload(pair) || pair.KeepsDriveItem(file.Id)) return;
        var localAbsPath = PathHelper.ToAbsolute(pair.LocalPath, relativePath);

        if (await HoldMissingTrackedAsync(file, relativePath, pair, ct)) return;
        // State lookup is not cancellable. Recheck before creating any missing parent.
        ct.ThrowIfCancellationRequested();
        if (TransferBlocked()) return;
        using var destinationParent = PinnedDirectory.Open(Path.GetDirectoryName(localAbsPath)!, ct);

        // A pre-upgrade remote ID alone is not evidence that SyncIt wrote this file.
        var trackedRemote = file.Id is null ? null :
            await _stateStore.GetRecordByDriveFileIdAsync(pair.Id, SyncSide.Remote, file.Id);
        if (GoogleDocExportMap.IsGoogleDoc(file.MimeType) && Path.Exists(localAbsPath))
        {
            if (!pair.ExportGoogleDocs) return;
            var savedPath = trackedRemote is { IsDeleted: false } && PathKey.Comparer.Equals(trackedRemote.RelativePath, relativePath)
                ? trackedRemote.RelativePath : relativePath;
            if (!await IsUnchangedExportAsync(pair, savedPath, localAbsPath, file.Id, ct))
            {
                await HoldOccupiedExportAsync(pair, savedPath, file.Id, ct);
                return;
            }
        }

        // Case-only rename on Drive ("notes.txt" -> "Notes.txt"): rename the local file too.
        // Windows treats both names as the same file, so the normal rename path missed it.
        if (file.Id is not null && trackedRemote is { } byId &&
            _globFilter.IsIncluded(byId.RelativePath, pair) && PathKey.IsCaseOnlyChange(byId.RelativePath, relativePath))
        {
            var oldAbs = PathHelper.ToAbsolute(pair.LocalPath, byId.RelativePath);
            var oldLocal = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, byId.RelativePath);
            // Legacy history cannot authorize a rename. Refresh changed binary content
            // under the original spelling, preserving the old bytes in Protected.
            // Only the newly published file has an identity eligible for a rename.
            if (oldLocal?.LocalIdentity == FileRecord.LegacyIdentity && IOFile.Exists(oldAbs) &&
                file.Md5Checksum is { Length: > 0 } updatedHash &&
                !string.Equals(updatedHash, byId.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                if (!await DownloadRemoteFileAsync(file, byId.RelativePath, pair, ct)) return;
                oldLocal = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, byId.RelativePath);
                byId = BuildRemoteRecord(pair.Id, byId.RelativePath, file);
            }
            if (IOFile.Exists(oldAbs) &&
                (oldLocal is not { IsDeleted: false, LocalIdentity: not null, ContentHash: not null } ||
                 await VerifiedFileMove.TryMoveAsync(oldAbs, () => localAbsPath, oldLocal.ContentHash,
                     move => _atomicWriter.CommitMove(oldAbs, localAbsPath, move), ct, oldLocal.LocalIdentity) is null))
            {
                await _stateStore.DeferDownloadAsync(pair.Id, new(file.Id, byId.RelativePath), ct);
                await ReportCollisionAsync(pair, relativePath, "Rename skipped. The original local file could not be verified. Review both copies.");
                return;
            }
            await _stateStore.RenameCaseAsync(pair.Id, byId.RelativePath, relativePath, file.Id, ct);
            LogActivity(ActivityType.Renamed, relativePath, details: $"Renamed from {byId.RelativePath}");
            _logger.LogInformation("Remote case-only rename: '{Old}' → '{New}'", byId.RelativePath, relativePath);
        }

        var localBaseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, relativePath);
        var remoteBaseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, relativePath);

        // Skip if the Drive revision matches our baseline — this is our own upload being
        // echoed back by the Changes API. No action needed; avoids unnecessary re-downloads
        // that can trigger FSW events and (in rare races) duplicate uploads.
        if (remoteBaseline is not null && remoteBaseline.DriveFileId == file.Id
            && !string.IsNullOrEmpty(remoteBaseline.DriveRevisionId)
            && remoteBaseline.DriveRevisionId == file.HeadRevisionId)
        {
            _logger.LogDebug("Skipping remote change for '{Path}' — revision unchanged (own upload echo).", relativePath);
            return;
        }

        // An occupied name blocks this Drive item only, never the rest of the page.
        if (file.Id is not null && (remoteBaseline is null || remoteBaseline.DriveFileId != file.Id))
        {
            var old = trackedRemote;
            var moved = old is not null && !PathKey.Comparer.Equals(old.RelativePath, relativePath);
            if (file.MimeType == "application/vnd.google-apps.folder")
            {
                await DownloadRemoteFileAsync(file, relativePath, pair, ct);
                return;
            }

            string? movedIdentity = null;
            if (moved && !Path.Exists(localAbsPath) && _globFilter.IsIncluded(old!.RelativePath, pair) &&
                file.Md5Checksum is { Length: > 0 } hash)
            {
                var source = PathHelper.ToAbsolute(pair.LocalPath, old.RelativePath);
                var tracked = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, old.RelativePath);
                if (IOFile.Exists(source) && tracked is { IsDeleted: false, LocalIdentity: not null } &&
                    string.Equals(tracked.ContentHash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    if (await VerifiedFileMove.TryMoveAsync(source, () => localAbsPath, hash,
                        move => _atomicWriter.CommitMove(source, localAbsPath, move), ct, tracked.LocalIdentity) is not null)
                        movedIdentity = tracked.LocalIdentity;
                }
            }

            if (Path.Exists(localAbsPath))
            {
                // A crash after the NTFS move can leave the old baseline at the old name.
                // Recover only the exact moved file, never an independent matching copy.
                if (movedIdentity is null && moved && _globFilter.IsIncluded(old!.RelativePath, pair) &&
                    !Path.Exists(PathHelper.ToAbsolute(pair.LocalPath, old.RelativePath)) &&
                    await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, old.RelativePath) is
                        { IsDeleted: false, LocalIdentity: not null } original &&
                    string.Equals(original.ContentHash, file.Md5Checksum, StringComparison.OrdinalIgnoreCase) &&
                    VerifiedFileMove.ReadyForRefresh(localAbsPath, original.LocalIdentity))
                    movedIdentity = original.LocalIdentity;
                if (movedIdentity is null || movedIdentity != VerifiedFileMove.ReadIdentity(localAbsPath) ||
                    !IOFile.Exists(localAbsPath) || string.IsNullOrEmpty(file.Md5Checksum) ||
                    !string.Equals(await HashHelper.ComputeMd5Async(localAbsPath, ct), file.Md5Checksum,
                        StringComparison.OrdinalIgnoreCase))
                {
                    await _stateStore.DeferDownloadAsync(pair.Id, new(file.Id, relativePath, NewDestination: true), ct);
                    await ReportCollisionAsync(pair, relativePath, "Move the existing local item aside to retry this Drive download.");
                    return;
                }
                var info = new FileInfo(localAbsPath);
                await _stateStore.SaveTransferAsync(BuildRemoteRecord(pair.Id, relativePath, file), new FileRecord
                {
                    SyncPairId = pair.Id, Side = SyncSide.Local, RelativePath = relativePath,
                    LocalIdentity = movedIdentity, SizeBytes = info.Length, ModifiedUtc = info.LastWriteTimeUtc, ContentHash = file.Md5Checksum
                });
            }
            else
            {
                try
                {
                    if (!await DownloadRemoteFileAsync(file, relativePath, pair, ct, restore: true)) return;
                }
                catch (IOException ex) when (IsAlreadyExists(ex) && Path.Exists(localAbsPath))
                {
                    await _stateStore.DeferDownloadAsync(pair.Id, new(file.Id, relativePath, NewDestination: true), ct);
                    await ReportCollisionAsync(pair, relativePath, "Move the existing local item aside to retry this Drive download.");
                    return;
                }
            }

            if (moved)
            {
                await _stateStore.RemoveRecordAsync(pair.Id, SyncSide.Remote, old!.RelativePath);
                // Retain a preserved source's local history so startup cannot treat it as a new upload.
                if (!Path.Exists(PathHelper.ToAbsolute(pair.LocalPath, old.RelativePath)))
                    await _stateStore.RemoveRecordAsync(pair.Id, SyncSide.Local, old.RelativePath);
                LogActivity(ActivityType.Renamed, relativePath, details: $"Renamed from {old.RelativePath}");
            }
            return;
        }

        if (localBaseline?.LocalIdentity is { } expected && expected != FileRecord.LegacyIdentity && IOFile.Exists(localAbsPath) &&
            VerifiedFileMove.ReadIdentity(localAbsPath) != expected)
        {
            if (file.Id is not null)
                await _stateStore.DeferDownloadAsync(pair.Id, new(file.Id, relativePath), ct);
            await ReportCollisionAsync(pair, relativePath, "Local file replaced. Review both copies before synchronizing.");
            return;
        }

        // Check if local also changed since baseline → conflict
        if (localBaseline is not null && IOFile.Exists(localAbsPath))
        {
            var detectResult = FastChangeDetector.CheckLocalFile(localAbsPath, localBaseline);
            if (detectResult == ChangeResult.NeedsHash)
            {
                var localHash = await HashHelper.ComputeMd5Async(localAbsPath, ct);
                if (localHash != localBaseline.ContentHash)
                {
                    // Both local and remote changed → conflict
                    var localInfo = new FileInfo(localAbsPath);
                    var localRecord = new FileRecord
                    {
                        SyncPairId   = pair.Id,
                        Side         = SyncSide.Local,
                        RelativePath = relativePath,
                        ContentHash  = localHash,
                        ModifiedUtc  = localInfo.LastWriteTimeUtc,
                        SizeBytes    = localInfo.Length,
                    };
                    await ResolveConflictAsync(localRecord, file, relativePath, pair, ct);
                    return;
                }
            }
        }

        // No conflict — download
        await DownloadRemoteFileAsync(file, relativePath, pair, ct);
    }

    private async Task HandleRemoteDeleteAsync(string driveFileId, bool confirmedTrash, SyncPair pair, List<DeletionRecord> removals, CancellationToken ct)
    {
        if (!SyncModePolicy.AllowsLocalDeleteFromRemote(pair)) return; // backup only: never delete on the PC
        // Find by driveFileId since we only have the ID, not the path
        var found = await _stateStore.GetRecordByDriveFileIdAsync(pair.Id, SyncSide.Remote, driveFileId);
        if (found is null || !_globFilter.IsIncluded(found.RelativePath, pair)) return;

        // Workspace exports are local copies. Drive has no binary checksum for them.
        if (ExportedFiles.IsExportOf(found)) return;

        // Check if local file was modified since our baseline — if so, keep it (local wins)
        var localAbsPath = PathHelper.ToAbsolute(pair.LocalPath, found.RelativePath);
        var localBaseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, found.RelativePath);
        if (localBaseline is not null && IOFile.Exists(localAbsPath))
        {
            var detectResult = FastChangeDetector.CheckLocalFile(localAbsPath, localBaseline);
            if (detectResult == ChangeResult.NeedsHash)
            {
                var localHash = await HashHelper.ComputeMd5Async(localAbsPath, ct);
                if (localHash != localBaseline.ContentHash)
                {
                    // Local file was modified but remote deleted — keep local, re-upload
                    _logger.LogWarning(
                        "Remote deleted '{Path}' but local was modified — keeping local copy and re-uploading.",
                        found.RelativePath);
                    await UploadLocalFileAsync(localAbsPath, found.RelativePath, pair, ct);
                    return;
                }
            }
        }

        var deletion = new DeletionRecord
        {
            SyncPairId    = pair.Id,
            RelativePath  = found.RelativePath,
            DriveFileId   = driveFileId,
            Side          = SyncSide.Local,   // we're deleting the LOCAL copy
            SizeBytes     = found.SizeBytes,
            ModifiedUtc   = found.ModifiedUtc,
            TriggerReason = confirmedTrash ? "DeletedRemotely" : "RemovedFromDriveView",
        };

        removals.Add(deletion);
    }

    // -------------------------------------------------------------------------
    // Upload / Download
    // -------------------------------------------------------------------------

    // The local draft and incoming Drive item have no common history. A watcher
    // event or rescan must not turn a name match into permission to update either.
    // A kept ID can still occupy a new local file's name. Retry when Drive reports a change to that ID.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _keptNameCollisions = new(PathKey.Comparer);

    private long _keptChangeVersion;

    private void RetryOccupiedName(SyncPair pair, string path) =>
        _changeQueue.Enqueue(new ChangeEvent
        {
            SyncPairId = pair.Id, Side = SyncSide.Local, RelativePath = path, Kind = ChangeKind.Created
        });

    private async Task<bool> IsBlockedMoveAsync(SyncPair pair, string path, string? driveId, CancellationToken ct,
        bool resolvingCopy = false)
    {
        if (pair.KeepsDriveItem(driveId))
        {
            _keptNameCollisions[path] = driveId!;
            await ReportCollisionAsync(pair, path,
                "Upload paused. A cloud-only file uses this name. Rename the local file or move the cloud-only file in Drive to retry.");
            await SetOverlayAsync(path, OverlaySyncState.Error, ct);
            return true;
        }
        var publishing = await _stateStore.PendingPublicationsAsync(pair.Id, ct);
        if (publishing?.Any(p => PathKey.Comparer.Equals(p.Local.RelativePath, path) ||
            (driveId != null && p.Remote.DriveFileId == driveId)) == true) return true;
        var pending = await _stateStore.DeferredDownloadsAsync(pair.Id, ct);
        var held = pending?.Any(item => !(resolvingCopy && item.CopyPath != null && item.DriveId == driveId) &&
            (item.DriveId == driveId || PathKey.Comparer.Equals(item.Path, path))) == true;
        if (!held)
        {
            // A watcher or startup comparison may discover a move before Changes
            // delivers it. Match the ID against its original name before treating
            // identical bytes as a baseline or applying any conflict preference.
            if (driveId is null ||
                await _stateStore.GetRecordByDriveFileIdAsync(pair.Id, SyncSide.Remote, driveId) is not { IsDeleted: false } known ||
                PathKey.Comparer.Equals(known.RelativePath, path)) return false;
            await _stateStore.DeferDownloadAsync(pair.Id, new(driveId, path, NewDestination: true), ct);
        }
        await ReportCollisionAsync(pair, path, "Upload paused while a Drive download needs review. Compare both copies before retrying.");
        return true;
    }

    private async Task<bool> UploadLocalFileAsync(string absolutePath, string relativePath, SyncPair pair, CancellationToken ct,
        string? existingDriveFileId = null, bool resolvingCopy = false, ChangeEvent? watcher = null)
    {
        if (!IOFile.Exists(absolutePath)) return false;

        if (await IsBlockedMoveAsync(pair, relativePath, existingDriveFileId, ct, resolvingCopy)) return false;
        if (DelayWrite(watcher)) return false;
        var fileName   = Path.GetFileName(relativePath);
        var parentRel  = Path.GetDirectoryName(relativePath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
        var parentId   = existingDriveFileId is null && parentRel.Length > 0
            ? await EnsureDriveFolderAsync(pair, parentRel, watcher, ct)
            : pair.RemoteFolderId;
        if (parentId is null) return false;

        // Look before creating: if Drive already has a file with this name here (no baseline yet,
        // e.g. after a reset, a crash mid-upload, or another device), reuse it instead of
        // creating a duplicate. Same content: just record it. Different content: conflict rules.
        if (existingDriveFileId is null)
        {
            var beforeLookup = Interlocked.Read(ref _keptChangeVersion);
            var existingRemote = await _driveService.FindFileAsync(parentId, fileName, ct);
            if (!pair.KeepsDriveItem(existingRemote?.Id)) _keptNameCollisions.TryRemove(relativePath, out _);
            if (existingRemote?.Id is not null)
            {
                if (await IsBlockedMoveAsync(pair, relativePath, existingRemote.Id, ct))
                {
                    // A poll may have consumed the rename while the lookup was in flight,
                    // before this path was registered for notifications.
                    if (pair.KeepsDriveItem(existingRemote.Id) && beforeLookup != Interlocked.Read(ref _keptChangeVersion))
                        RetryOccupiedName(pair, relativePath);
                    return false;
                }
                var localHash = await HashHelper.ComputeMd5Async(absolutePath, ct);
                var info = new FileInfo(absolutePath);
                var localRecord = new FileRecord
                {
                    SyncPairId = pair.Id, Side = SyncSide.Local, RelativePath = relativePath,
                    SizeBytes = info.Length, ModifiedUtc = info.LastWriteTimeUtc, ContentHash = localHash,
                };
                if (string.Equals(localHash, existingRemote.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    await _stateStore.UpsertRecordAsync(localRecord);
                    await _stateStore.UpsertRecordAsync(BuildRemoteRecord(pair.Id, relativePath, existingRemote));
                    await SetOverlayAsync(relativePath, OverlaySyncState.Synced, ct);
                    _logger.LogInformation("Already on Drive (same content), not uploading again: {Path}", relativePath);
                    return true;
                }
                _logger.LogInformation("Drive already has '{Path}' with different content; applying conflict rules instead of creating a copy.", relativePath);
                await ResolveConflictAsync(localRecord, existingRemote, relativePath, pair, ct, watcher);
                return false;
            }
        }

        await _transferSlim.WaitAsync(ct);
        try
        {
            if (DelayWrite(watcher)) return false;
            var fileSize = new FileInfo(absolutePath).Length;
            await SetOverlayAsync(relativePath, OverlaySyncState.Syncing, ct);

            var mimeType   = MimeTypeFor(relativePath);
            // When the file already exists on Drive (e.g. a conflict found during the first sync),
            // update it in place. Creating a new file would leave two files with the same name on Drive.
            var uploadingIdentity = VerifiedFileMove.ReadIdentity(absolutePath);
            ct.ThrowIfCancellationRequested();
            if (DelayWrite(watcher) || pair.KeepsDriveItem(existingDriveFileId) ||
                !_globFilter.IsIncluded(relativePath, pair)) return false;
            var progress = TransferTracker.Start(pair.Id, relativePath, TransferDirection.Upload, fileSize);
            var uploaded = await DriveWriteGuard.RunAsync(() => DelayWrite(watcher), () => existingDriveFileId is not null
                ? _driveService.UpdateFileAsync(existingDriveFileId, absolutePath, mimeType, progress, ct)
                : _driveService.UploadFileAsync(absolutePath, fileName, parentId, mimeType, progress, ct));
            if (uploaded is null)
            {
                TransferTracker.Fail(pair.Id, relativePath, "Paused for review.");
                return false;
            }
            var localMeta  = new FileInfo(absolutePath);

            await _stateStore.SaveTransferAsync(BuildRemoteRecord(pair.Id, relativePath, uploaded), new FileRecord
            {
                SyncPairId   = pair.Id,
                Side         = SyncSide.Local,
                RelativePath = relativePath,
                LocalIdentity = uploadingIdentity,
                SizeBytes    = localMeta.Length,
                ModifiedUtc  = localMeta.LastWriteTimeUtc,
                ContentHash  = uploaded.Md5Checksum,
            });

            TransferTracker.Complete(pair.Id, relativePath);
            await SetOverlayAsync(relativePath, OverlaySyncState.Synced, ct);
            Interlocked.Increment(ref _filesUploaded);
            _metrics.RecordUpload(localMeta.Length);
            LogActivity(ActivityType.Upload, relativePath, localMeta.Length);
            _logger.LogInformation(existingDriveFileId is null ? "Uploaded: {Path}" : "Updated: {Path}", relativePath);
            return true;
        }
        catch (Exception ex)
        {
            TransferTracker.Fail(pair.Id, relativePath, ex.Message);
            await SetOverlayAsync(relativePath, OverlaySyncState.Error);
            throw;
        }
        finally { _transferSlim.Release(); }
    }

    private async Task<bool> ReleaseRevertedMoveAsync(SyncPair pair, DeferredDownload held, string livePath, CancellationToken ct)
    {
        if (PathKey.Comparer.Equals(held.Path, livePath) ||
            await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, livePath) is not { IsDeleted: false } original ||
            original.DriveFileId != held.DriveId) return false;
        await _stateStore.ClearDestinationAsync(pair.Id, held.DriveId, held.Path, ct);
        return true;
    }

    // Retry an earlier page independently of the changes cursor. Never replay a
    // stored Drive payload, treat a missing local file as consent, or upload on
    // an ordinary retry. Revalidate the live pair, identity, path and revision.
    private async Task RetryDeferredAsync(SyncPair pair, IReadOnlyList<DeferredDownload> pending,
        IReadOnlyList<Change> changes, CancellationToken ct)
    {
        var changed = changes.Select(c => c.FileId).ToHashSet(StringComparer.Ordinal);
        foreach (var item in pending)
        {
            if (_deletionCoordinator.FrozenCount > 0) return;
            if (pair.KeepsDriveItem(item.DriveId))
            {
                await _stateStore.ForgetDownloadAsync(pair.Id, item.DriveId, ct);
                continue;
            }
            if (changed.Contains(item.DriveId)) continue;
            if ((await _stateStore.PendingPublicationsAsync(pair.Id, ct))?.Any(x => x.Remote.DriveFileId == item.DriveId) == true)
                continue;
            try
            {
                if (!_globFilter.IsIncluded(item.Path, pair)) continue;
                if (item.NewDestination)
                {
                    var incoming = await _driveService.GetFileAsync(item.DriveId, ct);
                    if (incoming is null || incoming.Trashed == true || incoming.Id != item.DriveId) continue;
                    var name = await _driveService.GetRelativePathAsync(item.DriveId, pair.RemoteFolderId, ct);
                    if (name is null) continue;
                    var destination = GetRemoteSyncRelativePath(incoming, name);
                    if (destination.StartsWith("My Drive/", StringComparison.OrdinalIgnoreCase) ||
                        destination.StartsWith("My Drive\\", StringComparison.OrdinalIgnoreCase) ||
                        !_globFilter.IsIncluded(destination, pair)) continue;
                    // A first download has no prior baseline to return to. Follow
                    // the live ID to its new path using normal collision checks.
                    if (destination != item.Path)
                        await ReleaseRevertedMoveAsync(pair, item, destination, ct);
                    else if (Path.Exists(PathHelper.ToAbsolute(pair.LocalPath, item.Path))) continue;
                    await HandleRemoteChangeAsync(incoming, destination, pair, ct);
                    continue;
                }
                var baseline = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, item.Path);
                var local = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, item.Path);
                if (baseline is not { IsDeleted: false } || baseline.DriveFileId != item.DriveId ||
                    local is not { IsDeleted: false, LocalIdentity: not null, ContentHash: not null })
                {
                    await _stateStore.ForgetDownloadAsync(pair.Id, item.DriveId, ct);
                    continue;
                }

                var path = PathHelper.ToAbsolute(pair.LocalPath, item.Path);
                var identity = local.LocalIdentity == FileRecord.LegacyIdentity
                    ? VerifiedFileMove.ReadIdentity(path) : local.LocalIdentity;
                if (identity is null || !VerifiedFileMove.ReadyForRefresh(path, identity)) continue;
                if (item.CopyPath != null && (pair.ConflictPolicy.Resolution != ConflictResolution.KeepBoth ||
                    Path.Exists(PathHelper.ToAbsolute(pair.LocalPath, item.CopyPath)))) continue;
                var file = await _driveService.GetFileAsync(item.DriveId, ct);
                if (file is null || file.Id != item.DriveId || file.Trashed == true) continue;
                var actual = await _driveService.GetRelativePathAsync(item.DriveId, pair.RemoteFolderId, ct);
                if (actual is null) continue;
                var livePath = GetRemoteSyncRelativePath(file, actual);
                if (livePath is null || !_globFilter.IsIncluded(livePath, pair) ||
                    livePath.StartsWith("My Drive/", StringComparison.OrdinalIgnoreCase) ||
                    livePath.StartsWith("My Drive\\", StringComparison.OrdinalIgnoreCase)) continue;
                if (!PathKey.Comparer.Equals(livePath, item.Path))
                {
                    await HandleRemoteChangeAsync(file, livePath, pair, ct);
                    continue;
                }
                if (livePath == item.Path && !string.IsNullOrEmpty(file.HeadRevisionId) &&
                    file.HeadRevisionId == baseline.DriveRevisionId)
                {
                    await _stateStore.ForgetDownloadAsync(pair.Id, item.DriveId, ct);
                    continue;
                }
                // A deferred conflict is a reason to compare again, not a decision to upload.
                // Undoing a local edit leaves only Drive changed, even with the original mtime.
                var current = await BuildLocalRecordAsync(pair.Id, item.Path, path);
                if (current is null || current.LocalIdentity != identity) continue;
                if (string.Equals(current.ContentHash, local.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    if (PathKey.IsCaseOnlyChange(item.Path, livePath))
                        await HandleRemoteChangeAsync(file, livePath, pair, ct);
                    else
                        await DownloadRemoteFileAsync(file, item.Path, pair, ct);
                }
                else if (item.ConflictHash != null && pair.ConflictPolicy.Resolution == ConflictResolution.PreferRemote &&
                         string.Equals(current.ContentHash, item.ConflictHash, StringComparison.OrdinalIgnoreCase))
                    await DownloadRemoteFileAsync(file, item.Path, pair, ct, conflictLocal: current);
                else if (item.CopyPath != null && pair.ConflictPolicy.Resolution == ConflictResolution.KeepBoth &&
                         SyncModePolicy.AllowsDownload(pair))
                    await ResolveConflictAsync(current, file, item.Path, pair, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Deferred download will retry for {Path}", item.Path);
            }
        }
    }

    private async Task DownloadNewRemoteItemAsync(DriveFile file, string relativePath, SyncPair pair, CancellationToken ct)
    {
        // The local scan may predate a long user review. Never replace a file created since then.
        if (!_globFilter.IsIncluded(relativePath, pair) || !SyncModePolicy.AllowsDownload(pair)) return;
        var path = PathHelper.ToAbsolute(pair.LocalPath, relativePath);
        if (!Path.Exists(path))
        {
            if (await HoldMissingTrackedAsync(file, relativePath, pair, ct)) return;
            try
            {
                await DownloadRemoteFileAsync(file, relativePath, pair, ct, restore: true);
                return;
            }
            catch (IOException ex) when (IsAlreadyExists(ex) && Path.Exists(path))
            {
                // Publication lost a create-only race. Report it just like an early collision.
            }
        }

        if (file.MimeType == "application/vnd.google-apps.folder" && Directory.Exists(path)) return;
        if (file.Id is not null)
            await _stateStore.DeferDownloadAsync(pair.Id, new(file.Id, relativePath, NewDestination: true), ct);
        if (GoogleDocExportMap.IsGoogleDoc(file.MimeType))
            await ReportOccupiedExportAsync(pair, relativePath);
        else
            await ReportCollisionAsync(pair, relativePath,
                "Download skipped because the local path exists. Review both copies and rename the Drive item to a unique name to retry.");
    }

    // NTFS and SQLite cannot share a transaction. The staged file retains its
    // identity across File.Move. Only finish a commit for that exact publication.
    private async Task RecoverPublicationsAsync(SyncPair pair, CancellationToken ct)
    {
        await _publicationLock.WaitAsync(ct);
        try
        {
            foreach (var item in await _stateStore.PendingPublicationsAsync(pair.Id, ct) ?? [])
            {
                var local = item.Local;
                if (!_globFilter.IsIncluded(local.RelativePath, pair)) continue;
                var path = PathHelper.ToAbsolute(pair.LocalPath, local.RelativePath);
                try
                {
                    if (local.LocalIdentity is null) continue;
                    using var read = IOFile.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var identity = VerifiedFileMove.ReadIdentity(path);
                    if (identity != local.LocalIdentity)
                    {
                        // A crash can also precede publication. A verified original
                        // means the staged download never became the live copy.
                        var original = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, local.RelativePath);
                        var remote = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, local.RelativePath);
                        if (original is { IsDeleted: false, ContentHash: not null, LocalIdentity: not null } &&
                            remote is { IsDeleted: false, DriveFileId: not null } && remote.DriveFileId == item.Remote.DriveFileId &&
                            identity != null && (identity == original.LocalIdentity ||
                                (original.LocalIdentity == FileRecord.LegacyIdentity &&
                                 original.ModifiedUtc == IOFile.GetLastWriteTimeUtc(path) &&
                                 original.SizeBytes == new FileInfo(path).Length)) &&
                            string.Equals(original.ContentHash, await HashHelper.ComputeMd5Async(path, ct), StringComparison.OrdinalIgnoreCase))
                        {
                            await _stateStore.DeferDownloadAsync(pair.Id, new(remote.DriveFileId, local.RelativePath), ct);
                            await _stateStore.DiscardPublicationAsync(pair.Id, local.RelativePath, local.LocalIdentity);
                            continue;
                        }
                        await ReportCollisionAsync(pair, local.RelativePath, "Interrupted download was replaced. Review both copies.");
                        continue;
                    }
                    if (string.Equals(local.ContentHash, await HashHelper.ComputeMd5Async(path, ct), StringComparison.OrdinalIgnoreCase))
                        await _stateStore.RecoverTransferAsync(item.Remote, local);
                    else
                        await ReportCollisionAsync(pair, local.RelativePath, "Interrupted download was edited. Review the local and Drive copies.");
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // There is no live publication to adopt. Leave missing-file
                    // review and explicit restore available at the original name.
                    if (local.LocalIdentity != null && Directory.Exists(pair.LocalPath))
                    {
                        if (item.Remote.DriveFileId is { } id &&
                            await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, local.RelativePath) is null)
                            await _stateStore.DeferDownloadAsync(pair.Id, new(id, local.RelativePath, NewDestination: true), ct);
                        await _stateStore.DiscardPublicationAsync(pair.Id, local.RelativePath, local.LocalIdentity);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Interrupted download unavailable. Retrying {Path} next cycle.", local.RelativePath);
                }
            }
        }
        finally { _publicationLock.Release(); }
    }

    private async Task<bool> DownloadRemoteFileAsync(
        Google.Apis.Drive.v3.Data.File file,
        string relativePath,
        SyncPair pair,
        CancellationToken ct, bool restore = false, FileRecord? conflictLocal = null, bool conflictCopy = false,
        DeletionRecord? review = null)
    {
        var explicitRestore = review != null;
        if (pair.KeepsDriveItem(file.Id) || (!explicitRestore && !SyncModePolicy.AllowsDownload(pair)))
        {
            _logger.LogDebug("Backup mode: not downloading '{Path}'.", relativePath);
            return false;
        }
        var isGoogleAppsType = file.MimeType?.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal) == true;
        var isFolder = file.MimeType == "application/vnd.google-apps.folder";

        // Google Apps types that aren't in our export map can never be downloaded —
        // skip them silently (e.g. shortcuts, maps, sites, Jamboard, etc.)
        if (isGoogleAppsType && !GoogleDocExportMap.IsGoogleDoc(file.MimeType) && !isFolder)
        {
            _logger.LogDebug("Skipping non-downloadable Google Apps file: {Path} (MIME: {Mime})", relativePath, file.MimeType);
            return false;
        }

        ct.ThrowIfCancellationRequested();
        if (!explicitRestore && TransferBlocked()) return false;
        // Folders are handled by EnsureFolderPathAsync, not download
        if (isFolder)
        {
            var folderLocalPath = PathHelper.ToAbsolute(pair.LocalPath, relativePath);
            using var folder = PinnedDirectory.Open(folderLocalPath, ct);
            await RememberFolderAsync(pair, relativePath);
            await SetOverlayAsync(relativePath, OverlaySyncState.Synced, ct);
            LogActivity(ActivityType.FolderCreated, relativePath, details: "Remote folder synced locally");
            return true;
        }

        var localPath = PathHelper.ToAbsolute(pair.LocalPath, relativePath);

        // Determine output path (Google Docs get a different extension)
        string outputPath = localPath;
        string? exportMime = null;

        if (GoogleDocExportMap.TryGetExport(file.MimeType, pair, out exportMime, out var ext))
        {
            if (!pair.ExportGoogleDocs)
            {
                _logger.LogDebug("Skipping Google Doc (export disabled): {Path}", relativePath);
                return false;
            }
            outputPath = localPath.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                ? localPath
                : localPath + ext;
        }
        else if (isGoogleAppsType)
        {
            // Safety: any remaining google-apps type without an export mapping can't be downloaded
            _logger.LogDebug("Skipping unknown Google Apps type: {Path} (MIME: {Mime})", relativePath, file.MimeType);
            return false;
        }

        FileRecord? previous = null;
        string? stagedIdentity = null;
        bool published = false, locked = false;
        await _transferSlim.WaitAsync(ct);
        try
        {
            if (!explicitRestore && TransferBlocked()) return false;
            var totalBytes = file.Size ?? 0;
            if (!restore && !conflictCopy && await HoldMissingTrackedAsync(file, relativePath, pair, ct))
                return false;
            var progress = TransferTracker.Start(pair.Id, relativePath, TransferDirection.Download, totalBytes);
            await SetOverlayAsync(relativePath, OverlaySyncState.Syncing, ct);
            string? writtenIdentity;
            string? expectedMd5 = string.IsNullOrEmpty(file.Md5Checksum) ? null : file.Md5Checksum;

            // Capture the synchronized version before any network wait. Never give a
            // concurrent save to the transfer merely because it now occupies this path.
            previous = !restore && !conflictCopy
                ? await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, relativePath) : null;
            var isExport = !string.IsNullOrEmpty(exportMime);
            var legacy = previous?.LocalIdentity == FileRecord.LegacyIdentity;
            var expectedIdentity = legacy ? VerifiedFileMove.ReadIdentity(outputPath) : previous?.LocalIdentity;
            Func<Task>? finalizeBackup = null;
            async Task PreservePreviousAsync()
            {
                if (previous is not { IsDeleted: false, ContentHash.Length: > 0, LocalIdentity: not null } ||
                    expectedIdentity is null || string.IsNullOrEmpty(file.Id)) throw new DownloadCollisionException();
                var source = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, relativePath);
                if (source is not { IsDeleted: false } || source.DriveFileId != file.Id ||
                    (isExport && previous.DriveFileId != file.Id)) throw new DownloadCollisionException();

                if (legacy)
                {
                    var current = new FileInfo(outputPath);
                    if (isExport || conflictLocal != null || string.IsNullOrEmpty(source.DriveRevisionId) ||
                        !string.Equals(source.ContentHash, previous.ContentHash, StringComparison.OrdinalIgnoreCase) ||
                        !current.Exists || current.Length != previous.SizeBytes || current.LastWriteTimeUtc != previous.ModifiedUtc)
                        throw new DownloadCollisionException();
                }
                var trash = new LocalTrashManager(_config.LocalTrashPath,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalTrashManager>.Instance);
                if (!trash.IsSameVolume(outputPath)) throw new DownloadCollisionException();
                // Prefer Remote may archive the specific edit compared by the resolver,
                // but never a subsequent save or a different Windows file.
                if (conflictLocal != null && (previous.LocalIdentity != conflictLocal.LocalIdentity ||
                    string.IsNullOrEmpty(conflictLocal.ContentHash))) throw new DownloadCollisionException();
                var archived = await trash.MoveVerifiedAsync(pair.Id, outputPath, relativePath,
                    conflictLocal?.ContentHash ?? previous.ContentHash,
                    move => _atomicWriter.CommitMove(outputPath, null, move), ct, expectedIdentity,
                    requireMainStreamOnly: true, keepIndefinitely: true);
                if (archived is null) throw new DownloadCollisionException();
                // A failed publish or interrupted state commit must never start
                // retention on the only copy of an edit.
                if (legacy || conflictLocal != null)
                    LogActivity(ActivityType.Info, relativePath, details: $"Original kept outside automatic cleanup: {archived}");
                else
                    finalizeBackup = async () =>
                    {
                        try
                        {
                            var saved = await trash.MoveVerifiedAsync(pair.Id, archived, relativePath,
                                previous.ContentHash, move => move(), ct, expectedIdentity, requireMainStreamOnly: true);
                            if (saved != null) ExportedFiles.ClearReadOnly(saved);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _logger.LogWarning(ex, "Could not move protected backup to regular trash for {Path}", relativePath);
                        }
                    };
            }

            async Task StageAsync(string temporary)
            {
                if (!explicitRestore && TransferBlocked()) throw new ReviewPendingException();
                if (conflictCopy) return;
                if (restore && !explicitRestore && await HoldMissingTrackedAsync(file, relativePath, pair, ct))
                    throw new ReviewPendingException();
                var info = new FileInfo(temporary);
                var staged = new FileRecord
                {
                    SyncPairId = pair.Id, RelativePath = relativePath, Side = SyncSide.Local,
                    ContentHash = expectedMd5 ?? await HashHelper.ComputeMd5Async(temporary, ct),
                    LocalIdentity = VerifiedFileMove.ReadIdentity(temporary),
                    ModifiedUtc = info.LastWriteTimeUtc, SizeBytes = info.Length,
                    DriveFileId = isExport ? file.Id : null
                };
                if (staged.LocalIdentity is null) throw new IOException("Cannot identify the staged download.");
                await _publicationLock.WaitAsync(ct);
                locked = true;
                if (review != null)
                {
                    // A long transfer can outlive a move, trash or replacement.
                    // Check the live ID, complete path and revision at publication.
                    var current = await ReviewedFileAsync(review, ct);
                    if (current.HeadRevisionId != file.HeadRevisionId ||
                        current.ModifiedTimeDateTimeOffset != file.ModifiedTimeDateTimeOffset ||
                        current.MimeType != file.MimeType ||
                        !string.Equals(current.Md5Checksum, file.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The Drive version changed during restore. Review it again.");
                    ct.ThrowIfCancellationRequested();
                }
                await _stateStore.StagePublicationAsync(new(BuildRemoteRecord(pair.Id, relativePath, file), staged), ct);
                stagedIdentity = staged.LocalIdentity;
                if (!explicitRestore && TransferBlocked()) throw new ReviewPendingException();
                if (previous != null) await PreservePreviousAsync();
            }
            var modified = file.ModifiedTimeDateTimeOffset?.UtcDateTime;
            if (isExport)
            {
                using var ms = new MemoryStream();
                await _driveService.ExportGoogleDocAsync(file.Id, exportMime!, ms, ct);
                ms.Position = 0;
                expectedMd5 = HashHelper.ComputeMd5(ms);
                ms.Position = 0;
                writtenIdentity = await _atomicWriter.WriteAsync(ms, outputPath, expectedMd5, modified,
                    ct, overwrite: false, beforeCreate: StageAsync);
                published = true;
                if (pair.ExportReadOnly) ExportedFiles.MarkReadOnly(outputPath);
            }
            else
            {
                writtenIdentity = await _atomicWriter.WriteFromCallbackAsync(
                    stream => _driveService.DownloadFileAsync(file.Id, stream, progress, ct),
                    outputPath, expectedMd5, modified, ct, overwrite: false, beforeCreate: StageAsync);
                published = true;
            }

            // A Keep Both copy is independent of the tracked Drive item. Never
            // bind a second local path to the same Drive ID.
            if (conflictCopy)
            {
                TransferTracker.Complete(pair.Id, relativePath);
                await SetOverlayAsync(relativePath, OverlaySyncState.Unknown, ct);
                return true;
            }

            // Update baseline records
            var localInfo = new FileInfo(outputPath);
            await _stateStore.SaveTransferAsync(BuildRemoteRecord(pair.Id, relativePath, file), new FileRecord
            {
                SyncPairId   = pair.Id,
                Side         = SyncSide.Local,
                RelativePath = relativePath,
                SizeBytes    = localInfo.Length,
                ModifiedUtc  = localInfo.LastWriteTimeUtc,
                LocalIdentity = writtenIdentity,
                DriveFileId  = string.IsNullOrEmpty(exportMime) ? null : file.Id,
                ContentHash  = expectedMd5,
            });
            if (finalizeBackup != null) await finalizeBackup();

            TransferTracker.Complete(pair.Id, relativePath);
            await SetOverlayAsync(relativePath, OverlaySyncState.Synced, ct);
            Interlocked.Increment(ref _filesDownloaded);
            _metrics.RecordDownload(file.Size ?? 0);
            LogActivity(ActivityType.Download, relativePath, file.Size ?? 0);
            _logger.LogInformation("Downloaded: {Path}", relativePath);
            return true;
        }
        catch (ReviewPendingException)
        {
            TransferTracker.Fail(pair.Id, relativePath, "Paused for review.");
            return false;
        }
        catch (IOException ex) when (!restore && (ex is DownloadCollisionException || IsAlreadyExists(ex)))
        {
            TransferTracker.Fail(pair.Id, relativePath, "Download destination changed.");
            await SetOverlayAsync(relativePath, OverlaySyncState.Error, ct);
            // Equal bytes do not grant replacement rights. Retain the live ID
            // across restarts and retry like an occupied first download.
            if (previous != null && file.Id != null)
                await _stateStore.DeferDownloadAsync(pair.Id, new(file.Id, relativePath,
                    ConflictHash: conflictLocal?.ContentHash, NewDestination: previous.LocalIdentity is null), ct);
            if (conflictCopy) return false; // The caller knows whether this conflict can be retried.
            if (!string.IsNullOrEmpty(exportMime))
                await ReportOccupiedExportAsync(pair, relativePath);
            else
                await ReportCollisionAsync(pair, relativePath,
                    "Local file preserved. Review both copies and rename the Drive item to a unique name to retry.");
            return false;
        }
        catch (Exception ex)
        {
            TransferTracker.Fail(pair.Id, relativePath, ex.Message);
            await SetOverlayAsync(relativePath, OverlaySyncState.Error);
            throw;
        }
        finally
        {
            try
            {
                if (!published && stagedIdentity != null)
                    await _stateStore.DiscardPublicationAsync(pair.Id, relativePath, stagedIdentity);
            }
            finally
            {
                if (locked) _publicationLock.Release();
                _transferSlim.Release();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Conflict resolution
    // -------------------------------------------------------------------------

    private sealed class ReviewPendingException : Exception;
    private sealed class DownloadCollisionException : IOException;

    private async Task<bool> IsUnchangedExportAsync(SyncPair pair, string relativePath, string path,
        string? driveId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(driveId) || !IOFile.Exists(path)) return false;
        var local = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, relativePath);
        if (local is not { IsDeleted: false, ContentHash.Length: > 0, LocalIdentity: not null } ||
            local.DriveFileId != driveId || local.LocalIdentity != VerifiedFileMove.ReadIdentity(path))
            return false;
        return string.Equals(await HashHelper.ComputeMd5Async(path, ct), local.ContentHash, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyExists(IOException ex) =>
        ex.HResult == unchecked((int)0x80070050) || ex.HResult == unchecked((int)0x800700B7);

    private async Task HoldOccupiedExportAsync(SyncPair pair, string savedPath, string? driveId, CancellationToken ct)
    {
        if (driveId != null &&
            await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, savedPath) is { IsDeleted: false } remote &&
            remote.DriveFileId == driveId &&
            await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, savedPath) is
                { IsDeleted: false, LocalIdentity: not null, ContentHash: not null } exported &&
            exported.DriveFileId == driveId && exported.LocalIdentity != FileRecord.LegacyIdentity)
            await _stateStore.DeferDownloadAsync(pair.Id, new(driveId, savedPath), ct);
        await ReportOccupiedExportAsync(pair, savedPath);
    }

    private Task ReportOccupiedExportAsync(SyncPair pair, string relativePath) =>
        pair.ExportGoogleDocs ? ReportCollisionAsync(pair, relativePath,
            "Export skipped because the local path exists. Rename the document in Drive to a unique name to retry.")
            : Task.CompletedTask;

    private async Task ReportCollisionAsync(SyncPair pair, string relativePath, string message)
    {
        _logger.LogWarning("{Path}: {Reason}", relativePath, message);
        if (_activityLog is not null)
            await _activityLog.RecordAsync(new ActivityRecord
            {
                SyncPairId = pair.Id, Type = ActivityType.Error,
                RelativePath = relativePath, Details = message
            });
    }

    private async Task HandleBothExistAsync(
        string relativePath,
        string localAbsPath,
        Google.Apis.Drive.v3.Data.File remoteFile,
        SyncPair pair,
        CancellationToken ct)
    {
        if (await IsBlockedMoveAsync(pair, relativePath, remoteFile.Id, ct)) return;
        // Windows resolves both spellings to one file, SQLite does not.
        // Follow the stable ID through the verified rename path before any
        // content-only adoption can create a second, unowned baseline.
        if (remoteFile.Id != null &&
            await _stateStore.GetRecordByDriveFileIdAsync(pair.Id, SyncSide.Remote, remoteFile.Id) is { IsDeleted: false } priorName &&
            PathKey.IsCaseOnlyChange(priorName.RelativePath, relativePath))
        {
            await HandleRemoteChangeAsync(remoteFile, relativePath, pair, ct);
            return;
        }
        // A restart or full rescan must not give an unrelated local file to a Workspace
        // document. Only a successful export establishes ownership. Preserve existing history.
        if (GoogleDocExportMap.TryGetExport(remoteFile.MimeType, pair, out _, out _))
        {
            if (!pair.ExportGoogleDocs || !SyncModePolicy.AllowsDownload(pair)) return;
            var known = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, relativePath);
            if (known is null || known.IsDeleted || known.DriveFileId != remoteFile.Id ||
                !await IsUnchangedExportAsync(pair, relativePath, localAbsPath, remoteFile.Id, ct))
            {
                await HoldOccupiedExportAsync(pair, relativePath, remoteFile.Id, ct);
                return;
            }

            // An expired checkpoint can hide a Drive edit. Refresh verified exports
            // unless the listing confirms the same revision or modification time.
            var unchanged = !string.IsNullOrEmpty(remoteFile.HeadRevisionId)
                ? known.DriveRevisionId == remoteFile.HeadRevisionId
                : remoteFile.ModifiedTimeDateTimeOffset?.UtcDateTime == known.ModifiedUtc;
            if (!unchanged) await DownloadRemoteFileAsync(remoteFile, relativePath, pair, ct);
            return;
        }

        if (remoteFile.Md5Checksum is null)
        {
            var localInfo = new FileInfo(localAbsPath);
            var localHash = await HashHelper.ComputeMd5Async(localAbsPath, ct);
            await _stateStore.UpsertRecordAsync(new FileRecord
            {
                SyncPairId = pair.Id, Side = SyncSide.Local, RelativePath = relativePath,
                SizeBytes  = localInfo.Length, ModifiedUtc = localInfo.LastWriteTimeUtc, ContentHash = localHash,
            });
            await _stateStore.UpsertRecordAsync(BuildRemoteRecord(pair.Id, relativePath, remoteFile));
            return;
        }

        var hash = await HashHelper.ComputeMd5Async(localAbsPath, ct);
        var prior = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, relativePath);
        var priorRemote = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, relativePath);
        if (prior is { IsDeleted: false, LocalIdentity: not null } &&
            priorRemote is { IsDeleted: false, DriveFileId: not null } && priorRemote.DriveFileId == remoteFile.Id &&
            hash.Equals(prior.ContentHash, StringComparison.OrdinalIgnoreCase) &&
            hash.Equals(priorRemote.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            // Rescans must preserve pre-upgrade history, including its original mtime.
            if (!hash.Equals(remoteFile.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                await DownloadRemoteFileAsync(remoteFile, relativePath, pair, ct);
            return;
        }
        if (hash.Equals(remoteFile.Md5Checksum, StringComparison.OrdinalIgnoreCase))
        {
            // Equal bytes avoid transfers but do not grant ownership of an independent
            // local file. Preserve only a binding established before this scan.
            var identity = prior is { IsDeleted: false, LocalIdentity: not null } &&
                priorRemote is { IsDeleted: false } && priorRemote.DriveFileId == remoteFile.Id &&
                prior.LocalIdentity == VerifiedFileMove.ReadIdentity(localAbsPath) ? prior.LocalIdentity : null;
            var localInfo = new FileInfo(localAbsPath);
            await _stateStore.UpsertRecordAsync(new FileRecord
            {
                SyncPairId = pair.Id, Side = SyncSide.Local, RelativePath = relativePath,
                LocalIdentity = identity, SizeBytes  = localInfo.Length, ModifiedUtc = localInfo.LastWriteTimeUtc, ContentHash = hash,
            });
            await _stateStore.UpsertRecordAsync(BuildRemoteRecord(pair.Id, relativePath, remoteFile));
            return;
        }

        // Content differs on initial sync — treat as conflict with no baseline
        var conflictInfo = new FileInfo(localAbsPath);
        var localRecord = new FileRecord
        {
            SyncPairId   = pair.Id, Side = SyncSide.Local, RelativePath = relativePath,
            ContentHash  = hash, ModifiedUtc = conflictInfo.LastWriteTimeUtc,
            SizeBytes    = conflictInfo.Length,
        };
        await ResolveConflictAsync(localRecord, remoteFile, relativePath, pair, ct);
    }

    /// <summary>Drive ID to update in place, or null for Google Docs (which can't take binary content).</summary>
    private static string? ExistingId(Google.Apis.Drive.v3.Data.File remoteFile) =>
        string.IsNullOrEmpty(remoteFile.Id) || (remoteFile.MimeType?.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal) ?? false)
            ? null : remoteFile.Id;

    private async Task ResolveConflictAsync(
        FileRecord localRecord,
        Google.Apis.Drive.v3.Data.File remoteFile,
        string relativePath,
        SyncPair pair,
        CancellationToken ct, ChangeEvent? watcher = null)
    {
        var remoteRecord = BuildRemoteRecord(pair.Id, relativePath, remoteFile);
        var baseline     = await _stateStore.GetRecordAsync(pair.Id, SyncSide.Local, relativePath);

        var action = _conflictResolver.Resolve(pair.ConflictPolicy, new ConflictContext
        {
            LocalRecord   = localRecord,
            RemoteRecord  = remoteRecord,
            BaselineRecord = baseline,
            RelativePath  = relativePath,
        });

        if (SyncModePolicy.ForceLocalWins(pair) && action.Outcome is ConflictOutcome.UseRemote or ConflictOutcome.KeepBoth)
            action = new ConflictResolutionAction { Outcome = ConflictOutcome.UseLocal, ReasonDescription = "Backup mode: the PC copy wins" };

        _logger.LogInformation("Conflict on '{Path}': {Outcome}", relativePath, action.Outcome);

        var localAbsPath = PathHelper.ToAbsolute(pair.LocalPath, relativePath);

        // A late create reported by a scan can still be queued in the watcher.
        // Conflict preferences must never discard a draft without shared history.
        if (action.Outcome == ConflictOutcome.UseRemote &&
            (baseline is null || baseline.IsDeleted || baseline.LocalIdentity is null ||
             VerifiedFileMove.ReadIdentity(localAbsPath) != baseline.LocalIdentity ||
             await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, relativePath) is not { IsDeleted: false } prior ||
             prior.DriveFileId != remoteFile.Id))
        {
            await ReportCollisionAsync(pair, relativePath,
                "Unverified local copy preserved. Review both copies and rename the Drive item to a unique name to retry.");
            return;
        }

        switch (action.Outcome)
        {
            case ConflictOutcome.UseLocal:
                if (!await UploadLocalFileAsync(localAbsPath, relativePath, pair, ct, ExistingId(remoteFile), watcher: watcher)) return;
                break;

            case ConflictOutcome.UseRemote:
                localRecord.LocalIdentity = baseline!.LocalIdentity;
                if (!await DownloadRemoteFileAsync(remoteFile, relativePath, pair, ct, conflictLocal: localRecord))
                    return;
                break;

            case ConflictOutcome.KeepBoth:
                if (action.KeepBothRemotePath is not { } copy || PathKey.Comparer.Equals(copy, relativePath) ||
                    ExistingId(remoteFile) is not { } driveId || string.IsNullOrEmpty(remoteFile.Md5Checksum))
                {
                    await ReportCollisionAsync(pair, relativePath, "Cannot verify a separate conflict copy. Review both files manually.");
                    return;
                }
                if (!await DownloadRemoteFileAsync(remoteFile, copy, pair, ct, conflictCopy: true))
                {
                    var tracked = baseline is { IsDeleted: false, ContentHash: not null, LocalIdentity: not null } &&
                        await _stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, relativePath) is { IsDeleted: false } known &&
                        known.DriveFileId == driveId;
                    if (tracked)
                        await _stateStore.DeferDownloadAsync(pair.Id, new(driveId, relativePath, copy), ct);
                    await ReportCollisionAsync(pair, copy, tracked
                        ? "Keep Both paused. Rename the existing conflict copy and use Sync Now to retry. Drive was not updated."
                        : "Keep Both paused without shared history. Compare both files manually and rename the Drive item to a unique name. Drive was not updated.");
                    return;
                }
                var copyPath = PathHelper.ToAbsolute(pair.LocalPath, copy);
                if (!IOFile.Exists(localAbsPath) || !IOFile.Exists(copyPath) ||
                    !string.Equals(await HashHelper.ComputeMd5Async(copyPath, ct), remoteFile.Md5Checksum, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(await HashHelper.ComputeMd5Async(localAbsPath, ct), localRecord.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    await ReportCollisionAsync(pair, relativePath, "A conflict copy changed. Drive was not updated. Review both files manually.");
                    return;
                }
                if (!await UploadLocalFileAsync(localAbsPath, relativePath, pair, ct, driveId, resolvingCopy: true, watcher: watcher)) return;
                break;

            case ConflictOutcome.NoConflict:
                // Update both baselines so future change detection works correctly
                await _stateStore.SaveTransferAsync(BuildRemoteRecord(pair.Id, relativePath, remoteFile), localRecord);
                break;
        }

        Interlocked.Increment(ref _conflictsResolved);
        LogActivity(ActivityType.ConflictResolved, relativePath, details: action.ReasonDescription);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void LogActivity(ActivityType type, string relativePath, long sizeBytes = 0, string? details = null)
    {
        if (_activityLog is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _activityLog.RecordAsync(new ActivityRecord
                {
                    SyncPairId = _pair.Id,
                    Type = type,
                    RelativePath = relativePath,
                    SizeBytes = sizeBytes,
                    Details = details,
                });
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to record activity log for {Type} '{Path}'", type, relativePath);
            }
        });
    }

    private async Task EnsurePageTokenAsync(SyncPair pair, CancellationToken ct)
    {
        var existing = await _stateStore.GetPageTokenAsync(pair.Id);
        if (existing is null)
        {
            var token = await _driveService.GetStartPageTokenAsync(ct);
            await _stateStore.SavePageTokenAsync(pair.Id, token);
            _logger.LogDebug("Initialized Drive page token for pair {Id}", pair.Id);
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _duplicateRemotePaths = new(PathKey.Comparer);

    /// <summary>Paths that have two or more files with the same name in the same Drive folder.</summary>
    public IReadOnlyCollection<string> DuplicateRemotePaths => _duplicateRemotePaths.Keys.ToList();

    /// <summary>
    /// Adds a listed Drive item. Drive allows several files with the same name in one folder;
    /// a Windows folder can't hold them. SyncIt keeps the most recently modified one and warns,
    /// instead of silently picking one at random.
    /// </summary>
    private void AddRemote(Dictionary<string, DriveFile> remoteFiles, string relativePath, DriveFile file, HashSet<string>? duplicates = null)
    {
        if (remoteFiles.TryGetValue(relativePath, out var existing) && existing.Id != file.Id)
        {
            if (duplicates is not null) duplicates.Add(relativePath);
            else if (_duplicateRemotePaths.TryAdd(relativePath, 0))
            {
                _logger.LogWarning(
                    "Google Drive has more than one item named '{Path}'. SyncIt syncs the most recently modified one; " +
                    "rename or remove the extra copy on drive.google.com.", relativePath);
                LogActivity(ActivityType.Error, relativePath, details: "Duplicate name on Google Drive: more than one file with this name. Syncing the newest.");
            }
            var newer = (file.ModifiedTimeDateTimeOffset ?? DateTimeOffset.MinValue) > (existing.ModifiedTimeDateTimeOffset ?? DateTimeOffset.MinValue);
            if (!newer) return;
        }
        remoteFiles[relativePath] = file;
    }

    private string? TryMakeRelative(string rootPath, string absolutePath)
    {
        try { return PathHelper.MakeRelative(rootPath, absolutePath); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to make relative path from '{Root}' for '{Path}'", rootPath, absolutePath);
            return null;
        }
    }

    private async Task<FileRecord?> BuildLocalRecordAsync(string pairId, string relativePath, string absolutePath)
    {
        if (!IOFile.Exists(absolutePath)) return null;
        var fi   = new FileInfo(absolutePath);
        var identity = VerifiedFileMove.ReadIdentity(absolutePath);
        var hash = await HashHelper.ComputeMd5Async(absolutePath);
        return new FileRecord
        {
            SyncPairId   = pairId,
            Side         = SyncSide.Local,
            RelativePath = relativePath,
            LocalIdentity = identity,
            SizeBytes    = fi.Length,
            ModifiedUtc  = fi.LastWriteTimeUtc,
            ContentHash  = hash,
        };
    }

    private static FileRecord BuildRemoteRecord(string pairId, string relativePath, Google.Apis.Drive.v3.Data.File file) =>
        new()
        {
            SyncPairId    = pairId,
            Side          = SyncSide.Remote,
            RelativePath  = relativePath,
            DriveFileId   = file.Id,
            DriveRevisionId = file.HeadRevisionId,
            SizeBytes     = file.Size ?? 0,
            ModifiedUtc   = file.ModifiedTimeDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow,
            ContentHash   = file.Md5Checksum,
            MimeType      = file.MimeType,
        };

    private string GetRemoteSyncRelativePath(Google.Apis.Drive.v3.Data.File file, string relativePath)
    {
        return GoogleDocExportMap.LocalPathFor(file.MimeType, _pair, relativePath);
    }

    /// <summary>Set overlay state for a file (if overlay store is available).</summary>
    private async Task SetOverlayAsync(string relativePath, OverlaySyncState state, CancellationToken ct = default)
    {
        if (_overlayStore is null) return;
        try
        {
            var absPath = PathHelper.ToAbsolute(_pair.LocalPath, relativePath);
            await _overlayStore.SetStateAsync(absPath, state, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to set overlay state for '{Path}'", relativePath);
        }
    }

    private static string MimeTypeFor(string relativePath)
    {
        var ext = Path.GetExtension(relativePath).ToLowerInvariant();
        return ext switch
        {
            ".pdf"  => "application/pdf",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".txt"  => "text/plain",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png"  => "image/png",
            ".zip"  => "application/zip",
            _       => "application/octet-stream",
        };
    }

    private void SetState(SyncState state, string? activity = null)
    {
        _state = state;
        var handler = StatusChanged;
        handler?.Invoke(GetStatus());
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        await _restoreStop.CancelAsync();
        // Cancel running consumer/poll tasks
        if (_internalCts is not null)
        {
            await _internalCts.CancelAsync();
            // No retry can create a new watcher or worker after the shutdown snapshot.
            try { await _startupRetry; }
            catch (OperationCanceledException) { }

            // Wait for tasks to complete (with timeout to avoid hanging)
            var tasks = new List<Task>();
            if (_consumerTask is not null) tasks.Add(_consumerTask);
            if (_pollTask is not null) tasks.Add(_pollTask);
            if (tasks.Count > 0)
            {
                try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30)); }
                catch (TimeoutException) { _logger.LogWarning("Engine tasks did not complete within 30s timeout."); }
                catch (Exception ex) { _logger.LogDebug(ex, "Error waiting for engine tasks to stop."); }
            }

            _internalCts.Dispose();
        }

        StopFileSystemWatcher();
        // Sync Now and explicit restores can run independently of the scheduled poll.
        // Leave the managed gate available for any queued callers to observe shutdown.
        await _cycleLock.WaitAsync();
        _cycleLock.Release();
        _restoreStop.Dispose();
        _publicationLock.Dispose();
        _transferSlim.Dispose();
        if (_changeQueue is IDisposable d) d.Dispose();
    }

    private void StopFileSystemWatcher()
    {
        if (_fsw is null) return;

        _fsw.EnableRaisingEvents = false;
        if (_fswCreated is not null) _fsw.Created -= _fswCreated;
        if (_fswChanged is not null) _fsw.Changed -= _fswChanged;
        if (_fswDeleted is not null) _fsw.Deleted -= _fswDeleted;
        if (_fswRenamed is not null) _fsw.Renamed -= _fswRenamed;
        if (_fswError is not null)   _fsw.Error   -= _fswError;
        _fsw.Dispose();
        _fsw = null;
    }
}
