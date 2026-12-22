using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SyncIt.Core.Helpers;
using SyncIt.Core.Ipc;
using SyncIt.Core.Models;
using SyncIt.Core.Safety;
using SyncIt.Core.Services;
using SyncIt.App.Forms;
using Google.Apis.Auth.OAuth2;

namespace SyncIt.App;

internal static class AppSettings
{
    internal static readonly string FilePath = PathHelper.Expand(@"%APPDATA%\SyncIt\syncit.json");
    internal static readonly SyncConfigFile File = new(FilePath);
}

/// <summary>
/// Unified single-process SyncIt application — runs like OneDrive / Google Drive.
/// Sync engines run on background threads, tray icon on the WinForms UI thread,
/// direct in-memory communication (no IPC, no child processes).
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed partial class SyncItApp : ApplicationContext
{
    internal static readonly string ConfigPath = AppSettings.FilePath;
    internal static readonly SyncConfigFile SettingsFile = AppSettings.File;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
        Converters                  = { new JsonStringEnumConverter() },
    };

    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<SyncItApp> _logger;
    private readonly IconManager _iconManager;
    private readonly TraySettings _traySettings;

    private NotifyIcon _notifyIcon = null!;
    private ContextMenuStrip _menu = null!;

    // Menu items updated dynamically
    private ToolStripMenuItem _statusItem = null!;
    private ToolStripMenuItem _pauseItem = null!;
    private ToolStripMenuItem _autoStartItem = null!;

    // Dashboard (kept alive so it can be shown/hidden)
    private DashboardForm? _dashboard;

    // Created on the UI thread so background work can always marshal UI calls to it.
    // (The tray menu's handle doesn't exist until it is first opened, so using it for Invoke
    // ran dialogs on worker threads.)
    private readonly Control _uiInvoker = new();

    // ── Sync engine state (in-process, no IPC) ─────────────────────────────────
    private SyncConfig _config = new();
    private CancellationTokenSource _engineCts = new();
    private readonly List<SyncEngine> _engines = new();
    private readonly List<DeletionCoordinator> _deletionCoordinators = new();
    private IConfigWatcher? _configWatcher;
    private IGoogleDriveService? _driveService;
    private IOverlayStateStore? _overlayStore;
    private IActivityLog? _activityLog;

    private readonly object _enginesLock = new();
    private readonly EngineLifecycleGate _lifecycle = new();
    private volatile bool _suppressConfigReload;
    private OAuthService? _oauthService;

    // Multi-account (1.3): one credential per signed-in account, one Drive service per (account, shared drive).
    private readonly Dictionary<string, UserCredential> _credentials = new();
    private readonly Dictionary<string, GoogleDriveService> _pairDrives = new();
    private readonly object _drivesLock = new();
    private UpdateInfo? _availableUpdate;
    private ToolStripMenuItem? _updateItem;
    private bool _globalPaused;
    private SyncStatus? _lastStatus;
    private List<FileTransferProgress>? _activeTransfers;
    private readonly List<string> _recentActivity = new();
    private DateTime _lastTransferPush = DateTime.MinValue;

    // Session start time — used to filter activity list to current session
    private readonly DateTime _sessionStartUtc = DateTime.UtcNow;

    // Account info cache
    private DriveAccountInfo? _accountInfo;
    private DateTime _lastAccountFetch = DateTime.MinValue;

    public SyncItApp(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
        _logger        = loggerFactory.CreateLogger<SyncItApp>();
        _iconManager   = new IconManager();
        _traySettings  = TraySettings.Load();
        _ = _uiInvoker.Handle; // force handle creation on the UI thread
        Theme.Initialize(_traySettings.Theme);

        InitializeNotifyIcon();
        _closeListener = new CloseListener(() => OnExit(this, EventArgs.Empty));

        // Start sync engine on a background thread
        _ = Task.Run(StartSyncEngineAsync);
    }

    // =========================================================================
    // Sync engine lifecycle (runs on background threads)
    // =========================================================================

    private async Task StartSyncEngineAsync()
    {
        var ct = _engineCts.Token;
        try
        {
            _logger.LogInformation("SyncIt starting...");

            // Load config
            if (!File.Exists(ConfigPath))
            {
                _logger.LogInformation("No config file found at {Path}. Creating a default one.", ConfigPath);
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                SettingsFile.Save(new SyncConfig(), ct: ct);
            }

            _config = JsonSerializer.Deserialize<SyncConfig>(
                await File.ReadAllTextAsync(ConfigPath, ct), JsonOpts)
                ?? throw new InvalidOperationException("Failed to parse syncit.json");

            // Migrate: ensure all pairs use Drive root ("root") as their remote base
            foreach (var pair in _config.SyncPairs)
            {
                if (AccountRegistry.NeedsLegacyRootMigration(pair))
                {
                    _logger.LogInformation(
                        "Migrating pair '{Id}' from folder '{OldFolder}' to Drive root. " +
                        "Previous folder will be added to SelectedSubfolders.",
                        pair.Id, pair.RemoteFolderName);

                    // Add the old folder name as a selected subfolder (if not already present)
                    var oldName = pair.RemoteFolderName.Replace("My Drive / ", "").Trim();
                    if (!string.IsNullOrEmpty(oldName) && !pair.SelectedSubfolders.Contains(oldName, StringComparer.OrdinalIgnoreCase))
                        pair.SelectedSubfolders.Add(oldName);

                    pair.RemoteFolderId   = "root";
                    pair.RemoteFolderName = "My Drive";

                    // Save migrated config
                    SettingsFile.Save(_config, ct: ct);

                    // Reset state DBs since the remote root changed
                    foreach (var db in new[] { _config.StateDbPath, _config.DeleteJournalPath })
                    {
                        var path = PathHelper.Expand(db);
                        foreach (var ext in new[] { "", "-shm", "-wal" })
                        {
                            var f = path + ext;
                            try { if (File.Exists(f)) File.Delete(f); }
                            catch (IOException ex) { _logger.LogWarning(ex, "Could not delete {File}", f); }
                        }
                    }
                }
            }

            // Not signed in yet: show the friendly sign-in window instead of silently opening a browser.
            if (!CredentialHelper.TokenExists(PathHelper.Expand(_config.TokenStorePath)) &&
                !_config.Accounts.Any(a => CredentialHelper.TokenExists(PathHelper.Expand(a.TokenStorePath))))
            {
                var signedIn = false;
                InvokeUI(() => signedIn = ShowSignIn());
                if (!signedIn)
                {
                    _logger.LogInformation("Not signed in. Waiting for the user to sign in from the tray menu.");
                    InvokeUI(() => SetTooltip("SyncIt — Not signed in"));
                    return;
                }
            }

            // Accounts: migrate a pre-1.3 single-account config in place (same token file, same pair IDs).
            if (AccountRegistry.Migrate(_config, p => CredentialHelper.TokenExists(PathHelper.Expand(p))))
            {
                _logger.LogInformation("Accounts: migrated existing sign-in to account '{Id}' ({Pairs} pair(s) bound).",
                    _config.Accounts[0].Id, _config.SyncPairs.Count);
                await SaveConfigQuietlyAsync(ct);
            }

            // Bind the pre-upgrade state before any settings edits, including disabled pairs.
            using (var startupStore = new FileStateStore(_config.StateDbPath, CreateLogger<FileStateStore>()))
            {
                await startupStore.InitializeAsync(ct);
                await startupStore.SeedLegacyScopesAsync(_config.SyncPairs, ct);
            }

            var driveService = await InitializeAccountsAsync(ct)
                ?? throw new InvalidOperationException("No signed-in Google account could be initialized.");
            _driveService = driveService;
            var globFilter   = new GlobFilter();
            var atomicWriter = new AtomicFileWriter(CreateLogger<AtomicFileWriter>());

            // Activity log
            _activityLog = new ActivityLog(_config.ActivityLogPath, CreateLogger<ActivityLog>());
            await _activityLog.InitializeAsync(ct);
            await _activityLog.PruneAsync(_config.ActivityLogRetentionDays, ct);

            // Prune local trash older than retention period
            var trashManager = new LocalTrashManager(_config.LocalTrashPath, CreateLogger<LocalTrashManager>());
            trashManager.PruneOldEntries();

            // Explorer overlay
            var firstPair = _config.SyncPairs.FirstOrDefault(p => p.Enabled);
            if (firstPair is not null)
            {
                var localPath = PathHelper.Expand(firstPair.LocalPath);
                _overlayStore = new CloudSyncProvider(localPath, "SyncIt", CreateLogger<CloudSyncProvider>());
                await _overlayStore.InitializeAsync(
                    isSyncedFilter: path => globFilter.IsIncluded(path, firstPair), ct);
            }

            try
            {
                _accountInfo = await driveService.GetAccountInfoAsync(ct);
                _lastAccountFetch = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to fetch initial account info.");
            }

            // Config hot-reload: created before the engines start so its content baseline is the config
            // that was loaded; edits made while engines start are applied as soon as it is started below.
            var watcher = new ConfigWatcher(ConfigPath, _config, CreateLogger<ConfigWatcher>());
            _configWatcher = watcher;
            bool restartIncomplete = false; // accessed inside the lifecycle gate

            // Start engines
            await StartEnginesAsync(driveService, globFilter, atomicWriter, ct);

            watcher.ConfigReloaded += snapshot =>
            {
                // Account switch / disconnect restart engines themselves; a second restart from the
                // file watcher is what created two engines for one folder in 1.1.0.
                if (_suppressConfigReload || SettingsFile.IsQuietSnapshot(snapshot)) return;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _lifecycle.ReloadAsync(SettingsFile, async newConfig =>
                        {
                            if (_suppressConfigReload || _configWatcher != watcher) return;
                            // A partially applied restart may already have assigned _config.
                            // Rebuild on retry even if the next diff would otherwise be empty.
                            var plan = restartIncomplete ? new ReloadPlan { RestartAll = true } : ConfigDiff.Plan(_config, newConfig);
                            restartIncomplete = true;
                            if (!plan.RestartAll)
                            {
                                await ApplyPartialReloadAsync(newConfig, plan, driveService);
                                restartIncomplete = false;
                                return;
                            }
                            _logger.LogInformation("Config reloaded — restarting engines...");
                            await StopEnginesCoreAsync();

                            var liveCt = _engineCts.Token;
                            await AdoptReloadAsync(newConfig, liveCt);
                            var newPair = newConfig.SyncPairs.FirstOrDefault(p => p.Enabled);

                            // Recreate overlay store for the (possibly new) sync folder path
                            var reloadGlobFilter = new GlobFilter();
                            if (newPair is not null)
                            {
                                var newLocalPath = PathHelper.Expand(newPair.LocalPath);
                                _overlayStore?.Dispose();
                                _overlayStore = new CloudSyncProvider(newLocalPath, "SyncIt", CreateLogger<CloudSyncProvider>());
                                await _overlayStore.InitializeAsync(
                                    isSyncedFilter: path => reloadGlobFilter.IsIncluded(path, newPair), liveCt);
                                _logger.LogInformation("Overlay store recreated for new path: {Path}", newLocalPath);
                            }

                            // Use current drive service and CTS (not stale captured locals)
                            var currentDrive = _driveService as GoogleDriveService ?? driveService;
                            await StartEnginesCoreAsync(currentDrive, reloadGlobFilter, new AtomicFileWriter(CreateLogger<AtomicFileWriter>()), liveCt);
                            LogAccountsReady();
                            restartIncomplete = false;
                        });
                    }
                    catch (Exception ex)
                    {
                        watcher.RetryOnNextCheck();
                        _logger.LogError(ex, "Failed to restart engines after config reload. Retrying on the next check.");
                    }
                });
            };
            _configWatcher.Start();

            // Auto-update (opt-out in Settings → Updates)
            _ = Task.Run(() => UpdateLoopAsync(ct));

            // Status push loop (updates tray every 10s)
            await StatusPushLoopAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "SyncIt engine fatal error.");
            InvokeUI(() =>
            {
                _notifyIcon.Icon = _iconManager.ErrorIcon;
                SetTooltip("SyncIt — Fatal error");
            });
        }
        finally
        {
            await StopEnginesAsync();
            _overlayStore?.Dispose();
        }
    }

    // =========================================================================
    // Accounts (1.3)
    // =========================================================================

    /// <summary>Loads every account that has a saved token (never opens a browser). Returns the primary account's Drive.</summary>
    private async Task<GoogleDriveService?> InitializeAccountsAsync(CancellationToken ct)
    {
        GoogleDriveService? primary = null;
        var emailsChanged = false;
        foreach (var account in _config.Accounts.ToList())
        {
            if (!CredentialHelper.TokenExists(PathHelper.Expand(account.TokenStorePath)))
            {
                _logger.LogWarning("Account '{Id}' has no saved sign-in; its pairs will not sync until it is added again.", account.Id);
                continue;
            }
            try
            {
                var oauth = new OAuthService(_config, account.TokenStorePath, CreateLogger<OAuthService>());
                var credential = await oauth.InitializeAsync(ct);
                lock (_drivesLock) _credentials[account.Id] = credential;
                var drive = new GoogleDriveService(credential, CreateLogger<GoogleDriveService>(), _config);
                if (primary is null) { primary = drive; _oauthService = oauth; }
                if (string.IsNullOrEmpty(account.Email))
                {
                    try { account.Email = (await drive.GetAccountInfoAsync(ct)).Email; emailsChanged = true; }
                    catch (Exception ex) { _logger.LogDebug(ex, "Could not read e-mail for account {Id}.", account.Id); }
                }
                if (drive != primary) drive.Dispose();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not initialize account '{Id}'.", account.Id);
            }
        }
        LogAccountsReady();
        if (emailsChanged) await SaveConfigQuietlyAsync(ct);
        return primary;
    }

    /// <summary>Drive service for a pair (its account + shared drive), or null if that account is not signed in.</summary>
    private GoogleDriveService? ResolveDrive(SyncPair pair, SyncConfig? snapshot = null)
    {
        var config = snapshot ?? _config;
        var account = AccountRegistry.ForPair(config, pair);
        if (pair.AccountId is { Length: > 0 } && account?.Id != pair.AccountId) return null;
        if (account is null) return null;
        lock (_drivesLock)
        {
            if (!_credentials.TryGetValue(account.Id, out var credential)) return null;
            var key = account.Id + "|" + (pair.SharedDriveId ?? "");
            if (!_pairDrives.TryGetValue(key, out var drive))
            {
                drive = new GoogleDriveService(credential, CreateLogger<GoogleDriveService>(), config, pair.SharedDriveId);
                _pairDrives[key] = drive;
            }
            return drive;
        }
    }

    private GoogleDriveService? DriveForAccount(string accountId)
    {
        lock (_drivesLock)
            return _credentials.TryGetValue(accountId, out var c)
                ? new GoogleDriveService(c, CreateLogger<GoogleDriveService>(), _config)
                : null;
    }

    private Task SaveConfigQuietlyAsync(CancellationToken ct = default)
    {
        SettingsFile.Save(_config, quiet: true, ct: ct);
        return Task.CompletedTask;
    }

    /// <summary>Signs in an additional Google account (browser account picker). Existing accounts are untouched.</summary>
    private async Task AddAccountAsync()
    {
        var account = new GoogleAccount();
        account.TokenStorePath = AccountRegistry.NewTokenPath(account.Id);
        try
        {
            var oauth = new OAuthService(_config, account.TokenStorePath, CreateLogger<OAuthService>());
            var credential = await Task.Run(() => oauth.ReauthorizeAsync());
            using var drive = new GoogleDriveService(credential, CreateLogger<GoogleDriveService>(), _config);
            var info = await drive.GetAccountInfoAsync();
            if (_config.Accounts.Any(a => string.Equals(a.Email, info.Email, StringComparison.OrdinalIgnoreCase)))
            {
                TryDeleteFile(PathHelper.Expand(account.TokenStorePath));
                InvokeUI(() => MessageBox.Show($"{info.Email} is already added.", "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Information));
                return;
            }
            account.Email = info.Email;
            _config.Accounts.Add(account);
            lock (_drivesLock) _credentials[account.Id] = credential;
            await SaveConfigQuietlyAsync();
            _logger.LogInformation("Account added: {Id} ({Email}).", account.Id, account.Email);
            LogAccountsReady();
            InvokeUI(() => ShowBalloon("SyncIt", $"Added {info.Email}. Use Add folder to sync one of its folders.", ToolTipIcon.Info));
        }
        catch (Exception ex)
        {
            TryDeleteFile(PathHelper.Expand(account.TokenStorePath));
            _logger.LogWarning(ex, "Adding an account failed.");
            InvokeUI(() => MessageBox.Show($"Could not add the account:\n{ex.Message}", "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Warning));
        }
    }

    /// <summary>Disconnects one account: revokes its access, deletes its token and removes its pairs
    /// (files on this PC and in Drive are not touched). The last account uses the full disconnect.</summary>
    private async Task DisconnectAccountByIdAsync(string accountId)
    {
        if (_config.Accounts.Count <= 1) { await DisconnectAccountAsync(); return; }
        var account = _config.Accounts.FirstOrDefault(a => a.Id == accountId);
        if (account is null) return;

        await StopEnginesAsync();
        UserCredential? credential;
        lock (_drivesLock)
        {
            _credentials.Remove(accountId, out credential);
            foreach (var key in _pairDrives.Keys.Where(k => k.StartsWith(accountId + "|", StringComparison.Ordinal)).ToList())
            {
                _pairDrives[key].Dispose();
                _pairDrives.Remove(key);
            }
        }
        if (credential is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await credential.RevokeTokenAsync(cts.Token);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not revoke access for account {Id} (continuing).", accountId); }
        }
        TryDeleteFile(PathHelper.Expand(account.TokenStorePath));

        var removed = AccountRegistry.Remove(_config, accountId);
        var store = CreateStateStore();
        await store.InitializeAsync();
        foreach (var pair in removed) await store.DeletePairAsync(pair.Id);
        await SaveConfigQuietlyAsync();
        _logger.LogInformation("Account {Id} disconnected; {Count} pair(s) removed.", accountId, removed.Count);
        LogAccountsReady();

        _driveService = DriveForAccount(_config.Accounts[0].Id) ?? _driveService;
        _lastAccountFetch = DateTime.MinValue;
        if (_driveService is GoogleDriveService primary)
            await StartEnginesAsync(primary, new GlobFilter(), new AtomicFileWriter(CreateLogger<AtomicFileWriter>()), _engineCts.Token);
        PushStatus();
    }

    // =========================================================================
    // Settings + auto-update (1.3)
    // =========================================================================

    private SettingsForm? _settings;

    private void ShowSettings(string page = "Accounts") => UiGuard.Run(() => ShowSettingsCore(page), "ShowSettings");

    private void ShowSettingsCore(string page)
    {
        if (_settings is not null && !_settings.IsDisposed) { _settings.Activate(); return; }
        _settings = new SettingsForm(new SettingsHost
        {
            LoadConfig = () => File.Exists(ConfigPath)
                ? JsonSerializer.Deserialize<SyncConfig>(File.ReadAllText(ConfigPath), JsonOpts) ?? _config
                : _config,
            // Normal write: the config watcher restarts the engines with the new settings.
            SaveConfig = c => SettingsFile.Save(c),
            AddAccount = AddAccountAsync,
            DisconnectAccount = DisconnectAccountByIdAsync,
            AddFolder = AddSyncFolder,
            CheckForUpdatesNow = () => CheckForUpdateAsync(interactive: true),
        }, page);
        _settings.FormClosed += (_, _) => _settings = null;
        _settings.Show();
    }

    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromMinutes(10) };

    private async Task UpdateLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), ct);
            while (!ct.IsCancellationRequested)
            {
                if (_config.CheckForUpdates) await CheckForUpdateAsync(interactive: false);
                await Task.Delay(TimeSpan.FromHours(24), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<string> CheckForUpdateAsync(bool interactive)
    {
        try
        {
            var checker = new UpdateChecker(UpdateHttp, _logger);
            var current = UpdateChecker.TryParseTag(AppInfo.Version, out var v) ? v : new Version(0, 0, 0);
            var update = await checker.CheckAsync(current);
            if (update is null)
            {
                _logger.LogInformation("Update check: SyncIt {Version} is up to date.", AppInfo.Version);
                return $"SyncIt {AppInfo.Version} is up to date.";
            }
            _availableUpdate = update;
            _logger.LogInformation("Update available: {Version}.", update.Version.ToString(3));
            InvokeUI(() =>
            {
                if (_updateItem is not null) { _updateItem.Text = $"Install update {update.Version.ToString(3)}..."; _updateItem.Visible = true; }
                if (!interactive)
                    ShowBalloon("SyncIt update available", $"Version {update.Version.ToString(3)} is ready. Click to install.", ToolTipIcon.Info);
            });
            if (interactive) InvokeUI(() => _ = InstallUpdateAsync());
            return $"Version {update.Version.ToString(3)} is available.";
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Update check failed: {Message}", ex.Message);
            return "Could not check for updates: " + ex.Message;
        }
    }

    private bool _installingUpdate;

    private async Task InstallUpdateAsync()
    {
        var update = _availableUpdate;
        if (update is null || _installingUpdate) return;
        if (MessageBox.Show($"Install SyncIt {update.Version.ToString(3)} now?\n\nSyncIt downloads the installer from GitHub, checks it against the release's SHA256SUMS, then restarts. Your sign-in, folders and settings are kept.",
                "SyncIt update", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        _installingUpdate = true;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "SyncIt-update");
            var setup = await new UpdateChecker(UpdateHttp, _logger).DownloadVerifiedAsync(update, dir);
            _logger.LogInformation("Starting installer for {Version}.", update.Version.ToString(3));
            Process.Start(new ProcessStartInfo(setup, "/SILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /RELAUNCH=1") { UseShellExecute = true });
            OnExit(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update install failed.");
            MessageBox.Show("The update could not be installed:\n" + ex.Message, "SyncIt update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _installingUpdate = false; }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Task StartEnginesAsync(
        GoogleDriveService driveService,
        GlobFilter globFilter,
        AtomicFileWriter atomicWriter,
        CancellationToken ct) =>
        _lifecycle.RunAsync(async () =>
        {
            // Always start from a clean slate so engines can never pile up.
            await StopEnginesCoreAsync();
            await StartEnginesCoreAsync(driveService, globFilter, atomicWriter, ct);
        });

    private readonly Dictionary<string, DeletionCoordinator> _coordByPair = new();

    private async Task StartEnginesCoreAsync(
        GoogleDriveService driveService,
        GlobFilter globFilter,
        AtomicFileWriter atomicWriter,
        CancellationToken ct,
        ISet<string>? only = null)
    {
        foreach (var pair in SyncPairPlanner.EnabledUnique(_config.SyncPairs))
        {
            if (only is not null && !only.Contains(pair.Id)) continue;
            lock (_enginesLock) { if (_engines.Any(e => e.PairId == pair.Id)) continue; } // never two engines per pair
            if (pair.Encrypted) { StartEncryptedBackup(pair); continue; } // Experimental: separate one-way runner
            var pairDrive = ResolveDrive(pair);
            if (pairDrive is null)
            {
                _logger.LogWarning("Pair '{Id}' skipped: its Google account is not signed in.", pair.Id);
                continue;
            }
            var stateStore = CreateStateStore();
            await stateStore.InitializeAsync(ct);

            var deletionJournal = CreateDeletionJournal();
            await deletionJournal.InitializeAsync(ct);
            await deletionJournal.BindScopeAsync(pair, ct);

            var trashManager    = new LocalTrashManager(_config.LocalTrashPath, CreateLogger<LocalTrashManager>());
            var safetyValidator = new DeletionSafetyValidator(_config, stateStore, deletionJournal, CreateLogger<DeletionSafetyValidator>());
            var deletionCoord   = new DeletionCoordinator(
                _config, safetyValidator, deletionJournal, trashManager,
                pairDrive, stateStore, atomicWriter, CreateLogger<DeletionCoordinator>(),
                _activityLog);

            deletionCoord.DeletionFreezeTriggered += OnDeletionFreezeTriggered;
            HookActivityNotifications();
            lock (_enginesLock) { _deletionCoordinators.Add(deletionCoord); _coordByPair[pair.Id] = deletionCoord; }

            var changeQueue   = new ChangeQueue();
            var conflictRes   = new ConflictResolver(CreateLogger<ConflictResolver>());
            var retryTracker  = new FailedOperationTracker(_config, CreateLogger<FailedOperationTracker>());

            var engine = new SyncEngine(
                pair, _config, pairDrive, stateStore, conflictRes,
                deletionCoord, globFilter, changeQueue, safetyValidator,
                atomicWriter, CreateLogger<SyncEngine>(), _overlayStore, _activityLog, retryTracker);

            engine.StatusChanged += OnEngineStatusChanged;
            engine.TransferTracker.ProgressChanged += OnTransferProgress;

            lock (_enginesLock) { _engines.Add(engine); }
            var acct = AccountRegistry.ForPair(_config, pair);
            _logger.LogInformation("Starting pair {Id} for account {Account} ({AccountId}): {Local} <-> {Remote}",
                pair.Id, acct?.Email ?? "?", acct?.Id ?? "?", pair.LocalPath, AccountColors.RemoteLocation(pair));
            if (pair.Paused || _globalPaused || acct?.Paused == true) engine.Pause();
            await engine.StartAsync(pair, ct);
        }

        _logger.LogInformation("Started {Count} sync engine(s).", _engines.Count);
    }

    private Task StopEnginesAsync() => _lifecycle.RunAsync(StopEnginesCoreAsync);

    // Keep the last applied scope until every changed pair has been reset. A retry
    // must compare against that scope, including when a changed pair is disabled.
    private async Task AdoptReloadAsync(SyncConfig next, CancellationToken ct)
    {
        AccountRegistry.Migrate(next, p => CredentialHelper.TokenExists(PathHelper.Expand(p)));
        var changed = AccountRegistry.PairsWithChangedRemote(_config, next);
        if (changed.Count > 0)
        {
            using var store = new FileStateStore(next.StateDbPath, CreateLogger<FileStateStore>());
            await store.InitializeAsync(ct);
            await store.DeletePairsAsync(changed, ct);
        }
        ConfigDiff.ApplyHotSettings(_config, next);
        _config = next;
    }

    /// <summary>Config reload that only touches the pairs that changed (1.4+). Other pairs keep running - no rescans.</summary>
    private async Task ApplyPartialReloadAsync(SyncConfig newConfig, ReloadPlan plan, GoogleDriveService fallbackDrive)
    {
        _logger.LogInformation("Config reloaded - stopping {Stop} and starting {Start} pair(s); others keep running.", plan.Stop.Count, plan.Start.Count);
        if (plan.Stop.Count > 0) await StopEnginesCoreAsync(plan.Stop);
        await AdoptReloadAsync(newConfig, _engineCts.Token);
        if (plan.IsNoop)
        {
            LogAccountsReady();
            return;
        }

        foreach (var (id, paused) in plan.PauseChanges)
        {
            SyncEngine? e;
            lock (_enginesLock) { e = _engines.FirstOrDefault(x => x.PairId == id); }
            if (e is null) continue;
            if (paused || _globalPaused) e.Pause(); else e.Resume();
            _logger.LogInformation("Pair {Id} {State}.", id, paused ? "paused" : "resumed");
        }

        if (plan.Start.Count > 0)
        {
            var currentDrive = _driveService as GoogleDriveService ?? fallbackDrive;
            await StartEnginesCoreAsync(currentDrive, new GlobFilter(), new AtomicFileWriter(CreateLogger<AtomicFileWriter>()), _engineCts.Token, plan.Start);
        }
        LogAccountsReady();
        PushStatus();
    }

    private void LogAccountsReady() =>
        _logger.LogInformation("Accounts ready: {Count} of {Total} ({Emails}).", _credentials.Count, _config.Accounts.Count,
            string.Join(", ", _config.Accounts.Select(a => string.IsNullOrEmpty(a.Email) ? a.Id : a.Email)));

    private async Task StopEnginesCoreAsync() => await StopEnginesCoreAsync(null);

    // ── Experimental: encrypted backup folders ─────────────────────────────
    public static string VaultDir => PathHelper.Expand(@"%APPDATA%\SyncIt\vault");
    private readonly Dictionary<string, CancellationTokenSource> _encryptedRuns = new();

    private void StartEncryptedBackup(SyncPair pair)
    {
        if (!_config.ExperimentalFeatures) { _logger.LogInformation("Encrypted pair {Id} skipped: Experimental features are off.", pair.Id); return; }
        var drive = ResolveDrive(pair);
        var crypto = SyncIt.Core.Crypto.VaultPassphraseStore.Open(VaultDir, pair);
        if (drive is null || crypto is null) { _logger.LogWarning("Encrypted pair {Id} skipped: account or passphrase missing.", pair.Id); return; }
        lock (_encryptedRuns) { if (_encryptedRuns.ContainsKey(pair.Id)) return; _encryptedRuns[pair.Id] = new CancellationTokenSource(); }
        var cts = _encryptedRuns[pair.Id];
        var runner = new SyncIt.Core.Crypto.EncryptedBackupRunner(drive, crypto, Path.Combine(VaultDir, pair.Id + ".manifest.json"), CreateLogger<SyncIt.Core.Crypto.EncryptedBackupRunner>());
        var filter = new GlobFilter();
        _logger.LogInformation("Starting encrypted backup (beta) {Id}: {Local} -> {Remote}", pair.Id, pair.LocalPath, AccountColors.RemoteLocation(pair));
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var held = pair.Paused || _globalPaused || AccountRegistry.ForPair(_config, pair)?.Paused == true
                               || !SyncSchedule.IsActive(_config, DateTime.Now) || !RemovableDrives.IsAvailable(pair, SyncEngine.Volumes)
                               || !Directory.Exists(PathHelper.Expand(pair.LocalPath));
                    if (!held) await runner.BackupAsync(PathHelper.Expand(pair.LocalPath), pair.RemoteFolderId, p => filter.IsIncluded(p, pair), cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { _logger.LogWarning(ex, "Encrypted backup cycle failed for {Id}", pair.Id); }
                try { await Task.Delay(TimeSpan.FromMinutes(5), cts.Token); } catch (OperationCanceledException) { break; }
            }
        });
    }

    private void StopEncryptedBackups(ISet<string>? only)
    {
        lock (_encryptedRuns)
            foreach (var id in _encryptedRuns.Keys.Where(k => only is null || only.Contains(k)).ToList())
            { _encryptedRuns[id].Cancel(); _encryptedRuns.Remove(id); }
    }

    private async Task StopEnginesCoreAsync(ISet<string>? only)
    {
        StopEncryptedBackups(only);
        // Snapshot under lock to avoid races with concurrent Add/reads
        SyncEngine[] engines;
        DeletionCoordinator[] coordinators;
        lock (_enginesLock)
        {
            engines = _engines.Where(e => only is null || only.Contains(e.PairId)).ToArray();
            coordinators = only is null ? _deletionCoordinators.ToArray()
                : _coordByPair.Where(kv => only.Contains(kv.Key)).Select(kv => kv.Value).ToArray();
        }

        // Unsubscribe event handlers BEFORE disposing to prevent leaks
        foreach (var engine in engines)
        {
            engine.StatusChanged -= OnEngineStatusChanged;
            engine.TransferTracker.ProgressChanged -= OnTransferProgress;
        }
        foreach (var coord in coordinators)
            coord.DeletionFreezeTriggered -= OnDeletionFreezeTriggered;

        foreach (var engine in engines)
        {
            try { await engine.DisposeAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error stopping engine."); }
        }
        lock (_enginesLock)
        {
            foreach (var e in engines) _engines.Remove(e);
            foreach (var c in coordinators) _deletionCoordinators.Remove(c);
            foreach (var key in _coordByPair.Where(kv => coordinators.Contains(kv.Value)).Select(kv => kv.Key).ToList())
                _coordByPair.Remove(key);
        }
    }

    // =========================================================================
    // Status push loop (background → UI thread)
    // =========================================================================

    private async Task StatusPushLoopAsync(CancellationToken ct)
    {
        int loopCount = 0;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            loopCount++;

            // Refresh account info every 5 minutes
            if (_driveService is not null &&
                (DateTime.UtcNow - _lastAccountFetch).TotalMinutes >= 5)
            {
                try
                {
                    _accountInfo = await _driveService.GetAccountInfoAsync(ct);
                    _lastAccountFetch = DateTime.UtcNow;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to refresh account info.");
                }
            }

            PushStatus();

            // Every 5 minutes when idle: trim working set and collect Gen2
            if (loopCount % 30 == 0)
            {
                SyncEngine[] snapshot;
                lock (_enginesLock) { snapshot = _engines.ToArray(); }
                var isIdle = snapshot.All(e => e.GetStatus().State == SyncState.Idle);
                if (isIdle)
                {
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                    GC.WaitForPendingFinalizers();
                }
            }
        }
    }

    private void OnEngineStatusChanged(SyncPairStatus _) => PushStatus();
    private void OnTransferProgress(FileTransferProgress _) => ThrottledTransferPush();

    private void PushStatus()
    {
        var status = BuildStatus();
        _lastStatus = status;
        InvokeUI(() => UpdateUI(status));
    }

    private SyncStatus BuildStatus()
    {
        SyncEngine[] engines;
        lock (_enginesLock) { engines = _engines.ToArray(); }
        var pairStatuses = engines.Select(e => e.GetStatus()).ToList();
        foreach (var ps in pairStatuses)
        {
            var cfgPair = SyncPairPlanner.Owner(_config, ps.SyncPairId);
            if (cfgPair is null) continue;
            var acc = AccountRegistry.ForPair(_config, cfgPair);
            ps.AccountEmail   = AccountColors.Label(_config, cfgPair);
            ps.AccountColor   = AccountColors.For(_config, acc?.Id);
            ps.RemoteLocation = AccountColors.RemoteLocation(cfgPair);
            ps.Mode           = cfgPair.Mode;
            ps.AccountPaused  = acc?.Paused == true;
        }
        var status = new SyncStatus
        {
            State                 = _globalPaused ? SyncState.Paused : SyncState.Idle,
            LastSuccessfulSyncUtc = null,
            PairStatuses          = pairStatuses,
        };

        status.State =
            _globalPaused ? SyncState.Paused :
            pairStatuses.Any(p => p.State == SyncState.SafetyHalt) ? SyncState.SafetyHalt :
            pairStatuses.Any(p => p.State == SyncState.DeletionFrozen) ? SyncState.DeletionFrozen :
            pairStatuses.Any(p => p.State == SyncState.Error) ? SyncState.Error :
            pairStatuses.Any(p => p.State == SyncState.Offline) ? SyncState.Offline :
            pairStatuses.Any(p => p.State == SyncState.Syncing) ? SyncState.Syncing :
            pairStatuses.Count > 0 && pairStatuses.All(p => p.State == SyncState.Paused) ? SyncState.Paused :
            SyncState.Idle;

        status.LastError = pairStatuses
            .Select(p => p.LastError)
            .FirstOrDefault(static e => !string.IsNullOrWhiteSpace(e));

        if (_accountInfo is not null)
        {
            status.AccountEmail      = _accountInfo.Email;
            status.StorageUsedBytes  = _accountInfo.StorageUsedBytes;
            status.StorageTotalBytes = _accountInfo.StorageTotalBytes;
        }

        if (engines.Length > 0)
        {
            status.Metrics = new SyncMetricsSnapshot
            {
                TotalBytesUploaded   = engines.Sum(e => e.Metrics.TotalBytesUploaded),
                TotalBytesDownloaded = engines.Sum(e => e.Metrics.TotalBytesDownloaded),
                TotalApiCalls        = engines.Sum(e => e.Metrics.TotalApiCalls),
                TotalSyncCycles      = engines.Sum(e => e.Metrics.TotalSyncCycles),
                TotalErrors          = engines.Sum(e => e.Metrics.TotalErrors),
                LastCycleDurationMs  = engines.Max(e => e.Metrics.LastCycleDurationMs),
            };
        }

        return status;
    }

    // =========================================================================
    // Tray icon setup
    // =========================================================================

    private void InitializeNotifyIcon()
    {
        _menu = new ContextMenuStrip { ShowImageMargin = false };
        FluentMenuRenderer.Style(_menu);

        _statusItem = new ToolStripMenuItem("SyncIt — Starting...") { Enabled = false };
        _statusItem.Font = new Font(_statusItem.Font, FontStyle.Bold);
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add("Open Dashboard",      null, (_, _) => ShowDashboard());
        _menu.Items.Add("Open Sync Folder",    null, OnOpenSyncFolder);
        _menu.Items.Add("Sync Now",            null, OnSyncNow);
        _pauseItem = new ToolStripMenuItem("Pause Syncing", null, OnPauseResume);
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add("Accounts...",        null, (_, _) => ShowSettings("Accounts"));
        _menu.Items.Add("Add Google account...", null, async (_, _) => await UiGuard.RunAsync(AddAccountAsync, "AddAccount"));
        _menu.Items.Add("Settings...",        null, (_, _) => ShowSettings());
        var tools = new ToolStripMenuItem("Tools");
        tools.DropDownItems.Add("Restore deleted files...", null, (_, _) => UiGuard.Run(() => ShowHistory(null), "History"));
        tools.DropDownItems.Add("Find duplicates on Drive...", null, (_, _) => UiGuard.Run(ShowDuplicates, "Duplicates"));
        tools.DropDownItems.Add(new ToolStripSeparator());
        _encryptedAddItem = new ToolStripMenuItem("Add encrypted backup folder (beta)...", null, (_, _) => UiGuard.Run(AddEncryptedFolder, "AddEncrypted"));
        _encryptedRestoreItem = new ToolStripMenuItem("Restore encrypted backup (beta)...", null, async (_, _) => await UiGuard.RunAsync(RestoreEncryptedAsync, "RestoreEncrypted"));
        tools.DropDownItems.Add(_encryptedAddItem); tools.DropDownItems.Add(_encryptedRestoreItem);
        tools.DropDownOpening += (_, _) => { _encryptedAddItem.Visible = _encryptedRestoreItem.Visible = _config.ExperimentalFeatures; };
        _menu.Items.Add(tools);
        _updateItem = new ToolStripMenuItem("Install update...", null, async (_, _) => await UiGuard.RunAsync(InstallUpdateAsync, "InstallUpdate")) { Visible = false };
        _menu.Items.Add(_updateItem);
        _menu.Items.Add(new ToolStripSeparator());

        _autoStartItem = new ToolStripMenuItem("Start with Windows", null, OnToggleAutoStart)
        {
            Checked = AutoStartHelper.IsEnabled,
        };
        _menu.Items.Add(_autoStartItem);
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add("Open Logs Folder",   null, (_, _) => OnOpenLogs());
        _menu.Items.Add("Export Logs (zip)...", null, (_, _) => OnExportLogs());
        _menu.Items.Add($"About SyncIt {AppInfo.Version}", null, (_, _) => OnAbout());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Quit SyncIt", null, OnExit);

        _notifyIcon = new NotifyIcon
        {
            Text             = "SyncIt — Starting...",
            Icon             = _iconManager.IdleIcon,
            ContextMenuStrip = _menu,
            Visible          = true,
        };

        _notifyIcon.DoubleClick += (_, _) => ShowDashboard();
        _notifyIcon.BalloonTipClicked += async (_, _) => { if (_availableUpdate is not null) await InstallUpdateAsync(); };
    }

    // =========================================================================
    // UI updates (always runs on UI thread)
    // =========================================================================

    private void UpdateUI(SyncStatus status)
    {
        _notifyIcon.Icon = status.State switch
        {
            SyncState.Syncing        => _iconManager.SyncingIcon,
            SyncState.Paused         => _iconManager.PausedIcon,
            SyncState.Offline        => _iconManager.WarningIcon,
            SyncState.Error          => _iconManager.ErrorIcon,
            SyncState.SafetyHalt     => _iconManager.ErrorIcon,
            SyncState.DeletionFrozen => _iconManager.WarningIcon,
            _                        => _iconManager.IdleIcon,
        };

        SetTooltip(BuildTooltip(status));

        var stateText = status.State switch
        {
            SyncState.Idle    => "Up to date",
            SyncState.Syncing => "Syncing...",
            SyncState.Paused  => "Paused",
            SyncState.Offline => "Offline - retrying",
            SyncState.Error   => "Error",
            _                 => status.State.ToString(),
        };
        _statusItem.Text = status.AccountEmail is not null
            ? $"SyncIt — {status.AccountEmail} — {stateText}"
            : $"SyncIt — {stateText}";
        _pauseItem.Text = _globalPaused ? "Resume Syncing" : "Pause Syncing";
    }

    // =========================================================================
    // Dashboard
    // =========================================================================

    private void ShowDashboard() => UiGuard.Run(() => ShowDashboardCore(), "ShowDashboard");

    private void ShowDashboardCore()
    {
        if (_dashboard is not null && !_dashboard.IsDisposed)
        {
            _dashboard.WindowState = FormWindowState.Normal;
            _dashboard.BringToFront();
            _dashboard.Activate();
            return;
        }

        _dashboard = new DashboardForm(
            getStatus:        () => _lastStatus,
            getTransfers:     () => _activeTransfers,
            syncNow:          () => { foreach (var e in _engines) _ = Task.Run(() => e.TriggerSyncAsync(_engineCts.Token)); },
            pauseResume:      () => OnPauseResume(null, EventArgs.Empty),
            isPaused:         () => _globalPaused,
            fetchActivity:    async () => _activityLog is null ? null : await _activityLog.GetRecentAsync(200, sinceUtc: _sessionStartUtc),
            changeSyncFolder: pairId => ChangeSyncFolder(pairId),
            openSyncFolder:   () => OpenSyncFolder(),
            showAccountForm:  () => ShowSettings("Accounts"),
            addAccount:       () => _ = UiGuard.RunAsync(AddAccountAsync, "AddAccount"),
            addSyncFolder:    () => AddSyncFolder(),
            selectSubfolders:  pairId => SelectSubfolders(pairId),
            fetchAllActivity: async () => _activityLog is null ? null : await _activityLog.GetRecentAsync(500),
            togglePairPause:  pairId => TogglePairPause(pairId),
            showSettings:     () => ShowSettings()
        );
        _dashboard.PreviewRequested += async id =>
        {
            SyncEngine? engine;
            lock (_enginesLock) engine = _engines.FirstOrDefault(e => e.PairId == id);
            if (engine is null) return;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_engineCts.Token);
            using var preview = new Form { Text = "SyncIt — Preview & health", ClientSize = new Size(800, 520),
                StartPosition = FormStartPosition.CenterParent, Padding = new Padding(16) };
            var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false };
            list.Items.Add("Checking metadata… This preview does not apply changes.");
            preview.Controls.Add(list);
            preview.FormClosing += (_, _) => cancel.Cancel();
            preview.Show(_dashboard);
            try
            {
                var rows = await Task.Run(() => engine.PreviewAsync(cancel.Token), cancel.Token);
                if (preview.IsDisposed) return;
                list.Items.Clear();
                list.Items.Add("Metadata comparison • candidates may change after content checks");
                list.Items.AddRange(rows.ToArray());
                await Task.Delay(Timeout.Infinite, cancel.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Preview failed for {PairId}", id);
                MessageBox.Show("Could not compare both locations. Check connectivity and folder access.", "SyncIt");
            }
        };
        _dashboard.ReviewRequested += async id =>
        {
            DeletionCoordinator? coordinator;
            lock (_enginesLock) coordinator = _coordByPair.GetValueOrDefault(id);
            if (coordinator is null) return;
            try { await coordinator.RenotifyFrozenAsync(id, _engineCts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "Could not load held items"); }
        };
        _dashboard.FormClosed += (_, _) => _dashboard = null;
        _dashboard.Show();
    }

    // =========================================================================
    // Menu handlers — direct engine calls (no IPC)
    // =========================================================================

    private void OpenSyncFolder()
    {
        var localPath = _config.SyncPairs.FirstOrDefault(p => p.Enabled)?.LocalPath;
        if (localPath is not null)
        {
            localPath = PathHelper.Expand(localPath);
            if (Directory.Exists(localPath)) { Process.Start("explorer.exe", localPath); return; }
        }
        MessageBox.Show("No sync folder configured.", "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OnOpenSyncFolder(object? sender, EventArgs e) => OpenSyncFolder();

    private void OnSyncNow(object? sender, EventArgs e)
    {
        foreach (var engine in _engines)
            _ = Task.Run(() => engine.TriggerSyncAsync(_engineCts.Token));
    }

    private void OnPauseResume(object? sender, EventArgs e)
    {
        _globalPaused = !_globalPaused;
        SyncEngine[] engines;
        lock (_enginesLock) engines = _engines.ToArray();
        var config = _config;
        foreach (var engine in engines)
        {
            var pair = SyncPairPlanner.Owner(config, engine.PairId);
            if (_globalPaused || pair is not { Enabled: true, Paused: false } ||
                AccountRegistry.ForPair(config, pair)?.Paused == true) engine.Pause();
            else engine.Resume();
        }
        PushStatus();
    }

    private void ChangeSyncFolder(string pairId)
    {
        var pair = SyncPairPlanner.Owner(_config, pairId);
        if (pair is null)
        {
            _logger.LogWarning("ChangeSyncFolder: pair '{PairId}' not found in config.", pairId);
            return;
        }

        // Run the FolderBrowserDialog on a dedicated STA thread to avoid
        // COM marshalling deadlocks with the WinForms UI thread.
        string? selectedPath = null;
        var thread = new Thread(() =>
        {
            using var dialog = new FolderBrowserDialog
            {
                Description            = $"Choose local folder for \"{pair.RemoteFolderName}\"",
                UseDescriptionForTitle = true,
                SelectedPath           = PathHelper.Expand(pair.LocalPath),
                ShowNewFolderButton    = true,
            };
            if (dialog.ShowDialog() == DialogResult.OK)
                selectedPath = dialog.SelectedPath;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (selectedPath is null) return;

        if (string.Equals(PathHelper.Expand(pair.LocalPath), selectedPath, StringComparison.OrdinalIgnoreCase))
            return;

        // Update config file
        try
        {
            SettingsFile.UpdatePair(pair, owner => owner.LocalPath = selectedPath);

            MessageBox.Show(
                $"Sync folder changed to:\n{selectedPath}\n\nSyncIt will restart the sync engine to apply.",
                "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to update config:\n{ex.Message}", "SyncIt",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SelectSubfolders(string pairId)
    {
        var config = _config;
        var pair = SyncPairPlanner.Owner(config, pairId);
        if (pair is not null) EditSubfolders(config, pair);
    }

    private void EditSubfolders(SyncConfig config, SyncPair pair)
    {
        if (ResolveDrive(pair, config) is not { } drive)
        {
            MessageBox.Show("This folder's Google account is not connected.", "SyncIt",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var form = new SelectFoldersForm(pair, SettingsFile, drive) { RequireSelection = !pair.Enabled };
        if (form.ShowDialog() != DialogResult.OK || pair.Enabled) return;

        // Only the Add Folder path passes a disabled pair from a fresh disk snapshot.
        // Preview exactly what the picker saved. "Not now" leaves that selection disabled.
        var preview = SettingsFile.Load();
        var saved = SyncPairPlanner.Owner(preview, pair.Id);
        if (saved is null || saved.Enabled || !saved.SelectedSubfolders.SequenceEqual(form.SavedSelection) ||
            ResolveDrive(saved, preview) != drive || saved.RemoteFolderId != pair.RemoteFolderId ||
            saved.LocalPath != pair.LocalPath)
            throw new InvalidOperationException("Folder settings changed. Reopen the folder to preview it.");
        if (ConfirmFirstSync(saved, saved.LocalPath, drive, requirePreview: true) != DialogResult.Yes) return;
        SettingsFile.EnableAfterPreview(preview, saved);
    }

    private void OnSwitchAccount(object? sender, EventArgs e) => ShowAccountForm();

    private static void OnOpenLogs()
    {
        Directory.CreateDirectory(AppInfo.LogDir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppInfo.LogDir}\"") { UseShellExecute = true });
    }

    private void OnExportLogs()
    {
        using var dlg = new SaveFileDialog
        {
            Title    = "Export SyncIt logs",
            Filter   = "Zip archive (*.zip)|*.zip",
            FileName = $"syncit-logs-{DateTime.Now:yyyyMMdd-HHmm}.zip",
        };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        try
        {
            var n = LogExporter.Export(AppInfo.LogDir, dlg.FileName);
            MessageBox.Show($"Exported {n} log file(s) to:\n{dlg.FileName}\n\nTokens, secrets and email addresses were redacted. File and folder names are still included; review before sharing.",
                "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Log export failed.");
            MessageBox.Show($"Could not export logs: {ex.Message}", "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void OnAbout() =>
        MessageBox.Show($"SyncIt {AppInfo.Version}\nBidirectional Google Drive sync for Windows.\n\nMIT License - Copyright (c) 2026 SyncIt contributors\nhttps://github.com/madmike30/syncit",
            "About SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Information);

    private void ShowAccountForm() => UiGuard.Run(() => ShowAccountFormCore(), "ShowAccountForm");

    private void ShowAccountFormCore()
    {
        using var form = new AccountForm(
            _accountInfo?.Email,
            _accountInfo?.StorageUsedBytes ?? 0,
            _accountInfo?.StorageTotalBytes ?? 0,
            SwitchAccountAsync,
            DisconnectAccountAsync);
        form.ShowDialog();
    }

    /// <summary>Shows the sign-in window. Returns true when the user signed in.</summary>
    private bool ShowSignIn()
    {
        using var form = new FirstRunForm();
        return form.ShowDialog() == DialogResult.OK;
    }

    /// <summary>
    /// Disconnect &amp; remove account: stops syncing, revokes Google access, deletes the saved
    /// sign-in, the custom client (if any), the sync state and the sync pairs.
    /// Files in the synced folders and on Google Drive are not touched.
    /// </summary>
    private async Task DisconnectAccountAsync()
    {
        _suppressConfigReload = true;
        try
        {
            _engineCts.Cancel();
            await Task.Run(StopEnginesAsync);
            _configWatcher?.Dispose();
            _configWatcher = null;

            // Revoke at Google so the app no longer has access (best effort; offline is fine).
            if (_oauthService?.Credential is { } credential)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await credential.RevokeTokenAsync(cts.Token);
                    _logger.LogInformation("Google access revoked.");
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not revoke Google access (continuing)."); }
            }
            _oauthService = null;

            (_driveService as IDisposable)?.Dispose();
            _driveService = null;
            _overlayStore?.Dispose();
            _overlayStore = null;
            (_activityLog as IDisposable)?.Dispose();
            _activityLog = null;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            await Task.Run(() =>
            {
                var removed = AccountReset.RemoveLocalAccount(ConfigPath, _config);
                if (CredentialHelper.CredentialsExist()) CredentialHelper.DeleteClientCredentials();
                CloudSyncProvider.UnregisterAll("SyncIt", _logger);
                _logger.LogInformation("Account disconnected. Removed {Count} local file(s); sync pairs cleared.", removed.Count);
            });

            _accountInfo = null;
            _lastStatus = null;
            InvokeUI(() =>
            {
                _dashboard?.Close();
                _statusItem.Text = "SyncIt — Not signed in";
                SetTooltip("SyncIt — Not signed in");
            });
        }
        finally { _suppressConfigReload = false; }

        // Start over: shows the sign-in window again.
        _engineCts = new CancellationTokenSource();
        _ = Task.Run(StartSyncEngineAsync);
    }

    /// <summary>
    /// Adds a sync pair chosen by the user. The pair stays off until the user has picked
    /// folders and confirmed, so nothing starts syncing by surprise.
    /// </summary>
    private void AddSyncFolder() => UiGuard.Run(() => AddSyncFolderCore(), "AddSyncFolder");

    private void AddSyncFolderCore()
    {
        if (_driveService is null)
        {
            MessageBox.Show("Sign in to Google first.", "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string? selectedPath = null;
        var thread = new Thread(() =>
        {
            using var dialog = new FolderBrowserDialog
            {
                Description            = "Choose the folder on this PC to keep in sync with Google Drive",
                UseDescriptionForTitle = true,
                ShowNewFolderButton    = true,
            };
            if (dialog.ShowDialog() == DialogResult.OK) selectedPath = dialog.SelectedPath;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (selectedPath is null) return;

        try
        {
            var config = SettingsFile.Load();
            if (SyncPairPlanner.FindForEdit(config, selectedPath) is { } existing)
            {
                EditSubfolders(config, existing);
                return;
            }

            var pair = new SyncPair
            {
                Id               = SyncPairPlanner.NextPairId(config.SyncPairs),
                LocalPath        = selectedPath,
                RemoteFolderId   = "root",
                RemoteFolderName = "My Drive",
                Enabled          = false,
            };

            // Which account and which drive (My Drive or a shared drive)?
            AccountRegistry.Migrate(config, p => CredentialHelper.TokenExists(PathHelper.Expand(p)));
            using (var picker = new RemoteLocationDialog(config.Accounts, id => DriveForAccount(id)))
            {
                if (picker.ShowDialog() != DialogResult.OK || picker.AccountId is null) return;
                AccountRegistry.ApplyLocation(pair, picker.AccountId, picker.SharedDrive);
                if (picker.FolderPath is { } folderPath)
                {
                    var targetDrive = ResolveDrive(pair, config);
                    if (targetDrive is null) return;
                    var folderId = Task.Run(() => targetDrive.EnsureFolderPathAsync(pair.RemoteFolderId, folderPath)).GetAwaiter().GetResult();
                    AccountRegistry.ApplyRemoteFolder(pair, folderId, folderPath);
                    _logger.LogInformation("New pair {Id} targets {Remote}.", pair.Id, pair.RemoteFolderName);
                }
            }
            var pickerDrive = ResolveDrive(pair, config) ?? throw new InvalidOperationException("The selected account is not connected.");
            RemovableDrives.Bind(pair, SyncEngine.Volumes);
            if (pair.VolumeSerial is not null)
                _logger.LogInformation("Pair {Id} is on a separate disk (volume {Serial}); it syncs only while that disk is connected.", pair.Id, pair.VolumeSerial);
            _suppressConfigReload = true;
            try
            {
                config.SyncPairs.Add(pair);
                SettingsFile.Save(config);

                using (var form = new SelectFoldersForm(pair, SettingsFile, pickerDrive))
                    if (form.ShowDialog() != DialogResult.OK) return;

                var start = ConfirmFirstSync(pair, selectedPath, pickerDrive);

                config = JsonSerializer.Deserialize<SyncConfig>(File.ReadAllText(ConfigPath), JsonOpts) ?? config;
                var saved = SyncPairPlanner.Owner(config, pair.Id);
                if (saved is not null) saved.Enabled = start == DialogResult.Yes;
                SettingsFile.Save(config);
            }
            finally { _suppressConfigReload = false; }

            // One explicit restart (the watcher was muted while we edited the file).
            var newConfig = JsonSerializer.Deserialize<SyncConfig>(File.ReadAllText(ConfigPath), JsonOpts);
            if (newConfig is not null && _driveService is GoogleDriveService drive)
            {
                _config = newConfig;
                _ = Task.Run(async () =>
                {
                    var globFilter = new GlobFilter();
                    var first = SyncPairPlanner.EnabledUnique(_config.SyncPairs).FirstOrDefault();
                    if (first is not null && _overlayStore is null)
                    {
                        _overlayStore = new CloudSyncProvider(PathHelper.Expand(first.LocalPath), "SyncIt", CreateLogger<CloudSyncProvider>());
                        try { await _overlayStore.InitializeAsync(path => globFilter.IsIncluded(path, first), _engineCts.Token); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Explorer overlay unavailable."); }
                    }
                    await StartEnginesAsync(drive, globFilter, new AtomicFileWriter(CreateLogger<AtomicFileWriter>()), _engineCts.Token);
                    PushStatus();
                });
            }
        }
        catch (Exception ex)
        {
            _suppressConfigReload = false;
            MessageBox.Show($"Could not add the folder:\n{ex.Message}", "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task SwitchAccountAsync()
    {
        _suppressConfigReload = true;
        try { await SwitchAccountCoreAsync(); }
        finally { _suppressConfigReload = false; }
    }

    private async Task SwitchAccountCoreAsync()
    {
        // 1. Stop all sync engines (on background thread to avoid UI deadlock)
        _engineCts.Cancel();
        await Task.Run(StopEnginesAsync);

        // 2. Delete the primary account's token file directly to ensure a clean re-auth
        var primaryAccount = _config.Accounts.FirstOrDefault();
        var rawTokenPath = primaryAccount?.TokenStorePath ?? _config.TokenStorePath;
        var tokenPath = PathHelper.Expand(rawTokenPath);
        if (File.Exists(tokenPath))
            File.Delete(tokenPath);

        // 3. Re-authorize with account picker (forces Google account selection prompt)
        var oauthService = new OAuthService(_config, rawTokenPath, CreateLogger<OAuthService>());
        _oauthService = oauthService;
        var credential = await Task.Run(() => oauthService.ReauthorizeAsync());
        lock (_drivesLock)
        {
            if (primaryAccount is not null) _credentials[primaryAccount.Id] = credential;
            foreach (var d in _pairDrives.Values) d.Dispose();
            _pairDrives.Clear();
        }

        // 4. Recreate Drive service with new credential
        (_driveService as IDisposable)?.Dispose();
        var driveService = new GoogleDriveService(credential, CreateLogger<GoogleDriveService>(), _config);
        _driveService = driveService;

        // 5. Fetch new account info immediately
        _accountInfo = await Task.Run(() => driveService.GetAccountInfoAsync());
        _lastAccountFetch = DateTime.UtcNow;
        if (primaryAccount is not null) { primaryAccount.Email = _accountInfo.Email; await SaveConfigQuietlyAsync(); }

        // 6. Reset stale state databases (old account's file IDs are invalid)
        // Dispose activity log to release its SQLite connection
        (_activityLog as IDisposable)?.Dispose();
        _activityLog = null;

        // Clear SQLite connection pool — without this, pooled connections keep DB files locked
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        await Task.Run(() =>
        {
            foreach (var db in new[] { _config.StateDbPath, _config.DeleteJournalPath, _config.ActivityLogPath })
            {
                var path = PathHelper.Expand(db);
                foreach (var ext in new[] { "", "-shm", "-wal" })
                {
                    var f = path + ext;
                    try { if (File.Exists(f)) File.Delete(f); }
                    catch (IOException ex)
                    {
                        _logger.LogWarning(ex, "Could not delete {File} — SQLite connection may still be held.", f);
                    }
                }
            }
            _logger.LogInformation("Reset state databases for account switch.");
        });

        // 7. Ensure all pairs use Drive root and prompt for folder selection
        var firstPair = _config.SyncPairs.FirstOrDefault(p => p.Enabled);
        if (firstPair is not null)
        {
            // Migrate to Drive root if needed
            if (firstPair.RemoteFolderId != "root")
            {
                firstPair.RemoteFolderId   = "root";
                firstPair.RemoteFolderName = "My Drive";
            }

            // Prompt to select which folders to sync with new account
            var selectResult = MessageBox.Show(
                $"Switched to {_accountInfo.Email}.\n\nWould you like to select which Drive folders to sync?",
                "SyncIt", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

            if (selectResult == DialogResult.Yes)
                SelectSubfolders(firstPair.Id);
        }

        // 8. Recreate activity log (old DB was deleted)
        _engineCts = new CancellationTokenSource();
        var ct = _engineCts.Token;

        _activityLog = new ActivityLog(_config.ActivityLogPath, CreateLogger<ActivityLog>());
        await _activityLog.InitializeAsync(ct);

        // Re-read config in case ChangeDriveFolder updated it
        if (File.Exists(ConfigPath))
        {
            var updatedConfig = JsonSerializer.Deserialize<SyncConfig>(
                await File.ReadAllTextAsync(ConfigPath, ct), JsonOpts);
            if (updatedConfig is not null)
                _config = updatedConfig;
        }

        firstPair = _config.SyncPairs.FirstOrDefault(p => p.Enabled);
        var globFilter   = new GlobFilter();
        if (firstPair is not null)
        {
            var localPath = PathHelper.Expand(firstPair.LocalPath);
            _overlayStore?.Dispose();
            _overlayStore = new CloudSyncProvider(localPath, "SyncIt", CreateLogger<CloudSyncProvider>());
            await _overlayStore.InitializeAsync(
                isSyncedFilter: path => globFilter.IsIncluded(path, firstPair), ct);
        }

        // 9. Restart engines with new credential
        var atomicWriter = new AtomicFileWriter(CreateLogger<AtomicFileWriter>());
        await Task.Run(() => StartEnginesAsync(driveService, globFilter, atomicWriter, ct));

        // 10. Push updated status to UI
        PushStatus();

        // 11. Restart status push loop
        _ = Task.Run(() => StatusPushLoopAsync(ct));
        HookConnectivityEvents();
        StartShellCommandServer();
        try { RegisterExplorerMenu(Environment.ProcessPath ?? Application.ExecutablePath); }
        catch (Exception ex) { _logger.LogWarning(ex, "Explorer menu registration failed."); }

        _logger.LogInformation("Account switched to {Email}", _accountInfo.Email);
    }

    private void OnToggleAutoStart(object? sender, EventArgs e)
    {
        AutoStartHelper.SetEnabled(!AutoStartHelper.IsEnabled);
        _autoStartItem.Checked = AutoStartHelper.IsEnabled;
    }

    // =========================================================================
    // Connectivity: retry immediately when the network returns or the PC wakes up
    // =========================================================================

    private bool _connectivityHooked;

    private void HookConnectivityEvents()
    {
        if (_connectivityHooked) return;
        _connectivityHooked = true;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void UnhookConnectivityEvents()
    {
        if (!_connectivityHooked) return;
        _connectivityHooked = false;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }

    private void OnNetworkAvailabilityChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        _logger.LogInformation("Network {State}.", e.IsAvailable ? "available" : "unavailable");
        if (e.IsAvailable) WakeEngines("network available");
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) WakeEngines("network address changed");
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) WakeEngines("resumed from sleep");
    }

    private void WakeEngines(string reason)
    {
        SyncEngine[] snapshot;
        lock (_enginesLock) { snapshot = _engines.ToArray(); }
        var waking = snapshot.Where(e => e.StartupPending || e.ConsecutiveCycleFailures > 0 || reason == "resumed from sleep").ToArray();
        if (waking.Length == 0) return;
        _logger.LogInformation("Connectivity change ({Reason}); retrying sync now for {Count} pair(s).", reason, waking.Length);
        foreach (var e in waking) e.WakeUp();
    }

    private int _exiting;
    internal static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan HardExitTimeout = TimeSpan.FromSeconds(6);

    private async void OnExit(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _exiting, 1) == 1) return;
        var sw = Stopwatch.StartNew();
        _logger.LogInformation("Shutting down...");

        // Safety net: never hang around after the user asked us to quit.
        // Dedicated thread (not the thread pool, not the UI thread) so it fires even if both are stuck.
        new Thread(() =>
        {
            Thread.Sleep(HardExitTimeout);
            // Logging itself may be what is stuck, so it gets one second and never delays the exit.
            var log = new Thread(() =>
            {
                try
                {
                    _logger.LogWarning("Shutdown did not finish within {Sec} s; forcing exit.", HardExitTimeout.TotalSeconds);
                    Serilog.Log.CloseAndFlush();
                }
                catch { }
            }) { IsBackground = true };
            log.Start();
            log.Join(1000);
            Process.GetCurrentProcess().Kill();
        }) { IsBackground = true, Name = "SyncIt hard exit" }.Start();

        // SystemEvents unhooking can block on the SystemEvents thread, so it runs in the background.
        _ = Task.Run(() => { try { UnhookConnectivityEvents(); } catch { } });
        try { _dashboard?.Close(); } catch { }
        _notifyIcon.Visible = false;

        // Everything that can block (cancellation callbacks, watchers, engines) runs off the UI thread, bounded.
        try
        {
            await Task.Run(async () =>
            {
                _configWatcher?.Dispose();
                _engineCts.Cancel();
                await StopEnginesAsync();
            }).WaitAsync(GracefulStopTimeout);
        }
        catch (TimeoutException) { _logger.LogWarning("Engines did not stop within {Sec} s; exiting anyway.", GracefulStopTimeout.TotalSeconds); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error during graceful shutdown."); }

        _ = Task.Run(() => { try { _overlayStore?.Dispose(); } catch { } }).Wait(1000);
        _closeListener?.DestroyHandle();
        _logger.LogInformation("Shutdown complete in {Ms} ms.", sw.ElapsedMilliseconds);
        Application.Exit();
    }

    /// <summary>
    /// Hidden top-level window so a normal close request (taskkill without /F, installers, logoff)
    /// runs the same quit path as the tray menu instead of being ignored.
    /// </summary>
    private sealed class CloseListener : NativeWindow
    {
        private const int WM_CLOSE = 0x0010, WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
        private readonly Action _onClose;
        public CloseListener(Action onClose)
        {
            _onClose = onClose;
            CreateHandle(new CreateParams { Caption = "SyncIt" });
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLOSE || (m.Msg == WM_ENDSESSION && m.WParam != IntPtr.Zero)) { _onClose(); return; }
            if (m.Msg == WM_QUERYENDSESSION) { m.Result = (IntPtr)1; return; }
            base.WndProc(ref m);
        }
    }
    private CloseListener? _closeListener;

    // =========================================================================
    // Deletion freeze (engine event → UI)
    // =========================================================================

    private readonly HashSet<DeletionCoordinator> _reviewing = new();

    private void OnDeletionFreezeTriggered(DeletionCoordinator source, IReadOnlyList<DeletionRecord> records)
    {
        if (records.Count == 0 || _uiInvoker.IsDisposed) return;
        var pairId = records[0].SyncPairId;
        // A coordinator belongs to one engine and one bound journal scope. Pair IDs survive reloads.
        bool IsCurrent()
        {
            lock (_enginesLock) return _coordByPair.GetValueOrDefault(pairId) == source;
        }
        _uiInvoker.BeginInvoke(new Action(async () =>
        {
            if (!_reviewing.Add(source)) return;
            try
            {
                SyncEngine? engine;
                lock (_enginesLock)
                {
                    if (_coordByPair.GetValueOrDefault(pairId) != source) return;
                    engine = _engines.FirstOrDefault(e => e.PairId == pairId);
                }
                if (engine is null || !source.MatchesScope(SyncPairPlanner.EnabledUnique(_config.SyncPairs).SingleOrDefault(p => p.Id == pairId))) return;
                var ct = _engineCts.Token;
                _notifyIcon.Icon = _iconManager.WarningIcon;
                using var form = new DeletionWarningForm(PairAccountLabel(pairId) ?? pairId, records, engine.RecoveryOnly);
                form.ShowDialog();
                var selected = form.Selection;
                var decision = form.Decision;
                if (decision == ReviewAction.Hold || selected.Length == 0 || !IsCurrent()) return;
                if (!source.MatchesScope(SyncPairPlanner.EnabledUnique(_config.SyncPairs).SingleOrDefault(p => p.Id == pairId))) return;
                if (decision == ReviewAction.Restore)
                {
                    // Restore joins engine shutdown itself, so a reload can cancel a long download.
                    foreach (var item in selected) await engine.RestoreMissingAsync(item, ct);
                    return;
                }
                await _lifecycle.RunAsync(async () =>
                {
                    if (!IsCurrent()) return;
                    var config = _config;
                    var pair = SyncPairPlanner.EnabledUnique(config.SyncPairs).SingleOrDefault(p => p.Id == pairId);
                    if (pair is null || !source.MatchesScope(pair)) return;
                    if (selected.Any(r => r.ManualOnly))
                    {
                        if (decision == ReviewAction.Keep && selected.All(r => r.ManualOnly))
                            await source.ResolveAsync(pairId, selected.Select(r => r.Id).ToArray(), false, ct);
                        return;
                    }
                    if (decision == ReviewAction.Keep)
                    {
                        await source.KeepReviewedAsync(pair, selected, async () =>
                        {
                            SettingsFile.Keep(config, pair, SyncEngine.KeepPaths(selected), ct,
                                selected.Where(r => r.Side == SyncSide.Remote).Select(r => r.DriveFileId));
                            engine.ApplyCloudExclusions(pair);
                            await engine.RetireCloudOnlyAsync(ct);
                        }, ct);
                        return;
                    }
                    if (decision == ReviewAction.Trash)
                        await source.ResolveAsync(pairId, selected.Select(r => r.Id).ToArray(), true, ct);
                }, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Safety review failed for {PairId}", pairId);
                MessageBox.Show("Review incomplete. Check the remaining held items before resuming.", "SyncIt");
            }
            finally { _reviewing.Remove(source); }
        }));
    }

    // =========================================================================
    // Transfer progress (throttled to 1Hz)
    // =========================================================================

    private void ThrottledTransferPush()
    {
        if ((DateTime.UtcNow - _lastTransferPush).TotalSeconds < 1) return;
        _lastTransferPush = DateTime.UtcNow;
        SyncEngine[] snapshot;
        lock (_enginesLock) { snapshot = _engines.ToArray(); }
        _activeTransfers = snapshot.SelectMany(e => e.TransferTracker.ActiveTransfers).ToList();
    }

    // =========================================================================
    // First-run OAuth
    // =========================================================================

    public void RunAuthOnly()
    {
        using var form = new FirstRunForm();
        form.ShowDialog();
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private void InvokeUI(Action action)
    {
        if (_uiInvoker.InvokeRequired)
            _uiInvoker.Invoke(action);
        else
            action();
    }

    private void SetTooltip(string text) =>
        _notifyIcon.Text = text[..Math.Min(text.Length, 63)];

    // ── Notifications for conflicts and deletions (batched: one toast per burst) ──
    private IActivityLog? _notifyHookedLog;
    private readonly List<ActivityRecord> _pendingNotices = new();
    private System.Threading.Timer? _noticeTimer;

    private void HookActivityNotifications()
    {
        if (_activityLog is not ActivityLog log || ReferenceEquals(_notifyHookedLog, log)) return;
        if (_notifyHookedLog is ActivityLog old) old.Recorded -= OnActivityRecorded;
        log.Recorded += OnActivityRecorded;
        _notifyHookedLog = log;
    }

    private void OnActivityRecorded(ActivityRecord r)
    {
        if (!ActivityNotifier.ShouldNotify(r, _config.NotifyConflicts, _config.NotifyDeletions)) return;
        lock (_pendingNotices)
        {
            _pendingNotices.Add(r);
            _noticeTimer ??= new System.Threading.Timer(_ => FlushNotices(), null, 3000, Timeout.Infinite);
        }
    }

    private void FlushNotices()
    {
        List<ActivityRecord> batch;
        lock (_pendingNotices)
        {
            batch = _pendingNotices.ToList();
            _pendingNotices.Clear();
            _noticeTimer?.Dispose();
            _noticeTimer = null;
        }
        var msg = ActivityNotifier.Summarize(batch, PairAccountLabel);
        if (msg is { } m) InvokeUI(() => ShowBalloon(m.Title, m.Text, ToolTipIcon.Info));
    }

    private string? PairAccountLabel(string pairId)
    {
        var config = _config;
        var pair = SyncPairPlanner.Owner(config, pairId);
        return pair is null ? null : AccountColors.Label(config, pair);
    }

    // Per-pair and per-account pause (saved in syncit.json; the config watcher restarts engines).
    private void TogglePairPause(string pairId)
    {
        var pair = SyncPairPlanner.Owner(_config, pairId);
        if (pair is null) return;
        try { SettingsFile.UpdatePair(pair, owner => owner.Paused = !owner.Paused); }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not change pause state. {ex.Message}", "SyncIt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private SyncConfig LoadConfigFromDisk() => File.Exists(ConfigPath)
        ? JsonSerializer.Deserialize<SyncConfig>(File.ReadAllText(ConfigPath), JsonOpts) ?? _config
        : _config;

    private void ShowBalloon(string title, string text, ToolTipIcon icon)
    {
        if (!_traySettings.NotificationsEnabled) return;
        _notifyIcon.ShowBalloonTip(5000, title, text, icon);
    }

    private static string BuildTooltip(SyncStatus status)
    {
        var state = status.State switch
        {
            SyncState.Idle           => "Up to date",
            SyncState.Syncing        => "Syncing...",
            SyncState.Paused         => "Paused",
            SyncState.Offline        => "Offline - retrying",
            SyncState.Error          => "Error",
            SyncState.SafetyHalt     => "Safety Halt",
            SyncState.DeletionFrozen => "Deletion Frozen",
            _ => status.State.ToString(),
        };
        return TrayTooltip.Build(status, state);
    }

    private IFileStateStore CreateStateStore() =>
        new FileStateStore(_config.StateDbPath, CreateLogger<FileStateStore>());

    private DeletionJournal CreateDeletionJournal() =>
        new DeletionJournal(_config.DeleteJournalPath, CreateLogger<DeletionJournal>());

    private ILogger<T> CreateLogger<T>() => _loggerFactory.CreateLogger<T>();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _engineCts.Cancel();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _iconManager.Dispose();
            _engineCts.Dispose();
        }
        base.Dispose(disposing);
    }
}
