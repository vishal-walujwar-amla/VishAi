using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>One user connection as read from sys.dm_exec_connections + sys.dm_exec_sessions at one poll. Counters are cumulative for the session.</summary>
public sealed record TrafficConn(
    int SessionId, long LoginKey, int AgeSec, string? ClientAddr, string? Host, string? Program, string? Login, string? Database,
    long PacketsIn, long PacketsOut, int PacketSize, long CpuMs, long LogicalReads, long Writes, bool Running, int IdleSec = 0, int OpenTran = 0);

/// <summary>
/// One client's connections at the last poll: how many, how many running a request, how many asleep for 10+ minutes, and how many asleep
/// while holding an open transaction (their locks stay until the application commits: the classic cause of blocking nobody can see).
/// </summary>
public readonly record struct LiveStat(int Sessions, int Active, int Idle10, int IdleTran, int MaxIdleSec, int MaxTranIdleSec)
{
    public const int IdleLongSec = 600;
    public LiveStat Add(TrafficConn c) => new(Sessions + 1, Active + (c.Running ? 1 : 0),
        Idle10 + (!c.Running && c.IdleSec >= IdleLongSec ? 1 : 0), IdleTran + (!c.Running && c.OpenTran > 0 ? 1 : 0),
        Math.Max(MaxIdleSec, c.Running ? 0 : c.IdleSec), Math.Max(MaxTranIdleSec, !c.Running && c.OpenTran > 0 ? c.IdleSec : 0));
}

/// <summary>The grouping of traffic: one client of one server, as far as SQL Server can tell them apart.</summary>
public readonly record struct TrafficKey(int TargetId, string ClientAddr, string Host, string Program, string Login, string Database)
{
    public static TrafficKey Of(int targetId, TrafficConn c) => new(targetId, Clip(c.ClientAddr, 64), Clip(c.Host, 128), Clip(c.Program, 128), Clip(c.Login, 128), Clip(c.Database, 128));
    private static string Clip(string? s, int n) { s = (s ?? "").Trim(); return s.Length <= n ? s : s[..n]; }
}

/// <summary>
/// Turns polls of cumulative session counters into per-client traffic per time bucket. Pure and single-threaded per target
/// (the collector calls it under a lock), so the rules are unit-tested:
/// <list type="bullet">
/// <item>the first poll of a server only takes a baseline (sessions open before the app started would otherwise count their whole life);</item>
/// <item>a session that appeared since the previous poll counts in full (all its traffic happened in between) and as one connect;</item>
/// <item>a session seen before counts the difference; a counter that went down (never expected) counts as zero;</item>
/// <item>a bucket is handed out once, when a poll falls into a later bucket (or at <see cref="FlushAll"/>).</item>
/// </list>
/// </summary>
public sealed class TrafficAccumulator
{
    private sealed record Snap(long PacketsIn, long PacketsOut, long Cpu, long Reads, long Writes);

    private sealed class Agg
    {
        public long PacketsIn, PacketsOut, BytesIn, BytesOut, Cpu, Reads, Writes;
        public int Connects, Sessions, Active, Samples;
    }

    private sealed class TargetState
    {
        public Dictionary<(int, long), Snap> Sessions = new();
        public DateTime? LastPollUtc;
        public DateTime BucketUtc;
        public Dictionary<TrafficKey, Agg> Buckets = new();
        /// <summary>The connections open at the last successful poll, per client: what "open now" shows.</summary>
        public Dictionary<TrafficKey, LiveStat> Live = new();
        public DateTime? LiveUtc;
    }

    /// <summary>One client's connections open at the last poll of its server.</summary>
    public sealed record LiveRow(TrafficKey Key, int Sessions, int Active, DateTime SeenUtc, LiveStat Stat = default);

    /// <summary>The connections open right now on every server polled successfully within <paramref name="maxAge"/>.</summary>
    public List<LiveRow> Live(DateTime nowUtc, TimeSpan maxAge)
    {
        lock (_gate)
        {
            var list = new List<LiveRow>();
            foreach (var st in _targets.Values)
                if (st.LiveUtc is { } at && nowUtc - at <= maxAge)
                    foreach (var (k, n) in st.Live) list.Add(new LiveRow(k, n.Sessions, n.Active, at, n));
            return list;
        }
    }

    private readonly Dictionary<int, TargetState> _targets = new();
    private readonly object _gate = new();
    public TimeSpan BucketSize { get; }

    public TrafficAccumulator(TimeSpan bucketSize)
    {
        BucketSize = bucketSize < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : bucketSize;
    }

    public DateTime BucketOf(DateTime utc) => new(utc.Ticks - utc.Ticks % BucketSize.Ticks, DateTimeKind.Utc);

    /// <summary>Applies one poll of one server. Returns the rows of buckets that closed (usually none, one row per client every 5 minutes).</summary>
    public List<TrafficBucket> Apply(int targetId, IReadOnlyCollection<TrafficConn> conns, DateTime nowUtc)
    {
        lock (_gate)
        {
            var closed = new List<TrafficBucket>();
            if (!_targets.TryGetValue(targetId, out var st)) _targets[targetId] = st = new TargetState { BucketUtc = BucketOf(nowUtc) };
            var bucket = BucketOf(nowUtc);
            if (bucket != st.BucketUtc)
            {
                closed.AddRange(Rows(targetId, st));
                st.Buckets.Clear();
                st.BucketUtc = bucket;
            }

            var first = st.LastPollUtc is null;
            var since = first ? 0 : Math.Max(0, (nowUtc - st.LastPollUtc!.Value).TotalSeconds);
            var seen = new Dictionary<(int, long), Snap>(conns.Count);
            var perKey = new Dictionary<TrafficKey, LiveStat>();
            foreach (var c in conns)
            {
                var id = (c.SessionId, c.LoginKey);
                if (seen.ContainsKey(id)) continue;   // MARS or a duplicate row: count a session once
                var snap = new Snap(c.PacketsIn, c.PacketsOut, c.CpuMs, c.LogicalReads, c.Writes);
                seen[id] = snap;

                var key = TrafficKey.Of(targetId, c);
                if (!st.Buckets.TryGetValue(key, out var a)) st.Buckets[key] = a = new Agg();
                perKey[key] = perKey.GetValueOrDefault(key).Add(c);

                long dIn, dOut, dCpu, dReads, dWrites;
                if (st.Sessions.TryGetValue(id, out var prev))
                {
                    dIn = Pos(c.PacketsIn - prev.PacketsIn); dOut = Pos(c.PacketsOut - prev.PacketsOut);
                    dCpu = Pos(c.CpuMs - prev.Cpu); dReads = Pos(c.LogicalReads - prev.Reads); dWrites = Pos(c.Writes - prev.Writes);
                }
                else if (!first && c.AgeSec <= since + 10)
                {
                    // Opened since the previous poll: everything it did happened in between.
                    dIn = Pos(c.PacketsIn); dOut = Pos(c.PacketsOut); dCpu = Pos(c.CpuMs); dReads = Pos(c.LogicalReads); dWrites = Pos(c.Writes);
                    a.Connects++;
                }
                else
                {
                    // Baseline: open before we started watching (or missed by a failed poll), its past is not this bucket's traffic.
                    dIn = dOut = dCpu = dReads = dWrites = 0;
                }
                var size = Math.Max(512, c.PacketSize);
                a.PacketsIn += dIn; a.PacketsOut += dOut; a.BytesIn += dIn * size; a.BytesOut += dOut * size;
                a.Cpu += dCpu; a.Reads += dReads; a.Writes += dWrites;
            }
            foreach (var (key, n) in perKey)
            {
                var a = st.Buckets[key];
                a.Samples++;
                a.Sessions = Math.Max(a.Sessions, n.Sessions);
                a.Active = Math.Max(a.Active, n.Active);
            }
            st.Sessions = seen;
            st.LastPollUtc = nowUtc;
            st.Live = perKey;
            st.LiveUtc = nowUtc;
            return closed;
        }
    }

    /// <summary>A failed poll: the next successful one takes a new baseline instead of charging the gap to whoever is connected then.</summary>
    public void MarkFailed(int targetId)
    {
        lock (_gate)
        {
            if (_targets.TryGetValue(targetId, out var st)) { st.Sessions.Clear(); st.LastPollUtc = null; st.Live = new(); st.LiveUtc = null; }
        }
    }

    /// <summary>Hands out every open bucket (host stopping). The open buckets restart empty; readers SUM, so a later row with the same key adds up.</summary>
    public List<TrafficBucket> FlushAll()
    {
        lock (_gate)
        {
            var rows = new List<TrafficBucket>();
            foreach (var (id, st) in _targets) { rows.AddRange(Rows(id, st)); st.Buckets.Clear(); }
            return rows;
        }
    }

    /// <summary>A copy of the open buckets, so the dashboard shows the last minutes before they are written.</summary>
    public List<TrafficBucket> Snapshot()
    {
        lock (_gate) return _targets.SelectMany(t => Rows(t.Key, t.Value)).ToList();
    }

    /// <summary>Drops servers that are no longer monitored (their open bucket is handed out first).</summary>
    public List<TrafficBucket> RetainOnly(ISet<int> ids)
    {
        lock (_gate)
        {
            var rows = new List<TrafficBucket>();
            foreach (var id in _targets.Keys.Where(k => !ids.Contains(k)).ToList())
            {
                rows.AddRange(Rows(id, _targets[id]));
                _targets.Remove(id);
            }
            return rows;
        }
    }

    private static long Pos(long v) => v > 0 ? v : 0;

    private static IEnumerable<TrafficBucket> Rows(int targetId, TargetState st) =>
        st.Buckets.Where(kv => kv.Value.Samples > 0).Select(kv => new TrafficBucket
        {
            TargetId = targetId, BucketUtc = st.BucketUtc,
            ClientAddr = kv.Key.ClientAddr, HostName = kv.Key.Host, ProgramName = kv.Key.Program, LoginName = kv.Key.Login, DatabaseName = kv.Key.Database,
            PacketsIn = kv.Value.PacketsIn, PacketsOut = kv.Value.PacketsOut, BytesIn = kv.Value.BytesIn, BytesOut = kv.Value.BytesOut,
            CpuMs = kv.Value.Cpu, LogicalReads = kv.Value.Reads, Writes = kv.Value.Writes,
            Connects = kv.Value.Connects, Sessions = kv.Value.Sessions, Active = kv.Value.Active, Samples = kv.Value.Samples,
        }).ToList();
}
