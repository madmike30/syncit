using FluentAssertions;
using SyncIt.Core.Models;
using SyncIt.Core.Services;
using SyncIt.Tests.Helpers;

namespace SyncIt.Tests.Services;

public sealed class FileStateStoreTests : IAsyncLifetime
{
    private FileStateStore _store = null!;

    public async Task InitializeAsync()
    {
        _store = await TestHelpers.CreateInMemoryStateStoreAsync();
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task StartupSeeding_DuplicateAndDisabledEntriesCannotEraseActiveHistory()
    {
        using var root = new TempDirectory();
        var active = new SyncPair { Id = "active", LocalPath = root.Path };
        var ignored = new SyncPair { Id = active.Id, LocalPath = Path.Combine(root.Path, "ignored") };
        var disabled = new SyncPair { Id = "disabled", LocalPath = root.Path, Enabled = false };
        SyncPair[] entries = [new() { Id = active.Id, Enabled = false, LocalPath = "other" },
            active, ignored, disabled, new() { Id = "blank", Enabled = false }];
        await _store.SavePageTokenAsync(active.Id, "active-token");
        await _store.SavePageTokenAsync(disabled.Id, "disabled-token");
        await _store.UpsertRecordAsync(new FileRecord { SyncPairId = active.Id, RelativePath = "held.txt",
            Side = SyncSide.Remote, DriveFileId = "held-id" });
        for (int i = 0; i < 2; i++)
        {
            await _store.SeedLegacyScopesAsync(entries, default);
            await _store.BindPairAsync(active, default);
            (await _store.GetPageTokenAsync(active.Id)).Should().Be("active-token");
            (await _store.GetRecordAsync(active.Id, SyncSide.Remote, "held.txt"))!.DriveFileId.Should().Be("held-id");
        }
        disabled.RemoteFolderId = "changed";
        await _store.SeedLegacyScopesAsync(entries, default);
        (await _store.GetPageTokenAsync(disabled.Id)).Should().Be("disabled-token");
        disabled.Enabled = true;
        await _store.BindPairAsync(disabled, default);
        (await _store.GetPageTokenAsync(disabled.Id)).Should().BeNull();
    }

    [Fact]
    public async Task AppliedScopeSurvivesRestart_AdoptsLegacyOnceAndResetsChangedRemote()
    {
        using var root = new TempDirectory();
        var path = Path.Combine(root.Path, "state.db");
        var pair = new SyncPair { Id = "pair", LocalPath = root.Path, RemoteFolderId = "old" };
        FileStateStore Open() => new(path, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileStateStore>.Instance);
        using (var old = Open())
        {
            await old.InitializeAsync();
            await old.SavePageTokenAsync(pair.Id, "cursor");
            await old.UpsertRecordAsync(new FileRecord { SyncPairId = pair.Id, RelativePath = "same.txt",
                Side = SyncSide.Remote, DriveFileId = "old-id" });
            await old.BindPairAsync(pair, default);
        }
        using var restarted = Open();
        await restarted.InitializeAsync();
        await restarted.BindPairAsync(pair, default);
        (await restarted.GetPageTokenAsync(pair.Id)).Should().Be("cursor");
        (await restarted.GetRecordAsync(pair.Id, SyncSide.Remote, "same.txt"))!.DriveFileId.Should().Be("old-id");
        pair.RemoteFolderId = "new";
        await restarted.BindPairAsync(pair, default);
        (await restarted.GetPageTokenAsync(pair.Id)).Should().BeNull();
        (await restarted.GetRecordAsync(pair.Id, SyncSide.Remote, "same.txt")).Should().BeNull();
        await restarted.SavePageTokenAsync(pair.Id, "fresh");
        await restarted.BindPairAsync(pair, default);
        (await restarted.GetPageTokenAsync(pair.Id)).Should().Be("fresh");
    }

    [Fact]
    public async Task FailedRemoteReset_RollsBackAllPairsAndRetryClearsOnlyChangedState()
    {
        var name = Guid.NewGuid().ToString("N");
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={name};Mode=Memory;Cache=Shared");
        await connection.OpenAsync();
        using var store = new FileStateStore(name, connection, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileStateStore>.Instance);
        await store.InitializeAsync();
        foreach (var id in new[] { "first", "second", "untouched" })
        {
            await store.SavePageTokenAsync(id, "old");
            await store.UpsertRecordAsync(new FileRecord { SyncPairId = id, RelativePath = "same.txt",
                Side = SyncSide.Remote, DriveFileId = "old-id" });
        }
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail_reset BEFORE DELETE ON pair_state WHEN OLD.sync_pair_id='second' BEGIN SELECT RAISE(ABORT,'test interruption'); END;";
        await command.ExecuteNonQueryAsync();
        string[] changed = ["first", "second"];
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => store.DeletePairsAsync(changed, default));
        foreach (var id in changed)
        {
            (await store.GetPageTokenAsync(id)).Should().Be("old");
            (await store.GetRecordAsync(id, SyncSide.Remote, "same.txt"))!.DriveFileId.Should().Be("old-id");
        }
        command.CommandText = "DROP TRIGGER fail_reset";
        await command.ExecuteNonQueryAsync();
        await store.DeletePairsAsync(changed, default);
        foreach (var id in changed)
        {
            (await store.GetPageTokenAsync(id)).Should().BeNull();
            (await store.GetRecordAsync(id, SyncSide.Remote, "same.txt")).Should().BeNull();
        }
        (await store.GetPageTokenAsync("untouched")).Should().Be("old");
        (await store.GetRecordAsync("untouched", SyncSide.Remote, "same.txt"))!.DriveFileId.Should().Be("old-id");
    }

    [Fact]
    public async Task UpsertRecord_ThenGetRecord_ReturnsCorrectData()
    {
        var record = TestHelpers.CreateFileRecord(relativePath: "docs/report.txt");
        await _store.UpsertRecordAsync(record);

        var result = await _store.GetRecordAsync("test0001", SyncSide.Local, "docs/report.txt");

        result.Should().NotBeNull();
        result!.RelativePath.Should().Be("docs/report.txt");
        result.SizeBytes.Should().Be(1024);
        result.ContentHash.Should().Be("abc123");
    }

    [Fact]
    public async Task UpsertRecord_SameKey_OverwritesPreviousValues()
    {
        var record1 = TestHelpers.CreateFileRecord(contentHash: "hash1");
        await _store.UpsertRecordAsync(record1);

        var record2 = TestHelpers.CreateFileRecord(contentHash: "hash2");
        await _store.UpsertRecordAsync(record2);

        var result = await _store.GetRecordAsync("test0001", SyncSide.Local, "docs/file.txt");
        result!.ContentHash.Should().Be("hash2");
    }

    [Fact]
    public async Task MarkDeleted_SetsIsDeletedTrue()
    {
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord());
        await _store.MarkDeletedAsync("test0001", SyncSide.Local, "docs/file.txt");

        var result = await _store.GetRecordAsync("test0001", SyncSide.Local, "docs/file.txt");
        result!.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task RemoveRecord_DeletesFromDatabase()
    {
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord());
        await _store.RemoveRecordAsync("test0001", SyncSide.Local, "docs/file.txt");

        var result = await _store.GetRecordAsync("test0001", SyncSide.Local, "docs/file.txt");
        result.Should().BeNull();
    }

    [Fact]
    public async Task StreamRecords_ReturnsAllNonDeletedRecords()
    {
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "a.txt"));
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "b.txt"));
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "c.txt"));

        var records = new List<FileRecord>();
        await foreach (var r in _store.StreamRecordsAsync("test0001", SyncSide.Local))
            records.Add(r);

        records.Should().HaveCount(3);
    }

    [Fact]
    public async Task StreamRecords_ExcludesDeletedRecords()
    {
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "a.txt"));
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "b.txt"));
        await _store.MarkDeletedAsync("test0001", SyncSide.Local, "b.txt");

        var records = new List<FileRecord>();
        await foreach (var r in _store.StreamRecordsAsync("test0001", SyncSide.Local))
            records.Add(r);

        records.Should().HaveCount(1);
        records[0].RelativePath.Should().Be("a.txt");
    }

    [Fact]
    public async Task CountRecords_ReturnsCorrectCount()
    {
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "a.txt"));
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "b.txt"));

        var count = await _store.CountRecordsAsync("test0001", SyncSide.Local);
        count.Should().Be(2);
    }

    [Fact]
    public async Task CountRecords_ExcludesDeleted()
    {
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "a.txt"));
        await _store.UpsertRecordAsync(TestHelpers.CreateFileRecord(relativePath: "b.txt"));
        await _store.MarkDeletedAsync("test0001", SyncSide.Local, "b.txt");

        var count = await _store.CountRecordsAsync("test0001", SyncSide.Local);
        count.Should().Be(1);
    }

    [Fact]
    public async Task PageToken_SaveAndRetrieve_RoundTrips()
    {
        await _store.SavePageTokenAsync("test0001", "token-abc-123");
        var token = await _store.GetPageTokenAsync("test0001");
        token.Should().Be("token-abc-123");
    }

    [Fact]
    public async Task PageToken_NonExistentPair_ReturnsNull()
    {
        var token = await _store.GetPageTokenAsync("nonexistent");
        token.Should().BeNull();
    }

    [Fact]
    public async Task LastSyncTime_SaveAndRetrieve_RoundTrips()
    {
        var syncTime = new DateTime(2026, 3, 15, 12, 0, 0, DateTimeKind.Utc);
        await _store.SetLastSyncTimeAsync("test0001", syncTime);

        var result = await _store.GetLastSyncTimeAsync("test0001");
        result.Should().Be(syncTime);
    }

    [Fact]
    public async Task UpdateMtime_OnlyChangesMtime()
    {
        var original = TestHelpers.CreateFileRecord(contentHash: "keep-this");
        await _store.UpsertRecordAsync(original);

        var newTime = DateTime.UtcNow.AddHours(1);
        await _store.UpdateMtimeAsync("test0001", SyncSide.Local, "docs/file.txt", newTime);

        var result = await _store.GetRecordAsync("test0001", SyncSide.Local, "docs/file.txt");
        result!.ModifiedUtc.Should().BeCloseTo(newTime, TimeSpan.FromSeconds(1));
        result.ContentHash.Should().Be("keep-this");
    }

    [Fact]
    public async Task GetRecord_NonExistentPath_ReturnsNull()
    {
        var result = await _store.GetRecordAsync("test0001", SyncSide.Local, "nonexistent.txt");
        result.Should().BeNull();
    }

    [Fact]
    public async Task PendingDeletionCycles_SaveAndRetrieve()
    {
        await _store.SetPendingDeletionCyclesAsync("test0001", 5);
        var cycles = await _store.GetPendingDeletionCyclesAsync("test0001");
        cycles.Should().Be(5);
    }
}
