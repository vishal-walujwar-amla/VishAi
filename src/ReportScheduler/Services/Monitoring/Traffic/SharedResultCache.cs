using System.Collections.Concurrent;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>
/// Computes a value once per key and shares it: callers that arrive while it is being computed wait for the same task, and the result is
/// reused until it is older than the time to live. A failed computation is not kept. The caller's cancellation only stops its own wait.
/// </summary>
public sealed class SharedResultCache<T> where T : class
{
    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<string, Entry> _items = new();
    private readonly Func<DateTime> _clock;
    private sealed record Entry(Task<T> Task, DateTime StartedUtc) { public DateTime? DoneUtc { get; set; } }

    /// <summary>A "fresh" request reuses a value younger than this, so a refresh loop cannot keep the database busy.</summary>
    public static readonly TimeSpan MinFresh = TimeSpan.FromSeconds(5);

    public SharedResultCache(TimeSpan ttl, Func<DateTime>? clock = null) { _ttl = ttl; _clock = clock ?? (() => DateTime.UtcNow); }

    public int Count => _items.Count;

    /// <summary>Forgets every finished value (after new data was added), so the next caller calculates again.</summary>
    public void Clear() { foreach (var kv in _items) if (kv.Value.Task.IsCompleted) _items.TryRemove(kv); }

    public async Task<(T Value, DateTime AtUtc)> GetAsync(string key, bool fresh, Func<Task<T>> compute, CancellationToken ct)
    {
        var now = _clock();
        Entry? e;
        while (true)
        {
            if (_items.TryGetValue(key, out e))
            {
                var running = !e.Task.IsCompleted;
                var age = now - (e.DoneUtc ?? e.StartedUtc);
                var usable = running || (e.Task.IsCompletedSuccessfully && age < (fresh ? MinFresh : _ttl));
                if (usable) break;
                _items.TryRemove(new KeyValuePair<string, Entry>(key, e));
            }
            var created = new Entry(Task.Run(compute), now);
            if (_items.TryAdd(key, created)) { e = created; Prune(now); break; }
        }
        try
        {
            var v = await e.Task.WaitAsync(ct);
            e.DoneUtc ??= _clock();
            return (v, e.DoneUtc.Value);
        }
        catch when (e.Task.IsFaulted || e.Task.IsCanceled)
        {
            _items.TryRemove(new KeyValuePair<string, Entry>(key, e));     // the next caller tries again
            throw;
        }
    }

    private void Prune(DateTime now)
    {
        if (_items.Count < 64) return;
        foreach (var kv in _items) if (kv.Value.Task.IsCompleted && now - kv.Value.StartedUtc > _ttl) _items.TryRemove(kv);
    }
}
