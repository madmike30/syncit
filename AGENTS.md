# AGENTS.md — SyncIt Project Guide

## Project Overview

SyncIt is a Windows Google Drive sync application (like OneDrive/Google Drive desktop). It runs as a single-process WinForms app with a system tray icon, background sync engines, and a dashboard UI. Users pick a local root folder (e.g. `C:\Users\You\My Drive`) and select which Google Drive folders to sync under it — similar to Google Drive Desktop's selective sync.

## Tech Stack

- **.NET 8.0 / C# 12**, target: `net8.0-windows10.0.19041.0`
- **WinForms** (ApplicationContext pattern — no main window, tray icon + popup forms)
- **Google Drive API v3** — Changes API polling, file upload/download, Google Docs export
- **SQLite** (WAL mode) — state store, deletion journal, activity log, overlay state
- **Serilog** — structured logging to `%APPDATA%\SyncIt\logs\`
- **Polly** — retry policies for Drive API calls
- **xUnit + Moq + FluentAssertions** — test project

## Architecture

```
SyncIt.App/          — WinForms entry point, tray icon, dashboard UI, forms
  SyncItApp.cs       — Main ApplicationContext: owns tray icon + sync engines
  Forms/             — DashboardForm, FirstRunForm, AccountForm, SelectFoldersForm, etc.
SyncIt.Core/         — All sync logic (no UI dependency)
  Services/          — SyncEngine, GoogleDriveService, ChangeQueue, DeletionCoordinator, etc.
  Safety/            — DeletionSafetyValidator, DeletionJournal (3-layer deletion safety)
  Models/            — SyncConfig, SyncPair, FileRecord, ChangeEvent, etc.
  Helpers/           — AtomicFileWriter, HashHelper, PathHelper, RetryHelper, etc.
  IO/                — ThrottledStream (bandwidth control)
SyncIt.Tests/        — xUnit test project
```

## Key Design Decisions

### Single-process architecture
No separate service/tray processes. SyncIt.App runs sync engines on background threads and the tray icon on the UI thread. Previous SyncIt.Service and SyncIt.Tray projects were removed.

### Selective folder sync (Google Drive Desktop model)
The sync root is always Google Drive root (`"root"` alias). Users select which Drive folders to sync via `SelectFoldersForm` (checkbox tree with lazy-loading). Selected folders are stored in `SyncPair.SelectedSubfolders`. Empty list = sync everything. `GlobFilter` enforces the selection — files outside selected subfolders are excluded from all sync operations (initial sync, reconciliation, poll, FSW events).

### Deletion safety pipeline (3 layers)
1. **Baseline validation** — only delete files with known sync history
2. **Threshold freeze** — freeze above the configured count limit, at least three items affecting 20% of the baseline, or missing startup files. Never trash Drive files or folders in response to local deletion. Offer exclusion or restore for individual files. Only reviewed IDs can be approved
3. **Grace period** — confirmed Drive trash events wait 2 poll cycles (~60s) before moving eligible local files to `.syncit-trash`

### Echo detection
After uploading, the Changes API echoes the change back. `DriveRevisionId` comparison prevents re-downloading our own uploads.

### Google Docs handling
Google Apps files (Docs, Sheets, etc.) use Export API, not Download. `GoogleDocExportMap` maps MIME types to export formats. Non-exportable types (shortcuts, forms, maps) are skipped. Google Apps files have no `md5Checksum` — only a successful export establishes ownership. Preserve unrelated occupied paths on polling, restart and rescan. Verify the activity notice and rename the Drive document to a unique name to retry.

### Change detection
- **Local**: FileSystemWatcher → ChangeQueue (500ms debounce) → consumer task
- **Remote**: Polling via Drive Changes API with page tokens (default 30s interval)

### Initial sync & reconciliation
- **Initial sync** (no baselines): Lists remote files via `ListFilesWithPathsAsync` (builds paths during traversal — no extra API calls per file), compares against local files. Both-exist → hash compare, local-only → upload, remote-only → download. Uses `Parallel.ForEachAsync` with concurrency 8.
- **Reconciliation** (has baselines): Checks baselines against local filesystem. Missing tracked files → one frozen review, modified files → change events. New files without baselines (e.g. newly added subfolder) go through `ReconcileNewFilesViaInitialSyncAsync` which lists remote files first to avoid blind re-uploads.

### Memory optimization
- Workstation GC with concurrent collection (client app, not server)
- Periodic GC.Collect when idle (every 5 min)
- `TransferTracker.ActiveTransfers` returns dict values directly instead of `.ToList()`
- `FailedOperationTracker` caches counts instead of enumerating on every query
- `StopEnginesAsync` snapshots engine lists to avoid "collection modified" during shutdown

### Multiple accounts (1.3)
`SyncConfig.Accounts` lists signed-in Google accounts; each `GoogleAccount` has its own DPAPI token file
(`%APPDATA%\SyncIt\accounts\<id>.bin`; the pre-1.3 account keeps `token.bin` as account `default`).
`SyncPair.AccountId` binds a pair to an account; `AccountRegistry` holds the pure logic (migration, resolution,
add/remove, changed-remote detection). `SyncItApp` keeps one `UserCredential` per account and one
`GoogleDriveService` per (account, shared drive). Never re-key pair IDs: `state.db` is keyed by pair ID.

### Shared drives (1.3)
`SyncPair.SharedDriveId` + `RemoteFolderId = <drive id>`. `GoogleDriveService(…, sharedDriveId)` scopes listings and
the Changes API to that drive; every request goes through `DriveRequestScope.Apply` (supportsAllDrives etc.).
The legacy "move non-root pairs to My Drive root" migration must skip shared-drive pairs
(`AccountRegistry.NeedsLegacyRootMigration`).

### Auto-update (1.3)
`UpdateChecker` reads `releases/latest` (published only), offers only GitHub HTTPS assets with a `SHA256SUMS`
entry, and `DownloadVerifiedAsync` deletes any installer whose hash does not match. The app runs the installer with
`/SILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /RELAUNCH=1` only after the user confirms. Opt-out:
`SyncConfig.CheckForUpdates`.

### Settings window (1.3)
`Forms/SettingsForm` (nav + pages) talks to the app only through `SettingsHost`; pure helpers live in
`PairSettingsEditor`. Saving writes `syncit.json`; the config watcher restarts engines, resetting only pairs whose
remote changed.

## Release rules
- Bump `Directory.Build.props`, update README (features + honest comparison table), CHANGELOG, ROADMAP and this file.
- Tag `vX.Y.Z` → the release workflow builds a DRAFT with setup.exe, portable zip and SHA256SUMS.
- Never move or force-push a tag; if a release run fails, fix and release the next patch version.
- Commits use the noreply author; run gitleaks before pushing.

## Build & Run

```bash
# Build
dotnet build

# Publish (creates publish/ directory)
dotnet publish SyncIt.App/SyncIt.App.csproj -c Release -o publish --self-contained false

# Run (silent, no console window)
wscript SyncIt.vbs

# Run tests
dotnet test SyncIt.Tests/
```

The `SyncIt.vbs` script launches the per-user installed SyncIt executable silently. `SyncIt.bat` also works but shows a brief console flash.

## Configuration

Config lives at `%APPDATA%\SyncIt\syncit.json`. Key settings:
- `syncPairs` — array of `{ id, localPath, remoteFolderId, remoteFolderName, selectedSubfolders }`
- `remoteFolderId` — always `"root"` (Google Drive root); auto-migrated from old specific folder IDs
- `selectedSubfolders` — list of folder paths to sync (empty = sync all)
- `pollIntervalSeconds` — remote polling interval (default 30)
- `maxDeletionsPerCycle` — freeze threshold (default 50)
- `deletionGraceCycles` — wait cycles before executing delete (default 2)
- `maxUploadKBps` / `maxDownloadKBps` — bandwidth throttle (0 = unlimited)
- OAuth tokens stored in `%APPDATA%\SyncIt\token.bin`
- Client ID/secret stored in Windows Credential Manager (not in config)

## Data Files (all in %APPDATA%\SyncIt/)

| File | Purpose |
|------|---------|
| `state.db` | File baselines (local + remote side records, page tokens) |
| `delete-journal.db` | Deletion records with status tracking |
| `activity.db` | Sync activity history |
| `overlay-state.db` | Windows Explorer overlay icon state |
| `token.bin` | OAuth refresh token |
| `syncit.json` | User configuration |

## Important Patterns

### SyncEngine lifecycle
`StartAsync` → safety check → ensure page token → setup FSW → **validate remote folder access** → preserve pending reviews → initial sync (if no baseline) or reconciliation (if baselines exist) → start consumer task + poll loop concurrently. Initial sync uses `Parallel.ForEachAsync` with bounded concurrency (8) for uploads, downloads, and hash comparisons.

### Selective folder sync flow
1. User opens Dashboard → clicks "Select folders" → `SelectFoldersForm` opens
2. Form loads top-level Drive folders via `ListSubfoldersAsync(root, maxDepth:1)` (lazy-loading)
3. Expanding a node loads its children on-demand via `BeforeExpand` event
4. On OK: saves `SelectedSubfolders` to config → ConfigWatcher fires → engines restart
5. `GlobFilter.IsExcluded` checks `SelectedSubfolders` — files must be inside (or parent of) a selected subfolder
6. Initial sync only lists files from selected subfolders, not entire Drive

### File change flow (local → remote)
FSW event → `OnLocalChange` → filter (glob, size, lock check) → `ChangeQueue.Enqueue` → 500ms debounce → `ConsumeChangesAsync` → glob filter check → `HandleLocalChangeAsync` (conflict check → upload) or `HandleLocalDeleteAsync` (→ DeletionCoordinator).

### File change flow (remote → local)
Poll timer → `RunSyncCycleAsync` → `ListChangesAsync` → `GetRelativePathAsync` (parent walk to root folder) → glob filter check → `HandleRemoteChangeAsync` (echo check → rename detection → conflict check → download) or `HandleRemoteDeleteAsync` (conflict check → DeletionCoordinator).

### Conflict resolution
When both local and remote changed since baseline: `ConflictResolver` applies the configured strategy (default: `RemoteWins`). Options: `LocalWins`, `RemoteWins`, `KeepBoth` (renames local with `.conflict` suffix), `NoConflict`.

### Account switching & state DB lifecycle
`SwitchAccountAsync` in SyncItApp: stop engines → delete token → re-authorize (with account picker) → dispose old DriveService → **reset all state DBs** (state.db, delete-journal.db, activity.db) via `SqliteConnection.ClearAllPools()` + file deletion → validate new account's access to configured Drive folder → recreate ActivityLog + CloudSyncProvider → restart engines. Since 1.3 a config change resets only the pairs whose account, shared drive or `RemoteFolderId` changed (`AccountRegistry.PairsWithChangedRemote` + `IFileStateStore.DeletePairAsync`). Account switching acts on the primary (first) account.

### Path resolution
- **Fast path** (`ListFilesWithPathsAsync`): Builds relative paths during folder traversal — no per-file API calls. Used for initial sync and reconciliation of new folders. 40x faster than `GetRelativePathAsync` for bulk listing.
- **API path** (`GetRelativePathAsync`): Walks parent chain from file to `rootFolderId` using `DriveFolderCache`. Used for poll-cycle changes where individual file paths are needed. Resolves `"root"` alias to actual Drive root ID automatically.
- **Safety**: `RunSyncCycleAsync` rejects any path starting with `My Drive/` as a safety net against cache pollution from the Changes API.

### Activity log session filtering
Dashboard activity list only shows entries from the current session (`_sessionStartUtc`). The full Activity History form shows all historical records.

## Live Smoke Tests

When a live test is required (after significant changes to sync logic, FSW handling, deletion pipeline, or activity logging), run through all of these tests. Requires a running SyncIt instance with at least one configured sync pair.

### Prerequisites
```bash
# Build, test, publish
taskkill //IM SyncIt.exe //F 2>/dev/null
dotnet build && dotnet test SyncIt.Tests/ && dotnet publish SyncIt.App/SyncIt.App.csproj -c Release -o publish --self-contained false

# Launch and wait for engine start
wscript SyncIt.vbs
# Verify running: tasklist //FI "IMAGENAME eq SyncIt.exe"
# Check logs: tail %APPDATA%\SyncIt\logs\syncit-<date>.log
```

### Test Matrix

Run each test sequentially, waiting ~35s between tests for a full poll cycle. Verify each operation in the log file.

| # | Operation | Command | Expected Log |
|---|-----------|---------|--------------|
| 1 | **Create file** | `echo "test" > <syncfolder>/test-file.txt` | `Uploaded: test-file.txt` + echo skip on next poll |
| 2 | **Modify file** | `echo "modified" >> <syncfolder>/test-file.txt` | `Updated: test-file.txt` |
| 3 | **Create folder** | `mkdir <syncfolder>/test-folder` | `Created Drive folder 'test-folder'` + `Folder created: test-folder` |
| 4 | **Create nested file** | `echo "nested" > <syncfolder>/test-folder/nested.txt` | `Uploaded: test-folder/nested.txt` |
| 5 | **Rename file** | `mv <syncfolder>/test-file.txt <syncfolder>/renamed.txt` | `Renamed on Drive: renamed.txt` |
| 6 | **Rename folder** | `mv <syncfolder>/test-folder <syncfolder>/folder-renamed` | `Folder renamed: 'test-folder' → 'folder-renamed'` |
| 7 | **Delete file** | `rm <syncfolder>/renamed.txt` | `Review held` → (wait 2 cycles) → `Exclude or restore, verify Drive file retained` |
| 8 | **Delete folder** | `rm -rf <syncfolder>/folder-renamed` | Keep the Drive folder and check child files separately |

### Verification
- **Logs**: `tail -100 %APPDATA%\SyncIt\logs\syncit-<date>.log` — check for errors, successful operations
- **Activity DB**: Query `activity.db` for records matching all ActivityType values: Upload, Download, Renamed, FolderCreated, Deleted
- **Echo detection**: After each upload, the next poll cycle should show `Skipping remote change ... revision unchanged (own upload echo)`
- **Deletion safety**: Removing a local file must keep the Drive copy through both cycles and hold review for exclusion or restore. Trashing a test file manually in Drive must go through validation, journal and two grace cycles before an unchanged local copy can move to local trash. Files without baselines are rejected.

## Common Pitfalls

- **SyncIt.exe must be killed before rebuilding** — the DLL gets locked. Use `taskkill //IM SyncIt.exe //F`.
- **State reset for clean sync**: delete `state.db`, `delete-journal.db`, `activity.db` in AppData. This forces a fresh initial sync on next launch.
- **Google Apps MIME types** (`application/vnd.google-apps.*`) cannot be downloaded via `DownloadFileAsync` — they must use Export API or be skipped. Binary download throws "Only files with binary content can be downloaded." Google Apps files have `md5Checksum = null` — always handle this in hash comparisons.
- **Google Drive "root" alias**: `"root"` is a special alias for My Drive root, but the actual folder ID is a different string. `GetRelativePathAsync` must resolve `"root"` to the real ID via `GetFileAsync("root")` before parent chain comparison. Cached in `_resolvedRootId`.
- **Path resolution**: `GetRelativePathAsync` walks the parent chain from a file up to `rootFolderId`. It returns `null` for files outside the sync tree or for the root folder itself.
- **ListFilesWithPathsAsync vs GetRelativePathAsync**: For bulk listing (initial sync, reconciliation), always use `ListFilesWithPathsAsync` which builds paths during traversal. `GetRelativePathAsync` makes an API call per file and is 40x slower for bulk operations. Use it only for individual file path resolution during poll cycles.
- **FSW needs `NotifyFilters.DirectoryName`** for folder create/delete/rename events — without it, only file events fire.
- **Empty folders must be synced**: `ListFilesAsync` must yield folder entries (not just recurse into them), and `InitialSyncAsync` must enumerate local directories separately from files. `DownloadRemoteFileAsync` handles folders via `Directory.CreateDirectory`.
- **Top-level selected folder not in remoteFiles**: `ListFilesWithPathsAsync` starts listing from *inside* a folder, so the folder itself isn't yielded. Must manually add selected subfolder entries to `remoteFiles` dict to avoid phantom "FolderCreated" activity.
- **Reconciliation blind upload trap**: When a new subfolder is added to `SelectedSubfolders`, its files have no baselines. Naive reconciliation would queue all as "Created" → blind upload. `ReconcileNewFilesViaInitialSyncAsync` lists remote files first and runs `HandleBothExistAsync` for matches.
- **SelectedSubfolders GlobFilter**: The filter must check all items, not just nested paths. A root-level bypass (e.g. `path.Contains('/')`) causes ALL local root folders to sync. The filter checks: `path starts with prefix`, `path equals prefix`, OR `prefix starts with path` (for parent directories of selected folders).
- **Cloud Files pin state constants**: `CF_PIN_STATE_UNSPECIFIED = 0`, `CF_PIN_STATE_PINNED = 1`, `CF_PIN_STATE_UNPINNED = 2` (blue cloud), `CF_PIN_STATE_EXCLUDED = 3` (no icon). Getting PINNED wrong (using 2 instead of 1) causes blue cloud icons instead of green checkmarks.
- **Cloud Files selective status display**: Under a sync root, ALL items show a status icon by default. To show green checkmarks only for synced items: set synced items to `IN_SYNC + PINNED` (green checkmark), set non-synced items to `IN_SYNC + EXCLUDED` (no visible icon). `UNPINNED` shows sync arrows or blue cloud — doesn't hide the icon. `CfRevertPlaceholder` also doesn't hide it. `EXCLUDED` is the only pin state that suppresses the icon entirely.
- **Cloud Files overlay for folders**: Both `SetInSyncState` AND `CfSetPinState(PINNED)` must be called for items to show green checkmarks. `CfConvertToPlaceholder` with `CF_CONVERT_FLAG_MARK_IN_SYNC` alone is not sufficient — items still need to be pinned.
- **Cloud Files stale connection on crash**: If the process is force-killed (e.g. `taskkill /F` before rebuild), `CfDisconnectSyncRoot` never runs. On next startup, `CfConnectSyncRoot` fails with `ERROR_CLOUD_FILE_ALREADY_CONNECTED` (0x80070186). Fix: unregister the sync root via `StorageProviderSyncRootManager.Unregister()`, re-register, and retry. May require Explorer restart if stale subfolder registrations interfere.
- **Cloud Files sync root cleanup**: Always clean up stale sync root registrations from our provider prefix on startup. Multiple overlapping registrations (e.g. parent + subfolder roots from a failed experiment) cause `UnauthorizedAccessException` on `Register`. Enumerate via `GetCurrentSyncRoots()`, unregister any matching our provider ID prefix before registering.
- **FolderBrowserDialog hangs on UI thread**: The COM-based dialog can deadlock with the WinForms message pump. Run it on a dedicated STA thread with `thread.SetApartmentState(ApartmentState.STA)`.
- **OAuth account picker**: `GoogleWebAuthorizationBroker.AuthorizeAsync` auto-selects the last Google account. To force the account picker, use a custom `GoogleAuthorizationCodeFlow` with `Prompt = "select_account"` on the `Initializer`. Note: `"consent"` forces re-consent but may auto-select the same account — use `"select_account"` to force the account chooser. The dedicated `Prompt` property on `GoogleAuthorizationCodeFlow.Initializer` is preferred over `UserDefinedQueryParams`.
- **State DB reset on account/folder change**: Stale `state.db` records from a previous account or folder cause phantom deletion detections (files exist in baseline but not locally → treated as "deleted locally" and held unnecessarily for review). Always reset state DBs when switching accounts or changing the sync folder.
- **SQLite connection pooling**: `Microsoft.Data.Sqlite` pools connections internally. Call `SqliteConnection.ClearAllPools()` before deleting `.db` files, otherwise you get "file in use" errors even after disposing all store objects.
- **DriveFolderCache pollution**: The Changes API returns changes across ALL of Google Drive, not just the sync folder. Folder entries from changes outside the sync tree can pollute the cache, causing `GetRelativePathAsync` to resolve paths like `My Drive/folder/file.txt` instead of just `file.txt`. The `My Drive/` path rejection in `RunSyncCycleAsync` is a safety net for this.
- **Config watcher stale captures**: Event handler lambdas in `ConfigReloaded` must use instance fields (`_driveService`, `_engineCts.Token`) rather than captured locals from the startup scope. After account switch, the original captured references are stale/cancelled.
- **StopEnginesAsync collection modified**: The `_engines` list can be modified concurrently during shutdown. Always snapshot to a local array before iterating.
