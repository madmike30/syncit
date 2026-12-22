using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;
using SyncIt.Core.Safety;
using SyncIt.Core.Services;
using SyncIt.Tests.Helpers;
using Change = Google.Apis.Drive.v3.Data.Change;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace SyncIt.Tests.Services;

/// <summary>1.4.0: account colours/labels, schedule, backup-only, notifications, config diff, folder deletes, remote folder targets.</summary>
public sealed class V14FeatureTests
{
    private static SyncConfig TwoAccounts()
    {
        var c = new SyncConfig();
        c.Accounts.Add(new GoogleAccount { Id = "a1", Email = "me@example.com" });
        c.Accounts.Add(new GoogleAccount { Id = "a2", Email = "eve@example.com" });
        c.SyncPairs.Add(new SyncPair { Id = "p1", AccountId = "a1", LocalPath = @"C:\A" });
        c.SyncPairs.Add(new SyncPair { Id = "p2", AccountId = "a2", LocalPath = @"C:\B", RemoteFolderId = "f9", RemoteFolderName = "My Drive / SyncIt-Test", RemoteFolderPinned = true });
        return c;
    }

    // ── Account identity ────────────────────────────────────────────────
    [Fact]
    public void AccountColors_AreStableAndDistinctPerAccount()
    {
        var c = TwoAccounts();
        AccountColors.For(c, "a1").Should().Be(AccountColors.Palette[0]);
        AccountColors.For(c, "a2").Should().Be(AccountColors.Palette[1]);
        AccountColors.For(c, "missing").Should().Be("#707070");
        AccountColors.Initial("eve@example.com").Should().Be("E");
        AccountColors.Initial(null).Should().Be("?");
        AccountColors.Label(c, c.SyncPairs[1]).Should().Be("eve@example.com");
    }

    [Theory]
    [InlineData("root", "My Drive", null, "My Drive")]
    [InlineData("f9", "My Drive / SyncIt-Test", null, "My Drive / SyncIt-Test")]
    [InlineData("f9", "SyncIt-Test", null, "My Drive / SyncIt-Test")]
    [InlineData("d1", "Shared drive: Eng", "d1", "Shared drive: Eng")]
    [InlineData("d1", "Eng", "d1", "Shared drive: Eng")]
    public void RemoteLocation_IsHumanReadable(string id, string name, string? shared, string expected)
    {
        AccountColors.RemoteLocation(new SyncPair { RemoteFolderId = id, RemoteFolderName = name, SharedDriveId = shared })
            .Should().Be(expected);
    }

    [Fact]
    public void DescribePair_ShowsAccountLocationAndMode()
    {
        var c = TwoAccounts();
        c.SyncPairs[1].Mode = SyncMode.BackupOnly;
        var text = PairSettingsEditor.DescribePair(c.SyncPairs[1], c);
        text.Should().StartWith("eve@example.com · My Drive / SyncIt-Test").And.Contain("[backup]");
    }

    [Fact]
    public void TrayTooltip_ListsAccountsAndFitsWindowsLimit()
    {
        var s = new SyncStatus { PairStatuses =
        {
            new SyncPairStatus { AccountEmail = "me@example.com" },
            new SyncPairStatus { AccountEmail = "eve@example.com" },
        } };
        var tip = TrayTooltip.Build(s, "Up to date");
        tip.Should().Contain("[M]").And.Contain("[E]").And.Contain("2 accounts");
        tip.Length.Should().BeLessOrEqualTo(63);
        TrayTooltip.Build(new SyncStatus { PairStatuses = { new SyncPairStatus { AccountEmail = new string('x', 80) + "@example.com" } } }, "Error")
            .Length.Should().BeLessOrEqualTo(63);
    }

    // ── Schedule ────────────────────────────────────────────────────────
    [Theory]
    [InlineData(false, 8, 23, 3, true)]
    [InlineData(true, 8, 23, 7, false)]
    [InlineData(true, 8, 23, 8, true)]
    [InlineData(true, 8, 23, 22, true)]
    [InlineData(true, 8, 23, 23, false)]
    [InlineData(true, 22, 6, 23, true)]
    [InlineData(true, 22, 6, 5, true)]
    [InlineData(true, 22, 6, 12, false)]
    [InlineData(true, 9, 9, 3, true)]
    public void Schedule_ActiveHours(bool enabled, int start, int end, int hour, bool expected)
    {
        SyncSchedule.IsActive(enabled, start, end, new DateTime(2026, 10, 25, hour, 30, 0)).Should().Be(expected);
    }

    // ── Backup-only policy ──────────────────────────────────────────────
    [Fact]
    public void BackupOnly_NeverChangesThePc()
    {
        var p = new SyncPair { Mode = SyncMode.BackupOnly };
        SyncModePolicy.AllowsDownload(p).Should().BeFalse();
        SyncModePolicy.AllowsLocalDeleteFromRemote(p).Should().BeFalse();
        SyncModePolicy.ForceLocalWins(p).Should().BeTrue();
        SyncModePolicy.PropagatesLocalDeletes(p).Should().BeFalse("default keeps deleted files on Drive");
        p.BackupKeepDeletedOnDrive = false;
        SyncModePolicy.PropagatesLocalDeletes(p).Should().BeTrue();
        var two = new SyncPair();
        SyncModePolicy.AllowsDownload(two).Should().BeTrue();
        SyncModePolicy.PropagatesLocalDeletes(two).Should().BeTrue();
    }

    [Fact]
    public void ApplyMode_ReportsChanges()
    {
        var p = new SyncPair();
        PairSettingsEditor.ApplyMode(p, SyncMode.TwoWay, true).Should().BeFalse();
        PairSettingsEditor.ApplyMode(p, SyncMode.BackupOnly, true).Should().BeTrue();
        p.Mode.Should().Be(SyncMode.BackupOnly);
    }

    // ── Notifications ───────────────────────────────────────────────────
    [Fact]
    public void Notifier_FiltersBySetting_AndSummarizesBursts()
    {
        var conflict = new ActivityRecord { SyncPairId = "p2", Type = ActivityType.ConflictResolved, RelativePath = "a/report.docx" };
        var del = new ActivityRecord { SyncPairId = "p2", Type = ActivityType.Deleted, RelativePath = "b/x.txt" };
        var upload = new ActivityRecord { Type = ActivityType.Upload };
        ActivityNotifier.ShouldNotify(conflict, true, false).Should().BeTrue();
        ActivityNotifier.ShouldNotify(conflict, false, true).Should().BeFalse();
        ActivityNotifier.ShouldNotify(del, true, false).Should().BeFalse();
        ActivityNotifier.ShouldNotify(upload, true, true).Should().BeFalse();

        var one = ActivityNotifier.Summarize(new[] { conflict }, _ => "eve@example.com")!.Value;
        one.Title.Should().Contain("1 conflict resolved").And.Contain("eve@example.com");
        one.Text.Should().Be("report.docx");
        var many = ActivityNotifier.Summarize(new[] { del, del, del }, _ => null)!.Value;
        many.Title.Should().Contain("3 items deleted");
        many.Text.Should().Contain("and 2 more");
        ActivityNotifier.Summarize(Array.Empty<ActivityRecord>(), _ => null).Should().BeNull();
    }

    // ── Config reload diff ──────────────────────────────────────────────
    private static SyncConfig Clone(SyncConfig c) =>
        System.Text.Json.JsonSerializer.Deserialize<SyncConfig>(System.Text.Json.JsonSerializer.Serialize(c))!;

    [Fact]
    public void ConfigDiff_IdenticalConfig_IsNoop()
    {
        var c = TwoAccounts();
        ConfigDiff.Plan(c, Clone(c)).IsNoop.Should().BeTrue();
    }

    [Fact]
    public void ConfigDiff_HotSettingsOnly_RestartsNothing()
    {
        var c = TwoAccounts();
        var n = Clone(c);
        n.ActiveHoursEnabled = true; n.NotifyConflicts = false; n.CheckForUpdates = false;
        var plan = ConfigDiff.Plan(c, n);
        plan.IsNoop.Should().BeTrue();
        ConfigDiff.ApplyHotSettings(c, n);
        c.ActiveHoursEnabled.Should().BeTrue();
        c.NotifyConflicts.Should().BeFalse();
    }

    [Fact]
    public void ConfigDiff_AddingASecondPair_StartsOnlyThatPair()
    {
        var c = TwoAccounts();
        c.SyncPairs.RemoveAt(1);
        var n = Clone(TwoAccounts());
        var plan = ConfigDiff.Plan(c, n);
        plan.RestartAll.Should().BeFalse();
        plan.Start.Should().BeEquivalentTo(new[] { "p2" });
        plan.Stop.Should().BeEmpty();
    }

    [Fact]
    public void ConfigDiff_ChangingOnePair_RestartsOnlyThatPair()
    {
        var c = TwoAccounts();
        var n = Clone(c);
        n.SyncPairs[1].ExcludeGlobs.Add("*.bak");
        var plan = ConfigDiff.Plan(c, n);
        plan.RestartAll.Should().BeFalse();
        plan.Stop.Should().BeEquivalentTo(new[] { "p2" });
        plan.Start.Should().BeEquivalentTo(new[] { "p2" });
    }

    [Fact]
    public void ConfigDiff_PauseOfPairOrAccount_IsAPauseNotARestart()
    {
        var c = TwoAccounts();
        var n = Clone(c);
        n.Accounts[1].Paused = true;
        var plan = ConfigDiff.Plan(c, n);
        plan.Stop.Should().BeEmpty();
        plan.PauseChanges.Should().ContainKey("p2").WhoseValue.Should().BeTrue();
        n = Clone(c);
        n.SyncPairs[0].Paused = true;
        ConfigDiff.Plan(c, n).PauseChanges.Should().ContainKey("p1");
    }

    [Fact]
    public void ConfigDiff_GlobalEngineSettingOrFirstPairChange_RestartsAll()
    {
        var c = TwoAccounts();
        var n = Clone(c);
        n.PollIntervalSeconds = 99;
        ConfigDiff.Plan(c, n).RestartAll.Should().BeTrue();
        n = Clone(c);
        n.SyncPairs[0].LocalPath = @"C:\Other";
        ConfigDiff.Plan(c, n).RestartAll.Should().BeTrue();
    }

    // ── Remote folder target ────────────────────────────────────────────
    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("SyncIt-Test", "SyncIt-Test")]
    [InlineData("/My Drive/Work\\Docs/ ", "Work/Docs")]
    public void NormalizeRemoteFolderPath(string? input, string? expected)
    {
        AccountRegistry.NormalizeRemoteFolderPath(input).Should().Be(expected);
    }

    [Fact]
    public void NormalizeRemoteFolderPath_RejectsDotDot()
    {
        var act = () => AccountRegistry.NormalizeRemoteFolderPath("a/../b");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void PinnedRemoteFolder_IsNeverMigratedToRoot()
    {
        var p = new SyncPair();
        AccountRegistry.ApplyRemoteFolder(p, "f9", "SyncIt-Test");
        p.RemoteFolderName.Should().Be("My Drive / SyncIt-Test");
        p.RemoteFolderId.Should().Be("f9");
        AccountRegistry.NeedsLegacyRootMigration(p).Should().BeFalse();
        AccountRegistry.NeedsLegacyRootMigration(new SyncPair { RemoteFolderId = "f9" }).Should().BeTrue("legacy pairs still migrate");
    }

    // ── Engine behaviour ────────────────────────────────────────────────
    private sealed record H(SyncEngine Engine, Mock<IGoogleDriveService> Drive, IFileStateStore Store, Mock<IDeletionCoordinator> Del, SyncPair Pair, SyncConfig Config);

    private static async Task<H> Engine(string root, Action<SyncPair>? setup = null, IGlobFilter? filter = null, IActivityLog? activity = null)
    {
        var pair = TestHelpers.CreateTestSyncPair();
        pair.LocalPath = root;
        setup?.Invoke(pair);
        var config = TestHelpers.CreateTestSyncConfig();
        var drive = new Mock<IGoogleDriveService>();
        var store = await TestHelpers.CreateInMemoryStateStoreAsync();
        var del = new Mock<IDeletionCoordinator>();
        del.Setup(d => d.SubmitAsync(It.IsAny<SyncPair>(), It.IsAny<IReadOnlyList<DeletionRecord>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var glob = new Mock<IGlobFilter>();
        glob.Setup(g => g.IsIncluded(It.IsAny<string>(), It.IsAny<SyncPair>())).Returns(true);
        var journal = await TestHelpers.CreateInMemoryDeletionJournalAsync();
        var safety = new DeletionSafetyValidator(config, store, journal, NullLogger<DeletionSafetyValidator>.Instance);
        var engine = new SyncEngine(pair, config, drive.Object, store, new ConflictResolver(NullLogger<ConflictResolver>.Instance), del.Object,
            filter ?? glob.Object, new ChangeQueue(), safety, new AtomicFileWriter(NullLogger<AtomicFileWriter>.Instance),
            NullLogger<SyncEngine>.Instance, activityLog: activity);
        return new H(engine, drive, store, del, pair, config);
    }

    private static Task Invoke(object target, string method, params object?[] args) =>
        (Task)target.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args)!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DriveMove_PreservesEditedOrExcludedLocalCopy(bool excluded)
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path, p => p.CloudOnlyPaths = excluded ? ["private"] : [], new GlobFilter());
        Directory.CreateDirectory(Path.Combine(temp.Path, "private"));
        var old = Path.Combine(temp.Path, "private", "old.txt");
        await File.WriteAllTextAsync(old, "edited locally");
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local,
            RelativePath = "private/old.txt", ContentHash = excluded ? await HashHelper.ComputeMd5Async(old) : "older" });
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "private/old.txt", DriveFileId = "id" });
        var file = new DriveFile { Id = "id", Name = "new.txt", MimeType = "text/plain", Size = 0,
            ModifiedTimeDateTimeOffset = DateTime.UtcNow };
        await Invoke(h.Engine, "HandleRemoteChangeAsync", file, "new.txt", h.Pair, CancellationToken.None);
        File.ReadAllText(old).Should().Be("edited locally");
        (await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Local, "private/old.txt")).Should().NotBeNull();
        File.Exists(Path.Combine(temp.Path, "new.txt")).Should().BeTrue();
        if (!excluded)
        {
            var replacement = new DriveFile { Id = "another", Name = "old.txt", MimeType = "text/plain", Md5Checksum = "changed" };
            await Invoke(h.Engine, "HandleRemoteChangeAsync", replacement,
                "private/old.txt", h.Pair, CancellationToken.None);
            (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle(x => x.NewDestination);
            File.ReadAllText(old).Should().Be("edited locally");
        }
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(false, "file.txt")]
    [InlineData(true, "file.txt")]
    [InlineData(false, "File.txt")]
    [InlineData(false, "renamed.txt")]
    [InlineData(true, "renamed.txt")]
    public async Task MissingTrackedFile_RequiresReviewWhenDriveArrivesBeforeWatcher(bool rescan, string name)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        foreach (var side in new[] { SyncSide.Remote, SyncSide.Local })
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                RelativePath = "file.txt", DriveFileId = "id", DriveRevisionId = "old" });
        var file = new DriveFile { Id = "id", Name = name, MimeType = "text/plain", HeadRevisionId = "new" };
        await Invoke(h.Engine, rescan ? "DownloadNewRemoteItemAsync" : "HandleRemoteChangeAsync", file, name,
            h.Pair, CancellationToken.None);
        h.Del.Verify(d => d.SubmitAsync(h.Pair, It.Is<IReadOnlyList<DeletionRecord>>(items =>
            items.Count == 1 && items[0].Side == SyncSide.Remote && items[0].DriveFileId == "id"),
            It.IsAny<CancellationToken>()), Times.Once);
        File.Exists(Path.Combine(root.Path, name)).Should().BeFalse();
        if (name == "renamed.txt")
        {
            foreach (var side in new[] { SyncSide.Remote, SyncSide.Local })
            {
                (await h.Store.GetRecordAsync(h.Pair.Id, side, "file.txt")).Should().BeNull();
                (await h.Store.GetRecordAsync(h.Pair.Id, side, name)).Should().NotBeNull();
            }
            h.Del.Verify(d => d.SubmitAsync(h.Pair, It.Is<IReadOnlyList<DeletionRecord>>(items =>
                items[0].RelativePath == name), It.IsAny<CancellationToken>()), Times.Once);
        }
        h.Drive.VerifyNoOtherCalls();
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewOpenedBeforeDriveRename_RequiresCurrentNameBeforeDecision(bool keep)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        foreach (var side in new[] { SyncSide.Remote, SyncSide.Local })
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                RelativePath = "before.txt", DriveFileId = "id", DriveRevisionId = "old" });
        var review = new DeletionRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "before.txt", DriveFileId = "id", TriggerReason = "DeletedLocally" };
        var file = new DriveFile { Id = "id", Name = "after.txt", MimeType = "text/plain" };
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(file);
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(file.Name);
        if (keep)
        {
            var paths = SyncEngine.KeepPaths([review]);
            paths.Should().BeEmpty("the old name could be reused by a different file");
            h.Engine.ApplyCloudExclusions(new SyncPair { Id = h.Pair.Id, CloudOnlyPaths = paths.ToArray(), CloudOnlyDriveIds = ["id"] });
            await h.Engine.RetireCloudOnlyAsync(default);
            foreach (var side in new[] { SyncSide.Remote, SyncSide.Local })
                (await h.Store.GetRecordAsync(h.Pair.Id, side, "before.txt")).Should().BeNull();
            await Invoke(h.Engine, "HandleRemoteChangeAsync", file, file.Name, h.Pair, CancellationToken.None);
            Directory.EnumerateFiles(root.Path).Should().BeEmpty();
            var replacement = new DriveFile { Id = "other", Name = "before.txt", MimeType = "text/plain", Size = 0 };
            await Invoke(h.Engine, "HandleRemoteChangeAsync", replacement, replacement.Name, h.Pair, CancellationToken.None);
            File.Exists(Path.Combine(root.Path, replacement.Name)).Should().BeTrue();
            (await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Remote, replacement.Name))!.DriveFileId.Should().Be("other");
            await h.Engine.DisposeAsync();
            return;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Engine.RestoreMissingAsync(review, default));
        h.Del.Verify(d => d.SubmitAsync(h.Pair, It.Is<IReadOnlyList<DeletionRecord>>(items =>
            items.Count == 1 && items[0].RelativePath == "after.txt" && items[0].DriveFileId == "id"),
            It.IsAny<CancellationToken>()), Times.Once);
        h.Del.Verify(d => d.ResolveAsync(h.Pair.Id, It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(review.Id)),
            false, It.IsAny<CancellationToken>()), Times.Once);
        Directory.EnumerateFiles(root.Path).Should().BeEmpty();
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task StopDuringRestore_CancelsAndJoinsBeforeReplacement()
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var item = new DeletionRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "file.txt", DriveFileId = "id", TriggerReason = "DeletedLocally" };
        foreach (var side in new[] { SyncSide.Remote, SyncSide.Local })
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                RelativePath = item.RelativePath, DriveFileId = "id" });
        var atCommit = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>()))
            .Returns(async (string id, CancellationToken token) =>
            {
                if (++reads == 2)
                {
                    atCommit.SetResult(token);
                    await release.Task.WaitAsync(timeout.Token); // emulate a late response ignoring cancellation
                }
                return new DriveFile { Id = id, Name = "file.txt", MimeType = "text/plain", HeadRevisionId = "one" };
            });
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(item.RelativePath);
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) => stream.WriteByte(42))
            .Returns(Task.CompletedTask);
        var restore = h.Engine.RestoreMissingAsync(item, timeout.Token);
        var token = await atCommit.Task.WaitAsync(timeout.Token);
        var stop = h.Engine.DisposeAsync().AsTask();
        try
        {
            // CancelAsync dispatches linked token callbacks asynchronously.
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => cancelled.TrySetResult());
            await Task.WhenAny(stop, cancelled.Task).WaitAsync(timeout.Token);
            stop.IsCompleted.Should().BeFalse();
            token.IsCancellationRequested.Should().BeTrue();
        }
        finally { release.SetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore);
        await stop.WaitAsync(timeout.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Engine.RestoreMissingAsync(item, default));
        File.Exists(Path.Combine(root.Path, item.RelativePath)).Should().BeFalse();
        (await h.Store.PendingPublicationsAsync(h.Pair.Id, default)).Should().BeEmpty();
        h.Del.Invocations.Should().NotContain(i => i.Method.Name == "ResolveAsync");
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("revision")]
    [InlineData("trash")]
    public async Task Restore_RechecksDriveBeforePublishing(string change)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        const string before = "old/file.txt";
        var item = new DeletionRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = before, DriveFileId = "id", TriggerReason = "DeletedLocally" };
        foreach (var side in new[] { SyncSide.Remote, SyncSide.Local })
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                RelativePath = before, DriveFileId = "id" });
        var sent = false;
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            new DriveFile { Id = "id", Name = "file.txt", MimeType = "text/plain",
                Trashed = sent && change == "trash", HeadRevisionId = sent && change == "revision" ? "two" : "one" });
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => sent && change == "parent" ? "new/file.txt" : before);
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) =>
            {
                stream.WriteByte(42);
                sent = true;
            }).Returns(Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Engine.RestoreMissingAsync(item, default));
        sent.Should().BeTrue();
        File.Exists(Path.Combine(root.Path, before)).Should().BeFalse();
        File.Exists(Path.Combine(root.Path, "new/file.txt")).Should().BeFalse();
        (await h.Store.PendingPublicationsAsync(h.Pair.Id, default)).Should().BeEmpty();
        if (change == "parent")
            h.Del.Verify(d => d.SubmitAsync(h.Pair, It.Is<IReadOnlyList<DeletionRecord>>(rows =>
                rows.Single().RelativePath == "new/file.txt"), It.IsAny<CancellationToken>()), Times.Once);
        else h.Del.VerifyNoOtherCalls();
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task KeepBeforeDriveRename_ExcludesTheSameIdOnLaterChanges()
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var held = new DeletionRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "before.txt", DriveFileId = "id" };
        h.Engine.ApplyCloudExclusions(new SyncPair { Id = h.Pair.Id,
            CloudOnlyPaths = SyncEngine.KeepPaths([held]).ToArray(), CloudOnlyDriveIds = ["id"] });
        new GlobFilter().IsIncluded("before.txt", h.Pair).Should().BeTrue();
        foreach (var name in new[] { "after.txt", "again.txt" })
        {
            var file = new DriveFile { Id = "id", Name = name, MimeType = "text/plain" };
            await Invoke(h.Engine, "HandleRemoteChangeAsync", file, name, h.Pair, CancellationToken.None);
            File.Exists(Path.Combine(root.Path, name)).Should().BeFalse();
        }
        h.Drive.VerifyNoOtherCalls();
        await h.Engine.DisposeAsync();
    }

    private sealed class RetryFactory(HttpMessageHandler handler) : Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(Google.Apis.Http.CreateHttpClientArgs args) => handler;
    }

    private sealed class RetryHandler : HttpMessageHandler
    {
        public int Sends { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    { Content = new StringContent("""{"files":[]}""", System.Text.Encoding.UTF8, "application/json") });
            Sends++;
            return Task.FromResult(Sends == 1
                ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    { Content = new StringContent("""{"id":"made","name":"folder"}""", System.Text.Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DriveWriteGuard_ChecksSdkRetries(bool heldAfterFirstSend)
    {
        var handler = new RetryHandler();
        using var drive = new GoogleDriveService(NullLogger<GoogleDriveService>.Instance,
            new Google.Apis.Drive.v3.DriveService(new Google.Apis.Services.BaseClientService.Initializer
                { ApplicationName = "SyncIt.Tests", HttpClientFactory = new RetryFactory(handler) }), null, null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await DriveWriteGuard.RunAsync(() => heldAfterFirstSend && handler.Sends > 0,
            () => drive.EnsureFolderPathAsync("root-id", "folder", timeout.Token));
        result.Should().Be(heldAfterFirstSend ? null : "made");
        handler.Sends.Should().Be(heldAfterFirstSend ? 1 : 2);
    }

    [Fact]
    public async Task DriveWriteGuard_RespectsPairHoldAfterLookupWithoutAffectingAnotherPair()
    {
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = false;
        var writes = 0;
        async Task<string> Write()
        {
            await lookup.Task;
            DriveWriteGuard.Check();
            Interlocked.Increment(ref writes);
            return "sent";
        }
        var waiting = DriveWriteGuard.RunAsync(() => held, Write);
        var other = DriveWriteGuard.RunAsync(() => false, Write);
        held = true;
        lookup.SetResult();
        (await waiting).Should().BeNull();
        (await other).Should().Be("sent");
        writes.Should().Be(1);
        held = false;
        (await DriveWriteGuard.RunAsync(() => held, Write)).Should().Be("sent");
        writes.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeptName_ReportsBlockedUploadAndRetriesWhenDriveReleasesName(bool duringLookup)
    {
        using var root = new TempDirectory();
        var activity = new Mock<IActivityLog>();
        var h = await Engine(root.Path, p => p.CloudOnlyDriveIds = ["kept"], activity: activity.Object);
        var path = Path.Combine(root.Path, "new.txt");
        File.WriteAllText(path, "unrelated");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        var kept = new DriveFile { Id = "kept", Name = "new.txt", MimeType = "text/plain" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Drive.SetupSequence(d => d.FindFileAsync(h.Pair.RemoteFolderId, "new.txt", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                started.SetResult();
                await release.Task;
                return kept;
            }).ReturnsAsync((DriveFile?)null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var ev = new ChangeEvent { SyncPairId = h.Pair.Id, RelativePath = "new.txt", Kind = ChangeKind.Created };
        await h.Store.SavePageTokenAsync(h.Pair.Id, "before");
        var moved = new DriveFile { Id = "kept", Name = "archive.txt", MimeType = "text/plain" };
        h.Drive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Change>)new[] { new Change { File = moved, FileId = "kept" } }, "after"));
        var upload = Invoke(h.Engine, "HandleLocalChangeAsync", ev, h.Pair, ct);
        await started.Task.WaitAsync(ct);
        if (duringLookup) await h.Engine.TriggerSyncAsync(ct);
        release.SetResult();
        await upload;
        activity.Verify(a => a.RecordAsync(It.Is<ActivityRecord>(r => r.Type == ActivityType.Error &&
            r.RelativePath == "new.txt" && r.Details!.Contains("cloud-only")), It.IsAny<CancellationToken>()), Times.Once);
        h.Drive.Invocations.Should().NotContain(i => i.Method.Name == "UploadFileAsync" || i.Method.Name == "UpdateFileAsync");

        h.Drive.Setup(d => d.UploadFileAsync(path, "new.txt", h.Pair.RemoteFolderId, It.IsAny<string>(),
            It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DriveFile { Id = "fresh", Name = "new.txt", MimeType = "text/plain" });
        if (!duringLookup) await h.Engine.TriggerSyncAsync(ct);
        var queue = (IChangeQueue)typeof(SyncEngine).GetField("_changeQueue", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(h.Engine)!;
        await foreach (var retry in queue.ReadAllAsync(ct))
        {
            await Invoke(h.Engine, "HandleLocalChangeAsync", retry, h.Pair, ct);
            break;
        }
        (await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Remote, "new.txt"))!.DriveFileId.Should().Be("fresh");
        h.Pair.KeepsDriveItem("kept").Should().BeTrue();
        File.ReadAllText(path).Should().Be("unrelated");
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task QueuedUpdate_DoesNotWriteDuringReviewAndReplaysOnce()
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var path = Path.Combine(root.Path, "existing.txt");
        File.WriteAllText(path, "edited");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "existing.txt", DriveFileId = "id" });
        h.Drive.Setup(d => d.UpdateFileAsync("id", path, It.IsAny<string>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DriveFile { Id = "id", Name = "existing.txt", MimeType = "text/plain" });
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var slots = (SemaphoreSlim)typeof(SyncEngine).GetField("_transferSlim", flags)!.GetValue(h.Engine)!;
        var queue = (IChangeQueue)typeof(SyncEngine).GetField("_changeQueue", flags)!.GetValue(h.Engine)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        for (int i = 0; i < 3; i++) await slots.WaitAsync(ct);
        var ev = new ChangeEvent { SyncPairId = h.Pair.Id, RelativePath = "existing.txt", Kind = ChangeKind.Modified };
        var work = Invoke(h.Engine, "HandleLocalChangeAsync", ev, h.Pair, ct);
        await Task.Delay(100, ct);
        work.IsCompleted.Should().BeFalse();
        h.Del.SetupGet(d => d.FrozenCount).Returns(1);
        slots.Release(3);
        await work;
        h.Drive.VerifyNoOtherCalls();
        h.Del.SetupGet(d => d.FrozenCount).Returns(0);
        await foreach (var retry in queue.ReadAllAsync(ct))
        {
            await Invoke(h.Engine, "HandleLocalChangeAsync", retry, h.Pair, ct);
            break;
        }
        h.Drive.Verify(d => d.UpdateFileAsync("id", path, It.IsAny<string>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()), Times.Once);
        (queue.PendingCount + queue.ReadyCount).Should().Be(0);
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseDuringPoll_ReplaysPageWithoutCreatingFoldersOrAdvancingTrash(bool duringPathLookup)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        await using var engine = h.Engine;
        await h.Store.SavePageTokenAsync(h.Pair.Id, "before");
        var folder = new DriveFile { Id = "dir", Name = "incoming", MimeType = "application/vnd.google-apps.folder" };
        var changes = new[] { new Change { FileId = "dir", File = folder },
            new Change { FileId = "removed", File = new DriveFile { Id = "removed", Trashed = true } } };
        var hold = true;
        h.Drive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>()))
            .Callback(() => { if (hold && !duringPathLookup) engine.Pause(); })
            .ReturnsAsync(((IReadOnlyList<Change>)changes, "after"));
        h.Drive.Setup(d => d.GetRelativePathAsync("dir", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .Callback(() => { if (hold && duringPathLookup) engine.Pause(); })
            .ReturnsAsync(folder.Name);

        await engine.TriggerSyncAsync(default);
        var path = Path.Combine(root.Path, folder.Name);
        Directory.Exists(path).Should().BeFalse();
        (await h.Store.GetPageTokenAsync(h.Pair.Id)).Should().Be("before");
        h.Del.Invocations.Should().NotContain(i => i.Method.Name == "SubmitAsync" || i.Method.Name == "ExecuteApprovedAsync");

        hold = false;
        engine.Resume();
        await engine.TriggerSyncAsync(default);
        Directory.Exists(path).Should().BeTrue();
        (await h.Store.GetPageTokenAsync(h.Pair.Id)).Should().Be("after");
        h.Del.Verify(d => d.ExecuteApprovedAsync(h.Pair, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LastDownloadPausedForReview_RetriesSamePageOnResume()
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var file = new DriveFile { Id = "id", Name = "new.txt", MimeType = "text/plain", HeadRevisionId = "new" };
        await h.Store.SavePageTokenAsync(h.Pair.Id, "before");
        h.Drive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Change>)new[] { new Change { File = file, FileId = "id" } }, "after"));
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(file.Name);
        var paused = false;
        var attempts = 0;
        h.Del.SetupGet(d => d.FrozenCount).Returns(() => paused ? 1 : 0);
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) =>
            {
                paused = ++attempts == 1;
                stream.Write("new"u8);
            }).Returns(Task.CompletedTask);
        await h.Engine.TriggerSyncAsync(default);
        var path = Path.Combine(root.Path, file.Name);
        File.Exists(path).Should().BeFalse();
        (await h.Store.GetPageTokenAsync(h.Pair.Id)).Should().Be("before");
        paused = false;
        await h.Engine.TriggerSyncAsync(default);
        (await h.Store.GetPageTokenAsync(h.Pair.Id)).Should().Be("after");
        File.ReadAllText(path).Should().Be("new");
        attempts.Should().Be(2);
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task ExpiredDriveCursor_MissingReviewPrecedesTransfersAndRetainsCheckpoint()
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        await h.Store.SavePageTokenAsync(h.Pair.Id, "before");
        File.WriteAllText(Path.Combine(root.Path, "unrelated.txt"), "pending upload");
        foreach (var side in new[] { SyncSide.Remote, SyncSide.Local })
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                RelativePath = "missing.txt", DriveFileId = "id" });
        var frozen = 0;
        h.Del.SetupGet(d => d.FrozenCount).Returns(() => frozen);
        h.Del.Setup(d => d.SubmitAsync(h.Pair, It.IsAny<IReadOnlyList<DeletionRecord>>(), It.IsAny<CancellationToken>()))
            .Callback<SyncPair, IReadOnlyList<DeletionRecord>, CancellationToken>((_, items, _) => frozen = items.Count)
            .ReturnsAsync(true);
        h.Drive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Google.GoogleApiException("drive", "Page token expired") { HttpStatusCode = System.Net.HttpStatusCode.Gone });
        h.Drive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("fresh");
        await h.Engine.TriggerSyncAsync(default);
        frozen.Should().Be(1);
        h.Drive.Invocations.Select(x => x.Method.Name).Should().Equal("ListChangesAsync", "GetStartPageTokenAsync");
        (await h.Store.GetPageTokenAsync(h.Pair.Id)).Should().Be("before");
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task OverlappingSyncNow_WaitsForPriorCheckpointAndHonorsCancellation()
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        await h.Store.SavePageTokenAsync(h.Pair.Id, "before");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Drive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>())).Returns(async () =>
        {
            entered.TrySetResult();
            await release.Task;
            return ((IReadOnlyList<Change>)Array.Empty<Change>(), "middle");
        });
        h.Drive.Setup(d => d.ListChangesAsync("middle", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Change>)Array.Empty<Change>(), "last"));
        var first = h.Engine.TriggerSyncAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            using var cancel = new CancellationTokenSource();
            var waiter = h.Engine.TriggerSyncAsync(cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(first, h.Engine.TriggerSyncAsync(default));
        h.Drive.Verify(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>()), Times.Once);
        (await h.Store.GetPageTokenAsync(h.Pair.Id)).Should().Be("last");
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearedCollision_RetriesRemoteOnlyWhenLocalMatchesBaseline(bool revertedConflict)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        const string name = "retry.txt";
        var path = Path.Combine(root.Path, name);
        await File.WriteAllTextAsync(path, "old");
        var hash = await HashHelper.ComputeMd5Async(path);
        await h.Store.SavePageTokenAsync(h.Pair.Id, "before");
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, RelativePath = name, Side = SyncSide.Local,
            ContentHash = hash, SizeBytes = 3, ModifiedUtc = File.GetLastWriteTimeUtc(path), LocalIdentity = VerifiedFileMove.ReadIdentity(path) });
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, RelativePath = name, Side = SyncSide.Remote,
            ContentHash = hash, DriveFileId = "id", DriveRevisionId = "one" });
        var file = new DriveFile { Id = "id", Name = name, MimeType = "text/plain", HeadRevisionId = "two",
            Md5Checksum = HashHelper.ComputeMd5(new MemoryStream("new"u8.ToArray())) };
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(name);
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(file);
        h.Drive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Change>)new[] { new Change { File = file, FileId = "id" } }, "after"));
        h.Drive.Setup(d => d.ListChangesAsync("after", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<Change>)Array.Empty<Change>(), "after"));
        var downloads = 0;
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) =>
            {
                if (++downloads == 1) File.WriteAllText(path + ":notes", "keep");
                stream.Write("new"u8);
            }).Returns(Task.CompletedTask);
        await h.Engine.TriggerSyncAsync(CancellationToken.None);
        (await h.Store.GetPageTokenAsync(h.Pair.Id)).Should().Be("after");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle();
        await h.Engine.TriggerSyncAsync(CancellationToken.None);
        File.ReadAllText(path + ":notes").Should().Be("keep");
        downloads.Should().Be(1);
        File.Delete(path + ":notes");
        if (revertedConflict)
        {
            h.Pair.ConflictPolicy.Resolution = ConflictResolution.KeepBoth;
            await h.Store.DeferDownloadAsync(h.Pair.Id, new("id", name, "free-copy.txt"), default);
        }
        await h.Engine.TriggerSyncAsync(CancellationToken.None);
        File.ReadAllText(path).Should().Be("new");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().BeEmpty();
        await h.Engine.TriggerSyncAsync(CancellationToken.None);
        downloads.Should().Be(2);
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData("original.txt")]
    [InlineData("Original.txt")]
    public async Task ReplacedFile_RetriesAfterTrackedOriginalReturns(string liveName)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        const string name = "original.txt";
        var path = Path.Combine(root.Path, name);
        await File.WriteAllTextAsync(path, "old");
        var hash = await HashHelper.ComputeMd5Async(path);
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, RelativePath = name, Side = SyncSide.Local,
            ContentHash = hash, SizeBytes = 3, ModifiedUtc = File.GetLastWriteTimeUtc(path), LocalIdentity = VerifiedFileMove.ReadIdentity(path) });
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, RelativePath = name, Side = SyncSide.Remote,
            ContentHash = hash, DriveFileId = "id", DriveRevisionId = "one" });
        var file = new DriveFile { Id = "id", Name = liveName, MimeType = "text/plain", HeadRevisionId = "two",
            Md5Checksum = HashHelper.ComputeMd5(new MemoryStream("new"u8.ToArray())) };
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(liveName);
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(file);
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) => stream.Write("new"u8))
            .Returns(Task.CompletedTask);
        File.Move(path, path + ".saved");
        File.WriteAllText(path, "draft");
        await Invoke(h.Engine, "HandleRemoteChangeAsync", file, liveName, h.Pair, CancellationToken.None);
        var pending = await h.Store.DeferredDownloadsAsync(h.Pair.Id, default);
        pending.Should().ContainSingle();
        File.ReadAllText(path).Should().Be("draft");
        File.Move(path, path + ".draft");
        File.Move(path + ".saved", path);
        await Invoke(h.Engine, "RetryDeferredAsync", h.Pair, pending, Array.Empty<Change>(), CancellationToken.None);
        Directory.GetFiles(root.Path).Select(Path.GetFileName).Should().Contain(liveName);
        File.ReadAllText(path).Should().Be("new");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().BeEmpty();
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoteRetry_PreservesLaterEditsAndContinuesPage(bool preferRemote)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path, p => p.ConflictPolicy.Resolution = ConflictResolution.PreferRemote);
        const string name = "blocked.txt";
        var path = Path.Combine(root.Path, name);
        File.WriteAllText(path, "draft");
        var hash = await HashHelper.ComputeMd5Async(path);
        var file = new DriveFile { Id = "id", Name = name, MimeType = "text/plain", HeadRevisionId = "two",
            Md5Checksum = HashHelper.ComputeMd5(new MemoryStream("new"u8.ToArray())) };
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(name);
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(file);
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) => stream.Write("new"u8))
            .Returns(Task.CompletedTask);
        if (preferRemote)
        {
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, RelativePath = name, Side = SyncSide.Local,
                ContentHash = "old", LocalIdentity = VerifiedFileMove.ReadIdentity(path) });
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, RelativePath = name, Side = SyncSide.Remote,
                DriveFileId = "id", DriveRevisionId = "one" });
            File.WriteAllText(path, "second edit");
            await Invoke(h.Engine, "DownloadRemoteFileAsync", file, name, h.Pair, CancellationToken.None, false,
                new FileRecord { ContentHash = hash, LocalIdentity = VerifiedFileMove.ReadIdentity(path) }, false, null);
        }
        else
        {
            await h.Store.SavePageTokenAsync(h.Pair.Id, "before");
            h.Drive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>()))
                .ReturnsAsync(((IReadOnlyList<Change>)new[] { new Change { File = file, FileId = "id" } }, "after"));
            await h.Engine.TriggerSyncAsync(default);
            (await h.Store.GetPageTokenAsync(h.Pair.Id)).Should().Be("after");
        }
        var pending = await h.Store.DeferredDownloadsAsync(h.Pair.Id, default);
        pending.Should().ContainSingle();
        await Invoke(h.Engine, "RetryDeferredAsync", h.Pair, pending, Array.Empty<Change>(), CancellationToken.None);
        File.ReadAllText(path).Should().Be(preferRemote ? "second edit" : "draft");
        if (preferRemote) File.WriteAllText(path, "draft");
        else File.Move(path, path + ".saved");
        await Invoke(h.Engine, "RetryDeferredAsync", h.Pair, pending, Array.Empty<Change>(), CancellationToken.None);
        File.ReadAllText(path).Should().Be("new");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().BeEmpty();
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedFirstDownload_FollowsLiveNameWithoutOverwritingDraft(bool occupied)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var target = Path.Combine(root.Path, "changed.txt");
        if (occupied) File.WriteAllText(target, "mine");
        var file = new DriveFile { Id = "id", Name = "changed.txt", MimeType = "text/plain", HeadRevisionId = "three",
            Md5Checksum = HashHelper.ComputeMd5(new MemoryStream("new"u8.ToArray())) };
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(file.Name);
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(file);
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) => stream.Write("new"u8))
            .Returns(Task.CompletedTask);
        await h.Store.DeferDownloadAsync(h.Pair.Id, new("id", "old.txt", NewDestination: true), default);
        await Invoke(h.Engine, "RetryDeferredAsync", h.Pair, await h.Store.DeferredDownloadsAsync(h.Pair.Id, default),
            Array.Empty<Change>(), CancellationToken.None);
        File.ReadAllText(target).Should().Be(occupied ? "mine" : "new");
        var pending = await h.Store.DeferredDownloadsAsync(h.Pair.Id, default);
        if (occupied) pending.Should().ContainSingle(x => x.NewDestination && x.Path == file.Name);
        else pending.Should().BeEmpty();
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedMissingTarget_ReleasesPublicationForReviewOrFirstDownload(bool tracked)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var remote = new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote, RelativePath = "missing.txt", DriveFileId = "id" };
        var local = new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local, RelativePath = "missing.txt", LocalIdentity = "staged" };
        if (tracked) await h.Store.UpsertRecordAsync(remote);
        await h.Store.StagePublicationAsync(new(remote, local), default);
        await Invoke(h.Engine, "RecoverPublicationsAsync", h.Pair, CancellationToken.None);
        (await h.Store.PendingPublicationsAsync(h.Pair.Id, default)).Should().BeEmpty();
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Count.Should().Be(tracked ? 0 : 1);
        h.Drive.VerifyNoOtherCalls();
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task InterruptedBeforePublication_RechecksOriginalWithoutAdoptingStagedBytes()
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var path = Path.Combine(root.Path, "test.txt");
        File.WriteAllText(path, "old");
        File.WriteAllText(path + ".temp", "updated");
        var remote = new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote, RelativePath = "test.txt",
            DriveFileId = "id", DriveRevisionId = "before", ContentHash = await HashHelper.ComputeMd5Async(path) };
        var local = new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local, RelativePath = "test.txt",
            LocalIdentity = VerifiedFileMove.ReadIdentity(path), ContentHash = remote.ContentHash };
        await h.Store.SaveTransferAsync(remote, local);
        remote.DriveRevisionId = "after";
        local.LocalIdentity = VerifiedFileMove.ReadIdentity(path + ".temp");
        local.ContentHash = await HashHelper.ComputeMd5Async(path + ".temp");
        await h.Store.StagePublicationAsync(new(remote, local), default);
        await Invoke(h.Engine, "RecoverPublicationsAsync", h.Pair, CancellationToken.None);
        (await h.Store.PendingPublicationsAsync(h.Pair.Id, default)).Should().BeEmpty();
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle();
        (await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Remote, "test.txt"))!.DriveRevisionId.Should().Be("before");
        File.ReadAllText(path).Should().Be("old");
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task InterruptedPublication_RecoversBeforePollingAndProtectsAgainstStaleWatcherEvents()
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var path = Path.Combine(root.Path, "test.txt");
        File.WriteAllText(path, "published");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        var remote = new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote, RelativePath = "test.txt",
            DriveFileId = "id", DriveRevisionId = "r2", ContentHash = await HashHelper.ComputeMd5Async(path) };
        var local = new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local, RelativePath = "test.txt",
            LocalIdentity = VerifiedFileMove.ReadIdentity(path), ContentHash = remote.ContentHash };
        await h.Store.StagePublicationAsync(new(remote, local), default);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Invoke(h.Engine, "RecoverPublicationsAsync", h.Pair, CancellationToken.None);
            (await h.Store.PendingPublicationsAsync(h.Pair.Id, default)).Should().ContainSingle();
        }
        var ev = new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Modified, RelativePath = "test.txt" };
        await Invoke(h.Engine, "HandleLocalChangeAsync", ev, h.Pair, CancellationToken.None);
        await h.Engine.TriggerSyncAsync(default);
        (await h.Store.PendingPublicationsAsync(h.Pair.Id, default)).Should().BeEmpty();
        (await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Remote, "test.txt"))!.DriveRevisionId.Should().Be("r2");
        await h.Store.DeferDownloadAsync(h.Pair.Id, new("id", "test.txt"), default);
        await Invoke(h.Engine, "HandleLocalChangeAsync", ev, h.Pair, CancellationToken.None);
        h.Drive.Invocations.Should().NotContain(i => i.Method.Name == "UpdateFileAsync" || i.Method.Name == "UploadFileAsync");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle();
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task FailedLocalWrite_RollsBackRevisionAndKeepsRetry()
    {
        using var root = new TempDirectory();
        using var store = new FileStateStore(Path.Combine(root.Path, "test.db"), NullLogger<FileStateStore>.Instance);
        await store.InitializeAsync();
        var remote = new FileRecord { SyncPairId = "pair", Side = SyncSide.Remote, RelativePath = "x", DriveFileId = "id", DriveRevisionId = "one" };
        var local = new FileRecord { SyncPairId = "pair", Side = SyncSide.Local, RelativePath = "x" };
        await store.SaveTransferAsync(remote, local);
        await store.DeferDownloadAsync("pair", new("id", "x"), default);
        remote.DriveRevisionId = "two";
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(root.Path, "test.db")}");
        await db.OpenAsync();
        using var command = db.CreateCommand();
        command.CommandText = $"CREATE TRIGGER reject_local BEFORE INSERT ON file_records WHEN NEW.side={(int)SyncSide.Local} BEGIN SELECT RAISE(ABORT, 'local failure'); END";
        await command.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => store.SaveTransferAsync(remote, local));
        (await store.GetRecordAsync("pair", SyncSide.Remote, "x"))!.DriveRevisionId.Should().Be("one");
        (await store.DeferredDownloadsAsync("pair", default)).Should().ContainSingle();
        command.CommandText = "DROP TRIGGER reject_local";
        await command.ExecuteNonQueryAsync();
        await store.SaveTransferAsync(remote, local);
        (await store.DeferredDownloadsAsync("pair", default)).Should().BeEmpty();
    }

    [Fact]
    public async Task DeferredCopy_SurvivesStoreRestartButNotPairReset()
    {
        using var root = new TempDirectory();
        var path = Path.Combine(root.Path, "test.db");
        var item = new DeferredDownload("id", "doc.txt", ConflictHash: "draft");
        using (var original = new FileStateStore(path, NullLogger<FileStateStore>.Instance))
        {
            await original.InitializeAsync();
            await original.DeferDownloadAsync("pair", item, default);
        }
        using var reopened = new FileStateStore(path, NullLogger<FileStateStore>.Instance);
        await reopened.InitializeAsync();
        (await reopened.DeferredDownloadsAsync("pair", default)).Should().Equal(item);
        (await reopened.DeferredDownloadsAsync("other", default)).Should().BeEmpty();
        await reopened.SetInventoryPendingAsync("pair", true, default);
        (await reopened.InventoryPendingAsync("pair", default)).Should().BeTrue();
        await reopened.DeletePairAsync("pair");
        (await reopened.InventoryPendingAsync("pair", default)).Should().BeFalse();
        (await reopened.DeferredDownloadsAsync("pair", default)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevertedMove_StopsBlockingOriginalEvenWithSameRevision(bool inPage)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var file = new DriveFile { Id = "id", Name = "old.txt", HeadRevisionId = "one", MimeType = "text/plain" };
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = file.Name, DriveFileId = file.Id, DriveRevisionId = "one" });
        await h.Store.DeferDownloadAsync(h.Pair.Id, new("id", "new.txt", NewDestination: true), default);
        await h.Store.SavePageTokenAsync(h.Pair.Id, "before");
        File.WriteAllText(Path.Combine(root.Path, "new.txt"), "mine");
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(file.Name);
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(file);
        IReadOnlyList<Change> page = inPage ? [new Change { File = file, FileId = "id" }] : [];
        h.Drive.Setup(d => d.ListChangesAsync("before", It.IsAny<CancellationToken>())).ReturnsAsync((page, "after"));
        await h.Engine.TriggerSyncAsync(default);
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().BeEmpty();
        File.ReadAllText(Path.Combine(root.Path, "new.txt")).Should().Be("mine");
        await h.Store.DeferDownloadAsync(h.Pair.Id, new("id", "third.txt", NewDestination: true), default);
        await h.Store.ClearDestinationAsync(h.Pair.Id, "id", "new.txt", default);
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle(x => x.Path == "third.txt");
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateDraft_PreventsWatcherUploadAfterInventory(bool duringTransfer)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path, p => p.ConflictPolicy.Resolution = ConflictResolution.PreferLocal);
        var target = Path.Combine(root.Path, "new.txt");
        var file = new DriveFile { Id = "id", Name = "new.txt", MimeType = "text/plain" };
        if (!duringTransfer) File.WriteAllText(target, "late");
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) =>
            {
                File.WriteAllText(target, "late");
                stream.Write("new"u8);
            }).Returns(Task.CompletedTask);
        await Invoke(h.Engine, "DownloadNewRemoteItemAsync", file, file.Name, h.Pair, CancellationToken.None);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(-1));
        await Invoke(h.Engine, "HandleLocalChangeAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Created,
            RelativePath = file.Name }, h.Pair, CancellationToken.None);
        h.Drive.Invocations.Should().NotContain(x => x.Method.Name != "DownloadFileAsync");
        File.ReadAllText(target).Should().Be("late");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle(x => x.NewDestination);
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PrePollMove_HoldsIdentityBeforeComparisonOrUpload(bool scan, bool matching)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var target = Path.Combine(root.Path, "new.txt");
        File.WriteAllText(target, "independent");
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(-1));
        var file = new DriveFile { Id = "id", Name = "new.txt", MimeType = "text/plain",
            Md5Checksum = matching ? await HashHelper.ComputeMd5Async(target) : "other" };
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "old.txt", DriveFileId = file.Id, ContentHash = file.Md5Checksum });
        h.Drive.Setup(d => d.FindFileAsync(h.Pair.RemoteFolderId, file.Name, It.IsAny<CancellationToken>())).ReturnsAsync(file);
        if (scan)
            await Invoke(h.Engine, "HandleBothExistAsync", file.Name, target, file, h.Pair, CancellationToken.None);
        else
            await Invoke(h.Engine, "HandleLocalChangeAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Modified,
                RelativePath = file.Name }, h.Pair, CancellationToken.None);
        h.Drive.Invocations.Should().NotContain(x => x.Method.Name != "FindFileAsync");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle(x => x.NewDestination && x.Path == file.Name);
        (await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Remote, file.Name)).Should().BeNull();
        File.ReadAllText(target).Should().Be("independent");
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemoteIdentity_CannotClaimIndependentMatchingDestination(bool moved)
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        var target = Path.Combine(temp.Path, "new.txt");
        await File.WriteAllTextAsync(target, "identical");
        var hash = await HashHelper.ComputeMd5Async(target);
        var identity = VerifiedFileMove.ReadIdentity(target);
        if (moved)
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
                RelativePath = "old.txt", DriveFileId = "id", ContentHash = hash });
        var file = new DriveFile { Id = "id", Name = "new.txt", MimeType = "text/plain", Md5Checksum = hash };
        await Invoke(h.Engine, "HandleRemoteChangeAsync", file, "new.txt", h.Pair, CancellationToken.None);
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle(x => x.NewDestination);
        VerifiedFileMove.ReadIdentity(target).Should().Be(identity);
        foreach (var side in new[] { SyncSide.Local, SyncSide.Remote })
            (await h.Store.GetRecordAsync(h.Pair.Id, side, "new.txt")).Should().BeNull();
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData("new.txt")]
    [InlineData("Old.txt")]
    public async Task DriveRename_IdenticalReplacementStaysAtOriginalPath(string name)
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        var source = Path.Combine(temp.Path, "old.txt");
        await File.WriteAllTextAsync(source, "original");
        var hash = await HashHelper.ComputeMd5Async(source);
        var originalId = VerifiedFileMove.ReadIdentity(source);
        originalId.Should().NotBeNull();
        foreach (var side in new[] { SyncSide.Local, SyncSide.Remote })
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                RelativePath = "old.txt", DriveFileId = "id", LocalIdentity = side == SyncSide.Local ? originalId : null, ContentHash = hash });
        File.Move(source, source + ".saved");
        await File.WriteAllTextAsync(source, "original");
        var replacement = VerifiedFileMove.ReadIdentity(source);
        replacement.Should().NotBe(originalId);
        var file = new DriveFile { Id = "id", Name = name, MimeType = "text/plain", Md5Checksum = hash };
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) => stream.Write("original"u8))
            .Returns(Task.CompletedTask);
        await Invoke(h.Engine, "HandleRemoteChangeAsync", file, name, h.Pair, CancellationToken.None);
        Directory.GetFiles(temp.Path).Select(Path.GetFileName).Should().Contain("old.txt");
        VerifiedFileMove.ReadIdentity(source).Should().Be(replacement);
        if (name == "new.txt")
        {
            var synced = await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Local, name);
            synced!.LocalIdentity.Should().NotBeNull().And.NotBe(replacement);
            synced.LocalIdentity.Should().Be(VerifiedFileMove.ReadIdentity(Path.Combine(temp.Path, name)));
        }
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(false, true)]
    public async Task RemoteMove_RenamesUnchangedCopyOrReportsOccupiedDestination(bool occupied, bool interrupted = false)
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        var source = Path.Combine(temp.Path, "old.txt");
        var target = Path.Combine(temp.Path, "new.txt");
        await File.WriteAllTextAsync(source, "original");
        if (occupied) await File.WriteAllTextAsync(target, "mine");
        var hash = await HashHelper.ComputeMd5Async(source);
        foreach (var side in new[] { SyncSide.Local, SyncSide.Remote })
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                RelativePath = "old.txt", DriveFileId = "id", LocalIdentity = side == SyncSide.Local ? VerifiedFileMove.ReadIdentity(source) : null, ContentHash = hash });
        var file = new DriveFile { Id = "id", Name = "new.txt", MimeType = "text/plain", Md5Checksum = hash,
            ModifiedTimeDateTimeOffset = DateTime.UtcNow };
        if (interrupted) File.Move(source, target);
        Task Move() => Invoke(h.Engine, "HandleRemoteChangeAsync", file, "new.txt", h.Pair, CancellationToken.None);
        if (occupied)
        {
            await Move();
            (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle(x => x.NewDestination);
            File.WriteAllText(target, "new draft");
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(-1));
            await Invoke(h.Engine, "HandleLocalChangeAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Modified,
                RelativePath = "new.txt" }, h.Pair, CancellationToken.None);
            await Invoke(h.Engine, "HandleBothExistAsync", "new.txt", target, file, h.Pair, CancellationToken.None);
            await Invoke(h.Engine, "UploadLocalFileAsync", source, "old.txt", h.Pair, CancellationToken.None, "id", false, null);
            (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().ContainSingle(x => x.NewDestination);
            File.ReadAllText(target).Should().Be("new draft");
            File.ReadAllText(source).Should().Be("original");
        }
        else
        {
            await Move();
            File.ReadAllText(target).Should().Be("original");
            File.Exists(source).Should().BeFalse();
            (await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Remote, "new.txt"))!.DriveFileId.Should().Be("id");
        }
        h.Drive.VerifyNoOtherCalls();
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DriveMove_RefusesRedirectedDestinationBeforeWriting(bool hasSource)
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        Directory.CreateSymbolicLink(Path.Combine(temp.Path, "link"), outside.Path);
        var h = await Engine(temp.Path);
        var source = Path.Combine(temp.Path, "old.txt");
        await File.WriteAllTextAsync(source, "original");
        var hash = await HashHelper.ComputeMd5Async(source);
        if (hasSource)
            foreach (var side in new[] { SyncSide.Local, SyncSide.Remote })
                await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                    RelativePath = "old.txt", DriveFileId = "id", ContentHash = hash });
        var file = new DriveFile { Id = "id", Name = "new.txt", MimeType = "text/plain", Md5Checksum = hash };
        await Assert.ThrowsAsync<IOException>(() => Invoke(h.Engine, "HandleRemoteChangeAsync",
            file, "link/new-folder/new.txt", h.Pair, CancellationToken.None));
        File.ReadAllText(source).Should().Be("original");
        Directory.EnumerateFileSystemEntries(outside.Path).Should().BeEmpty();
        h.Drive.VerifyNoOtherCalls();
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task BackupOnly_RemoteChangeIsNotDownloaded()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path, p => p.Mode = SyncMode.BackupOnly);
        var file = new DriveFile { Id = "r1", Name = "new.txt", MimeType = "text/plain", Md5Checksum = "abc", Size = 3 };
        await Invoke(h.Engine, "HandleRemoteChangeAsync", file, "new.txt", h.Pair, CancellationToken.None);
        File.Exists(Path.Combine(temp.Path, "new.txt")).Should().BeFalse();
        h.Drive.Verify(d => d.DownloadFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<IProgress<long>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackupOnly_RemoteDeleteNeverDeletesLocal(bool confirmedTrash)
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path, p => p.Mode = SyncMode.BackupOnly);
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "keep.txt"), "x");
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote, RelativePath = "keep.txt", DriveFileId = "d1" });
        var batch = new List<DeletionRecord>();
        await Invoke(h.Engine, "HandleRemoteDeleteAsync", "d1", confirmedTrash, h.Pair, batch, CancellationToken.None);
        batch.Should().BeEmpty();
        File.Exists(Path.Combine(temp.Path, "keep.txt")).Should().BeTrue();
        h.Del.Verify(d => d.SubmitAsync(It.IsAny<SyncPair>(), It.IsAny<IReadOnlyList<DeletionRecord>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task BackupOnly_LocalDeleteKeepsDriveCopyByDefault()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path, p => p.Mode = SyncMode.BackupOnly);
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote, RelativePath = "gone.txt", DriveFileId = "d1" });
        await Invoke(h.Engine, "HandleLocalDeleteAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Deleted, RelativePath = "gone.txt" }, h.Pair, CancellationToken.None);
        h.Del.Verify(d => d.SubmitAsync(It.IsAny<SyncPair>(), It.IsAny<IReadOnlyList<DeletionRecord>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeletedLocalFolder_KeepsDriveFolderEvenWhenAllContentIsKnown()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        h.Drive.Setup(d => d.FindFolderAsync(h.Pair.RemoteFolderId, "SyncIt-Test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DriveFile { Id = "fold", Name = "SyncIt-Test", MimeType = "application/vnd.google-apps.folder" });
        h.Drive.Setup(d => d.ListFilesWithPathsAsync("fold", "", It.IsAny<CancellationToken>()))
            .Returns(() => Items((new DriveFile { Id = "s", MimeType = "application/vnd.google-apps.folder" }, "sub")));
        await Invoke(h.Engine, "HandleLocalDeleteAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Deleted, RelativePath = "SyncIt-Test" }, h.Pair, CancellationToken.None);
        h.Del.Verify(d => d.SubmitAsync(h.Pair, It.IsAny<IReadOnlyList<DeletionRecord>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, "r1")]
    [InlineData(true, "r1")]
    [InlineData(false, null)]
    public async Task Rename_DeferredUploadChecksForInterveningDriveEdit(bool undo, string? revision)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path, p => p.ConflictPolicy.Resolution = ConflictResolution.PreferRemote);
        var path = Path.Combine(root.Path, "new.txt");
        File.WriteAllText(path, "same");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        var hash = await HashHelper.ComputeMd5Async(path);
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "old.txt", DriveFileId = "id", ContentHash = hash });
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local,
            RelativePath = "old.txt", LocalIdentity = VerifiedFileMove.ReadIdentity(path), ContentHash = hash });
        File.AppendAllText(path, " local edit");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        var paused = false;
        h.Del.SetupGet(d => d.FrozenCount).Returns(() => paused ? 1 : 0);
        h.Drive.Setup(d => d.MoveFileAsync("id", "new.txt", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .Callback(() => paused = true)
            .ReturnsAsync(new DriveFile { Id = "id", Name = "new.txt", Md5Checksum = hash, HeadRevisionId = revision });
        var rename = new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Renamed,
            RelativePath = "new.txt", OldRelativePath = "old.txt" };
        await Invoke(h.Engine, "HandleLocalChangeAsync", rename, h.Pair, CancellationToken.None);
        paused.Should().BeTrue();
        var saved = await h.Store.GetRecordAsync(h.Pair.Id, SyncSide.Local, "new.txt");
        saved.Should().NotBeNull();
        saved!.ContentHash.Should().Be(hash);
        if (undo)
        {
            File.WriteAllText(path, "same");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        }
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DriveFile { Id = "id", Name = "new.txt", MimeType = "text/plain",
                Md5Checksum = "22af645d1859cb5ca6da0c484f1f37ea", HeadRevisionId = "r2" });
        h.Drive.Setup(d => d.DownloadFileAsync("id", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, stream, _, _) => stream.Write("new"u8))
            .Returns(Task.CompletedTask);
        paused = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var queue = (IChangeQueue)typeof(SyncEngine).GetField("_changeQueue", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(h.Engine)!;
        await foreach (var retry in queue.ReadAllAsync(timeout.Token))
        {
            retry.Kind.Should().Be(ChangeKind.Modified);
            await Invoke(h.Engine, "HandleLocalChangeAsync", retry, h.Pair, timeout.Token);
            break;
        }
        File.ReadAllText(path).Should().Be(undo ? "same" : "new");
        if (!undo) h.Drive.Verify(d => d.GetFileAsync("id", It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        h.Drive.Invocations.Should().NotContain(i => i.Method.Name == "UpdateFileAsync");
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rename_HoldsOriginalAndNeverOverwritesNewDriveContent(bool remoteChanged)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var path = Path.Combine(root.Path, "new.txt");
        File.WriteAllText(path, "same");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        var hash = await HashHelper.ComputeMd5Async(path);
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "old.txt", DriveFileId = "id", ContentHash = hash });
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local,
            RelativePath = "old.txt", LocalIdentity = VerifiedFileMove.ReadIdentity(path), ContentHash = hash });
        h.Drive.Setup(d => d.MoveFileAsync("id", "new.txt", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Task.Yield();
                Assert.Throws<IOException>(() => File.Move(path, path + ".saved"));
                return new DriveFile { Id = "id", Name = "new.txt", Md5Checksum = remoteChanged ? "changed" : hash };
            });
        await Invoke(h.Engine, "HandleLocalChangeAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Renamed,
            RelativePath = "new.txt", OldRelativePath = "old.txt" }, h.Pair, CancellationToken.None);
        h.Drive.Invocations.Select(x => x.Method.Name).Should().Equal("MoveFileAsync");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Count.Should().Be(remoteChanged ? 1 : 0);
        File.Move(path, path + ".saved");
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("legacy")]
    [InlineData("different")]
    public async Task UnverifiedRename_LeavesDriveUntouched(string? identity)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path);
        var path = Path.Combine(root.Path, "new.txt");
        File.WriteAllText(path, "same");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "old.txt", DriveFileId = "id" });
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local,
            RelativePath = "old.txt", LocalIdentity = identity, ContentHash = await HashHelper.ComputeMd5Async(path) });
        await Invoke(h.Engine, "HandleLocalChangeAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Renamed,
            RelativePath = "new.txt", OldRelativePath = "old.txt" }, h.Pair, CancellationToken.None);
        h.Drive.Invocations.Should().BeEmpty();
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData("Notes", false)]
    [InlineData("notes", false)]
    [InlineData("Notes", true)]
    [InlineData("notes", true)]
    public async Task TrackedExport_RetriesAfterOriginalBytesReturn(string liveName, bool rescan)
    {
        using var root = new TempDirectory();
        var h = await Engine(root.Path, p => p.ExportGoogleDocs = true);
        const string name = "Notes.docx";
        var path = Path.Combine(root.Path, name);
        File.WriteAllText(path, "old");
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, RelativePath = name, Side = SyncSide.Local,
            DriveFileId = "id", ContentHash = await HashHelper.ComputeMd5Async(path), LocalIdentity = VerifiedFileMove.ReadIdentity(path) });
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, RelativePath = name, Side = SyncSide.Remote,
            DriveFileId = "id", DriveRevisionId = "one" });
        var file = new DriveFile { Id = "id", Name = liveName, MimeType = "application/vnd.google-apps.document", HeadRevisionId = "two" };
        h.Drive.Setup(d => d.GetRelativePathAsync("id", h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(liveName);
        h.Drive.Setup(d => d.GetFileAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(file);
        h.Drive.Setup(d => d.ExportGoogleDocAsync("id", It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, Stream, CancellationToken>((_, _, stream, _) => stream.Write("new"u8))
            .Returns(Task.CompletedTask);
        File.WriteAllText(path, "draft");
        if (rescan)
            await Invoke(h.Engine, "HandleBothExistAsync", liveName + ".docx", path, file, h.Pair, CancellationToken.None);
        else
            await Invoke(h.Engine, "HandleRemoteChangeAsync", file, liveName + ".docx", h.Pair, CancellationToken.None);
        var pending = await h.Store.DeferredDownloadsAsync(h.Pair.Id, default);
        pending.Should().ContainSingle();
        File.ReadAllText(path).Should().Be("draft");
        File.WriteAllText(path, "old");
        await Invoke(h.Engine, "RetryDeferredAsync", h.Pair, pending, Array.Empty<Change>(), CancellationToken.None);
        Directory.GetFiles(root.Path).Select(Path.GetFileName).Should().Contain(liveName + ".docx");
        File.ReadAllText(path).Should().Be("new");
        (await h.Store.DeferredDownloadsAsync(h.Pair.Id, default)).Should().BeEmpty();
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task RenamingOutOfExclusion_NeverMovesCloudSource()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path, p => p.CloudOnlyPaths = ["private"], new GlobFilter());
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "private/file.txt", DriveFileId = "cloud" });
        var target = Path.Combine(temp.Path, "file.txt");
        h.Drive.Setup(d => d.UploadFileAsync(target, "file.txt", It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DriveFile { Id = "new" });
        await File.WriteAllTextAsync(target, "new");
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(-1));
        await Invoke(h.Engine, "HandleLocalChangeAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Renamed,
            RelativePath = "file.txt", OldRelativePath = "private/file.txt" }, h.Pair, CancellationToken.None);
        h.Drive.Invocations.Should().NotContain(i => i.Method.Name == "MoveFileAsync" || i.Method.Name == "TrashFileAsync");
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectoryOnlyDelete_ReviewsTrackedIncludedChildrenInOneBatch(bool trackedParent)
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path, p => p.CloudOnlyPaths = ["gone/private"], new GlobFilter());
        if (trackedParent)
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
                RelativePath = "gone", DriveFileId = "parent", MimeType = "application/vnd.google-apps.folder" });
        foreach (var name in new[] { "gone/first", "gone/sub/second", "gone/private/third", "gone-other/file", "gone/cloud" })
            foreach (var side in new[] { SyncSide.Local, SyncSide.Remote })
                if (side == SyncSide.Remote || name != "gone/cloud")
                    await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                        RelativePath = name, DriveFileId = name, MimeType = "text/plain" });
        await Invoke(h.Engine, "HandleLocalDeleteAsync", new ChangeEvent { SyncPairId = h.Pair.Id,
            Kind = ChangeKind.Deleted, RelativePath = "gone" }, h.Pair, CancellationToken.None);
        h.Del.Verify(d => d.SubmitAsync(h.Pair, It.Is<IReadOnlyList<DeletionRecord>>(rows =>
            rows.Count == 2 && rows.All(r => r.Side == SyncSide.Remote) &&
            rows.Any(r => r.RelativePath == "gone/first") && rows.Any(r => r.RelativePath == "gone/sub/second")),
            It.IsAny<CancellationToken>()), Times.Once);
        h.Drive.VerifyNoOtherCalls();
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task ExistingFolderBaseline_KeepsDriveFolderOnLiveDelete()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Remote,
            RelativePath = "tracked", DriveFileId = "id", MimeType = "application/vnd.google-apps.folder" });
        await Invoke(h.Engine, "HandleLocalDeleteAsync", new ChangeEvent { SyncPairId = h.Pair.Id,
            Kind = ChangeKind.Deleted, RelativePath = "tracked" }, h.Pair, CancellationToken.None);
        h.Del.Verify(d => d.SubmitAsync(h.Pair, It.IsAny<IReadOnlyList<DeletionRecord>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EmptyRoot_OnlyExcludedHistoryDoesNotHaltStartup()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path, p => { p.SelectedSubfolders.Clear(); p.CloudOnlyPaths = ["cloud"]; });
        var journal = await TestHelpers.CreateInMemoryDeletionJournalAsync();
        var safety = new DeletionSafetyValidator(h.Config, h.Store, journal, NullLogger<DeletionSafetyValidator>.Instance);
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local,
            RelativePath = "cloud/missing.txt", DriveFileId = "id" });
        (await safety.CheckLocalFolderAsync(h.Pair)).EmptyRoot.Should().BeFalse();
        await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = SyncSide.Local,
            RelativePath = "wanted.txt", DriveFileId = "other" });
        (await safety.CheckLocalFolderAsync(h.Pair)).EmptyRoot.Should().BeTrue();
    }

    [Fact]
    public async Task EmptyRoot_ReviewsMissingItemsWithoutStartingSync()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        foreach (var side in new[] { SyncSide.Local, SyncSide.Remote })
            await h.Store.UpsertRecordAsync(new FileRecord { SyncPairId = h.Pair.Id, Side = side,
                RelativePath = "missing.txt", DriveFileId = "id", MimeType = "text/plain" });
        await h.Engine.StartAsync(h.Pair, CancellationToken.None);
        h.Engine.RecoveryOnly.Should().BeTrue();
        h.Engine.Resume();
        await h.Engine.TriggerSyncAsync(CancellationToken.None);
        h.Drive.VerifyNoOtherCalls();
        h.Del.Verify(d => d.SubmitAsync(h.Pair, It.Is<IReadOnlyList<DeletionRecord>>(rows =>
            rows.Single().TriggerReason == "MissingAtStartup"), It.IsAny<CancellationToken>()), Times.Once);
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentKeepsAndStaleSettings_PreserveBothDecisionsOnDisk()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "test.json");
        var settings = new SyncConfigFile(path);
        SyncConfig Fresh() => new() { SyncPairs = [new SyncPair { Id = "a" }, new SyncPair { Id = "b" }] };
        var current = Fresh();
        var stale = Fresh();
        settings.Save(current);
        await Task.WhenAll(current.SyncPairs.Select(pair => Task.Run(() =>
            settings.Keep(current, pair, [pair.Id + ".txt"], CancellationToken.None, [pair.Id + "-id"]))));
        settings.IsQuietSnapshot(current).Should().BeTrue();
        settings.Save(stale);
        settings.IsQuietSnapshot(stale).Should().BeFalse();
        settings.Update(c => c.PollIntervalSeconds = 57);
        settings.Load().PollIntervalSeconds.Should().Be(57);
        var options = new System.Text.Json.JsonSerializerOptions
            { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        var disk = System.Text.Json.JsonSerializer.Deserialize<SyncConfig>(File.ReadAllText(path), options)!;
        disk.SyncPairs[0].CloudOnlyPaths.Should().Equal("a.txt");
        disk.SyncPairs[1].CloudOnlyPaths.Should().Equal("b.txt");
        disk.SyncPairs[0].KeepsDriveItem("a-id").Should().BeTrue();
        disk.SyncPairs[1].KeepsDriveItem("b-id").Should().BeTrue();
        stale.SyncPairs[0].RemoteFolderId = "changed";
        settings.Save(stale);
        settings.Load().SyncPairs[0].CloudOnlyPaths.Should().BeEmpty();
        settings.Load().SyncPairs[0].CloudOnlyDriveIds.Should().BeEmpty();
        settings.Load().SyncPairs[1].KeepsDriveItem("b-id").Should().BeTrue();
        settings.Load().SyncPairs[1].CloudOnlyPaths.Should().Equal("b.txt");
        Assert.Throws<InvalidOperationException>(() =>
            settings.Keep(current, current.SyncPairs[0], ["wrong.txt"], CancellationToken.None));
        current.SyncPairs[0].CloudOnlyPaths.Should().Equal("a.txt");
    }

    [Fact]
    public async Task PartialReload_KeepDecisionReachesOriginalEnginePair()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        h.Engine.ApplyCloudExclusions(new SyncPair { Id = h.Pair.Id, CloudOnlyPaths = ["archive"] });
        new GlobFilter().IsIncluded("archive/file", h.Pair).Should().BeFalse();
        await h.Engine.DisposeAsync();
    }

    [Fact]
    public async Task DeletedLocalFolder_IsKeptOnDrive_WhenItHoldsFilesNeverSyncedHere()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        h.Drive.Setup(d => d.FindFolderAsync(h.Pair.RemoteFolderId, "Shared", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DriveFile { Id = "fold", Name = "Shared", MimeType = "application/vnd.google-apps.folder" });
        h.Drive.Setup(d => d.ListFilesWithPathsAsync("fold", "", It.IsAny<CancellationToken>()))
            .Returns(() => Items((new DriveFile { Id = "u", Name = "unknown.pdf", MimeType = "application/pdf" }, "unknown.pdf")));
        await Invoke(h.Engine, "HandleLocalDeleteAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Deleted, RelativePath = "Shared" }, h.Pair, CancellationToken.None);
        h.Del.Verify(d => d.SubmitAsync(It.IsAny<SyncPair>(), It.IsAny<IReadOnlyList<DeletionRecord>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeletedLocalFolder_ThatStillExists_IsIgnored()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "Here"));
        var h = await Engine(temp.Path);
        await Invoke(h.Engine, "HandleLocalDeleteAsync", new ChangeEvent { SyncPairId = h.Pair.Id, Kind = ChangeKind.Deleted, RelativePath = "Here" }, h.Pair, CancellationToken.None);
        h.Drive.Verify(d => d.FindFolderAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MissingLocalRoot_IsReportedOnce_AndRecoversWhenItReturns()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.Path, "pair");
        Directory.CreateDirectory(root);
        var h = await Engine(root);
        h.Engine.LocalRootRecheck = TimeSpan.FromMilliseconds(50);
        Directory.Delete(root);
        h.Engine.CheckLocalRoot();
        h.Engine.CheckLocalRoot(); // second call must not re-report
        h.Engine.LocalRootMissing.Should().BeTrue();
        h.Engine.GetStatus().LastError.Should().Be("Local folder missing");

        Directory.CreateDirectory(root);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (h.Engine.LocalRootMissing && DateTime.UtcNow < until) await Task.Delay(50);
        h.Engine.LocalRootMissing.Should().BeFalse();
        h.Engine.GetStatus().LastError.Should().BeNull();
        await h.Engine.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupFailure_RetriesFullValidationThenPollsOnceAwake(bool interruptedScan)
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        await using var engine = h.Engine;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var attempts = 0;
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Config.PollIntervalSeconds = 1;
        h.Drive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("t");
        h.Drive.Setup(d => d.GetFileAsync(h.Pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++attempts == 1 && !interruptedScan ? null : new DriveFile { Id = h.Pair.RemoteFolderId });
        h.Drive.Setup(d => d.ListFilesWithPathsAsync(h.Pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Returns(() => attempts == 1 ? throw new TaskCanceledException("request timeout") : Items());
        h.Drive.Setup(d => d.ListChangesAsync("t", It.IsAny<CancellationToken>()))
            .Callback(() => polled.TrySetResult())
            .ReturnsAsync(((IReadOnlyList<Change>)Array.Empty<Change>(), "t2"));

        await engine.StartAsync(h.Pair, ct);
        engine.GetStatus().State.Should().Be(SyncState.Error);
        engine.Pause();
        await engine.TriggerSyncAsync(ct);
        attempts.Should().Be(1);
        engine.Resume();
        if (interruptedScan) engine.WakeUp();
        else await engine.TriggerSyncAsync(ct);
        await polled.Task.WaitAsync(ct);
        attempts.Should().Be(2);
        (await h.Store.InventoryPendingAsync(h.Pair.Id, ct)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupPause_HoldsValidationAndInventoryUntilResume(bool duringScan)
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        await using var engine = h.Engine;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var path = Path.Combine(temp.Path, "incoming.txt");
        var item = new DriveFile { Id = "file", Name = "incoming.txt", MimeType = "text/plain",
            Md5Checksum = "22af645d1859cb5ca6da0c484f1f37ea", HeadRevisionId = "r1", Size = 3 };
        var paused = false;
        void PauseOnce()
        {
            if (paused) return;
            engine.Pause();
            paused = true;
        }
        h.Drive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("before");
        h.Drive.Setup(d => d.GetFileAsync(h.Pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .Callback(() => { if (!duringScan) PauseOnce(); })
            .ReturnsAsync(new DriveFile { Id = h.Pair.RemoteFolderId });
        h.Drive.Setup(d => d.ListFilesWithPathsAsync(h.Pair.RemoteFolderId, "", It.IsAny<CancellationToken>()))
            .Callback(() => { if (duringScan) PauseOnce(); }).Returns(() => Items((item, item.Name)));
        h.Drive.Setup(d => d.DownloadFileAsync("file", It.IsAny<Stream>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, IProgress<long>, CancellationToken>((_, output, _, _) => output.Write("new"u8))
            .Returns(Task.CompletedTask);

        await engine.StartAsync(h.Pair, ct);
        engine.GetStatus().State.Should().Be(SyncState.Paused);
        File.Exists(path).Should().BeFalse();
        h.Drive.Invocations.Should().NotContain(i => i.Method.Name == "DownloadFileAsync");
        if (duringScan) (await h.Store.InventoryPendingAsync(h.Pair.Id, ct)).Should().BeTrue();
        engine.Resume();
        while (!File.Exists(path) || await h.Store.InventoryPendingAsync(h.Pair.Id, ct))
            await Task.Delay(25, ct);
        File.ReadAllText(path).Should().Be("new");
        h.Drive.Invocations.Count(i => i.Method.Name == "DownloadFileAsync").Should().Be(1);
    }

    [Fact]
    public async Task Shutdown_CancelsStartupRetryBeforeWatcherAndPoll()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Drive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("t");
        h.Drive.Setup(d => d.GetFileAsync(h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        await h.Engine.StartAsync(h.Pair, timeout.Token);
        h.Drive.Setup(d => d.GetFileAsync(h.Pair.RemoteFolderId, It.IsAny<CancellationToken>()))
            .Returns(async (string id, CancellationToken ct) =>
            {
                retry.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new DriveFile { Id = id };
            });
        h.Engine.WakeUp();
        await retry.Task.WaitAsync(timeout.Token);
        await h.Engine.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        h.Drive.Verify(d => d.ListChangesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Drive.Verify(d => d.ListFilesWithPathsAsync(It.IsAny<string>(), "", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OutsideActiveHours_NoRemotePolling()
    {
        using var temp = new TempDirectory();
        var h = await Engine(temp.Path);
        h.Config.PollIntervalSeconds = 1;
        h.Config.ActiveHoursEnabled = true;
        h.Config.ActiveHoursStart = 8;
        h.Config.ActiveHoursEnd = 9;
        h.Engine.LocalNow = () => new DateTime(2026, 10, 25, 3, 0, 0);
        h.Del.Setup(d => d.RenotifyFrozenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        h.Drive.Setup(d => d.GetStartPageTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("t");
        h.Drive.Setup(d => d.GetFileAsync(h.Pair.RemoteFolderId, It.IsAny<CancellationToken>())).ReturnsAsync(new DriveFile { Id = h.Pair.RemoteFolderId });
        h.Drive.Setup(d => d.ListFilesWithPathsAsync(h.Pair.RemoteFolderId, "", It.IsAny<CancellationToken>())).Returns(() => Items());
        h.Drive.Setup(d => d.ListChangesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new List<Change>() as IReadOnlyList<Change>, "t2"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await h.Engine.StartAsync(h.Pair, cts.Token);
        await Task.Delay(2500);
        h.Drive.Verify(d => d.ListChangesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Engine.GetStatus().State.Should().Be(SyncState.Paused);

        h.Engine.LocalNow = () => new DateTime(2026, 10, 25, 8, 30, 0);
        h.Engine.WakeUp();
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until)
        {
            if (h.Drive.Invocations.Any(i => i.Method.Name == "ListChangesAsync")) break;
            await Task.Delay(50);
        }
        h.Drive.Verify(d => d.ListChangesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        await h.Engine.DisposeAsync();
    }

    private static async IAsyncEnumerable<(DriveFile File, string RelativePath)> Items(params (DriveFile, string)[] items)
    {
        foreach (var i in items) { yield return i; await Task.Yield(); }
    }
}
