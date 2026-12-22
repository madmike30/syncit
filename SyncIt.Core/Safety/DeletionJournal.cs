using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;

namespace SyncIt.Core.Safety;

/// <summary>
/// Append-only audit log of all deletions (delete-journal.db).
/// Every deletion is recorded BEFORE execution.
/// Rows are never deleted — this is a permanent audit trail.
///
/// The journal answers: "What did SyncIt delete, when, and why?"
/// </summary>
public sealed class DeletionJournal : IDisposable
{
    private readonly string _connectionString;
    private readonly ILogger<DeletionJournal> _logger;
    private readonly SqliteConnection? _keepAliveConnection;

    public DeletionJournal(string dbPath, ILogger<DeletionJournal> logger)
    {
        var expanded = PathHelper.Expand(dbPath);
        PathHelper.EnsureDirectory(Path.GetDirectoryName(expanded)!);
        _connectionString = $"Data Source={expanded};Cache=Shared;Mode=ReadWriteCreate";
        _logger = logger;
    }

    /// <summary>
    /// Creates an in-memory DeletionJournal for testing.
    /// Uses a named in-memory database so multiple connections share the same data.
    /// </summary>
    internal DeletionJournal(string name, SqliteConnection keepAlive, ILogger<DeletionJournal> logger)
    {
        _keepAliveConnection = keepAlive;
        _connectionString = $"Data Source={name};Mode=Memory;Cache=Shared";
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS deletion_records (
                id             TEXT PRIMARY KEY,
                sync_pair_id   TEXT NOT NULL,
                relative_path  TEXT NOT NULL,
                side           INTEGER NOT NULL,
                drive_file_id  TEXT,
                size_bytes     INTEGER NOT NULL DEFAULT 0,
                modified_utc   TEXT NOT NULL,
                scheduled_utc  TEXT NOT NULL,
                executed_utc   TEXT,
                trigger_reason TEXT NOT NULL,
                status         INTEGER NOT NULL,
                trash_path     TEXT,
                grace_cycles   INTEGER NOT NULL DEFAULT 0
            ) STRICT;

            CREATE TABLE IF NOT EXISTS deletion_local_files (
                id TEXT PRIMARY KEY, local_identity TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS deletion_scopes (
                pair_id TEXT PRIMARY KEY, scope TEXT NOT NULL
            ) STRICT;

            CREATE TABLE IF NOT EXISTS deletion_approvals (
                id TEXT PRIMARY KEY REFERENCES deletion_records(id) ON DELETE CASCADE
            ) STRICT;

            CREATE TABLE IF NOT EXISTS deletion_failures (
                id TEXT PRIMARY KEY, attempts INTEGER NOT NULL
            ) STRICT;

            CREATE INDEX IF NOT EXISTS idx_del_status
            ON deletion_records (status, scheduled_utc);

            CREATE INDEX IF NOT EXISTS idx_del_pair
            ON deletion_records (sync_pair_id, status);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
        _logger.LogDebug("DeletionJournal initialized.");
    }

    // A review is valid only for the same local root and Drive identity, including after offline edits.
    private (string PairId, string Scope)? _boundScope;

    internal static string ScopeKey(SyncPair pair) =>
        System.Text.Json.JsonSerializer.Serialize(new {
            Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(PathHelper.Expand(pair.LocalPath))).ToUpperInvariant(),
            pair.AccountId, pair.SharedDriveId, pair.RemoteFolderId
        });

    internal bool MatchesScope(SyncPair? pair) =>
        pair != null && _boundScope == (pair.Id, ScopeKey(pair));

    public async Task BindScopeAsync(SyncPair pair, CancellationToken ct = default)
    {
        var scope = ScopeKey(pair);
        await using var conn = await OpenAsync(ct);
        using var tx = conn.BeginTransaction();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE deletion_records SET status=@frozen, trigger_reason='PreviousScope:' || trigger_reason
            WHERE sync_pair_id=@pair AND status IN (@pending,@frozen)
              AND trigger_reason NOT LIKE 'PreviousScope:%'
              AND NOT EXISTS (SELECT 1 FROM deletion_scopes WHERE pair_id=@pair AND scope=@scope);
            INSERT INTO deletion_scopes(pair_id,scope) VALUES(@pair,@scope)
            ON CONFLICT(pair_id) DO UPDATE SET scope=excluded.scope;
            """;
        cmd.Parameters.AddWithValue("@scope", scope);
        cmd.Parameters.AddWithValue("@pair", pair.Id);
        cmd.Parameters.AddWithValue("@pending", (int)DeletionStatus.Pending);
        cmd.Parameters.AddWithValue("@frozen", (int)DeletionStatus.Frozen);
        await cmd.ExecuteNonQueryAsync(ct);
        tx.Commit();
        _boundScope = (pair.Id, scope);
    }

    public async Task<int> RecordFailureAsync(string id, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO deletion_failures VALUES (@id, 1)
            ON CONFLICT(id) DO UPDATE SET attempts=attempts+1 RETURNING attempts;
            """;
        cmd.Parameters.AddWithValue("@id", id);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task ResolveAsync(string pairId, IReadOnlyCollection<string> ids, bool approve, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        await using var conn = await OpenAsync(ct);
        using var tx = conn.BeginTransaction();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE deletion_records SET status=@next, grace_cycles=0
            WHERE sync_pair_id=@pair AND id=@id AND status=@frozen AND (@approve=0 OR
                (side=@local AND trigger_reason NOT LIKE 'PreviousScope:%' AND trigger_reason NOT LIKE 'OtherVolume:%'));
            """;
        cmd.Parameters.AddWithValue("@pair", pairId);
        cmd.Parameters.AddWithValue("@approve", approve ? 1 : 0);
        cmd.Parameters.AddWithValue("@local", (int)SyncSide.Local);
        cmd.Parameters.AddWithValue("@next", (int)(approve ? DeletionStatus.Pending : DeletionStatus.Cancelled));
        cmd.Parameters.AddWithValue("@frozen", (int)DeletionStatus.Frozen);
        await using var remember = conn.CreateCommand();
        remember.Transaction = tx;
        remember.CommandText = """
            INSERT OR IGNORE INTO deletion_approvals(id) VALUES (@id);
            UPDATE deletion_failures SET attempts=0 WHERE id=@id;
            """;
        var approvedId = remember.Parameters.Add("@id", SqliteType.Text);
        var key = cmd.Parameters.Add("@id", SqliteType.Text);
        foreach (var id in ids)
        {
            key.Value = id;
            if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("The review changed. Refresh before deciding.");
            if (approve)
            {
                approvedId.Value = id;
                await remember.ExecuteNonQueryAsync(ct);
            }
        }
        tx.Commit();
    }

    public async Task<HashSet<string>> ActivePathsAsync(string pairId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT side, relative_path FROM deletion_records WHERE sync_pair_id=@pair AND status IN (0,2) AND trigger_reason NOT LIKE 'PreviousScope:%'";
        cmd.Parameters.AddWithValue("@pair", pairId);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            paths.Add($"{reader.GetInt32(0)}:{reader.GetString(1)}");
        return paths;
    }

    /// <summary>Record a new deletion before it is executed.</summary>
    public Task RecordAsync(DeletionRecord record, CancellationToken ct = default) =>
        RecordBatchAsync([record], ct);

    public async Task RecordBatchAsync(IEnumerable<DeletionRecord> records, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO deletion_records
                (id, sync_pair_id, relative_path, side, drive_file_id, size_bytes,
                 modified_utc, scheduled_utc, executed_utc, trigger_reason, status, trash_path, grace_cycles)
            VALUES
                (@id, @pair, @path, @side, @driveId, @size, @mtime, @sched, @exec,
                 @reason, @status, @trash, @grace);
            INSERT INTO deletion_local_files(id, local_identity)
                SELECT @id, @identity WHERE @identity IS NOT NULL;
            """;
        using var tx = conn.BeginTransaction();
        cmd.Transaction = tx;
        foreach (var record in records)
        {
            cmd.Parameters.Clear();
            AddParams(cmd, record);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        tx.Commit();
    }

    /// <summary>Update the status (and optional executed time / trash path) of an existing record.</summary>
    public async Task UpdateStatusAsync(
        string id,
        DeletionStatus status,
        DateTime? executedUtc = null,
        string? trashPath = null,
        bool resetGraceCycles = false,
        CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = resetGraceCycles
            ? """
              UPDATE deletion_records
              SET status=@status, executed_utc=@exec, trash_path=@trash, grace_cycles=0
              WHERE id=@id;
              """
            : """
              UPDATE deletion_records
              SET status=@status, executed_utc=@exec, trash_path=@trash
              WHERE id=@id;
              """;
        cmd.Parameters.AddWithValue("@id",     id);
        cmd.Parameters.AddWithValue("@status", (int)status);
        cmd.Parameters.AddWithValue("@exec",   (object?)executedUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@trash",  (object?)trashPath ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Freeze unreviewed pending deletions for a pair (used when freeze threshold is exceeded).</summary>
    public async Task<int> FreezeAllPendingAsync(string syncPairId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE deletion_records
            SET status=@frozen
            WHERE sync_pair_id=@p AND status=@pending
              AND id NOT IN (SELECT id FROM deletion_approvals);
            """;
        cmd.Parameters.AddWithValue("@p",       syncPairId);
        cmd.Parameters.AddWithValue("@pending", (int)DeletionStatus.Pending);
        cmd.Parameters.AddWithValue("@frozen",  (int)DeletionStatus.Frozen);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Update the grace cycle counter on a pending deletion.</summary>
    public async Task DecrementGraceCycleAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = "UPDATE deletion_records SET grace_cycles = grace_cycles - 1 WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Tick down grace cycles for ALL pending deletions for a pair (called once per sync cycle).
    /// Stops at 0 — items at 0 are picked up by GetReadyToExecuteAsync on the same cycle.
    /// </summary>
    public async Task DecrementAllPendingGraceCyclesAsync(string syncPairId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE deletion_records
            SET grace_cycles = grace_cycles - 1
            WHERE sync_pair_id=@p AND status=@pending AND grace_cycles > 0;
            """;
        cmd.Parameters.AddWithValue("@p",       syncPairId);
        cmd.Parameters.AddWithValue("@pending", (int)DeletionStatus.Pending);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Get all pending (Pending) deletions for a pair that have exhausted their grace period.</summary>
    public async IAsyncEnumerable<DeletionRecord> GetReadyToExecuteAsync(
        string syncPairId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM deletion_records LEFT JOIN deletion_local_files USING(id)
            WHERE sync_pair_id=@p AND status=@pending AND grace_cycles <= 0
            ORDER BY scheduled_utc;
            """;
        cmd.Parameters.AddWithValue("@p",       syncPairId);
        cmd.Parameters.AddWithValue("@pending", (int)DeletionStatus.Pending);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            yield return ReadRecord(reader);
    }

    /// <summary>Count pending + frozen (not yet executed) deletions for a pair.</summary>
    public async Task<int> CountPendingAsync(string syncPairId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM deletion_records
            WHERE sync_pair_id=@p AND status IN (@pending, @frozen);
            """;
        cmd.Parameters.AddWithValue("@p",       syncPairId);
        cmd.Parameters.AddWithValue("@pending", (int)DeletionStatus.Pending);
        cmd.Parameters.AddWithValue("@frozen",  (int)DeletionStatus.Frozen);
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result);
    }

    /// <summary>Count only active Pending deletions (not Frozen) for threshold checks.</summary>
    public async Task<int> CountActivePendingAsync(string syncPairId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM deletion_records
            WHERE sync_pair_id=@p AND status=@pending;
            """;
        cmd.Parameters.AddWithValue("@p",       syncPairId);
        cmd.Parameters.AddWithValue("@pending", (int)DeletionStatus.Pending);
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result);
    }

    /// <summary>Get all frozen deletions for a pair (awaiting user approval).</summary>
    public async IAsyncEnumerable<DeletionRecord> GetFrozenAsync(
        string syncPairId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM deletion_records LEFT JOIN deletion_local_files USING(id)
            WHERE sync_pair_id=@p AND status=@frozen ORDER BY scheduled_utc;
            """;
        cmd.Parameters.AddWithValue("@p",      syncPairId);
        cmd.Parameters.AddWithValue("@frozen", (int)DeletionStatus.Frozen);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            yield return ReadRecord(reader);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private bool _pragmasSet;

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

    private static void AddParams(SqliteCommand cmd, DeletionRecord r)
    {
        cmd.Parameters.AddWithValue("@id",     r.Id);
        cmd.Parameters.AddWithValue("@identity", (object?)r.LocalIdentity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@pair",   r.SyncPairId);
        cmd.Parameters.AddWithValue("@path",   r.RelativePath);
        cmd.Parameters.AddWithValue("@side",   (int)r.Side);
        cmd.Parameters.AddWithValue("@driveId",(object?)r.DriveFileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@size",   r.SizeBytes);
        cmd.Parameters.AddWithValue("@mtime",  r.ModifiedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@sched",  r.ScheduledUtc.ToString("O"));
        cmd.Parameters.AddWithValue("@exec",   (object?)r.ExecutedUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@reason", r.TriggerReason);
        cmd.Parameters.AddWithValue("@status", (int)r.Status);
        cmd.Parameters.AddWithValue("@trash",  (object?)r.TrashPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@grace",  r.GraceCyclesRemaining);
    }

    private static DeletionRecord ReadRecord(SqliteDataReader r) => new()
    {
        Id            = r.GetString(r.GetOrdinal("id")),
        LocalIdentity = r["local_identity"] as string,
        SyncPairId    = r.GetString(r.GetOrdinal("sync_pair_id")),
        RelativePath  = r.GetString(r.GetOrdinal("relative_path")),
        Side          = (SyncSide)r.GetInt32(r.GetOrdinal("side")),
        DriveFileId   = r.IsDBNull(r.GetOrdinal("drive_file_id")) ? null : r.GetString(r.GetOrdinal("drive_file_id")),
        SizeBytes     = r.GetInt64(r.GetOrdinal("size_bytes")),
        ModifiedUtc   = DateTime.Parse(r.GetString(r.GetOrdinal("modified_utc")), null, System.Globalization.DateTimeStyles.RoundtripKind),
        ScheduledUtc  = DateTime.Parse(r.GetString(r.GetOrdinal("scheduled_utc")), null, System.Globalization.DateTimeStyles.RoundtripKind),
        ExecutedUtc   = r.IsDBNull(r.GetOrdinal("executed_utc")) ? null : DateTime.Parse(r.GetString(r.GetOrdinal("executed_utc")), null, System.Globalization.DateTimeStyles.RoundtripKind),
        TriggerReason = r.GetString(r.GetOrdinal("trigger_reason")),
        Status        = (DeletionStatus)r.GetInt32(r.GetOrdinal("status")),
        TrashPath     = r.IsDBNull(r.GetOrdinal("trash_path")) ? null : r.GetString(r.GetOrdinal("trash_path")),
        GraceCyclesRemaining = r.GetInt32(r.GetOrdinal("grace_cycles")),
    };

    public void Dispose()
    {
        _keepAliveConnection?.Dispose();
    }
}
