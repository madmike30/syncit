using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;
using SyncIt.Core.Safety;
using SyncIt.Core.Services;
using SyncIt.Tests.Helpers;

namespace SyncIt.Tests.Services;

public sealed class SyncEngineTests : IAsyncLifetime
{
    private readonly Mock<IActivityLog> _activity = new();
    private SyncEngine _engine = null!;
    private SyncPair _pair = null!;
    private SyncConfig _config = null!;
    private Mock<IGoogleDriveService> _mockDrive = null!;
    private Mock<IFileStateStore> _mockStateStore = null!;
    private Mock<IConflictResolver> _mockConflictResolver = null!;
    private Mock<IDeletionCoordinator> _mockDeletionCoordinator = null!;
    private Mock<IGlobFilter> _mockGlobFilter = null!;
    private Mock<IChangeQueue> _mockChangeQueue = null!;

    public async Task InitializeAsync()
    {
        _pair = TestHelpers.CreateTestSyncPair();
        _config = TestHelpers.CreateTestSyncConfig();
        _mockDrive = new Mock<IGoogleDriveService>();
        _mockStateStore = new Mock<IFileStateStore>();
        _mockStateStore.Setup(s => s.DeferredDownloadsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<DeferredDownload>());
        _mockConflictResolver = new Mock<IConflictResolver>();
        _mockDeletionCoordinator = new Mock<IDeletionCoordinator>();
        _mockGlobFilter = new Mock<IGlobFilter>();
        _mockChangeQueue = new Mock<IChangeQueue>();

        // DeletionSafetyValidator is a concrete class — we need to create a real one
        // with mocked dependencies to pass to SyncEngine
        var stateStore = await TestHelpers.CreateInMemoryStateStoreAsync();
        var journal = await TestHelpers.CreateInMemoryDeletionJournalAsync();
        var safetyValidator = new DeletionSafetyValidator(
            _config, stateStore, journal, NullLogger<DeletionSafetyValidator>.Instance);

        var atomicWriter = new AtomicFileWriter(NullLogger<AtomicFileWriter>.Instance);

        _engine = new SyncEngine(
            _pair, _config, _mockDrive.Object, _mockStateStore.Object,
            _mockConflictResolver.Object, _mockDeletionCoordinator.Object,
            _mockGlobFilter.Object, _mockChangeQueue.Object, safetyValidator,
            atomicWriter, NullLogger<SyncEngine>.Instance, activityLog: _activity.Object);
    }

    public Task DisposeAsync()
    {
        return _engine.DisposeAsync().AsTask();
    }

    [Fact]
    public async Task FrozenJournal_DrivesStatusAndBlocksManualSync()
    {
        _mockDeletionCoordinator.SetupGet(d => d.FrozenCount).Returns(11);
        _engine.GetStatus().PendingDeletions.Should().Be(11);
        _engine.GetStatus().State.Should().Be(SyncState.DeletionFrozen);
        await _engine.TriggerSyncAsync(CancellationToken.None);
        _mockDrive.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Preview_ReportsDuplicatesWithoutAdvancingOrWriting()
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _pair.SelectedSubfolders.Clear();
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        var a = new Google.Apis.Drive.v3.Data.File { Id = "a", Name = "copy.txt", MimeType = "text/plain" };
        var b = new Google.Apis.Drive.v3.Data.File { Id = "b", Name = "copy.txt", MimeType = "text/plain" };
        _mockDrive.Setup(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(ListFilesWithPaths((a, "copy.txt"), (b, "copy.txt")));
        using var store = await TestHelpers.CreateInMemoryStateStoreAsync();
        _mockStateStore.Setup(s => s.StreamRecordsAsync(_pair.Id, SyncSide.Local, It.IsAny<CancellationToken>()))
            .Returns(store.StreamRecordsAsync(_pair.Id, SyncSide.Local));
        var preview = await _engine.PreviewAsync(CancellationToken.None);
        preview.Should().Contain(line => line.Contains("Duplicate name") && line.Contains("copy.txt"));
        Directory.EnumerateFileSystemEntries(root.Path).Should().BeEmpty();
        _mockDrive.Verify(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()), Times.Once);
        _mockDrive.VerifyNoOtherCalls();
        _mockStateStore.Verify(s => s.StreamRecordsAsync(_pair.Id, SyncSide.Local, It.IsAny<CancellationToken>()), Times.Once);
        _mockStateStore.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PauseDuringBaselineLookup_LeavesNestedParentAndCursorUntouched()
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        const string path = "missing/child/incoming.txt";
        var file = new Google.Apis.Drive.v3.Data.File { Id = "id", Name = "incoming.txt", MimeType = "text/plain" };
        _mockGlobFilter.Setup(f => f.IsIncluded(path, _pair)).Returns(true);
        _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("before");
        _mockDrive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Google.Apis.Drive.v3.Data.Change>)[new() { FileId = file.Id, File = file }], "after"));
        _mockDrive.Setup(d => d.GetRelativePathAsync(file.Id, _pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(path);
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<FileRecord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockStateStore.Setup(s => s.GetRecordByDriveFileIdAsync(_pair.Id, SyncSide.Remote, file.Id))
            .Callback(() => lookup.TrySetResult()).Returns(reply.Task);

        var poll = _engine.TriggerSyncAsync(default);
        await lookup.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _engine.Pause();
        reply.SetResult(null);
        await poll.WaitAsync(TimeSpan.FromSeconds(5));
        Directory.Exists(Path.Combine(root.Path, "missing")).Should().BeFalse();
        _mockStateStore.Verify(s => s.SavePageTokenAsync(_pair.Id, It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnavailableDrive_ReloadsLocalReviews(bool tokenFailure)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        if (tokenFailure)
            _mockDrive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        else
            _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("cursor");
        await _engine.StartAsync(_pair, CancellationToken.None);
        _mockDeletionCoordinator.Verify(d => d.RenotifyFrozenAsync(_pair.Id, It.IsAny<CancellationToken>()), Times.Once);
        _engine.GetStatus().State.Should().Be(SyncState.Error);
    }

    [Fact]
    public void AtomicDownloadRename_IsNotQueuedEvenBeforeDestinationCooldown()
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        var target = Path.Combine(root.Path, "report.docx");
        var handler = typeof(SyncEngine).GetMethod("OnLocalRename",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        handler.Invoke(_engine, [_pair, target + ".syncit-tmp-" + Guid.NewGuid().ToString("N"), target]);
        _mockChangeQueue.Verify(q => q.Enqueue(It.IsAny<ChangeEvent>()), Times.Never);
        handler.Invoke(_engine, [_pair, target + ".user", target]);
        _mockChangeQueue.Verify(q => q.Enqueue(It.IsAny<ChangeEvent>()), Times.Once);
    }

    [Fact]
    public async Task FolderMovedFromExclusion_QueuesNestedFilesAndEmptyFolders()
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _mockDrive.Setup(d => d.EnsureFolderPathAsync(_pair.RemoteFolderId, "new", It.IsAny<CancellationToken>()))
            .ReturnsAsync("new-folder-id");
        Directory.CreateDirectory(Path.Combine(root.Path, "new", "empty"));
        File.WriteAllText(Path.Combine(root.Path, "new", "child.txt"), "test");
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns((string path, SyncPair _) => path != "old");
        var handler = typeof(SyncEngine).GetMethod("HandleLocalChangeAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var change = new ChangeEvent { SyncPairId = _pair.Id, Kind = ChangeKind.Renamed,
            OldRelativePath = "old", RelativePath = "new" };
        await (Task)handler.Invoke(_engine, [change, _pair, CancellationToken.None])!;
        foreach (var path in new[] { "new/child.txt", "new/empty" })
            _mockChangeQueue.Verify(q => q.Enqueue(It.Is<ChangeEvent>(e =>
                e.Kind == ChangeKind.Created && e.RelativePath == path)), Times.Once);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task InterruptedFirstInventory_ReplaysBeforePollingEvenWithPartialState(int records)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _pair.SelectedSubfolders.Clear();
        var remote = new Google.Apis.Drive.v3.Data.File { Id = "incoming", Name = "new.txt", MimeType = "text/plain" };
        var frozen = 0;
        var attempts = 0;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        _mockDrive.Setup(d => d.GetFileAsync(_pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(remote);
        _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("cursor");
        _mockStateStore.Setup(s => s.CountRecordsAsync(_pair.Id, SyncSide.Local)).ReturnsAsync(records);
        _mockStateStore.Setup(s => s.InventoryPendingAsync(_pair.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _mockStateStore.Setup(s => s.StreamRecordsAsync(_pair.Id, SyncSide.Local, It.IsAny<CancellationToken>())).Returns(StreamRecords());
        _mockStateStore.Setup(s => s.SetInventoryPendingAsync(_pair.Id, false, It.IsAny<CancellationToken>()))
            .Callback(() => completed.TrySetResult()).Returns(Task.CompletedTask);
        _mockDeletionCoordinator.SetupGet(d => d.FrozenCount).Returns(() => Volatile.Read(ref frozen));
        _mockDrive.Setup(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(() => ListFilesWithPaths((remote, "new.txt")));
        _mockDrive.Setup(d => d.DownloadFileAsync("incoming", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, Stream stream, IProgress<long> _, CancellationToken token) =>
            {
                await _engine.TriggerSyncAsync(token);
                if (++attempts == 1) Volatile.Write(ref frozen, 1);
                stream.Write("new"u8);
            });
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _engine.StartAsync(_pair, ct.Token);
        completed.Task.IsCompleted.Should().BeFalse();
        _mockDrive.Verify(d => d.ListChangesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Volatile.Write(ref frozen, 0);
        await completed.Task.WaitAsync(ct.Token);
        File.ReadAllText(Path.Combine(root.Path, "new.txt")).Should().Be("new");
        attempts.Should().Be(2);
        await ct.CancelAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldStartup_WaitsThenComparesNewFilesBeforeLiveEvents(bool interruptScan)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _pair.SelectedSubfolders.Clear();
        var path = Path.Combine(root.Path, "same.txt");
        await File.WriteAllTextAsync(path, "existing");
        var remote = new Google.Apis.Drive.v3.Data.File { Id = "same", Name = "same.txt", MimeType = "text/plain",
            Md5Checksum = await HashHelper.ComputeMd5Async(path), Size = 8, ModifiedTimeDateTimeOffset = DateTime.UtcNow };
        var attempts = 0;
        var compared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        _mockDrive.Setup(d => d.GetFileAsync(_pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(remote);
        _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("cursor");
        _mockStateStore.Setup(s => s.CountRecordsAsync(_pair.Id, SyncSide.Local)).ReturnsAsync(1);
        _mockStateStore.Setup(s => s.StreamRecordsAsync(_pair.Id, SyncSide.Local, It.IsAny<CancellationToken>())).Returns(StreamRecords());
        _mockDeletionCoordinator.SetupGet(d => d.FrozenCount).Returns(1);
        _mockDrive.Setup(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(() => interruptScan && ++attempts == 1
                ? throw new IOException("transient scan failure")
                : ListFilesWithPaths((remote, "same.txt"),
                (new Google.Apis.Drive.v3.Data.File { Id = "late", Name = "late.txt", MimeType = "text/plain" }, "late.txt")));
        _mockStateStore.Setup(s => s.UpsertRecordAsync(It.Is<FileRecord>(r => r.DriveFileId == "same")))
            .Callback(() => compared.TrySetResult()).Returns(Task.CompletedTask);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _engine.StartAsync(_pair, ct.Token);
        compared.Task.IsCompleted.Should().BeFalse();
        _mockChangeQueue.Verify(q => q.Enqueue(It.IsAny<ChangeEvent>()), Times.Never);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "late.txt"), "mine");
        _mockDeletionCoordinator.SetupGet(d => d.FrozenCount).Returns(0);
        await compared.Task.WaitAsync(ct.Token);
        while (!_mockChangeQueue.Invocations.Any(i => i.Method.Name == "ReadAllAsync"))
            await Task.Delay(20, ct.Token);
        File.ReadAllText(Path.Combine(root.Path, "late.txt")).Should().Be("mine");
        _mockDrive.Invocations.Should().NotContain(i => i.Method.Name == "DownloadFileAsync");
        _mockDrive.Verify(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()), Times.Exactly(interruptScan ? 2 : 1));
        await ct.CancelAsync();
    }

    [Fact]
    public async Task MissingTrackedFolder_IsKeptAndLegacyReviewCanRestoreItEmpty()
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        var local = TestHelpers.CreateFileRecord(relativePath: "empty");
        var remote = TestHelpers.CreateFileRecord(relativePath: "empty", side: SyncSide.Remote);
        remote.DriveFileId = "folder";
        remote.MimeType = "application/vnd.google-apps.folder";
        var folder = new Google.Apis.Drive.v3.Data.File { Id = "folder", Name = "empty", MimeType = remote.MimeType };
        _mockDrive.Setup(d => d.GetFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(folder);
        _mockDrive.Setup(d => d.GetRelativePathAsync("folder", _pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync("empty");
        _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("cursor");
        _mockStateStore.Setup(s => s.CountRecordsAsync(_pair.Id, SyncSide.Local)).ReturnsAsync(1);
        _mockStateStore.Setup(s => s.StreamRecordsAsync(_pair.Id, SyncSide.Local, It.IsAny<CancellationToken>())).Returns(StreamRecords(local));
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Remote, "empty")).ReturnsAsync(remote);
        _mockGlobFilter.Setup(f => f.IsIncluded("empty", _pair)).Returns(true);
        DeletionRecord? review = null;
        _mockDeletionCoordinator.Setup(d => d.SubmitAsync(_pair, It.IsAny<IReadOnlyList<DeletionRecord>>(), It.IsAny<CancellationToken>()))
            .Callback<SyncPair, IReadOnlyList<DeletionRecord>, CancellationToken>((_, rows, _) => review = rows.Single()).ReturnsAsync(true);
        _mockDeletionCoordinator.SetupGet(d => d.FrozenCount).Returns(1);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _engine.StartAsync(_pair, ct.Token);
        review.Should().BeNull();
        review = new DeletionRecord { SyncPairId = _pair.Id, Side = SyncSide.Remote,
            RelativePath = "empty", DriveFileId = "folder", TriggerReason = "MissingAtStartup" };
        await _engine.RestoreMissingAsync(review, ct.Token);
        Directory.Exists(Path.Combine(root.Path, "empty")).Should().BeTrue();
        // Restoring a child first creates its parent directory.
        var parent = review with { RelativePath = "parent", Id = "parent-id", DriveFileId = "parent-drive" };
        var child = Path.Combine(root.Path, "parent", "child.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(child)!);
        await File.WriteAllTextAsync(child, "preserve");
        _mockDrive.Setup(d => d.GetFileAsync("parent-drive", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Google.Apis.Drive.v3.Data.File { Id = "parent-drive", MimeType = remote.MimeType });
        _mockDrive.Setup(d => d.GetRelativePathAsync("parent-drive", _pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync("parent");
        _mockGlobFilter.Setup(f => f.IsIncluded("parent", _pair)).Returns(true);
        await _engine.RestoreMissingAsync(parent, ct.Token);
        File.ReadAllText(child).Should().Be("preserve");
        _mockDeletionCoordinator.Verify(d => d.ResolveAsync(_pair.Id,
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains("parent-id")), false, It.IsAny<CancellationToken>()), Times.Once);
        await ct.CancelAsync();
    }

    [Theory]
    [InlineData(SyncSide.Local)]
    [InlineData(SyncSide.Remote)]
    public async Task Rescan_PreferLocalCannotClaimUnrelatedDriveItem(SyncSide side)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _pair.SelectedSubfolders.Clear();
        _pair.ConflictPolicy.Resolution = ConflictResolution.PreferLocal;
        File.WriteAllText(Path.Combine(root.Path, "kept.txt"), "preserved");
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        var other = new Google.Apis.Drive.v3.Data.File { Id = "other", Name = "kept.txt", MimeType = "text/plain", Md5Checksum = "different" };
        _mockDrive.Setup(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(ListFilesWithPaths((other, "kept.txt")));
        _mockStateStore.Setup(s => s.CountRecordsAsync(_pair.Id, side)).ReturnsAsync(1);
        _mockStateStore.Setup(s => s.StreamRecordsAsync(_pair.Id, side, It.IsAny<CancellationToken>()))
            .Returns(StreamRecords(new FileRecord { SyncPairId = _pair.Id, Side = side,
                RelativePath = "kept.txt", DriveFileId = "original" }));
        var scan = typeof(SyncEngine).GetMethod("InitialSyncAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)scan.Invoke(_engine, [_pair, CancellationToken.None, null])!;
        _mockDrive.Verify(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()), Times.Once);
        _mockDrive.VerifyNoOtherCalls();
        _mockStateStore.Invocations.Should().Contain(call => call.Method.Name == nameof(IFileStateStore.DeferDownloadAsync));
        File.ReadAllText(Path.Combine(root.Path, "kept.txt")).Should().Be("preserved");
    }

    [Fact]
    public async Task Rescan_DistinguishesOldEmptyFolderFromNewLocalFolder()
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _pair.SelectedSubfolders.Clear();
        Directory.CreateDirectory(Path.Combine(root.Path, "old"));
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        var folder = new Google.Apis.Drive.v3.Data.File { Id = "dir", Name = "old", MimeType = "application/vnd.google-apps.folder" };
        _mockDrive.SetupSequence(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(ListFilesWithPaths((folder, "old"))).Returns(ListFilesWithPaths());
        FileRecord? marker = null;
        _mockStateStore.Setup(s => s.UpsertRecordAsync(It.IsAny<FileRecord>()))
            .Callback<FileRecord>(r => marker = r).Returns(Task.CompletedTask);
        var scan = typeof(SyncEngine).GetMethod("InitialSyncAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)scan.Invoke(_engine, [_pair, CancellationToken.None, null])!;
        marker!.RelativePath.Should().Be("old");
        marker.MimeType.Should().Be(folder.MimeType);
        _mockStateStore.Setup(s => s.CountRecordsAsync(_pair.Id, SyncSide.Remote)).ReturnsAsync(1);
        _mockStateStore.Setup(s => s.StreamRecordsAsync(_pair.Id, SyncSide.Remote, It.IsAny<CancellationToken>()))
            .Returns(StreamRecords(marker));
        Directory.CreateDirectory(Path.Combine(root.Path, "new"));
        await (Task)scan.Invoke(_engine, [_pair, CancellationToken.None, null])!;
        _mockDrive.Verify(d => d.EnsureFolderPathAsync(_pair.RemoteFolderId, "old", It.IsAny<CancellationToken>()), Times.Never);
        _mockDrive.Verify(d => d.EnsureFolderPathAsync(_pair.RemoteFolderId, "new", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(SyncSide.Remote)]
    [InlineData(SyncSide.Local)]
    public async Task ResumedInventory_DoesNotRecreateTrackedFileMissingFromDrive(SyncSide side)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _pair.SelectedSubfolders.Clear();
        Directory.CreateDirectory(Path.Combine(root.Path, "prior"));
        File.WriteAllText(Path.Combine(root.Path, "prior", "known.txt"), "known");
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        _mockDrive.Setup(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(ListFilesWithPaths());
        _mockStateStore.Setup(s => s.CountRecordsAsync(_pair.Id, side)).ReturnsAsync(1);
        _mockStateStore.Setup(s => s.StreamRecordsAsync(_pair.Id, side, It.IsAny<CancellationToken>()))
            .Returns(StreamRecords(new FileRecord { SyncPairId = _pair.Id, Side = side,
                RelativePath = "prior/known.txt", DriveFileId = side == SyncSide.Remote ? "original" : null }));
        var scan = typeof(SyncEngine).GetMethod("InitialSyncAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)scan.Invoke(_engine, [_pair, CancellationToken.None, null])!;
        _mockDrive.Invocations.Should().NotContain(call =>
            call.Method.Name.Contains("Upload") || call.Method.Name == nameof(IGoogleDriveService.EnsureFolderPathAsync));
    }

    [Theory]
    [InlineData(SyncMode.BackupOnly)]
    [InlineData(SyncMode.TwoWay)]
    public async Task RestoreGoogleDocument_UsesLocalExportExtension(SyncMode mode)
    {
        _pair.Mode = mode;
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _pair.ExportGoogleDocs = true;
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Remote, relativePath: "Notes.docx", status: DeletionStatus.Frozen);
        item.DriveFileId = "doc";
        var doc = new Google.Apis.Drive.v3.Data.File { Id = "doc", Name = "Notes", MimeType = "application/vnd.google-apps.document" };
        _mockGlobFilter.Setup(f => f.IsIncluded(item.RelativePath, _pair)).Returns(true);
        _mockDrive.Setup(d => d.GetFileAsync("doc", It.IsAny<CancellationToken>())).ReturnsAsync(doc);
        _mockDrive.Setup(d => d.GetRelativePathAsync("doc", _pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync("Notes");
        _mockDrive.Setup(d => d.ExportGoogleDocAsync("doc", It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, Stream, CancellationToken>((_, _, stream, _) => stream.WriteByte(42)).Returns(Task.CompletedTask);
        await _engine.RestoreMissingAsync(item, CancellationToken.None);
        File.ReadAllBytes(Path.Combine(root.Path, "Notes.docx")).Should().Equal((byte)42);
        _mockStateStore.Verify(s => s.SaveTransferAsync(It.IsAny<FileRecord>(), It.Is<FileRecord>(r =>
            r.Side == SyncSide.Local && r.DriveFileId == "doc" && r.ContentHash != null)), Times.Once);
        var second = item with { Id = "second", DriveFileId = "gone" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.RestoreMissingAsync(second, CancellationToken.None));
        _mockDeletionCoordinator.Verify(d => d.ResolveAsync(_pair.Id,
            It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 1 && ids.Contains(item.Id)),
            false, It.IsAny<CancellationToken>()), Times.Once);
        _mockDeletionCoordinator.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateOnlyRace_LeavesUserFileVisibleToWatcher(bool streaming)
    {
        using var root = new TempDirectory();
        var path = Path.Combine(root.Path, "race.txt");
        var writer = new AtomicFileWriter(NullLogger<AtomicFileWriter>.Instance);
        if (streaming)
        {
            await Assert.ThrowsAsync<IOException>(() => writer.WriteFromCallbackAsync(async output =>
            {
                await File.WriteAllTextAsync(path, "mine");
                writer.IsInProgress(path).Should().BeFalse();
                output.WriteByte(42);
            }, path, null, null, overwrite: false));
        }
        else
        {
            await File.WriteAllTextAsync(path, "mine");
            using var input = new MemoryStream(new byte[] { 42 });
            await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(input, path, null, null, overwrite: false));
        }
        writer.IsInProgress(path).Should().BeFalse();
        File.ReadAllText(path).Should().Be("mine");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task NewRemoteItem_OccupiedAfterInventory_PreservesAndReports(bool workspace, bool duringTransfer)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        var relative = workspace ? "notes.docx" : "notes.txt";
        var path = Path.Combine(root.Path, relative);
        _mockGlobFilter.Setup(f => f.IsIncluded(relative, _pair)).Returns(true);
        var file = new Google.Apis.Drive.v3.Data.File
        {
            Id = "id", Name = "notes", MimeType = workspace ? GoogleDocExportMap.DocMime : "text/plain"
        };
        if (!duringTransfer) await File.WriteAllTextAsync(path, "mine");
        void Transfer(Stream target)
        {
            Assert.True(duringTransfer);
            File.WriteAllText(path, "mine");
            target.Write("cloud"u8);
        }
        _mockDrive.Setup(d => d.ExportGoogleDocAsync("id", It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, Stream, CancellationToken>((_, _, stream, _) => Transfer(stream)).Returns(Task.CompletedTask);
        _mockDrive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) => Transfer(stream)).Returns(Task.CompletedTask);
        var dispatch = typeof(SyncEngine).GetMethod("DownloadNewRemoteItemAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)dispatch.Invoke(_engine, [file, relative, _pair, CancellationToken.None])!;
        _mockStateStore.Verify(s => s.DeferDownloadAsync(_pair.Id,
            It.Is<DeferredDownload>(x => x.NewDestination && x.Path == relative && x.DriveId == "id"),
            It.IsAny<CancellationToken>()), Times.Once);
        File.ReadAllText(path).Should().Be("mine");
        _mockStateStore.Verify(s => s.UpsertRecordAsync(It.IsAny<FileRecord>()), Times.Never);
        _activity.Verify(a => a.RecordAsync(It.Is<ActivityRecord>(r => r.Type == ActivityType.Error &&
            r.RelativePath == relative && r.Details!.Contains("unique name")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredCheckpoint_ReportsLegacyExportOrRefreshesVerifiedCopyBeforeAdvancing(bool proven)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _pair.SelectedSubfolders.Clear();
        _config.LocalTrashPath = Path.Combine(root.Path, "test-trash");
        const string relative = "report.docx";
        var path = Path.Combine(root.Path, relative);
        await File.WriteAllTextAsync(path, "old");
        var doc = new Google.Apis.Drive.v3.Data.File
        {
            Id = "doc", Name = "report", MimeType = GoogleDocExportMap.DocMime, HeadRevisionId = "2"
        };
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Remote, relative))
            .ReturnsAsync(new FileRecord { DriveFileId = doc.Id, DriveRevisionId = "1", MimeType = doc.MimeType });
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Local, relative))
            .ReturnsAsync(new FileRecord { DriveFileId = proven ? doc.Id : null, LocalIdentity = VerifiedFileMove.ReadIdentity(path), ContentHash = await HashHelper.ComputeMd5Async(path) });
        _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("old");
        _mockDrive.Setup(d => d.ListChangesAsync("old", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Google.GoogleApiException("drive", "Page token expired") { HttpStatusCode = System.Net.HttpStatusCode.Gone });
        _mockDrive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("fresh");
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        _mockDrive.Setup(d => d.ListFilesWithPathsAsync(_pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(ListFilesWithPaths((doc, "report")));
        _mockDrive.Setup(d => d.ExportGoogleDocAsync("doc", It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, Stream, CancellationToken>((_, _, stream, _) => stream.Write("new"u8)).Returns(Task.CompletedTask);
        bool notice = false, completed = false;
        _activity.Setup(a => a.RecordAsync(It.Is<ActivityRecord>(r => r.Type == ActivityType.Error &&
                r.RelativePath == relative && r.Details!.Contains("Rename")), It.IsAny<CancellationToken>()))
            .Callback(() => notice = true).Returns(Task.CompletedTask);
        _mockStateStore.Setup(s => s.SavePageTokenAsync(_pair.Id, "fresh"))
            .Callback(() => completed = proven ? File.ReadAllText(path) == "new" : notice).Returns(Task.CompletedTask);
        await _engine.TriggerSyncAsync(CancellationToken.None);
        completed.Should().BeTrue();
        notice.Should().Be(!proven);
        File.ReadAllText(path).Should().Be(proven ? "new" : "old");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OccupiedGoogleExport_PreservesLocalAndContinuesPage(bool legacy)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        var path = Path.Combine(root.Path, "report.docx");
        await File.WriteAllTextAsync(path, "mine");
        _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("old");
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        if (legacy)
        {
            _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Remote, "report.docx"))
                .ReturnsAsync(new FileRecord { DriveFileId = "report", MimeType = GoogleDocExportMap.DocMime });
            _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Local, "report.docx"))
                .ReturnsAsync(new FileRecord { ContentHash = await HashHelper.ComputeMd5Async(path) });
        }
        var changes = new[] { "report", "later" }.Select(id =>
            new Google.Apis.Drive.v3.Data.Change
            {
                FileId = id, File = new Google.Apis.Drive.v3.Data.File
                {
                    Id = id, Name = id, MimeType = "application/vnd.google-apps." + (id == "report" ? "document" : "folder")
                }
            }).ToArray();
        foreach (var c in changes)
            _mockDrive.Setup(d => d.GetRelativePathAsync(c.FileId!, _pair.RemoteFolderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(c.FileId);
        _mockDrive.Setup(d => d.ListChangesAsync("old", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Google.Apis.Drive.v3.Data.Change>)changes, "new"));
        await _engine.TriggerSyncAsync(CancellationToken.None);
        // Startup reconciliation sees the same two files after the checkpoint advanced.
        var reconcile = typeof(SyncEngine).GetMethod("HandleBothExistAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)reconcile.Invoke(_engine, ["report.docx", path, changes[0].File, _pair, CancellationToken.None])!;
        File.ReadAllText(path).Should().Be("mine");
        _mockStateStore.Verify(s => s.UpsertRecordAsync(It.Is<FileRecord>(r => r.RelativePath == "report.docx")), Times.Never);
        Directory.Exists(Path.Combine(root.Path, "later")).Should().BeTrue();
        _mockStateStore.Verify(s => s.SavePageTokenAsync(_pair.Id, "new"), Times.Once);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    [InlineData("unchanged")]
    [InlineData("readonly")]
    [InlineData("stream")]
    public async Task WorkspaceEdit_UpdatesOnlyUnchangedProvenExport(string scenario)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _config.LocalTrashPath = Path.Combine(root.Path, "test-trash");
        const string relative = "doc.docx";
        var path = Path.Combine(root.Path, relative);
        await File.WriteAllTextAsync(path, "old");
        var local = new FileRecord { DriveFileId = "id", SizeBytes = 3, LocalIdentity = VerifiedFileMove.ReadIdentity(path),
            ModifiedUtc = File.GetLastWriteTimeUtc(path), ContentHash = await HashHelper.ComputeMd5Async(path) };
        var modified = scenario is "before" or "during";
        if (scenario == "before") await File.WriteAllTextAsync(path, "own");
        if (scenario == "readonly") File.SetAttributes(path, FileAttributes.ReadOnly);
        if (scenario == "stream") await File.WriteAllTextAsync(path + ":notes", "keep");
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Remote, relative))
            .ReturnsAsync(new FileRecord { DriveFileId = "id", MimeType = GoogleDocExportMap.DocMime });
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Local, relative)).ReturnsAsync(local);
        var doc = new Google.Apis.Drive.v3.Data.File { Id = "id", Name = "doc", MimeType = GoogleDocExportMap.DocMime };
        _mockDrive.Setup(d => d.ExportGoogleDocAsync("id", It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, Stream, CancellationToken>((_, _, stream, _) =>
            {
                stream.Write("new"u8);
                if (scenario == "during") File.WriteAllText(path, "own");
            }).Returns(Task.CompletedTask);
        var handler = typeof(SyncEngine).GetMethod("HandleRemoteChangeAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)handler.Invoke(_engine, [doc, relative, _pair, CancellationToken.None])!;
        if (scenario == "stream")
        {
            File.ReadAllText(path).Should().Be("old");
            File.ReadAllText(path + ":notes").Should().Be("keep");
            return;
        }
        File.ReadAllText(path).Should().Be(modified ? "own" : "new");
        if (!modified)
        {
            var archived = Directory.GetFiles(_config.LocalTrashPath, relative, SearchOption.AllDirectories).Single();
            File.ReadAllText(archived).Should().Be("old");
            File.GetAttributes(archived).HasFlag(FileAttributes.ReadOnly).Should().BeFalse();
            File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly).Should().Be(_pair.ExportReadOnly);
        }
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("stream")]
    [InlineData("unchanged")]
    public async Task BinaryRefresh_ProtectsConcurrentSavesAndArchivesOnlyVerifiedBytes(string scenario)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _config.LocalTrashPath = Path.Combine(root.Path, "test-trash");
        const string relative = "draft.txt";
        var path = Path.Combine(root.Path, relative);
        await File.WriteAllTextAsync(path, "old");
        var local = new FileRecord { LocalIdentity = VerifiedFileMove.ReadIdentity(path), SizeBytes = 3,
            ModifiedUtc = File.GetLastWriteTimeUtc(path), ContentHash = await HashHelper.ComputeMd5Async(path) };
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Remote, relative))
            .ReturnsAsync(new FileRecord { DriveFileId = "id", DriveRevisionId = "before" });
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Local, relative)).ReturnsAsync(local);
        var file = new Google.Apis.Drive.v3.Data.File { Id = "id", Name = relative, MimeType = "text/plain",
            HeadRevisionId = "after", Md5Checksum = HashHelper.ComputeMd5(new MemoryStream("new"u8.ToArray())) };
        _mockDrive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) =>
            {
                if (scenario == "replace")
                {
                    File.WriteAllText(path + ".save", "own");
                    File.Move(path + ".save", path, true);
                }
                if (scenario == "stream") File.WriteAllText(path + ":notes", "keep");
                stream.Write("new"u8);
            }).Returns(Task.CompletedTask);
        var handler = typeof(SyncEngine).GetMethod("HandleRemoteChangeAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)handler.Invoke(_engine, [file, relative, _pair, CancellationToken.None])!;
        if (scenario == "unchanged")
        {
            File.ReadAllText(path).Should().Be("new");
            File.ReadAllText(Directory.GetFiles(_config.LocalTrashPath, relative, SearchOption.AllDirectories).Single()).Should().Be("old");
            return;
        }
        File.ReadAllText(path).Should().Be(scenario == "replace" ? "own" : "old");
        if (scenario == "stream") File.ReadAllText(path + ":notes").Should().Be("keep");
        _mockStateStore.Verify(s => s.UpsertRecordAsync(It.IsAny<FileRecord>()), Times.Never);
        _activity.Verify(a => a.RecordAsync(It.Is<ActivityRecord>(r => r.Type == ActivityType.Error &&
            r.RelativePath == relative), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyBinaryRescan_RefreshesOnlyVerifiedHistoryAndProtectsPreviousCopy(bool unchanged)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _config.LocalTrashPath = Path.Combine(root.Path, "test-trash");
        const string relative = "doc.txt";
        var path = Path.Combine(root.Path, relative);
        await File.WriteAllTextAsync(path, "old");
        var hash = await HashHelper.ComputeMd5Async(path);
        var local = new FileRecord { LocalIdentity = FileRecord.LegacyIdentity, ContentHash = hash,
            SizeBytes = 3, ModifiedUtc = File.GetLastWriteTimeUtc(path) };
        if (!unchanged) File.SetLastWriteTimeUtc(path, local.ModifiedUtc.AddMinutes(1));
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Local, relative)).ReturnsAsync(local);
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Remote, relative))
            .ReturnsAsync(new FileRecord { DriveFileId = "id", DriveRevisionId = "before", ContentHash = hash });
        var file = new Google.Apis.Drive.v3.Data.File { Id = "id", Name = relative, MimeType = "text/plain",
            HeadRevisionId = "after", Md5Checksum = HashHelper.ComputeMd5(new MemoryStream("new"u8.ToArray())) };
        _mockDrive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) => stream.Write("new"u8))
            .Returns(Task.CompletedTask);
        var handler = typeof(SyncEngine).GetMethod("HandleBothExistAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)handler.Invoke(_engine, [relative, path, file, _pair, CancellationToken.None])!;
        File.ReadAllText(path).Should().Be(unchanged ? "new" : "old");
        if (unchanged)
        {
            var protectedRoot = Path.Combine(_config.LocalTrashPath, _pair.Id, "Protected");
            File.ReadAllText(Directory.GetFiles(protectedRoot, relative, SearchOption.AllDirectories).Single()).Should().Be("old");
        }
        else _mockStateStore.Verify(s => s.UpsertRecordAsync(It.IsAny<FileRecord>()), Times.Never);
    }

    [Theory]
    [InlineData(ConflictOutcome.UseRemote, false)]
    [InlineData(ConflictOutcome.UseRemote, true)]
    [InlineData(ConflictOutcome.KeepBoth, false)]
    [InlineData(ConflictOutcome.KeepBoth, true)]
    public async Task TwoSidedConflict_RequiresSuccessfulPublication(ConflictOutcome outcome, bool collision)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _config.LocalTrashPath = Path.Combine(root.Path, "test-trash");
        const string relative = "draft.txt", copy = "draft.conflict.txt";
        _mockGlobFilter.Setup(f => f.IsIncluded(relative, _pair)).Returns(true);
        var path = Path.Combine(root.Path, relative);
        var alternate = Path.Combine(root.Path, copy);
        await File.WriteAllTextAsync(path, "mine");
        var local = new FileRecord { RelativePath = relative, ContentHash = await HashHelper.ComputeMd5Async(path) };
        var baseline = new FileRecord { LocalIdentity = VerifiedFileMove.ReadIdentity(path), ContentHash = "old" };
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Remote, relative))
            .ReturnsAsync(new FileRecord { DriveFileId = "id", DriveRevisionId = "before" });
        _mockStateStore.Setup(s => s.GetRecordAsync(_pair.Id, SyncSide.Local, relative)).ReturnsAsync(baseline);
        var file = new Google.Apis.Drive.v3.Data.File { Id = "id", Name = relative, MimeType = "text/plain",
            HeadRevisionId = "after", Md5Checksum = HashHelper.ComputeMd5(new MemoryStream("new"u8.ToArray())) };
        _mockConflictResolver.Setup(r => r.Resolve(It.IsAny<ConflictPolicyOptions>(), It.IsAny<ConflictContext>()))
            .Returns(new ConflictResolutionAction { Outcome = outcome, KeepBothRemotePath = copy });
        if (collision && outcome == ConflictOutcome.KeepBoth) await File.WriteAllTextAsync(alternate, "existing");
        _mockDrive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) =>
            {
                if (collision && outcome == ConflictOutcome.UseRemote) File.WriteAllText(path, "later");
                stream.Write("new"u8);
            }).Returns(Task.CompletedTask);
        _mockDrive.Setup(d => d.UpdateFileAsync("id", path, It.IsAny<string>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Google.Apis.Drive.v3.Data.File { Id = "id", Md5Checksum = local.ContentHash });
        var handler = typeof(SyncEngine).GetMethod("ResolveConflictAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)handler.Invoke(_engine, [local, file, relative, _pair, CancellationToken.None, null])!;
        _mockDrive.Verify(d => d.UpdateFileAsync("id", path, It.IsAny<string>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()),
            !collision && outcome == ConflictOutcome.KeepBoth ? Times.Once() : Times.Never());
        if (outcome == ConflictOutcome.KeepBoth)
        {
            File.ReadAllText(alternate).Should().Be(collision ? "existing" : "new");
            File.ReadAllText(path).Should().Be("mine");
            _mockStateStore.Verify(s => s.UpsertRecordAsync(It.Is<FileRecord>(r => r.RelativePath == copy)), Times.Never);
        }
        else
        {
            File.ReadAllText(path).Should().Be(collision ? "later" : "new");
            if (!collision)
                File.ReadAllText(Directory.GetFiles(Path.Combine(_config.LocalTrashPath, _pair.Id, "Protected"),
                    relative, SearchOption.AllDirectories).Single()).Should().Be("mine");
        }
        if (collision)
            _activity.Verify(a => a.RecordAsync(It.Is<ActivityRecord>(r => r.Type == ActivityType.Error), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MultipleDriveRemovals_AreJournaledTogetherBeforeCheckpoint()
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("old");
        _mockGlobFilter.Setup(f => f.IsIncluded(It.IsAny<string>(), _pair)).Returns(true);
        var changes = new[] { "one", "two" }.Select(id =>
            new Google.Apis.Drive.v3.Data.Change { FileId = id, Removed = true }).ToArray();
        foreach (var c in changes)
        {
            var record = TestHelpers.CreateFileRecord(relativePath: c.FileId, side: SyncSide.Remote);
            record.DriveFileId = c.FileId;
            _mockStateStore.Setup(s => s.GetRecordByDriveFileIdAsync(_pair.Id, SyncSide.Remote, c.FileId)).ReturnsAsync(record);
        }
        _mockDrive.Setup(d => d.ListChangesAsync("old", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Google.Apis.Drive.v3.Data.Change>)changes, "new"));
        var sequence = new MockSequence();
        _mockDeletionCoordinator.InSequence(sequence).Setup(d => d.SubmitAsync(_pair,
            It.Is<IReadOnlyList<DeletionRecord>>(rows => rows.Count == 2), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _mockStateStore.InSequence(sequence).Setup(s => s.SavePageTokenAsync(_pair.Id, "new")).Returns(Task.CompletedTask);
        await _engine.TriggerSyncAsync(CancellationToken.None);
        _mockDeletionCoordinator.Verify(d => d.SubmitAsync(_pair, It.Is<IReadOnlyList<DeletionRecord>>(rows => rows.Count == 2),
            It.IsAny<CancellationToken>()), Times.Once);
        _mockStateStore.Verify(s => s.SavePageTokenAsync(_pair.Id, "new"), Times.Once);
    }

    [Fact]
    public async Task RemoteFailure_DoesNotAdvanceChangeToken()
    {
        _mockStateStore.Setup(s => s.GetPageTokenAsync(_pair.Id)).ReturnsAsync("old");
        var change = new Google.Apis.Drive.v3.Data.Change
        {
            FileId = "id", File = new Google.Apis.Drive.v3.Data.File { Id = "id" }
        };
        _mockDrive.Setup(d => d.ListChangesAsync("old", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Google.Apis.Drive.v3.Data.Change>)new[] { change }, "new"));
        _mockDrive.Setup(d => d.GetRelativePathAsync("id", _pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("interrupted"));
        await _engine.TriggerSyncAsync(CancellationToken.None);
        _mockDrive.Verify(d => d.ListChangesAsync("old", It.IsAny<CancellationToken>()), Times.Once);
        _mockStateStore.Verify(s => s.SavePageTokenAsync(_pair.Id, "new"), Times.Never);
    }

    [Fact]
    public void GetStatus_ReturnsCorrectPairId()
    {
        var status = _engine.GetStatus();

        status.SyncPairId.Should().Be(_pair.Id);
        status.LocalPath.Should().Be(_pair.LocalPath);
        status.RemoteFolderName.Should().Be(_pair.RemoteFolderName);
    }

    [Fact]
    public void Pause_SetsStatePaused()
    {
        _engine.Pause();
        var status = _engine.GetStatus();

        status.State.Should().Be(SyncState.Paused);
    }

    [Fact]
    public void Resume_AfterPause_SetsStateIdle()
    {
        _engine.Pause();
        _engine.Resume();

        var status = _engine.GetStatus();
        status.State.Should().Be(SyncState.Idle);
    }

    [Fact]
    public async Task StartAsync_SafetyCheckFails_SetsSafetyHalt()
    {
        // Set the local path to a non-existent directory so startup check fails
        _pair.LocalPath = @"C:\definitely\does\not\exist\syncit-test";

        // Also set up the state store to return a baseline count > 0 to trigger the safety check
        _mockStateStore.Setup(s => s.CountRecordsAsync(_pair.Id, SyncSide.Local))
            .ReturnsAsync(10);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // StartAsync should handle the safety failure gracefully
        await _engine.StartAsync(_pair, cts.Token);

        var status = _engine.GetStatus();
        status.State.Should().Be(SyncState.SafetyHalt);
    }

    [Fact]
    public void TransferTracker_IsAccessible()
    {
        _engine.TransferTracker.Should().NotBeNull();
        _engine.TransferTracker.ActiveTransfers.Should().BeEmpty();
    }

    [Fact]
    public void StatusChanged_EventFiresOnPause()
    {
        SyncPairStatus? receivedStatus = null;
        _engine.StatusChanged += status => receivedStatus = status;

        _engine.Pause();

        receivedStatus.Should().NotBeNull();
        receivedStatus!.State.Should().Be(SyncState.Paused);
    }

    [Fact]
    public void StatusChanged_EventFiresOnResume()
    {
        var statuses = new List<SyncPairStatus>();
        _engine.StatusChanged += status => statuses.Add(status);

        _engine.Pause();
        _engine.Resume();

        statuses.Should().HaveCountGreaterThanOrEqualTo(2);
        statuses.Last().State.Should().Be(SyncState.Idle);
    }

    [Fact]
    public async Task StartAsync_ReconcileFails_ClearsPendingChangesAndStopsWatcher()
    {
        using var tempDir = new TempDirectory();
        var pair = TestHelpers.CreateTestSyncPair();
        pair.LocalPath = tempDir.Path;

        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "new.txt"), "hello");

        var config = TestHelpers.CreateTestSyncConfig();
        var drive = new Mock<IGoogleDriveService>();
        var stateStore = new Mock<IFileStateStore>();
        var conflictResolver = new Mock<IConflictResolver>();
        var deletionCoordinator = new Mock<IDeletionCoordinator>();
        var globFilter = new Mock<IGlobFilter>();
        var changeQueue = new ChangeQueue();

        var baselineStore = await TestHelpers.CreateInMemoryStateStoreAsync();
        var journal = await TestHelpers.CreateInMemoryDeletionJournalAsync();
        var safetyValidator = new DeletionSafetyValidator(
            config, baselineStore, journal, NullLogger<DeletionSafetyValidator>.Instance);
        var atomicWriter = new AtomicFileWriter(NullLogger<AtomicFileWriter>.Instance);

        var engine = new SyncEngine(
            pair, config, drive.Object, stateStore.Object, conflictResolver.Object,
            deletionCoordinator.Object, globFilter.Object, changeQueue, safetyValidator,
            atomicWriter, NullLogger<SyncEngine>.Instance);

        deletionCoordinator.Setup(d => d.RenotifyFrozenAsync(pair.Id, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        drive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("token-1");
        drive.Setup(d => d.GetFileAsync(pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Google.Apis.Drive.v3.Data.File { Id = pair.RemoteFolderId, Name = "root" });
        drive.Setup(d => d.ListSubfoldersAsync(pair.RemoteFolderId, "", 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("boom"));

        stateStore.Setup(s => s.GetPageTokenAsync(pair.Id)).ReturnsAsync((string?)null);
        stateStore.Setup(s => s.SavePageTokenAsync(pair.Id, "token-1")).Returns(Task.CompletedTask);
        stateStore.Setup(s => s.CountRecordsAsync(pair.Id, SyncSide.Local)).ReturnsAsync(1);
        stateStore.Setup(s => s.StreamRecordsAsync(pair.Id, SyncSide.Local, It.IsAny<CancellationToken>()))
            .Returns(StreamRecords(TestHelpers.CreateFileRecord(pairId: pair.Id, relativePath: "old.txt")));

        globFilter.Setup(g => g.IsIncluded(It.IsAny<string>(), pair)).Returns(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await engine.StartAsync(pair, cts.Token);

        var statusAfterFailure = engine.GetStatus();
        statusAfterFailure.State.Should().Be(SyncState.Error);
        statusAfterFailure.PendingChanges.Should().Be(0);

        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "later.txt"), "world");
        await Task.Delay(900);

        engine.GetStatus().PendingChanges.Should().Be(0);

        await engine.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_InitialSyncWithSanitizedRemotePath_DownloadsFileAndCompletes()
    {
        using var tempDir = new TempDirectory();

        var pair = TestHelpers.CreateTestSyncPair();
        pair.LocalPath = tempDir.Path;

        var config = TestHelpers.CreateTestSyncConfig();
        var drive = new Mock<IGoogleDriveService>();
        var stateStore = await TestHelpers.CreateInMemoryStateStoreAsync();
        var conflictResolver = new Mock<IConflictResolver>();
        var deletionCoordinator = new Mock<IDeletionCoordinator>();
        var globFilter = new Mock<IGlobFilter>();
        var changeQueue = new ChangeQueue();

        var journal = await TestHelpers.CreateInMemoryDeletionJournalAsync();
        var safetyValidator = new DeletionSafetyValidator(
            config, stateStore, journal, NullLogger<DeletionSafetyValidator>.Instance);
        var atomicWriter = new AtomicFileWriter(NullLogger<AtomicFileWriter>.Instance);

        var engine = new SyncEngine(
            pair, config, drive.Object, stateStore, conflictResolver.Object,
            deletionCoordinator.Object, globFilter.Object, changeQueue, safetyValidator,
            atomicWriter, NullLogger<SyncEngine>.Instance);

        const string remoteName = "CONF: test/plan?.txt";
        var sanitizedRelativePath = PathHelper.CombineRemoteRelativePath("", remoteName);
        var remoteFile = new Google.Apis.Drive.v3.Data.File
        {
            Id = "drive-file-1",
            Name = remoteName,
            MimeType = "text/plain",
            ModifiedTimeDateTimeOffset = DateTimeOffset.UtcNow,
        };

        deletionCoordinator.Setup(d => d.RenotifyFrozenAsync(pair.Id, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        drive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("token-1");
        drive.Setup(d => d.GetFileAsync(pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Google.Apis.Drive.v3.Data.File { Id = pair.RemoteFolderId, Name = "root" });
        drive.Setup(d => d.ListFilesWithPathsAsync(pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(ListFilesWithPaths((remoteFile, sanitizedRelativePath)));
        drive.Setup(d => d.DownloadFileAsync(remoteFile.Id, It.IsAny<Stream>(), It.IsAny<IProgress<long>?>(), It.IsAny<CancellationToken>()))
            .Returns< string, Stream, IProgress<long>?, CancellationToken >(async (_, stream, progress, _) =>
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes("hello from drive");
                await stream.WriteAsync(bytes);
                progress?.Report(bytes.Length);
            });

        globFilter.Setup(g => g.IsIncluded(It.IsAny<string>(), pair)).Returns(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await engine.StartAsync(pair, cts.Token);

        var expectedLocalPath = Path.Combine(tempDir.Path, sanitizedRelativePath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(expectedLocalPath).Should().BeTrue();

        var localRecord = await stateStore.GetRecordAsync(pair.Id, SyncSide.Local, sanitizedRelativePath);
        var remoteRecord = await stateStore.GetRecordAsync(pair.Id, SyncSide.Remote, sanitizedRelativePath);

        localRecord.Should().NotBeNull();
        remoteRecord.Should().NotBeNull();
        engine.GetStatus().State.Should().NotBe(SyncState.Error);

        await engine.DisposeAsync();
        stateStore.Dispose();
        journal.Dispose();
    }

    private static async IAsyncEnumerable<FileRecord> StreamRecords(params FileRecord[] records)
    {
        foreach (var record in records)
        {
            yield return record;
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<(Google.Apis.Drive.v3.Data.File File, string RelativePath)> ListFilesWithPaths(
        params (Google.Apis.Drive.v3.Data.File File, string RelativePath)[] items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.Yield();
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "syncit-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup for test temp dirs.
            }
        }
    }
}
