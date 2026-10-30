using System.Collections.Concurrent;
using System.Globalization;

namespace ReportScheduler.Services.Monitoring;

/// <summary>
/// Turns cumulative counters into rates by comparing each poll with the previous one for the same server: batch requests become requests per second
/// and per minute (RPM), the deadlock counter becomes a count per poll and over the last ten polls. Pure apart from its own memory, so it is unit-tested
/// with exact numbers.
/// </summary>
public sealed class RateTracker
{
    private readonly ConcurrentDictionary<int, (DateTime At, double? Batch, double? Deadlocks)> _previous = new();
    private readonly ConcurrentDictionary<int, Queue<int>> _deadlockWindow = new();

    public const int DeadlockWindowPolls = 10;

    /// <summary>Reads <c>batch_requests</c> and <c>deadlocks_total</c> from <paramref name="m"/> and adds <c>batch_req_sec</c>, <c>rpm</c>, <c>deadlocks_delta</c> and <c>deadlocks_recent</c> when a rate can be measured.</summary>
    public void Apply(int id, Dictionary<string, object?> m, DateTime nowUtc)
    {
        var batch = ToDouble(m.GetValueOrDefault("batch_requests")); var dl = ToDouble(m.GetValueOrDefault("deadlocks_total"));
        if (batch is null && dl is null) return;     // this server does not report either counter: keep the previous readings
        if (_previous.TryGetValue(id, out var prev))
        {
            var secs = (nowUtc - prev.At).TotalSeconds;
            // A counter that went down means a restart (or, on Azure, a different host): skip that interval instead of reporting nonsense.
            if (batch is not null && prev.Batch is not null && secs > 1 && batch >= prev.Batch)
            {
                var rate = (batch.Value - prev.Batch.Value) / secs;
                m["batch_req_sec"] = Math.Round(rate, 1);
                m["rpm"] = Math.Round(rate * 60);                       // requests per minute, from the exact rate (not the rounded per-second figure)
            }
            if (dl is not null && prev.Deadlocks is not null)
            {
                var delta = dl >= prev.Deadlocks ? (int)(dl.Value - prev.Deadlocks.Value) : 0;
                m["deadlocks_delta"] = delta;
                var q = _deadlockWindow.GetOrAdd(id, _ => new Queue<int>());
                lock (q) { q.Enqueue(delta); while (q.Count > DeadlockWindowPolls) q.Dequeue(); m["deadlocks_recent"] = q.Sum(); }
            }
        }
        _previous[id] = (nowUtc, batch ?? prev.Batch, dl ?? prev.Deadlocks);
    }

    private static double? ToDouble(object? v) =>
        v is null ? null : double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
}
