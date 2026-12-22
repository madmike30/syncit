using Microsoft.Data.Sqlite;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;

namespace SyncIt.Core.Services;

/// <summary>
/// SQLite-backed baseline state store.
/// Uses raw ADO.NET (no EF Core) for minimal memory footprint.
/// All enumeration is streaming via IAsyncEnumerable.
/// </summary>
public sealed class FileStateStore : IFileStateStore
{
    private readonly string _connectionString;
    private readonly ILogger<FileStateStore> _logger;
    private volatile bool _pragmasSet;

    // Kept alive so named in-memory databases persist across connections.
    private readonly SqliteConnection? _keepAliveConnection;

    public FileStateStore(string dbPath, ILogger<FileStateStore> logger)
    {
        var expanded = PathHelper.Expand(dbPath);
        PathHelper.EnsureDirectory(Path.GetDirectoryName(expanded)!);
        _connectionString = $"Data Source={expanded};Cache=Shared;Mode=ReadWriteCreate";
        _logger = logger;
    }

    /// <summary>
    /// Creates an in-memory FileStateStore for testing.
    /// Uses a named in-memory database so multiple connections share the same data.
    /// The keepAlive connection prevents the database from being garbage-collected.
    /// </summary>
    internal FileStateStore(string name, SqliteConnection keepAlive, ILogger<FileStateStore> logger)
    {
        _keepAliveConnection = keepAlive;
        _connectionString = $"Data Source={name};Mode=Memory;Cache=Shared";
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS file_records (
                sync_pair_id   TEXT NOT NULL,
                side           INTEGER NOT NULL,
                relative_path  TEXT NOT NULL,
                drive_file_id  TEXT,
                drive_revision TEXT,
                size_bytes     INTEGER NOT NULL DEFAULT 0,
                modified_utc   TEXT NOT NULL,
                content_hash   TEXT,
                is_deleted     INTEGER NOT NULL DEFAULT 0,
                mime_type      TEXT,
                recorded_utc   TEXT NOT NULL,
                PRIMARY KEY (sync_pair_id, side, relative_path)
            ) STRICT;
            """, ct);

        // A pre-upgrade record cannot prove which Windows file was synchronized.
        await using (var columns = conn.CreateCommand())
        {
            columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('file_records') WHERE name='local_identity'";
            if (Convert.ToInt32(await columns.ExecuteScalarAsync(ct)) == 0)
                await ExecuteNonQueryAsync(conn, "ALTER TABLE file_records ADD COLUMN local_identity TEXT DEFAULT 'legacy'", ct);
        }

        await ExecuteNonQueryAsync(conn, """
            CREATE INDEX IF NOT EXISTS idx_records_pair_side
            ON file_records (sync_pair_id, side);
            """, ct);

        await ExecuteNonQueryAsync(conn, """
            CREATE INDEX IF NOT EXISTS idx_records_drive_file_id
            ON file_records (drive_file_id) WHERE drive_file_id IS NOT NULL;
            """, ct);

        await ExecuteNonQueryAsync(conn, """
            CREATE INDEX IF NOT EXISTS idx_records_active
            ON file_records (sync_pair_id, side) WHERE is_deleted = 0;
            """, ct);

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS pair_state (
                sync_pair_id             TEXT PRIMARY KEY,
                drive_page_token         TEXT,
                last_sync_utc            TEXT,
                pending_deletion_cycles  INTEGER NOT NULL DEFAULT 0
            ) STRICT;
            """, ct);

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS applied_scopes (pair TEXT PRIMARY KEY, scope TEXT NOT NULL) STRICT;
            CREATE TABLE IF NOT EXISTS pending_inventory (pair TEXT PRIMARY KEY) STRICT;
            CREATE TABLE IF NOT EXISTS pending_publications (
                pair TEXT NOT NULL, path TEXT NOT NULL, identity TEXT NOT NULL, payload TEXT NOT NULL,
                PRIMARY KEY (pair, path)
            ) STRICT;
            CREATE TABLE IF NOT EXISTS deferred_downloads (
                pair TEXT NOT NULL, drive_id TEXT NOT NULL, path TEXT NOT NULL, copy_path TEXT,
                new_destination INTEGER NOT NULL DEFAULT 0, conflict_hash TEXT,
                PRIMARY KEY (pair, drive_id)
            ) STRICT;
            """, ct);

        await using var deferredColumns = conn.CreateCommand();
        deferredColumns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('deferred_downloads') WHERE name='new_destination'";
        if (Convert.ToInt32(await deferredColumns.ExecuteScalarAsync(ct)) == 0)
            await ExecuteNonQueryAsync(conn, """
                ALTER TABLE deferred_downloads ADD COLUMN new_destination INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE deferred_downloads ADD COLUMN conflict_hash TEXT;
                """, ct);
        _logger.LogDebug("FileStateStore initialized.");
    }

    // -------------------------------------------------------------------------
    // Single-record operations
    // -------------------------------------------------------------------------

    public async Task<FileRecord?> GetRecordAsync(string syncPairId, SyncSide side, string relativePath)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText =
            "SELECT * FROM file_records WHERE sync_pair_id=@p AND side=@s AND relative_path=@r LIMIT 1";
        cmd.Parameters.AddWithValue("@p", syncPairId);
        cmd.Parameters.AddWithValue("@s", (int)side);
        cmd.Parameters.AddWithValue("@r", relativePath);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadRecord(reader) : null;
    }

    public async Task UpsertRecordAsync(FileRecord record)
    {
        await using var conn = await OpenAsync();
        await WriteRecordAsync(conn, null, record);
    }

    public async Task<bool> InventoryPendingAsync(string pairId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM pending_inventory WHERE pair=@p";
        cmd.Parameters.AddWithValue("@p", pairId);
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    public async Task SetInventoryPendingAsync(string pairId, bool pending, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = pending ? "INSERT OR IGNORE INTO pending_inventory(pair) VALUES(@p)"
            : "DELETE FROM pending_inventory WHERE pair=@p";
        cmd.Parameters.AddWithValue("@p", pairId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task StagePublicationAsync(PendingPublication item, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO pending_publications(pair,path,identity,payload) VALUES(@p,@path,@identity,@data)";
        cmd.Parameters.AddWithValue("@p", item.Local.SyncPairId);
        cmd.Parameters.AddWithValue("@path", item.Local.RelativePath);
        cmd.Parameters.AddWithValue("@identity", item.Local.LocalIdentity!);
        cmd.Parameters.AddWithValue("@data", JsonSerializer.Serialize(item));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<PendingPublication>> PendingPublicationsAsync(string pairId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM pending_publications WHERE pair=@p";
        cmd.Parameters.AddWithValue("@p", pairId);
        var pending = new List<PendingPublication>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            pending.Add(JsonSerializer.Deserialize<PendingPublication>(reader.GetString(0))!);
        return pending;
    }

    public async Task DiscardPublicationAsync(string pairId, string path, string identity)
    {
        await using var conn = await OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM pending_publications WHERE pair=@p AND path=@path AND identity=@identity";
        cmd.Parameters.AddWithValue("@p", pairId);
        cmd.Parameters.AddWithValue("@path", path);
        cmd.Parameters.AddWithValue("@identity", identity);
        await cmd.ExecuteNonQueryAsync();
    }

    // Only after the reviewed IDs are durable. Retire both baselines together
    // so a later file at the old name is evaluated independently.
    public async Task RetireCloudOnlyAsync(string pairId, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        await using var conn = await OpenAsync();
        using var tx = conn.BeginTransaction();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM file_records WHERE sync_pair_id=@pair AND relative_path IN
                (SELECT relative_path FROM file_records WHERE sync_pair_id=@pair
                 AND side=@remote AND drive_file_id=@id);
            DELETE FROM deferred_downloads WHERE pair=@pair AND drive_id=@id;
            """;
        cmd.Parameters.AddWithValue("@pair", pairId);
        cmd.Parameters.AddWithValue("@remote", (int)SyncSide.Remote);
        var id = cmd.Parameters.Add("@id", SqliteType.Text);
        foreach (var value in ids)
        {
            id.Value = value;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        tx.Commit();
    }

    // A single SQLite transaction preserves both sides and their identities
    // across a case-only change, including a restart after the Windows move.
    public async Task RenameCaseAsync(string pairId, string oldPath, string path, string driveId, CancellationToken ct)
    {
        await using var conn = await OpenAsync();
        using var tx = conn.BeginTransaction();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE file_records SET relative_path=@new
            WHERE sync_pair_id=@pair AND relative_path=@old AND side=@remote AND drive_file_id=@id AND is_deleted=0;
            """;
        cmd.Parameters.AddWithValue("@pair", pairId);
        cmd.Parameters.AddWithValue("@old", oldPath);
        cmd.Parameters.AddWithValue("@new", path);
        cmd.Parameters.AddWithValue("@remote", (int)SyncSide.Remote);
        cmd.Parameters.AddWithValue("@id", driveId);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new IOException("Drive identity changed during rename.");
        cmd.CommandText = """
            UPDATE file_records SET relative_path=@new WHERE sync_pair_id=@pair AND relative_path=@old AND side=@local;
            UPDATE deferred_downloads SET path=@new WHERE pair=@pair AND drive_id=@id AND path=@old;
            """;
        cmd.Parameters.AddWithValue("@local", (int)SyncSide.Local);
        await cmd.ExecuteNonQueryAsync(ct);
        tx.Commit();
    }

    // Follow a renamed Drive ID for review only. No Windows file has been
    // moved, so the old identity cannot authorize replacing the new path.
    public async Task<bool> RelocateMissingAsync(string pairId, string oldPath, string path, string driveId, CancellationToken ct)
    {
        await using var conn = await OpenAsync();
        using var tx = conn.BeginTransaction();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE OR IGNORE file_records SET relative_path=@new, local_identity=NULL
            WHERE sync_pair_id=@pair AND relative_path=@old AND is_deleted=0
              AND (side=@local OR (side=@remote AND drive_file_id=@id))
            """;
        cmd.Parameters.AddWithValue("@pair", pairId);
        cmd.Parameters.AddWithValue("@old", oldPath);
        cmd.Parameters.AddWithValue("@new", path);
        cmd.Parameters.AddWithValue("@local", (int)SyncSide.Local);
        cmd.Parameters.AddWithValue("@remote", (int)SyncSide.Remote);
        cmd.Parameters.AddWithValue("@id", driveId);
        if (await cmd.ExecuteNonQueryAsync(ct) != 2) return false;
        tx.Commit();
        return true;
    }

    public Task SaveTransferAsync(FileRecord remote, FileRecord local) =>
        CommitTransferAsync(remote, local, clearRetry: true);

    // Polling may have recorded a newer revision while the published file was locked.
    public Task RecoverTransferAsync(FileRecord remote, FileRecord local) =>
        CommitTransferAsync(remote, local, clearRetry: false);

    private async Task CommitTransferAsync(FileRecord remote, FileRecord local, bool clearRetry)
    {
        if (remote.Side != SyncSide.Remote || local.Side != SyncSide.Local ||
            remote.SyncPairId != local.SyncPairId || remote.RelativePath != local.RelativePath)
            throw new ArgumentException("Transfer records must describe the same item.");
        await using var conn = await OpenAsync();
        using var tx = conn.BeginTransaction();
        await WriteRecordAsync(conn, tx, remote);
        await WriteRecordAsync(conn, tx, local);
        if (remote.DriveFileId != null)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM deferred_downloads WHERE pair=@pair AND drive_id=@driveId AND @clear;
                DELETE FROM pending_publications WHERE pair=@pair AND path=@path AND identity=@identity;
                """;
            cmd.Parameters.AddWithValue("@clear", clearRetry);
            cmd.Parameters.AddWithValue("@path", local.RelativePath);
            cmd.Parameters.AddWithValue("@identity", (object?)local.LocalIdentity ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@pair", remote.SyncPairId);
            cmd.Parameters.AddWithValue("@driveId", remote.DriveFileId);
            await cmd.ExecuteNonQueryAsync();
        }
        tx.Commit();
    }

    private static async Task WriteRecordAsync(SqliteConnection conn, SqliteTransaction? tx, FileRecord record)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO file_records
                (sync_pair_id, side, relative_path, drive_file_id, drive_revision,
                 size_bytes, modified_utc, content_hash, is_deleted, mime_type, recorded_utc, local_identity)
            VALUES
                (@pair, @side, @path, @driveId, @rev, @size, @mtime, @hash, @deleted, @mime, @rec, @identity)
            ON CONFLICT(sync_pair_id, side, relative_path) DO UPDATE SET
                drive_file_id  = excluded.drive_file_id,
                drive_revision = excluded.drive_revision,
                local_identity = excluded.local_identity,
                size_bytes     = excluded.size_bytes,
                modified_utc   = excluded.modified_utc,
                content_hash   = excluded.content_hash,
                is_deleted     = excluded.is_deleted,
                mime_type      = excluded.mime_type,
                recorded_utc   = excluded.recorded_utc;
            """;
        AddRecordParams(cmd, record);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateMtimeAsync(string syncPairId, SyncSide side, string relativePath, DateTime newMtime)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE file_records SET modified_utc=@mtime, recorded_utc=@rec WHERE sync_pair_id=@p AND side=@s AND relative_path=@r";
        cmd.Parameters.AddWithValue("@mtime", newMtime.ToString("O"));
        cmd.Parameters.AddWithValue("@rec",   DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("@p",     syncPairId);
        cmd.Parameters.AddWithValue("@s",     (int)side);
        cmd.Parameters.AddWithValue("@r",     relativePath);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task MarkDeletedAsync(string syncPairId, SyncSide side, string relativePath)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE file_records SET is_deleted=1, recorded_utc=@rec WHERE sync_pair_id=@p AND side=@s AND relative_path=@r";
        cmd.Parameters.AddWithValue("@rec", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("@p",   syncPairId);
        cmd.Parameters.AddWithValue("@s",   (int)side);
        cmd.Parameters.AddWithValue("@r",   relativePath);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RemoveRecordAsync(string syncPairId, SyncSide side, string relativePath)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText =
            "DELETE FROM file_records WHERE sync_pair_id=@p AND side=@s AND relative_path=@r";
        cmd.Parameters.AddWithValue("@p", syncPairId);
        cmd.Parameters.AddWithValue("@s", (int)side);
        cmd.Parameters.AddWithValue("@r", relativePath);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<FileRecord?> GetRecordByDriveFileIdAsync(string syncPairId, SyncSide side, string driveFileId)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText =
            "SELECT * FROM file_records WHERE sync_pair_id=@p AND side=@s AND drive_file_id=@d AND is_deleted=0 LIMIT 1";
        cmd.Parameters.AddWithValue("@p", syncPairId);
        cmd.Parameters.AddWithValue("@s", (int)side);
        cmd.Parameters.AddWithValue("@d", driveFileId);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadRecord(reader) : null;
    }

    // -------------------------------------------------------------------------
    // Streaming enumeration
    // -------------------------------------------------------------------------

    public async IAsyncEnumerable<FileRecord> StreamRecordsAsync(
        string syncPairId,
        SyncSide side,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText =
            "SELECT * FROM file_records WHERE sync_pair_id=@p AND side=@s AND is_deleted=0 ORDER BY relative_path";
        cmd.Parameters.AddWithValue("@p", syncPairId);
        cmd.Parameters.AddWithValue("@s", (int)side);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            yield return ReadRecord(reader);
    }

    public async Task<int> CountRecordsAsync(string syncPairId, SyncSide side)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM file_records WHERE sync_pair_id=@p AND side=@s AND is_deleted=0";
        cmd.Parameters.AddWithValue("@p", syncPairId);
        cmd.Parameters.AddWithValue("@s", (int)side);
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt32(result);
    }

    public Task DeletePairAsync(string syncPairId) => DeletePairsAsync([syncPairId], default);

    public async Task DeletePairsAsync(IReadOnlyList<string> pairIds, CancellationToken ct)
    {
        await using var conn = await OpenAsync();
        using var tx = conn.BeginTransaction();
        foreach (var id in pairIds)
            await ClearPairAsync(conn, tx, id, ct);
        tx.Commit();
    }

    private static async Task ClearPairAsync(SqliteConnection conn, SqliteTransaction tx, string id, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM file_records WHERE sync_pair_id=@p; DELETE FROM pair_state WHERE sync_pair_id=@p; DELETE FROM deferred_downloads WHERE pair=@p; DELETE FROM pending_publications WHERE pair=@p; DELETE FROM pending_inventory WHERE pair=@p; DELETE FROM applied_scopes WHERE pair=@p;";
        cmd.Parameters.AddWithValue("@p", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Seed unbound legacy state only. An ignored or disabled entry must never
    // invalidate another pair's history. Only an engine starting a pair can rebind it.
    public async Task SeedLegacyScopesAsync(IReadOnlyList<SyncPair> pairs, CancellationToken ct)
    {
        var candidates = SyncPairPlanner.EnabledUnique(pairs);
        foreach (var group in pairs.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
            if (group.Count() == 1 && !group.First().Enabled) candidates.Add(group.First());

        await using var conn = await OpenAsync();
        using var tx = conn.BeginTransaction();
        foreach (var pair in candidates)
        {
            if (string.IsNullOrWhiteSpace(pair.Id) || string.IsNullOrWhiteSpace(pair.LocalPath)) continue;
            string scope;
            try { scope = Safety.DeletionJournal.ScopeKey(pair); }
            catch (Exception ex) when (!pair.Enabled && ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _logger.LogWarning("Skipping invalid disabled folder during scope migration.");
                continue;
            }
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO applied_scopes(pair,scope) VALUES(@p,@scope)";
            cmd.Parameters.AddWithValue("@p", pair.Id);
            cmd.Parameters.AddWithValue("@scope", scope);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        tx.Commit();
    }

    public async Task BindPairAsync(SyncPair pair, CancellationToken ct)
    {
        var scope = Safety.DeletionJournal.ScopeKey(pair);
        await using var conn = await OpenAsync();
        using var tx = conn.BeginTransaction();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@p", pair.Id);
        cmd.CommandText = "SELECT scope FROM applied_scopes WHERE pair=@p";
        var previous = await cmd.ExecuteScalarAsync(ct) as string;
        if (previous != scope)
        {
            // 1.4.5 had no binding. Adopt its existing records once, without a destructive rescan.
            // Subsequent changes must clear the old IDs and cursor in the same commit as the binding.
            if (previous != null) await ClearPairAsync(conn, tx, pair.Id, ct);
            cmd.CommandText = "INSERT INTO applied_scopes(pair,scope) VALUES(@p,@scope)";
            cmd.Parameters.AddWithValue("@scope", scope);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        tx.Commit();
    }

    // -------------------------------------------------------------------------
    // Pair-level state
    // -------------------------------------------------------------------------

    public async Task DeferDownloadAsync(string pairId, DeferredDownload item, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO deferred_downloads(pair,drive_id,path,copy_path,new_destination,conflict_hash) VALUES(@p,@id,@path,@copy,@new,@hash)";
        cmd.Parameters.AddWithValue("@p", pairId);
        cmd.Parameters.AddWithValue("@id", item.DriveId);
        cmd.Parameters.AddWithValue("@path", item.Path);
        cmd.Parameters.AddWithValue("@new", item.NewDestination);
        cmd.Parameters.AddWithValue("@hash", (object?)item.ConflictHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@copy", (object?)item.CopyPath ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<DeferredDownload>> DeferredDownloadsAsync(string pairId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT drive_id,path,copy_path,new_destination,conflict_hash FROM deferred_downloads WHERE pair=@p";
        cmd.Parameters.AddWithValue("@p", pairId);
        var pending = new List<DeferredDownload>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            pending.Add(new(reader.GetString(0), reader.GetString(1), reader["copy_path"] as string,
                reader.GetBoolean(3), reader["conflict_hash"] as string));
        return pending;
    }

    public async Task ClearDestinationAsync(string pairId, string driveId, string heldPath, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM deferred_downloads WHERE pair=@p AND drive_id=@id AND path=@path AND new_destination=1";
        cmd.Parameters.AddWithValue("@p", pairId);
        cmd.Parameters.AddWithValue("@id", driveId);
        cmd.Parameters.AddWithValue("@path", heldPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ForgetDownloadAsync(string pairId, string driveId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM deferred_downloads WHERE pair=@p AND drive_id=@id";
        cmd.Parameters.AddWithValue("@p", pairId);
        cmd.Parameters.AddWithValue("@id", driveId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<string?> GetPageTokenAsync(string syncPairId)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT drive_page_token FROM pair_state WHERE sync_pair_id=@p";
        cmd.Parameters.AddWithValue("@p", syncPairId);
        var result = await cmd.ExecuteScalarAsync();
        return result as string;
    }

    public async Task SavePageTokenAsync(string syncPairId, string pageToken)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO pair_state (sync_pair_id, drive_page_token)
            VALUES (@p, @token)
            ON CONFLICT(sync_pair_id) DO UPDATE SET drive_page_token=excluded.drive_page_token;
            """;
        cmd.Parameters.AddWithValue("@p",     syncPairId);
        cmd.Parameters.AddWithValue("@token", pageToken);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<DateTime?> GetLastSyncTimeAsync(string syncPairId)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT last_sync_utc FROM pair_state WHERE sync_pair_id=@p";
        cmd.Parameters.AddWithValue("@p", syncPairId);
        var result = await cmd.ExecuteScalarAsync();
        return result is string s ? DateTime.Parse(s, null, System.Globalization.DateTimeStyles.RoundtripKind) : null;
    }

    public async Task SetLastSyncTimeAsync(string syncPairId, DateTime syncTimeUtc)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO pair_state (sync_pair_id, last_sync_utc)
            VALUES (@p, @t)
            ON CONFLICT(sync_pair_id) DO UPDATE SET last_sync_utc=excluded.last_sync_utc;
            """;
        cmd.Parameters.AddWithValue("@p", syncPairId);
        cmd.Parameters.AddWithValue("@t", syncTimeUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> GetPendingDeletionCyclesAsync(string syncPairId)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT pending_deletion_cycles FROM pair_state WHERE sync_pair_id=@p";
        cmd.Parameters.AddWithValue("@p", syncPairId);
        var result = await cmd.ExecuteScalarAsync();
        return result is long l ? (int)l : 0;
    }

    public async Task SetPendingDeletionCyclesAsync(string syncPairId, int cycles)
    {
        await using var conn = await OpenAsync();
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO pair_state (sync_pair_id, pending_deletion_cycles)
            VALUES (@p, @c)
            ON CONFLICT(sync_pair_id) DO UPDATE SET pending_deletion_cycles=excluded.pending_deletion_cycles;
            """;
        cmd.Parameters.AddWithValue("@p", syncPairId);
        cmd.Parameters.AddWithValue("@c", cycles);
        await cmd.ExecuteNonQueryAsync();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        if (!_pragmasSet && _keepAliveConnection is null)
        {
            await using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
            await pragma.ExecuteNonQueryAsync(ct);
            _pragmasSet = true;
        }

        return conn;
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql, CancellationToken ct = default)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Column order matches: sync_pair_id(0), side(1), relative_path(2), drive_file_id(3),
    // drive_revision(4), size_bytes(5), modified_utc(6), content_hash(7), is_deleted(8), mime_type(9), recorded_utc(10)
    private static FileRecord ReadRecord(SqliteDataReader r) => new()
    {
        SyncPairId      = r.GetString(0),
        Side            = (SyncSide)r.GetInt32(1),
        RelativePath    = r.GetString(2),
        DriveFileId     = r.IsDBNull(3) ? null : r.GetString(3),
        DriveRevisionId = r.IsDBNull(4) ? null : r.GetString(4),
        SizeBytes       = r.GetInt64(5),
        ModifiedUtc     = DateTime.Parse(r.GetString(6), null, System.Globalization.DateTimeStyles.RoundtripKind),
        ContentHash     = r.IsDBNull(7) ? null : r.GetString(7),
        IsDeleted       = r.GetInt32(8) == 1,
        MimeType        = r.IsDBNull(9) ? null : r.GetString(9),
        LocalIdentity   = (SyncSide)r.GetInt32(1) == SyncSide.Local ? r["local_identity"] as string : null,
        RecordedUtc     = DateTime.Parse(r.GetString(10), null, System.Globalization.DateTimeStyles.RoundtripKind),
    };

    private static void AddRecordParams(SqliteCommand cmd, FileRecord r)
    {
        cmd.Parameters.AddWithValue("@pair",    r.SyncPairId);
        cmd.Parameters.AddWithValue("@side",    (int)r.Side);
        cmd.Parameters.AddWithValue("@path",    r.RelativePath);
        cmd.Parameters.AddWithValue("@driveId", (object?)r.DriveFileId   ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@identity", (object?)r.LocalIdentity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rev",     (object?)r.DriveRevisionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@size",    r.SizeBytes);
        cmd.Parameters.AddWithValue("@mtime",   r.ModifiedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@hash",    (object?)r.ContentHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@deleted", r.IsDeleted ? 1 : 0);
        cmd.Parameters.AddWithValue("@mime",    (object?)r.MimeType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rec",     r.RecordedUtc.ToString("O"));
    }

    public void Dispose()
    {
        _keepAliveConnection?.Dispose();
    }
}
