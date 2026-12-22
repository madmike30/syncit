using SyncIt.Core.Models;

namespace SyncIt.Core.Helpers;

/// <summary>Decides which configured pairs get an engine.</summary>
public static class SyncPairPlanner
{
    /// <summary>
    /// Enabled pairs, at most one per pair ID and one per local folder.
    /// Two engines on the same folder race each other and can create duplicate files on Drive.
    /// </summary>
    public static List<SyncPair> EnabledUnique(IEnumerable<SyncPair> pairs)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SyncPair>();
        foreach (var pair in pairs)
        {
            if (!pair.Enabled) continue;
            var folder = NormalizeFolder(pair.LocalPath);
            if (!ids.Add(pair.Id ?? string.Empty)) continue;
            if (!folders.Add(folder)) continue;
            result.Add(pair);
        }
        return result;
    }

    // State is keyed by pair ID. An ignored duplicate must not reset the active
    // owner's cursor or supply a different account when settings are reloaded.
    public static List<SyncPair> StateOwners(IReadOnlyList<SyncPair> pairs)
    {
        var owners = EnabledUnique(pairs);
        var seen = owners.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in pairs.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
            if (!seen.Contains(group.Key) && group.Count() == 1) owners.Add(group.First());
        return owners;
    }

    public static SyncPair? Owner(SyncConfig config, string pairId) =>
        StateOwners(config.SyncPairs).SingleOrDefault(p => p.Id == pairId);

    // Include disabled folders: adding the same path edits its original mapping.
    public static SyncPair? FindForEdit(SyncConfig config, string path)
    {
        var key = NormalizeFolder(path);
        var matches = config.SyncPairs.Where(p =>
            string.Equals(NormalizeFolder(p.LocalPath), key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return null;
        var pair = matches.Count == 1 ? matches[0] :
            EnabledUnique(config.SyncPairs).SingleOrDefault(p => matches.Contains(p));
        if (pair is null || Owner(config, pair.Id) != pair)
            throw new InvalidOperationException("Multiple mappings conflict. Check the folder in Settings.");
        return pair;
    }

    public static string NormalizeFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return PathHelper.Expand(path.Trim()).Replace('/', '\\').TrimEnd('\\');
    }

    /// <summary>A new, unused pair ID such as "pair002".</summary>
    public static string NextPairId(IEnumerable<SyncPair> pairs)
    {
        var used = new HashSet<string>(pairs.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
        for (var i = 1; ; i++)
        {
            var id = $"pair{i:000}";
            if (!used.Contains(id)) return id;
        }
    }
}
