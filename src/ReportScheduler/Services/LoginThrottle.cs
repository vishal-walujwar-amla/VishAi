using System.Collections.Concurrent;

namespace ReportScheduler.Services;

/// <summary>
/// Slows down password guessing on the public sign-in page: after <see cref="MaxFailures"/> wrong passwords from one address
/// within <see cref="Window"/>, that address is locked out for <see cref="Lockout"/>. In-memory, per app instance.
/// </summary>
public sealed class LoginThrottle
{
    private sealed record Entry(int Failures, DateTime WindowStartUtc, DateTime? LockedUntilUtc);

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly Func<DateTime> _now;

    public int MaxFailures { get; }
    public TimeSpan Window { get; }
    public TimeSpan Lockout { get; }

    public LoginThrottle(int maxFailures = 5, TimeSpan? window = null, TimeSpan? lockout = null, Func<DateTime>? now = null)
    {
        MaxFailures = maxFailures;
        Window = window ?? TimeSpan.FromMinutes(10);
        Lockout = lockout ?? TimeSpan.FromMinutes(10);
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>How much longer this address is locked out (null = allowed to try).</summary>
    public TimeSpan? RemainingLockout(string key)
    {
        if (!_entries.TryGetValue(key, out var e) || e.LockedUntilUtc is not DateTime until) return null;
        var left = until - _now();
        if (left > TimeSpan.Zero) return left;
        _entries.TryRemove(key, out _);
        return null;
    }

    /// <param name="maxFailures">A different limit for this key (the whole address gets a higher one than one address + user name).</param>
    public void RecordFailure(string key, int? maxFailures = null)
    {
        var now = _now(); var max = maxFailures ?? MaxFailures;
        _entries.AddOrUpdate(key,
            _ => new Entry(1, now, max <= 1 ? now + Lockout : null),
            (_, e) =>
            {
                if (now - e.WindowStartUtc > Window) e = new Entry(0, now, null);
                var n = e.Failures + 1;
                return new Entry(n, e.WindowStartUtc, n >= max ? now + Lockout : null);
            });
    }

    /// <summary>Forgets every failure and lock (used by the local-only unlock). Returns how many entries were cleared.</summary>
    public int Clear() { var n = _entries.Count; _entries.Clear(); return n; }

    public void RecordSuccess(string key) => _entries.TryRemove(key, out _);
}
