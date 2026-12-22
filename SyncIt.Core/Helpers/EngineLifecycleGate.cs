using SyncIt.Core.Models;
using SyncIt.Core.Services;

namespace SyncIt.Core.Helpers;

/// <summary>
/// Serializes sync-engine lifecycle operations (start, stop, restart, account switch, disconnect).
/// Without it, an account switch and a config-file reload could both start engines for the same
/// pair at the same time, which produced two engines (and duplicate uploads) for one folder.
/// </summary>
public sealed class EngineLifecycleGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Watcher notifications are hints. A queued snapshot may predate a Keep or a
    // previous restart. Read, plan, stop and start within one lifecycle operation.
    public Task ReloadAsync(SyncConfigFile settings, Func<SyncConfig, Task> apply) =>
        RunAsync(async () =>
        {
            var current = settings.ReadForReload();
            if (current != null) await apply(current).ConfigureAwait(false);
        });

    public async Task RunAsync(Func<Task> action, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
}
