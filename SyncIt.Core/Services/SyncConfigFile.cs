using System.Text.Json;
using System.Text.Json.Serialization;
using SyncIt.Core.Helpers;
using SyncIt.Core.Models;

namespace SyncIt.Core.Services;

/// <summary>Serialize configuration publication, including review decisions from different pairs.</summary>
public sealed class SyncConfigFile(string path)
{
    private readonly object _gate = new();
    private string? _quietSnapshot;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true, WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private SyncConfig Read() => JsonSerializer.Deserialize<SyncConfig>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException("Cannot read sync settings.");

    public bool IsQuietSnapshot(SyncConfig config)
    {
        lock (_gate)
            return _quietSnapshot is not null && _quietSnapshot == JsonSerializer.Serialize(config, Options);
    }

    internal SyncConfig? ReadForReload()
    {
        lock (_gate)
        {
            // Use the same sharing mode as the watcher while the editor still has the file open.
            var current = JsonSerializer.Deserialize<SyncConfig>(ConfigWatcher.ReadShared(path), Options)
                ?? throw new InvalidDataException("Cannot reload sync settings.");
            return IsQuietSnapshot(current) ? null : current;
        }
    }

    public SyncConfig Load()
    {
        lock (_gate) return File.Exists(path) ? Read() : new SyncConfig();
    }

    public void Update(Action<SyncConfig> apply)
    {
        lock (_gate)
        {
            var latest = File.Exists(path) ? Read() : new SyncConfig();
            apply(latest);
            Publish(latest, CancellationToken.None);
            _quietSnapshot = null;
        }
    }

    // A modal picker may still be open when the account, remote or local root changes.
    public void UpdatePair(SyncPair expected, Action<SyncPair> apply) =>
        Update(latest =>
        {
            var owner = SyncPairPlanner.Owner(latest, expected.Id);
            if (owner == null || !SameScope(owner, expected) || owner.Enabled != expected.Enabled)
                throw new InvalidOperationException("The sync folder changed. Reopen its settings.");
            apply(owner);
            if (!SameScope(owner, expected))
            {
                // Match Save when the owner chooses a different local root.
                owner.CloudOnlyPaths = [];
                owner.CloudOnlyDriveIds = [];
            }
        });

    public void EnableAfterPreview(SyncConfig preview, SyncPair pair) =>
        Update(latest =>
        {
            var owner = SyncPairPlanner.FindForEdit(latest, pair.LocalPath);
            if (owner is null || owner.Id != pair.Id || owner.Enabled || owner.SelectedSubfolders.Count == 0 ||
                JsonSerializer.Serialize(latest, Options) != JsonSerializer.Serialize(preview, Options))
                throw new InvalidOperationException("Settings changed during preview. Reopen the folder and try again.");

            var root = SyncPairPlanner.NormalizeFolder(owner.LocalPath) + "\\";
            foreach (var other in latest.SyncPairs.Where(p => p.Enabled))
            {
                var path = SyncPairPlanner.NormalizeFolder(other.LocalPath) + "\\";
                if (root.StartsWith(path, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("An overlapping folder is already active. Check Settings.");
            }
            owner.Enabled = true;
        });

    private static bool SameScope(SyncPair saved, SyncPair pair) =>
        saved.AccountId == pair.AccountId && saved.SharedDriveId == pair.SharedDriveId &&
        saved.RemoteFolderId == pair.RemoteFolderId &&
        string.Equals(saved.LocalPath, pair.LocalPath, StringComparison.OrdinalIgnoreCase);

    public void Keep(SyncConfig current, SyncPair pair, IEnumerable<string> paths, CancellationToken ct, IEnumerable<string?>? driveIds = null)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            var latest = Read();
            var saved = SyncPairPlanner.StateOwners(latest.SyncPairs).SingleOrDefault(p => p.Id == pair.Id);
            if (saved is null || !SameScope(saved, pair))
                throw new InvalidOperationException("The sync folder changed. Review it again.");

            saved.CloudOnlyPaths = saved.CloudOnlyPaths.Concat(paths.Select(x => x.Replace('\\', '/')))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            saved.CloudOnlyDriveIds = saved.CloudOnlyDriveIds.Concat((driveIds ?? []).OfType<string>())
                .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToArray();
            var snapshot = Publish(latest, ct);
            pair.CloudOnlyDriveIds = saved.CloudOnlyDriveIds;
            pair.CloudOnlyPaths = saved.CloudOnlyPaths;
            // Do not silence a simultaneous settings change that still needs a reload.
            _quietSnapshot = snapshot == JsonSerializer.Serialize(current, Options) ? snapshot : null;
        }
    }

    public void Save(SyncConfig config, bool quiet = false, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            // The settings form can have been opened before the review finished.
            if (File.Exists(path))
            {
                var latest = Read();
                var previous = SyncPairPlanner.StateOwners(latest.SyncPairs);
                foreach (var pair in SyncPairPlanner.StateOwners(config.SyncPairs))
                {
                    var saved = previous.SingleOrDefault(p => p.Id == pair.Id);
                    if (saved is not null)
                    {
                        var same = SameScope(saved, pair);
                        pair.CloudOnlyPaths = same ? saved.CloudOnlyPaths : [];
                        pair.CloudOnlyDriveIds = same ? saved.CloudOnlyDriveIds : [];
                    }
                }
            }
            var snapshot = Publish(config, ct);
            _quietSnapshot = quiet ? snapshot : null;
        }
    }

    private string Publish(SyncConfig config, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(config, Options);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, json);
        ct.ThrowIfCancellationRequested();
        File.Move(temp, path, overwrite: true);
        return json;
    }
}
