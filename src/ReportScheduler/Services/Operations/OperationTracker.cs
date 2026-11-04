using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Operations;

/// <summary>What the browser shows for one running operation. All times are milliseconds.</summary>
public sealed class OpDto
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
    public string State { get; set; } = "running";           // running | attention (waiting for a person; nothing runs) | done | failed | stopped
    public long ElapsedMs { get; set; }
    public long? ExpectedMs { get; set; }
    public long? RemainingMs { get; set; }
    /// <summary>True when the work is taking longer than the estimate, so "time left" can not be promised.</summary>
    public bool Overrun { get; set; }
    public int? Percent { get; set; }
    public int? Step { get; set; }
    public int? Total { get; set; }
    public string? Message { get; set; }
    public string? Link { get; set; }
    public string? Error { get; set; }
}

/// <summary>Pure time-left rule shared by every operation (and mirrored in progress.js). Unit-tested.</summary>
public static class Eta
{
    /// <summary>
    /// With real progress (a percentage) the rate so far gives the time left; with only a typical duration, time left is that duration minus the time spent.
    /// Past the typical duration there is no honest "time left": the caller shows "taking longer than usual".
    /// </summary>
    public static (long? Remaining, bool Overrun) Compute(long elapsedMs, long? expectedMs, int? percent)
    {
        if (percent is > 0 and < 100 && elapsedMs >= 2000)
        {
            var byRate = (long)(elapsedMs * (100.0 - percent.Value) / percent.Value);
            if (expectedMs is > 0)
            {
                var byTypical = Math.Max(0, expectedMs.Value - elapsedMs);
                // trust the measured rate more as the work advances, the typical duration at the start
                var w = percent.Value / 100.0;
                return ((long)(byRate * w + byTypical * (1 - w)), false);
            }
            return (byRate, false);
        }
        if (expectedMs is > 0)
        {
            if (elapsedMs > expectedMs * 1.15) return (null, true);
            return (Math.Max(0, expectedMs.Value - elapsedMs), false);
        }
        return (null, false);
    }

    public static long? Median(IEnumerable<long> values)
    {
        var v = values.Where(x => x > 0).OrderBy(x => x).ToArray();
        if (v.Length == 0) return null;
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }
}

/// <summary>
/// Keeps what the application is busy with, so VishAI can show a status and the time left for anything slow: a one-click investigation, a scan, a multi-server run, an import.
/// In memory and per process; scheduled and queued jobs are read from their run tables by <see cref="OperationsApi"/> instead.
/// </summary>
public sealed class OperationTracker
{
    internal sealed class Op
    {
        public string Id = "", Name = "", Label = "", Owner = "", Kind = "";
        public DateTime StartedUtc = DateTime.UtcNow, FinishedUtc;
        public long? ExpectedMs; public int? Percent, Step, Total; public string? Message, Link, Error; public string State = "running";
    }

    private static readonly Regex IdRule = new(@"^[A-Za-z0-9_\-:.]{6,64}$", RegexOptions.Compiled);
    private readonly ConcurrentDictionary<string, Op> _ops = new();
    private readonly ConcurrentDictionary<string, Queue<long>> _history = new();
    private readonly Func<DateTime> _now;
    public OperationTracker(Func<DateTime>? now = null) { _now = now ?? (() => DateTime.UtcNow); }

    public static bool ValidId(string? id) => id is not null && IdRule.IsMatch(id);

    /// <summary>How long this kind of operation took the last few times (middle value), or null the first time.</summary>
    public long? Typical(string name) => _history.TryGetValue(name, out var q) ? Eta.Median(q.ToArray()) : null;

    private void Remember(string name, long ms)
    {
        var q = _history.GetOrAdd(name, _ => new Queue<long>());
        lock (q) { q.Enqueue(ms); while (q.Count > 12) q.Dequeue(); }
    }

    public OpScope Begin(string id, string name, string label, string? owner, string kind = "task", long? expectedMs = null, string? link = null)
    {
        Sweep();
        var op = new Op { Id = id, Name = name, Label = label, Owner = owner ?? "", Kind = kind, StartedUtc = _now(), ExpectedMs = expectedMs ?? Typical(name), Link = link };
        _ops[id] = op;
        return new OpScope(this, op);
    }

    /// <summary>The scope for a request that carries an X-VishAi-Op header, or a harmless no-op scope when it does not.</summary>
    public OpScope BeginFor(HttpContext http, string name, string label, string kind = "task", long? expectedMs = null)
    {
        var id = http.Request.Headers["X-VishAi-Op"].ToString();
        return ValidId(id) ? Begin(id, name, label, http.User.Identity?.Name, kind, expectedMs) : OpScope.None;
    }

    /// <summary>Updates an operation another part of the process started (a queued job reporting how far it is).</summary>
    public void Update(string id, int? percent = null, int? step = null, int? total = null, string? message = null)
    {
        if (!_ops.TryGetValue(id, out var o)) return;
        if (percent is not null) o.Percent = Math.Clamp(percent.Value, 0, 100);
        if (step is not null) o.Step = step; if (total is not null) o.Total = total; if (message is not null) o.Message = message;
        if (percent is null && o.Step is > 0 && o.Total is > 0) o.Percent = Math.Clamp(o.Step.Value * 100 / o.Total.Value, 0, 99);
    }

    internal void Finish(Op o, bool ok, string? error)
    {
        o.FinishedUtc = _now(); o.State = ok ? "done" : "failed"; o.Error = error; o.Percent = ok ? 100 : o.Percent;
        if (ok && o.Name.Length > 0) Remember(o.Name, (long)(o.FinishedUtc - o.StartedUtc).TotalMilliseconds);
    }

    private void Sweep()
    {
        var now = _now();
        foreach (var kv in _ops)
            if ((kv.Value.State != "running" && now - kv.Value.FinishedUtc > TimeSpan.FromSeconds(30)) || now - kv.Value.StartedUtc > TimeSpan.FromHours(3)) _ops.TryRemove(kv.Key, out _);
    }

    public OpDto? Find(string id) => _ops.TryGetValue(id, out var o) ? ToDto(o) : null;

    /// <summary>What a person may see: their own operations (administrators see everyone's), running ones and ones that ended a few seconds ago.</summary>
    public List<OpDto> Active(string? user, bool isAdmin)
    {
        Sweep();
        var now = _now();
        return _ops.Values.Where(o => (isAdmin || string.Equals(o.Owner, user, StringComparison.OrdinalIgnoreCase)) && (o.State == "running" || now - o.FinishedUtc < TimeSpan.FromSeconds(8)))
                          .OrderBy(o => o.StartedUtc).Select(ToDto).ToList();
    }

    private OpDto ToDto(Op o)
    {
        var end = o.State == "running" ? _now() : o.FinishedUtc;
        var elapsed = (long)Math.Max(0, (end - o.StartedUtc).TotalMilliseconds);
        var (rem, over) = o.State == "running" ? Eta.Compute(elapsed, o.ExpectedMs, o.Percent) : (0L, false);
        return new OpDto { Id = o.Id, Kind = o.Kind, Label = o.Label, State = o.State, ElapsedMs = elapsed, ExpectedMs = o.ExpectedMs, RemainingMs = rem, Overrun = over, Percent = o.Percent, Step = o.Step, Total = o.Total, Message = o.Message, Link = o.Link, Error = o.Error };
    }

    public sealed class OpScope : IDisposable
    {
        public static readonly OpScope None = new(null, null);
        private readonly OperationTracker? _t; private readonly Op? _o; private bool _failed; private string? _error;
        internal OpScope(OperationTracker? t, Op? o) { _t = t; _o = o; }
        public bool Active => _o is not null;
        public string? Id => _o?.Id;
        public void Report(int? percent = null, int? step = null, int? total = null, string? message = null) { if (_o is not null) _t!.Update(_o.Id, percent, step, total, message); }
        public void Fail(string? error) { _failed = true; _error = error; }
        public void Dispose() { if (_o is not null && _o.State == "running") _t!.Finish(_o, !_failed, _error); }
    }
}
