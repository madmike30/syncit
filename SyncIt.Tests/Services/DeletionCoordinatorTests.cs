using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;
using SyncIt.Core.Safety;
using SyncIt.Core.Services;
using SyncIt.Tests.Helpers;

namespace SyncIt.Tests.Services;

public sealed class DeletionCoordinatorTests : IAsyncLifetime
{
    private FileStateStore _stateStore = null!;
    private DeletionJournal _journal = null!;
    private DeletionCoordinator _coordinator = null!;
    private Mock<IGoogleDriveService> _mockDrive = null!;
    private SyncConfig _config = null!;
    private SyncPair _pair = null!;

    public async Task InitializeAsync()
    {
        _stateStore = await TestHelpers.CreateInMemoryStateStoreAsync();
        _journal = await TestHelpers.CreateInMemoryDeletionJournalAsync();
        _config = TestHelpers.CreateTestSyncConfig();
        _config.MaxDeletionsPerCycle = 3;
        _config.DeletionGraceCycles = 2;
        _pair = TestHelpers.CreateTestSyncPair();
        _mockDrive = new Mock<IGoogleDriveService>();

        var validator = new DeletionSafetyValidator(
            _config, _stateStore, _journal, NullLogger<DeletionSafetyValidator>.Instance);
        var trashManager = new LocalTrashManager(
            _config.LocalTrashPath, NullLogger<LocalTrashManager>.Instance);
        var atomicWriter = new AtomicFileWriter(NullLogger<AtomicFileWriter>.Instance);

        _coordinator = new DeletionCoordinator(
            _config, validator, _journal, trashManager, _mockDrive.Object,
            _stateStore, atomicWriter, NullLogger<DeletionCoordinator>.Instance);
    }

    public Task DisposeAsync()
    {
        _stateStore.Dispose();
        _journal.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalTrash_RechecksAfterHashAndKeepsRestoredDriveFile(bool lostAccess)
    {
        using var root = new TempDirectory();
        _pair.LocalPath = root.Path;
        var path = Path.Combine(root.Path, "returned.txt");
        await File.WriteAllTextAsync(path, "original");
        var item = TestHelpers.CreateDeletionRecord(relativePath: "returned.txt");
        item.TriggerReason = lostAccess ? "RemovedFromDriveView" : "DeletedRemotely";
        item.DriveFileId = "drive-id";
        var local = TestHelpers.CreateFileRecord(relativePath: item.RelativePath, contentHash: await HashHelper.ComputeMd5Async(path));
        local.LocalIdentity = VerifiedFileMove.ReadIdentity(path);
        var remote = TestHelpers.CreateFileRecord(relativePath: item.RelativePath, side: SyncSide.Remote, modifiedUtc: item.ModifiedUtc);
        remote.DriveFileId = item.DriveFileId;
        await _stateStore.UpsertRecordAsync(local);
        await _stateStore.UpsertRecordAsync(remote);
        _mockDrive.SetupSequence(d => d.GetFileAsync("drive-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync(lostAccess ? null : new Google.Apis.Drive.v3.Data.File { Id = "drive-id", Trashed = true })
            .ReturnsAsync(new Google.Apis.Drive.v3.Data.File { Id = "drive-id", Trashed = false });
        await _coordinator.SubmitAsync(_pair, [item]);
        if (lostAccess) await _coordinator.ResolveAsync(_pair.Id, [item.Id], true);
        for (int i = 0; i < 3; i++) await _coordinator.ExecuteApprovedAsync(_pair);
        _mockDrive.Verify(d => d.GetFileAsync("drive-id", It.IsAny<CancellationToken>()), Times.Exactly(2));
        File.ReadAllText(path).Should().Be("original");
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(0);
    }

    [Fact]
    public async Task SubmitAsync_UnderThreshold_RecordsWithGracePeriod()
    {
        await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "a.txt"));

        var deletions = new List<DeletionRecord>
        {
            TestHelpers.CreateDeletionRecord(relativePath: "a.txt"),
        };

        var frozen = await _coordinator.SubmitAsync(_pair, deletions);

        frozen.Should().BeFalse();

        var count = await _journal.CountPendingAsync("test0001");
        count.Should().Be(1);
    }

    [Fact]
    public async Task SubmitAsync_ExceedsThreshold_FreezesDeletions()
    {
        // Create baselines for 5 files
        for (int i = 0; i < 5; i++)
            await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: $"file{i}.txt"));

        var deletions = Enumerable.Range(0, 5)
            .Select(i => TestHelpers.CreateDeletionRecord(relativePath: $"file{i}.txt"))
            .ToList();

        bool freezeEventFired = false;
        _coordinator.DeletionFreezeTriggered += (_, _) => freezeEventFired = true;

        var frozen = await _coordinator.SubmitAsync(_pair, deletions);

        frozen.Should().BeTrue();
        freezeEventFired.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteApprovedAsync_LegacyRemoteApproval_NeverCallsTrashFile()
    {
        // Set up a record that's ready to execute (0 grace, pending)
        var record = TestHelpers.CreateDeletionRecord(
            side: SyncSide.Remote,
            relativePath: "remote.txt",
            graceCycles: 0);
        record.DriveFileId = "drive-id-123";
        _pair.LocalPath = Path.GetTempPath();
        record.RelativePath = Guid.NewGuid().ToString("N") + ".txt";
        record.ModifiedUtc = DateTime.UtcNow;
        var baseline = TestHelpers.CreateFileRecord(relativePath: record.RelativePath, side: SyncSide.Remote);
        baseline.DriveFileId = record.DriveFileId;
        baseline.ModifiedUtc = record.ModifiedUtc;
        await _stateStore.UpsertRecordAsync(baseline);
        _mockDrive.Setup(d => d.GetFileAsync(record.DriveFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Google.Apis.Drive.v3.Data.File { Id = record.DriveFileId, ModifiedTimeDateTimeOffset = record.ModifiedUtc });
        _mockDrive.Setup(d => d.GetRelativePathAsync(record.DriveFileId, _pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(record.RelativePath);
        await _journal.RecordAsync(record);

        _mockDrive.Setup(d => d.TrashFileAsync("drive-id-123", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _coordinator.ExecuteApprovedAsync(_pair);

        _mockDrive.Verify(d => d.TrashFileAsync("drive-id-123", It.IsAny<CancellationToken>()), Times.Never);
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(0);
    }

    [Fact]
    public async Task ApproveFrozenAsync_UnfreezesRecords()
    {
        var record = TestHelpers.CreateDeletionRecord(status: DeletionStatus.Frozen);
        await _journal.RecordAsync(record);

        await _coordinator.ResolveAsync("test0001", [record.Id], true);

        // Should now be Pending (unfrozen)
        var frozen = new List<DeletionRecord>();
        await foreach (var del in _journal.GetFrozenAsync("test0001"))
            frozen.Add(del);
        frozen.Should().BeEmpty();

        var pending = await _journal.CountPendingAsync("test0001");
        pending.Should().Be(1);
    }

    [Fact]
    public async Task CancelFrozenAsync_MarksAsCancelled()
    {
        var record = TestHelpers.CreateDeletionRecord(status: DeletionStatus.Frozen);
        await _journal.RecordAsync(record);

        await _coordinator.ResolveAsync("test0001", [record.Id], false);

        var frozen = new List<DeletionRecord>();
        await foreach (var del in _journal.GetFrozenAsync("test0001"))
            frozen.Add(del);
        frozen.Should().BeEmpty();

        var pending = await _journal.CountPendingAsync("test0001");
        pending.Should().Be(0); // cancelled, not pending
    }

    [Fact]
    public async Task CrossVolumeTrash_HoldsWithoutMovingOrApproving()
    {
        _pair.LocalPath = Path.GetPathRoot(Path.GetFullPath(_config.LocalTrashPath)) == @"Q:\" ? @"R:\sync" : @"Q:\sync";
        await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(side: SyncSide.Local));
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Local);
        (await _coordinator.SubmitAsync(_pair, [item])).Should().BeTrue();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _coordinator.ResolveAsync(_pair.Id, [item.Id], true));
        await foreach (var held in _journal.GetFrozenAsync(_pair.Id))
            held.OtherVolume.Should().BeTrue();
        await _coordinator.ExecuteApprovedAsync(_pair);
        _coordinator.FrozenCount.Should().Be(1);
        _mockDrive.VerifyNoOtherCalls();
        await _coordinator.ResolveAsync(_pair.Id, [item.Id], false);
        _coordinator.FrozenCount.Should().Be(0);
    }

    [Fact]
    public async Task LocalTrash_RefusesRedirectedTrashRoot()
    {
        using var root = new TempDirectory();
        using var outside = new TempDirectory();
        var path = Path.Combine(root.Path, "test.txt");
        var redirected = Path.Combine(root.Path, "trash");
        Directory.CreateSymbolicLink(redirected, outside.Path);
        await File.WriteAllTextAsync(path, "original");
        var hash = await HashHelper.ComputeMd5Async(path);
        var trash = new LocalTrashManager(redirected, NullLogger<LocalTrashManager>.Instance);
        await Assert.ThrowsAsync<IOException>(() => trash.MoveVerifiedAsync("pair", path, "test.txt", hash,
            _ => throw new InvalidOperationException("unexpected suppression"), CancellationToken.None));
        File.ReadAllText(path).Should().Be("original");
        Directory.EnumerateFileSystemEntries(outside.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task LocalTrash_NeverMovesTargetOfRedirectedPath()
    {
        using var root = new TempDirectory();
        using var outside = new TempDirectory();
        var target = Path.Combine(outside.Path, "unrelated.txt");
        var link = Path.Combine(root.Path, "link.txt");
        await File.WriteAllTextAsync(target, "identical");
        File.CreateSymbolicLink(link, target);
        var trash = new LocalTrashManager(root.Path, NullLogger<LocalTrashManager>.Instance);
        var moved = await trash.MoveVerifiedAsync("pair", link, "link.txt", await HashHelper.ComputeMd5Async(link),
            _ => throw new InvalidOperationException("must not suppress a refused move"), CancellationToken.None);
        moved.Should().BeNull();
        File.ReadAllText(target).Should().Be("identical");
        File.Exists(link).Should().BeTrue();
    }

    [Fact]
    public async Task FailedNativeMove_DoesNotSuppressSubsequentEdits()
    {
        using var root = new TempDirectory();
        var source = Path.Combine(root.Path, "test.txt");
        var target = Path.Combine(root.Path, "occupied.txt");
        await File.WriteAllTextAsync(source, "original");
        await File.WriteAllTextAsync(target, "other");
        var hash = await HashHelper.ComputeMd5Async(source);
        var writer = new AtomicFileWriter(NullLogger<AtomicFileWriter>.Instance);
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => VerifiedFileMove.TryMoveAsync(
            source, () => target, hash, move => writer.CommitMove(source, target, move), CancellationToken.None));
        writer.IsInProgress(source).Should().BeFalse();
        writer.IsInProgress(target).Should().BeFalse();
        writer.ConsumeMove(source, target).Should().BeFalse();
        var success = target + ".new";
        await VerifiedFileMove.TryMoveAsync(source, () => success, hash,
            move => writer.CommitMove(source, success, move), CancellationToken.None);
        writer.IsInProgress(success).Should().BeFalse();
        writer.ConsumeMove(source, target).Should().BeFalse();
        writer.ConsumeMove(source, success).Should().BeTrue();
        writer.ConsumeMove(source, success).Should().BeFalse();
    }

    [Fact]
    public async Task ProtectedMove_PublicationFailureRestoresSourceWithoutReplacingDestination()
    {
        using var root = new TempDirectory();
        var source = Path.Combine(root.Path, "test.txt");
        var target = Path.Combine(root.Path, "other.txt");
        var hold = Path.Combine(root.Path, "Protected", "hold");
        await File.WriteAllTextAsync(source, "original");
        await File.WriteAllTextAsync(target, "other");
        var hash = await HashHelper.ComputeMd5Async(source);
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => VerifiedFileMove.TryMoveAsync(
            source, () => target, hash, move => move(), CancellationToken.None, protectedPath: hold));
        File.ReadAllText(source).Should().Be("original");
        File.ReadAllText(target).Should().Be("other");
        File.Exists(hold).Should().BeFalse();
    }

    [Fact]
    public async Task LocalTrash_StreamCreatedDuringCommit_DoesNotExpire()
    {
        using var root = new TempDirectory();
        var path = Path.Combine(root.Path, "test.txt");
        await File.WriteAllTextAsync(path, "original");
        var trash = new LocalTrashManager(Path.Combine(root.Path, "trash"), NullLogger<LocalTrashManager>.Instance);
        var moved = await trash.MoveVerifiedAsync("pair", path, "test.txt", await HashHelper.ComputeMd5Async(path), move =>
        {
            using (var stream = new FileStream(path + ":notes", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                stream.Write("saved"u8);
            move();
        }, CancellationToken.None, requireMainStreamOnly: true);
        moved.Should().BeNull();
        File.ReadAllText(path + ":notes").Should().Be("saved");
        File.ReadAllText(path).Should().Be("original");
    }

    [Fact]
    public async Task LocalTrash_VerifiesAndMovesThroughOneLockedHandle()
    {
        using var root = new TempDirectory();
        var path = Path.Combine(root.Path, "test.txt");
        await File.WriteAllTextAsync(path, "original");
        var trash = new LocalTrashManager(root.Path, NullLogger<LocalTrashManager>.Instance);
        await File.WriteAllTextAsync(path + ":SyncItProbe", "metadata");
        var moved = await trash.MoveVerifiedAsync("pair", path, "test.txt", await HashHelper.ComputeMd5Async(path), move =>
        {
            Assert.Throws<IOException>(() => File.WriteAllText(path, "replacement"));
            Assert.Throws<IOException>(() => File.Move(path, path + ".new"));
            move();
        }, CancellationToken.None);
        File.ReadAllText(moved!).Should().Be("original");
        File.ReadAllText(moved + ":SyncItProbe").Should().Be("metadata");
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task FirstBinding_QuarantinesLegacyDecisionsWithoutScope()
    {
        await _journal.RecordAsync(TestHelpers.CreateDeletionRecord(side: SyncSide.Remote));
        await _journal.RecordAsync(TestHelpers.CreateDeletionRecord(side: SyncSide.Local) with { Status = DeletionStatus.Frozen });
        await _journal.BindScopeAsync(_pair);
        await _journal.BindScopeAsync(_pair);
        var held = new List<DeletionRecord>();
        await foreach (var row in _journal.GetFrozenAsync(_pair.Id)) held.Add(row);
        held.Should().HaveCount(2).And.OnlyContain(r => r.PreviousScope);
        (await _journal.ActivePathsAsync(_pair.Id, CancellationToken.None)).Should().BeEmpty();
        var ids = held.Select(r => r.Id).ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _coordinator.ResolveAsync(_pair.Id, ids, true));
        await _coordinator.ResolveAsync(_pair.Id, ids, false);
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(0);
    }

    [Fact]
    public async Task RootChange_InvalidatesPreviouslyApprovedDeletion()
    {
        await _journal.BindScopeAsync(_pair);
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Local);
        await _journal.RecordAsync(item with { Status = DeletionStatus.Frozen });
        await _coordinator.ResolveAsync(_pair.Id, [item.Id], true);
        await _journal.BindScopeAsync(_pair);
        (await _journal.CountActivePendingAsync(_pair.Id)).Should().Be(1);
        _pair.LocalPath = Path.Combine(_pair.LocalPath, "different");
        await _journal.BindScopeAsync(_pair);
        (await _journal.CountActivePendingAsync(_pair.Id)).Should().Be(0);
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _coordinator.ResolveAsync(_pair.Id, [item.Id], true));
    }

    [Fact]
    public async Task StartupRescan_PreservesExplicitApprovalForSameRecord()
    {
        await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(side: SyncSide.Local));
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Local);
        item.TriggerReason = "RemovedFromDriveView";
        await _coordinator.SubmitAsync(_pair, [item]);
        await _coordinator.ResolveAsync(_pair.Id, [item.Id], true);
        (await _coordinator.SubmitAsync(_pair, [item with { Id = Guid.NewGuid().ToString() }])).Should().BeFalse();
        (await _journal.CountActivePendingAsync(_pair.Id)).Should().Be(1);
        _coordinator.FrozenCount.Should().Be(0);
    }

    [Fact]
    public async Task Keep_RequiresOriginalFrozenSelectionBeforeAnySideEffect()
    {
        await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(side: SyncSide.Remote));
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Remote);
        item.TriggerReason = "MissingAtStartup";
        await _journal.BindScopeAsync(_pair);
        DeletionCoordinator? origin = null;
        IReadOnlyList<DeletionRecord> shown = [];
        _coordinator.DeletionFreezeTriggered += (sender, rows) => (origin, shown) = (sender, rows);
        await _coordinator.SubmitAsync(_pair, [item]);
        origin.Should().BeSameAs(_coordinator);
        var row = shown.Single();
        int saves = 0;
        Task Save() { saves++; return Task.CompletedTask; }
        Task Keep(params DeletionRecord[] rows) => origin!.KeepReviewedAsync(_pair, rows, Save, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Keep(row with { RelativePath = "other.txt" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Keep(row, row with { Id = "stale" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Keep(row with { DriveFileId = "changed" }));
        var root = _pair.LocalPath;
        _pair.LocalPath = Path.Combine(root, "replacement");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Keep(row));
        _pair.LocalPath = root;
        saves.Should().Be(0);
        await Keep(row);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Keep(row));
        saves.Should().Be(1);
        origin!.FrozenCount.Should().Be(0);
    }

    [Fact]
    public async Task OfflineBatch_FreezesEvenOne_AndDoesNotDuplicateAfterRestart()
    {
        await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(side: SyncSide.Remote));
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Remote);
        item.TriggerReason = "MissingAtStartup";
        IReadOnlyList<DeletionRecord>? snapshot = null;
        _coordinator.DeletionFreezeTriggered += (_, rows) => snapshot = rows;
        (await _coordinator.SubmitAsync(_pair, [item])).Should().BeTrue();
        snapshot.Should().ContainSingle(x => x.Id == item.Id && x.Status == DeletionStatus.Frozen);
        await _coordinator.RenotifyFrozenAsync(_pair.Id);
        await _coordinator.SubmitAsync(_pair, [item with { Id = Guid.NewGuid().ToString() }]);
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(1);
        _pair.CloudOnlyPaths = [item.RelativePath];
        await _coordinator.ResolveAsync(_pair.Id, [item.Id], false);
        await _coordinator.SubmitAsync(_pair, [item with { Id = Guid.NewGuid().ToString() }]);
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(0);
    }

    [Fact]
    public async Task ThreeOfTen_FreezeBelowAbsoluteLimit()
    {
        for (var i = 0; i < 10; i++)
            await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: $"{i}.txt"));
        var items = Enumerable.Range(0, 3).Select(i => TestHelpers.CreateDeletionRecord(relativePath: $"{i}.txt")).ToArray();
        (await _coordinator.SubmitAsync(_pair, items)).Should().BeTrue();
        _coordinator.FrozenCount.Should().Be(3);
    }

    [Fact]
    public async Task LiveFileRemovedOnPc_OnlyAllowsKeepOrRestore()
    {
        await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(side: SyncSide.Remote));
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Remote);
        item.TriggerReason = "DeletedLocally";
        (await _coordinator.SubmitAsync(_pair, [item])).Should().BeTrue();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _coordinator.ResolveAsync(_pair.Id, [item.Id], true));
        for (int i = 0; i < 4; i++) await _coordinator.ExecuteApprovedAsync(_pair);
        _coordinator.FrozenCount.Should().Be(1);
        await _coordinator.ResolveAsync(_pair.Id, [item.Id], false);
        _mockDrive.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LargeBatch_IsOneSnapshotWithNoExecutableRows()
    {
        var items = Enumerable.Range(0, 3782).Select(i => TestHelpers.CreateDeletionRecord(
            relativePath: $"archive/{i}.txt", side: SyncSide.Remote)).ToArray();
        foreach (var item in items)
        {
            item.TriggerReason = "MissingAtStartup";
            await _stateStore.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: item.RelativePath, side: item.Side));
        }
        var events = 0;
        _coordinator.DeletionFreezeTriggered += (_, rows) =>
        {
            events++;
            rows.Count.Should().Be(items.Length);
        };
        (await _coordinator.SubmitAsync(_pair, items)).Should().BeTrue();
        events.Should().Be(1);
        (await _journal.CountActivePendingAsync(_pair.Id)).Should().Be(0);
        _mockDrive.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ReviewScope_IsAtomicAndLeavesLaterItemsFrozen()
    {
        var first = TestHelpers.CreateDeletionRecord(status: DeletionStatus.Frozen);
        var later = TestHelpers.CreateDeletionRecord(relativePath: "later", status: DeletionStatus.Frozen);
        await _journal.RecordAsync(first);
        await _journal.RecordAsync(later);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _coordinator.ResolveAsync(_pair.Id, [first.Id, "stale"], true));
        (await _journal.CountActivePendingAsync(_pair.Id)).Should().Be(0);
        await _coordinator.ResolveAsync(_pair.Id, [first.Id], true);
        _coordinator.FrozenCount.Should().Be(1);
        await _coordinator.ExecuteApprovedAsync(_pair);
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupApproval_NeverTrashesDriveFolders(bool hasChild)
    {
        _pair.LocalPath = Path.GetTempPath();
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Remote, relativePath: Guid.NewGuid().ToString(), graceCycles: 0);
        item.DriveFileId = "folder";
        item.TriggerReason = "MissingAtStartup";
        var baseline = TestHelpers.CreateFileRecord(relativePath: item.RelativePath, side: item.Side, modifiedUtc: item.ModifiedUtc);
        baseline.DriveFileId = item.DriveFileId;
        await _stateStore.UpsertRecordAsync(baseline);
        await _journal.RecordAsync(item);
        _mockDrive.Setup(d => d.GetFileAsync("folder", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Google.Apis.Drive.v3.Data.File { Id = "folder", MimeType = "application/vnd.google-apps.folder",
                ModifiedTimeDateTimeOffset = item.ModifiedUtc });
        _mockDrive.Setup(d => d.GetRelativePathAsync("folder", _pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(item.RelativePath);
        static async IAsyncEnumerable<Google.Apis.Drive.v3.Data.File> Contents(bool hasChild)
        {
            await Task.Yield();
            if (hasChild) yield return new Google.Apis.Drive.v3.Data.File { Id = "untracked" };
        }
        _mockDrive.Setup(d => d.ListFilesAsync("folder", It.IsAny<CancellationToken>())).Returns(Contents(hasChild));
        await _coordinator.ExecuteApprovedAsync(_pair);
        _mockDrive.Verify(d => d.TrashFileAsync("folder", It.IsAny<CancellationToken>()), Times.Never());
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false, true)]
    public async Task RemovedFromDriveView_MustBeReviewedBeforeLocalTrash(bool timestampChanged, bool contentChanged,
        bool replaced = false, bool extraStream = false)
    {
        Directory.CreateDirectory(_pair.LocalPath);
        var name = Guid.NewGuid().ToString() + ".txt";
        var path = Path.Combine(_pair.LocalPath, name);
        await File.WriteAllTextAsync(path, "example");
        var item = TestHelpers.CreateDeletionRecord(relativePath: name);
        item.TriggerReason = "RemovedFromDriveView";
        item.DriveFileId = "missing";
        var local = TestHelpers.CreateFileRecord(relativePath: name, contentHash: await HashHelper.ComputeMd5Async(path),
            modifiedUtc: File.GetLastWriteTimeUtc(path));
        local.LocalIdentity = VerifiedFileMove.ReadIdentity(path);
        local.SizeBytes = new FileInfo(path).Length;
        var remote = TestHelpers.CreateFileRecord(relativePath: name, side: SyncSide.Remote, modifiedUtc: item.ModifiedUtc);
        remote.DriveFileId = item.DriveFileId;
        await _stateStore.UpsertRecordAsync(local);
        await _stateStore.UpsertRecordAsync(remote);
        (await _coordinator.SubmitAsync(_pair, [item])).Should().BeTrue();
        await _coordinator.ExecuteApprovedAsync(_pair);
        File.Exists(path).Should().BeTrue();
        await _coordinator.ResolveAsync(_pair.Id, [item.Id], true);
        if (extraStream) await File.WriteAllTextAsync(path + ":notes", "new stream");
        if (replaced)
        {
            File.Move(path, path + ".original");
            await File.WriteAllTextAsync(path, "example");
            await File.WriteAllTextAsync(path + ":notes", "new stream");
            File.SetLastWriteTimeUtc(path, local.ModifiedUtc);
        }
        if (contentChanged) await File.WriteAllTextAsync(path, "changed");
        if (timestampChanged) File.SetLastWriteTimeUtc(path, local.ModifiedUtc.AddMinutes(2));
        await _coordinator.ExecuteApprovedAsync(_pair);
        File.Exists(path).Should().Be(contentChanged || replaced || extraStream);
        if (replaced || extraStream) File.ReadAllText(path + ":notes").Should().Be("new stream");
        if (contentChanged) File.ReadAllText(path).Should().Be("changed");
    }

    [Fact]
    public async Task LegacyParentAndChildApprovals_NeverTrashDriveItems()
    {
        _pair.LocalPath = Path.GetTempPath();
        var folder = Guid.NewGuid().ToString();
        var order = new List<string>();
        foreach (var name in new[] { folder, folder + "/child" })
        {
            var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Remote, relativePath: name, graceCycles: 0);
            item.DriveFileId = name;
            item.TriggerReason = "MissingAtStartup";
            var baseline = TestHelpers.CreateFileRecord(relativePath: name, side: item.Side, modifiedUtc: item.ModifiedUtc);
            baseline.DriveFileId = name;
            await _stateStore.UpsertRecordAsync(baseline);
            await _journal.RecordAsync(item);
            _mockDrive.Setup(d => d.GetFileAsync(name, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Google.Apis.Drive.v3.Data.File { Id = name, ModifiedTimeDateTimeOffset = item.ModifiedUtc,
                    MimeType = name == folder ? "application/vnd.google-apps.folder" : "text/plain" });
            _mockDrive.Setup(d => d.GetRelativePathAsync(name, _pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(name);
            _mockDrive.Setup(d => d.TrashFileAsync(name, It.IsAny<CancellationToken>()))
                .Callback(() => order.Add(name)).Returns(Task.CompletedTask);
        }
        async IAsyncEnumerable<Google.Apis.Drive.v3.Data.File> Contents()
        {
            await Task.Yield();
            if (order.Count == 0) yield return new Google.Apis.Drive.v3.Data.File { Id = folder + "/child" };
        }
        _mockDrive.Setup(d => d.ListFilesAsync(folder, It.IsAny<CancellationToken>())).Returns(Contents());
        await _coordinator.ExecuteApprovedAsync(_pair);
        order.Should().BeEmpty();
    }

    [Fact]
    public async Task ReappearedLocalFile_PreventsDriveTrash()
    {
        var path = Path.GetTempFileName();
        _pair.LocalPath = Path.GetDirectoryName(path)!;
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Remote, relativePath: Path.GetFileName(path), graceCycles: 0);
        item.DriveFileId = "drive";
        await _journal.RecordAsync(item);
        await _coordinator.ExecuteApprovedAsync(_pair);
        _mockDrive.VerifyNoOtherCalls();
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(0);
    }

    [Fact]
    public async Task PersistentFailure_StopsAfterThreeAttempts()
    {
        _pair.LocalPath = Path.GetTempPath();
        var item = TestHelpers.CreateDeletionRecord(side: SyncSide.Local, relativePath: Guid.NewGuid().ToString(), graceCycles: 0);
        item.DriveFileId = "drive";
        await _journal.RecordAsync(item);
        _mockDrive.Setup(d => d.GetFileAsync("drive", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        for (int i = 0; i < 5; i++) await _coordinator.ExecuteApprovedAsync(_pair);
        _mockDrive.Verify(d => d.GetFileAsync("drive", It.IsAny<CancellationToken>()), Times.Exactly(3));
        _coordinator.FrozenCount.Should().Be(1);
        (await _journal.CountActivePendingAsync(_pair.Id)).Should().Be(0);
        await _coordinator.ResolveAsync(_pair.Id, [item.Id], true);
        for (int i = 0; i < 4; i++) await _coordinator.ExecuteApprovedAsync(_pair);
        _mockDrive.Verify(d => d.GetFileAsync("drive", It.IsAny<CancellationToken>()), Times.Exactly(6));
        await _coordinator.ResolveAsync(_pair.Id, [item.Id], false);
        (await _journal.CountPendingAsync(_pair.Id)).Should().Be(0);
    }

    [Fact]
    public void LiteralCloudExclusions_DoNotInterpretGlobCharacters()
    {
        _pair.CloudOnlyPaths = ["reports/[1]", "archive"];
        var filter = new GlobFilter();
        filter.IsIncluded("reports/[1]/file", _pair).Should().BeFalse();
        filter.IsIncluded("reports/1/file", _pair).Should().BeTrue();
        filter.IsIncluded("Archive/notes", _pair).Should().BeFalse();
        filter.IsIncluded("archive-copy/notes", _pair).Should().BeTrue();
    }

    [Fact]
    public async Task SubmitAsync_EmptyList_ReturnsFalse()
    {
        var frozen = await _coordinator.SubmitAsync(_pair, Array.Empty<DeletionRecord>());
        frozen.Should().BeFalse();
    }
}
