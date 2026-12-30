using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Audit;

/// <summary>
/// Fingerprints of statement text, in the forms the security investigation reads them back: Query Store keeps each statement on its own, without the
/// comment in front of it and with a parameter list "(@p int)" in front for parameterised calls; the plan cache and sessions keep the whole batch; every
/// source is read as LEFT(text, 8000). Pure and unit-tested.
/// </summary>
public static class OwnText
{
    /// <summary>Characters each statement source keeps (the investigation reads LEFT(text, 8000)).</summary>
    public const int SourceCut = 8000;
    /// <summary>Longest batch split into statements; longer ones are only fingerprinted whole (and cut).</summary>
    public const int MaxParse = 400_000;
    public const int MaxStatementsPerBatch = 300;

    /// <summary>The text as compared: parameter list and leading comments removed, whitespace collapsed, a final semicolon dropped.</summary>
    public static string Normalise(string text)
    {
        var t = text.AsSpan();
        while (true)
        {
            t = t.TrimStart();
            if (t.StartsWith("/*")) { var end = t.IndexOf("*/"); if (end < 0) return ""; t = t[(end + 2)..]; continue; }
            if (t.StartsWith("--")) { var nl = t.IndexOfAny('\n', '\r'); if (nl < 0) return ""; t = t[(nl + 1)..]; continue; }
            if (t.StartsWith("(@") && ParamListEnd(t) is var p and > 0) { t = t[p..]; continue; }
            break;
        }
        var sb = new StringBuilder(t.Length);
        var space = false;
        foreach (var ch in t)
        {
            if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        while (sb.Length > 0 && (sb[^1] == ';' || sb[^1] == ' ')) sb.Length--;
        return sb.ToString();
    }

    /// <summary>End of a "(@a int,@b nvarchar(10))" parameter list (balanced brackets), or -1.</summary>
    private static int ParamListEnd(ReadOnlySpan<char> t)
    {
        var depth = 0;
        for (var i = 0; i < t.Length && i < 20_000; i++)
        {
            if (t[i] == '(') depth++;
            else if (t[i] == ')' && --depth == 0) return i + 1;
            else if (t[i] == '\'') return -1;   // a literal: not a parameter list
        }
        return -1;
    }

    /// <summary>First 16 bytes of SHA-256 of the normalised text; null for empty text.</summary>
    public static (ulong, ulong)? Key(string text)
    {
        var n = Normalise(text);
        if (n.Length == 0) return null;
        Span<byte> h = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(n), h);
        return (BitConverter.ToUInt64(h[..8]), BitConverter.ToUInt64(h[8..16]));
    }

    public static byte[] ToBytes((ulong A, ulong B) k) { var b = new byte[16]; BitConverter.TryWriteBytes(b.AsSpan(0, 8), k.A); BitConverter.TryWriteBytes(b.AsSpan(8, 8), k.B); return b; }
    public static (ulong, ulong) FromBytes(byte[] b) => (BitConverter.ToUInt64(b, 0), BitConverter.ToUInt64(b, 8));

    /// <summary>Every fingerprint under which a statement source may show this batch: whole, cut at 8000, and each statement in it (also cut).</summary>
    public static HashSet<(ulong, ulong)> KeysOf(string batch)
    {
        var keys = new HashSet<(ulong, ulong)>();
        void Add(string s)
        {
            if (Key(s) is { } k) keys.Add(k);
            if (s.Length > SourceCut && Key(s[..SourceCut]) is { } c) keys.Add(c);
        }
        Add(batch);
        if (batch.Length > MaxParse) return keys;
        try
        {
            var parser = new TSql160Parser(true);
            using var reader = new StringReader(batch);
            var tree = parser.Parse(reader, out var errors);
            if (errors.Count > 0 || tree is null) return keys;
            var v = new StatementCollector();
            tree.Accept(v);
            foreach (var st in v.Statements.Take(MaxStatementsPerBatch))
                if (st.StartOffset >= 0 && st.FragmentLength > 0 && st.StartOffset + st.FragmentLength <= batch.Length)
                    Add(batch.Substring(st.StartOffset, st.FragmentLength));
        }
        catch (Exception) { /* fingerprinted whole only */ }
        return keys;
    }

    private sealed class StatementCollector : TSqlFragmentVisitor
    {
        public readonly List<TSqlStatement> Statements = new();
        public override void Visit(TSqlStatement node) { Statements.Add(node); base.Visit(node); }
    }
}

/// <summary>
/// Remembers a fingerprint (never the text) of every statement this app sends to a monitored server, in <c>rpt.OwnStatements</c>, so the security
/// investigation can leave VishAi's own monitoring, scans, console and toolkit queries out of its report however the server stored them
/// (2026-12-30: "investigation should not show VishAi queries, because we flag it to the application team"). It listens to SqlClient's diagnostic events,
/// so every module is covered without changing it. Only texts sent through this app are recorded, so an attacker cannot add one; a statement merely
/// shaped like ours is still reported.
/// </summary>
public sealed class OwnStatementLog : BackgroundService, IObserver<DiagnosticListener>
{
    public const int RetentionDays = 120;
    private const int MaxRecent = 200_000;

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<OwnStatementLog> _log;
    private readonly string? _appServer, _appDb;
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(20_000) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly ConcurrentDictionary<(ulong, ulong), DateTime> _seenBatches = new();   // batch fingerprint -> day last recorded
    private readonly ConcurrentDictionary<(ulong, ulong), byte> _recent = new();            // keys recorded since the last load
    private readonly ConcurrentQueue<(ulong, ulong)> _pending = new();
    private readonly List<IDisposable> _subs = new();
    private HashSet<(ulong, ulong)>? _loaded; private DateTime _loadedUtc;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    public OwnStatementLog(IServiceScopeFactory scopes, IConfiguration config, ILogger<OwnStatementLog> log)
    {
        _scopes = scopes; _log = log;
        try
        {
            var b = new SqlConnectionStringBuilder(config.GetConnectionString("SchedulerDb") ?? "");
            _appServer = b.DataSource; _appDb = b.InitialCatalog;
        }
        catch (Exception) { }
        _subs.Add(DiagnosticListener.AllListeners.Subscribe(this));
    }

    /// <summary>Statements recorded but not yet written (for tests and the investigation's note).</summary>
    public int PendingCount => _pending.Count + _queue.Reader.Count;

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener l)
    {
        if (l.Name != "SqlClientDiagnosticListener") return;
        lock (_subs) _subs.Add(l.Subscribe(new CommandObserver(this), name => name.EndsWith("WriteCommandBefore", StringComparison.Ordinal)));
    }
    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<DiagnosticListener>.OnError(Exception error) { }

    private sealed class CommandObserver(OwnStatementLog log) : IObserver<KeyValuePair<string, object?>>
    {
        private static readonly ConcurrentDictionary<Type, PropertyInfo?> Prop = new();
        public void OnNext(KeyValuePair<string, object?> e)
        {
            try
            {
                if (e.Value is null) return;
                var p = Prop.GetOrAdd(e.Value.GetType(), t => t.GetProperty("Command"));
                if (p?.GetValue(e.Value) is SqlCommand c) log.Observe(c);
            }
            catch (Exception) { /* never disturb the command */ }
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    /// <summary>Called for every command this process sends.</summary>
    internal void Observe(SqlCommand c)
    {
        if (c.CommandType != System.Data.CommandType.Text || string.IsNullOrWhiteSpace(c.CommandText)) return;
        var conn = c.Connection;
        if (conn is not null && IsAppDatabase(conn.DataSource, conn.Database)) return;   // the app's own database: EF and Hangfire, never investigated as a client
        Record(c.CommandText);
    }

    internal bool IsAppDatabase(string? server, string? database) =>
        _appDb is { Length: > 0 } && string.Equals(server, _appServer, StringComparison.OrdinalIgnoreCase) && string.Equals(database, _appDb, StringComparison.OrdinalIgnoreCase);

    /// <summary>Records a text this app sent (also used for texts from the audit trail at start-up).</summary>
    public void Record(string text)
    {
        if (OwnText.Key(text) is not { } bk) return;
        var today = DateTime.UtcNow.Date;
        if (_seenBatches.TryGetValue(bk, out var day) && day == today) return;
        if (_seenBatches.Count > MaxRecent) _seenBatches.Clear();
        _seenBatches[bk] = today;
        _queue.Writer.TryWrite(text);
    }

    /// <summary>Waits until everything recorded so far has been fingerprinted (tests).</summary>
    internal async Task DrainAsync(CancellationToken ct)
    {
        while (_queue.Reader.TryRead(out var t)) Fingerprint(t);
        await FlushAsync(ct);
    }

    private void Fingerprint(string text)
    {
        foreach (var k in OwnText.KeysOf(text))
        {
            if (_recent.Count < MaxRecent) _recent.TryAdd(k, 0);
            _pending.Enqueue(k);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await SeedFromAuditAsync(stop); } catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Own statements: reading the audit trail failed"); }
        var lastPrune = DateTime.MinValue;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
                wait.CancelAfter(TimeSpan.FromSeconds(10));
                try { await _queue.Reader.WaitToReadAsync(wait.Token); } catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
                while (_queue.Reader.TryRead(out var t)) Fingerprint(t);
                await FlushAsync(stop);
                if (DateTime.UtcNow - lastPrune > TimeSpan.FromDays(1)) { await PruneAsync(stop); lastPrune = DateTime.UtcNow; }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Own statements: saving fingerprints failed"); await Task.Delay(TimeSpan.FromSeconds(30), stop).ContinueWith(_ => { }); }
        }
    }

    /// <summary>Console, toolkit, DBA action and AI statements of the last <see cref="RetentionDays"/> days, so queries run before this log existed are known too.</summary>
    private async Task SeedFromAuditAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var since = DateTime.UtcNow.AddDays(-RetentionDays);
        var texts = await db.MonitorAudit.AsNoTracking().Where(a => a.WhenUtc >= since && a.Statement != null && a.Statement != "")
            .OrderByDescending(a => a.Id).Select(a => a.Statement!).Take(20_000).ToListAsync(ct);
        foreach (var t in texts.Distinct()) Record(t);
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        while (!_pending.IsEmpty) await FlushOnceAsync(ct);
    }

    private async Task FlushOnceAsync(CancellationToken ct)
    {
        var batch = new HashSet<(ulong, ulong)>();
        while (batch.Count < 20_000 && _pending.TryDequeue(out var k)) batch.Add(k);
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        foreach (var chunk in batch.Chunk(400))
        {
            var ps = new List<SqlParameter> { new("@now", System.Data.SqlDbType.DateTime2) { Value = now } };
            var values = new StringBuilder();
            for (var i = 0; i < chunk.Length; i++)
            {
                if (i > 0) values.Append(',');
                values.Append("(@k").Append(i).Append(')');
                ps.Add(new SqlParameter("@k" + i, System.Data.SqlDbType.Binary, 16) { Value = OwnText.ToBytes(chunk[i]) });
            }
            var sql = $"""
                MERGE rpt.OwnStatements WITH (HOLDLOCK) AS t
                USING (SELECT DISTINCT k FROM (VALUES {values}) v(k)) AS s ON t.KeyHash = s.k
                WHEN MATCHED AND t.LastUtc < DATEADD(DAY, -1, @now) THEN UPDATE SET LastUtc = @now
                WHEN NOT MATCHED THEN INSERT (KeyHash, FirstUtc, LastUtc) VALUES (s.k, @now, @now);
                """;
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () => await db.Database.ExecuteSqlRawAsync(sql, ps.Cast<object>().ToArray(), ct));
        }
    }

    private async Task PruneAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("DELETE TOP (50000) FROM rpt.OwnStatements WHERE LastUtc < DATEADD(DAY, -" + RetentionDays + ", SYSUTCDATETIME());", ct);
    }

    /// <summary>
    /// A test for "VishAi sent this": fingerprints from the database (re-read at most once a minute) plus those recorded since. Null when the log cannot be read;
    /// the investigation then says so instead of claiming it checked.
    /// </summary>
    public async Task<Func<string, bool>?> MatcherAsync(CancellationToken ct)
    {
        await _loadLock.WaitAsync(ct);
        try
        {
            if (_loaded is null || DateTime.UtcNow - _loadedUtc > TimeSpan.FromMinutes(1))
            {
                while (_queue.Reader.TryRead(out var t)) Fingerprint(t);
                await FlushAsync(ct);
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var set = new HashSet<(ulong, ulong)>();
                var conn = db.Database.GetDbConnection();
                await db.Database.OpenConnectionAsync(ct);
                try
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT KeyHash FROM rpt.OwnStatements";
                    cmd.CommandTimeout = 120;
                    await using var rd = await cmd.ExecuteReaderAsync(ct);
                    while (await rd.ReadAsync(ct)) set.Add(OwnText.FromBytes((byte[])rd.GetValue(0)));
                }
                finally { await db.Database.CloseConnectionAsync(); }
                _loaded = set; _loadedUtc = DateTime.UtcNow; _recent.Clear();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Own statements: could not read the fingerprints");
            if (_loaded is null) return null;
        }
        finally { _loadLock.Release(); }
        var loaded = _loaded!; var recent = _recent;
        return text => OwnText.Key(text) is { } k && (loaded.Contains(k) || recent.ContainsKey(k));
    }

    public override void Dispose()
    {
        lock (_subs) { foreach (var s in _subs) s.Dispose(); _subs.Clear(); }
        base.Dispose();
    }
}
