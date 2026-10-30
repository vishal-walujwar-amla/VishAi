using System.Text.Json;
using System.Text.RegularExpressions;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Profiler;

public static class CallStatus
{
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
    public const string TimedOut = "TimedOut";
    public const string Running = "Running";
    public const string Incomplete = "Incomplete";
}

/// <summary>An entity tag written by application instrumentation: <c>/*vishai:entity=Order;op=Load;corr=abc*/</c> or the same text in CONTEXT_INFO.</summary>
public sealed record ParsedTag(string Entity, string Operation, string? Correlation);

/// <summary>Entity mapping and query fingerprints. Pure.</summary>
public static partial class EntityMatcher
{
    [GeneratedRegex(@"vishai:entity=(?<e>[A-Za-z0-9_.\-]{1,100});op=(?<o>[A-Za-z0-9_.\-]{1,100})(?:;corr=(?<c>[A-Za-z0-9_.:\-]{1,100}))?")]
    private static partial Regex TagRx();
    [GeneratedRegex(@"--[^\r\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CommentRx();
    [GeneratedRegex(@"N?'(?:[^']|'')*'")]
    private static partial Regex StringRx();
    [GeneratedRegex(@"(?<![\w@#])-?\d+(?:\.\d+)?")]
    private static partial Regex NumberRx();
    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRx();

    public static ParsedTag? ParseTag(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = TagRx().Match(text);
        return m.Success ? new ParsedTag(m.Groups["e"].Value, m.Groups["o"].Value, m.Groups["c"].Success ? m.Groups["c"].Value : null) : null;
    }

    /// <summary>The query an RPC of sp_executesql carries (its first N'...' argument), else the text itself.</summary>
    public static string QueryText(string? statement)
    {
        if (string.IsNullOrEmpty(statement)) return "";
        var i = statement.IndexOf("sp_executesql", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return statement;
        var m = StringRx().Match(statement, i);
        if (!m.Success) return statement;
        var v = m.Value; var start = v.StartsWith('N') ? 2 : 1;
        return v[start..^1].Replace("''", "'");
    }

    /// <summary>Normalised shape of a query: comments, literals and spacing removed, lower case. Parameters and identifiers stay.</summary>
    public static string Normalize(string? sql)
    {
        var s = CommentRx().Replace(sql ?? "", " ");
        s = StringRx().Replace(s, "?");
        s = NumberRx().Replace(s, "?");
        return SpaceRx().Replace(s, " ").Trim().ToLowerInvariant();
    }

    public static string Fingerprint(string? sql) => ProfilerText.Sha256(Normalize(sql))[..16];

    /// <summary>
    /// Decides which entity operation a captured SQL call belongs to. Order: instrumentation tag (direct), fingerprint mapping (configured), text anchor
    /// mapping (inferred from a configured pattern). Anything else is not an entity call and stays out of the profiler view.
    /// </summary>
    public static (string Entity, string Operation, string Basis, string? Correlation)? Match(string? statement, string? contextText, IReadOnlyList<ProfilerEntityMap> maps, bool tagsEnabled)
    {
        if (tagsEnabled)
        {
            var tag = ParseTag(statement) ?? ParseTag(contextText);
            if (tag is not null) return (tag.Entity, tag.Operation, "instrumented", tag.Correlation);
        }
        var query = QueryText(statement);
        if (query.Length == 0) return null;
        var fp = Fingerprint(query);
        foreach (var m in maps.Where(m => m.Enabled && m.Kind == "fingerprint"))
            if (string.Equals(m.Pattern.Trim(), fp, StringComparison.OrdinalIgnoreCase)) return (m.Entity, m.Operation, "configured fingerprint", null);
        foreach (var m in maps.Where(m => m.Enabled && m.Kind == "text" && m.Pattern.Trim().Length >= 6))
            if (query.Contains(m.Pattern.Trim(), StringComparison.OrdinalIgnoreCase)) return (m.Entity, m.Operation, "inferred from configured text", null);
        return null;
    }
}

/// <summary>
/// Turns the events of a capture into logical invocations. Pure and unit-tested.
/// Events of one request share an activity id (TRACK_CAUSALITY); inside it, module_start/module_end pairs form a call stack, so a selected procedure
/// that runs inside another selected procedure is a nested call of its parent, never a second invocation. The RPC completion event of a call adds its
/// CPU, reads, writes and result. Separate executions stay separate even when their text is identical.
/// </summary>
public static class CallGrouper
{
    public sealed record Result(List<ProfilerCall> Calls, int Excluded, List<string> Notes);

    private sealed class Frame
    {
        public int? ObjectId; public ProfilerCall? Call; public Detail? Detail;
    }

    public sealed class Detail
    {
        public List<(ProfilerCall Call, Detail D, int Depth)> Nested { get; } = new();
        public List<long> Statements { get; } = new();
        public List<object> Errors { get; } = new();
        public List<long> Events { get; } = new();
        public List<string> Notes { get; } = new();
        public bool Attention;
        public bool Ended;
        public long? RpcEventId;
        public long StatementCpu, StatementReads, StatementWrites;
    }

    /// <param name="selected">Selected procedures by object id.</param>
    /// <param name="running">True while the capture is still running: an unfinished call is "Running" instead of "Incomplete".</param>
    public static Result Group(IEnumerable<ProfilerEvent> events, IReadOnlyDictionary<int, ScopedProc> selected, IReadOnlyList<ProfilerEntityMap> maps, bool tags, bool running, DateTime nowUtc, bool derivedStarts = false)
    {
        var calls = new List<ProfilerCall>(); var excluded = 0; var notes = new List<string>();
        foreach (var act0 in events.GroupBy(e => e.Activity ?? ("seq:" + e.Seq)))
        {
            var act = derivedStarts ? WithDerivedStarts(act0.ToList()) : act0.ToList();
            var stack = new List<Frame>();
            var top = new List<(ProfilerCall Call, Detail D)>();
            ProfilerCall? entityRoot = null;
            foreach (var e in act.OrderBy(e => e.ActivitySeq).ThenBy(e => e.Seq))
            {
                switch (e.Kind)
                {
                    case "module_start":
                    {
                        var proc = e.ObjectId is int oid && selected.TryGetValue(oid, out var p) ? p : null;
                        var parent = stack.LastOrDefault(f => f.Call is not null);
                        var call = proc is null ? null : NewCall(e, proc);
                        var d = call is null ? null : new Detail();
                        d?.Events.Add(e.Id);
                        if (call is not null && d is not null)
                        {
                            if (parent is null) top.Add((call, d));
                            else parent.Detail!.Nested.Add((call, d, stack.Count));
                        }
                        stack.Add(new Frame { ObjectId = e.ObjectId, Call = call, Detail = d });
                        break;
                    }
                    case "module_end":
                    {
                        var i = stack.FindLastIndex(f => f.ObjectId == e.ObjectId);
                        if (i < 0)
                        {
                            // Started before the capture (or its start event was lost): the call exists, its start is unknown.
                            if (e.ObjectId is int oid && selected.TryGetValue(oid, out var p) && stack.All(f => f.Call is null))
                            {
                                var c = NewCall(e, p); var d = new Detail { Ended = true }; d.Events.Add(e.Id);
                                d.Notes.Add("Start not captured (began before the capture or the start event was lost).");
                                c.DurationUs = e.DurationUs; c.Rows = e.Rows; c.Utc = e.DurationUs is long du ? e.Utc.AddTicks(-du * 10) : e.Utc;
                                top.Add((c, d));
                            }
                            break;
                        }
                        var f = stack[i];
                        stack.RemoveRange(i, stack.Count - i);
                        if (f.Call is not null && f.Detail is not null)
                        {
                            f.Detail.Ended = true; f.Detail.Events.Add(e.Id);
                            f.Call.DurationUs = e.DurationUs; f.Call.Rows = e.Rows;
                        }
                        break;
                    }
                    case "sp_statement_completed":
                    {
                        var f = stack.LastOrDefault(x => x.Call is not null && x.ObjectId == e.ObjectId) ?? stack.LastOrDefault(x => x.Call is not null);
                        if (f?.Detail is null) { excluded++; break; }
                        f.Detail.Statements.Add(e.Id); f.Call!.Statements++;
                        f.Detail.StatementCpu += e.CpuUs ?? 0; f.Detail.StatementReads += e.Reads ?? 0; f.Detail.StatementWrites += e.Writes ?? 0;
                        break;
                    }
                    case "rpc_completed" when !string.Equals(e.ObjectName, "sp_executesql", StringComparison.OrdinalIgnoreCase):
                    {
                        var hit = top.LastOrDefault(t => t.D.RpcEventId is null && string.Equals(t.Call.ProcName, e.ObjectName, StringComparison.OrdinalIgnoreCase));
                        if (hit.Call is null)
                        {
                            // An RPC with the selected name but without module events of a selected object id: another schema's procedure of the same
                            // name, or module events were lost. Shown, with the schema marked as not confirmed.
                            var name = e.ObjectName ?? "";
                            var any = selected.Values.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                            if (any is null) { excluded++; break; }
                            var c = NewCall(e, any); var d = new Detail { Ended = true };
                            d.Notes.Add("Schema not confirmed: no module event of the selected object was captured for this RPC.");
                            c.Utc = e.DurationUs is long du ? e.Utc.AddTicks(-du * 10) : e.Utc;
                            hit = (c, d); top.Add(hit);
                        }
                        ApplyRpc(hit.Call, hit.D, e);
                        break;
                    }
                    case "rpc_completed":
                    case "sql_batch_completed":
                    {
                        // The collector matched the raw text against the mappings when it stored the event; unmatched SQL was never stored.
                        var st = StoredTag.Parse(e.Tag);
                        var tag = EntityMatcher.ParseTag(st.Tag);
                        if (tag is null) { excluded++; break; }
                        var adhoc = st.Basis == StoredTag.AdHoc;
                        var c = new ProfilerCall
                        {
                            SessionId = e.SessionId, Source = adhoc ? "sql" : "entity-sql", Entity = adhoc ? null : tag.Entity, Operation = adhoc ? null : tag.Operation, EntityBasis = adhoc ? null : st.Basis, Correlation = tag.Correlation,
                            Path = adhoc ? (e.Kind == "sql_batch_completed" ? "SQL batch" : "Parameterised SQL") : tag.Entity + "." + tag.Operation,
                            Utc = e.DurationUs is long du ? e.Utc.AddTicks(-du * 10) : e.Utc, App = e.App, Login = e.Login, Spid = e.Spid, Activity = e.Activity,
                            Fingerprint = st.Fingerprint, ParamsRedacted = e.Statement
                        };
                        var d = new Detail { Ended = true };
                        ApplyRpc(c, d, e);
                        entityRoot = c;
                        top.Add((c, d));
                        break;
                    }
                    case "error_reported":
                    {
                        var f = stack.LastOrDefault(x => x.Call is not null);
                        var d = f?.Detail ?? (top.Count > 0 ? top[^1].D : null);
                        if (d is null) { excluded++; break; }
                        d.Errors.Add(new { number = e.ErrorNumber, severity = e.Severity, message = e.Message, eventId = e.Id, line = e.Line, handled = e.Result == "intercepted" ? true : e.Result == "not intercepted" ? false : (bool?)null });
                        d.Events.Add(e.Id);
                        break;
                    }
                    case "attention":
                        foreach (var f in stack.Where(x => x.Detail is not null)) f.Detail!.Attention = true;
                        if (top.Count > 0) top[^1].D.Attention = true;
                        break;
                    default:
                        excluded++;
                        break;
                }
            }

            // Procedures called inside a mapped entity request belong to it (when correlated by the same activity).
            foreach (var (call, d) in top)
            {
                if (entityRoot is not null && entityRoot.Source == "entity-sql" && call != entityRoot && call.Source == "procedure")
                { call.Entity ??= entityRoot.Entity; call.Operation ??= entityRoot.Operation; call.EntityBasis ??= "same request as " + entityRoot.EntityBasis; call.Correlation ??= entityRoot.Correlation; }
                Finish(call, d, running, nowUtc);
                calls.Add(call);
            }
        }
        return new Result(calls, excluded, notes);
    }

    /// <summary>
    /// Engines without module_start (some Azure SQL Database builds): each module_end gets a derived start at (end − duration), and the events are put
    /// in time order (starts before ends at the same instant, outer calls before inner ones), so the call stack and nesting still come out right.
    /// </summary>
    internal static List<ProfilerEvent> WithDerivedStarts(List<ProfilerEvent> act)
    {
        if (act.Any(e => e.Kind == "module_start") || !act.Any(e => e.Kind == "module_end")) return act;
        var list = new List<(ProfilerEvent E, long T, int Order, long Dur)>();
        foreach (var e in act)
        {
            if (e.Kind == "module_end")
            {
                var dur = Math.Max(0, e.DurationUs ?? 0);
                var start = new ProfilerEvent { Id = e.Id, SessionId = e.SessionId, Seq = e.Seq, Utc = e.Utc.AddTicks(-dur * 10), Kind = "module_start", Activity = e.Activity, Spid = e.Spid, ObjectId = e.ObjectId, ObjectName = e.ObjectName, App = e.App, Login = e.Login, Host = e.Host, Tag = e.Tag };
                list.Add((start, start.Utc.Ticks, 0, -dur));      // longer (outer) call starts first
                list.Add((e, e.Utc.Ticks, 2, dur));               // shorter (inner) call ends first
            }
            else list.Add((e, e.Utc.Ticks, 1, 0));
        }
        var n = 0;
        return list.OrderBy(x => x.T).ThenBy(x => x.Order).ThenBy(x => x.Dur).ThenBy(x => x.E.Seq)
                   .Select(x => { var c = x.E; c.ActivitySeq = ++n; return c; }).ToList();
    }

    /// <summary>"dbo.A → dbo.B → (dbo.C, dbo.D)": the procedure and what it called, in call order.</summary>
    private static string PathOf(ProfilerCall c, Detail d)
    {
        var me = c.SchemaName + "." + c.ProcName;
        if (d.Nested.Count == 0) return me;
        var kids = d.Nested.Select(n => PathOf(n.Call, n.D)).ToList();
        return me + " → " + (kids.Count == 1 ? kids[0] : "(" + string.Join(", ", kids) + ")");
    }

    private static object Tree(ProfilerCall c, Detail d, int depth) => new
    {
        proc = c.SchemaName + "." + c.ProcName, objectId = c.ObjectId, startUtc = c.Utc, depth, durationUs = c.DurationUs, rows = c.Rows, status = c.Status,
        statements = d.Statements, nested = c.NestedCalls, children = d.Nested.Select(n => Tree(n.Call, n.D, n.Depth)).ToList()
    };

    private static ProfilerCall NewCall(ProfilerEvent e, ScopedProc p)
    {
        var tag = EntityMatcher.ParseTag(StoredTag.Parse(e.Tag).Tag);
        return new()
        {
            SessionId = e.SessionId, Source = "procedure", SchemaName = p.Schema, ProcName = p.Name, ObjectId = p.ObjectId, Utc = e.Utc,
            App = e.App, Login = e.Login, Spid = e.Spid, Activity = e.Activity,
            Correlation = tag?.Correlation, Entity = tag?.Entity, Operation = tag?.Operation, EntityBasis = tag is null ? null : "instrumented"
        };
    }

    private static void ApplyRpc(ProfilerCall c, Detail d, ProfilerEvent e)
    {
        d.RpcEventId = e.Id; d.Events.Add(e.Id); d.Ended = true;
        c.DurationUs = e.DurationUs; c.CpuUs = e.CpuUs; c.Reads = e.Reads; c.Writes = e.Writes; c.Rows = e.Rows ?? c.Rows;
        c.ParamsRedacted = e.Statement;
        if (e.Result is "Abort" or "2") d.Attention = true;
        if (e.Result is "Error" or "1") d.Errors.Add(new { number = (int?)null, severity = (int?)null, message = "The RPC completed with result Error.", eventId = e.Id, line = (int?)null, handled = (bool?)false });
        c.ErrorSummary = e.Result;
    }

    private static void Finish(ProfilerCall c, Detail d, bool running, DateTime now)
    {
        var rpcResult = c.ErrorSummary; c.ErrorSummary = null;
        var errs = d.Errors.Select(x => JsonSerializer.SerializeToElement(x)).ToList();
        string? firstMsg = errs.Select(x => x.TryGetProperty("message", out var m) ? m.GetString() : null).FirstOrDefault(x => !string.IsNullOrEmpty(x));
        // An error the client received (not intercepted by TRY/CATCH) means the call failed, even though the RPC itself reports OK.
        // When the engine does not say whether it was intercepted, the error is not assumed to be handled.
        var unhandled = errs.Count(x => !(x.TryGetProperty("handled", out var h) && h.ValueKind == JsonValueKind.True));
        var unknown = errs.Any(x => !x.TryGetProperty("handled", out var h) || h.ValueKind == JsonValueKind.Null);
        if (d.RpcEventId is not null)
        {
            c.MetricBasis = "rpc_completed: duration, CPU, reads, writes measured";
            c.Status = rpcResult switch { "Abort" or "2" => CallStatus.Cancelled, "Error" or "1" => CallStatus.Failed, _ => unhandled > 0 ? CallStatus.Failed : CallStatus.Completed };
        }
        else if (d.Ended)
        {
            c.Status = unhandled > 0 ? CallStatus.Failed : CallStatus.Completed;
            if (d.Statements.Count > 0) { c.CpuUs = d.StatementCpu; c.Reads = d.StatementReads; c.Writes = d.StatementWrites; c.MetricBasis = "module_end duration measured; CPU/reads/writes = sum of captured statements"; }
            else c.MetricBasis = "module_end: duration measured; CPU/reads not reported by this event";
        }
        else
        {
            c.MetricBasis = "no completion event";
            c.Status = d.Attention ? CallStatus.Cancelled : errs.Count > 0 ? CallStatus.Failed : running && (now - c.Utc).TotalMinutes < 30 ? CallStatus.Running : CallStatus.Incomplete;
            if (d.Statements.Count > 0) { c.CpuUs = d.StatementCpu; c.Reads = d.StatementReads; c.Writes = d.StatementWrites; }
        }
        if (d.Attention && c.Status == CallStatus.Completed && d.RpcEventId is null) c.Status = CallStatus.Cancelled;
        if (errs.Count > 0)
            c.ErrorSummary = ProfilerText.Clip((c.Status == CallStatus.Completed ? $"{errs.Count} error(s) handled by TRY/CATCH inside; the procedure returned normally. " : unknown ? "(whether TRY/CATCH handled it is not reported by this engine) " : "") + (firstMsg ?? "Error"), 1000);
        else if (c.Status == CallStatus.Cancelled) c.ErrorSummary = "Cancelled by the client (attention).";
        else if (c.Status == CallStatus.Incomplete) c.ErrorSummary = "No completion event was captured; the outcome is unknown.";
        c.MetricBasis = ProfilerText.Clip(c.MetricBasis, 150); c.EntityBasis = c.EntityBasis is null ? null : ProfilerText.Clip(c.EntityBasis, 100);
        foreach (var n in d.Nested) Finish(n.Call, n.D, running, now);
        c.NestedCalls = d.Nested.Count;
        if (c.ParamsRedacted is not null) c.ParamsRedacted = LiteralRedactor.Redact(c.ParamsRedacted, 3900);
        if (c.Source == "procedure") c.Path = ProfilerText.Clip(PathOf(c, d), 1000);
        c.DetailJson = JsonSerializer.Serialize(new { nested = d.Nested.Select(n => Tree(n.Call, n.D, n.Depth)).ToList(), statements = d.Statements, errors = d.Errors, events = d.Events, rpcEventId = d.RpcEventId, notes = d.Notes, attention = d.Attention });
    }
}

/// <summary>What the collector stores in <see cref="ProfilerEvent.Tag"/>: the instrumentation/entity tag, how it was matched, and the query fingerprint.</summary>
public readonly record struct StoredTag(string? Tag, string? Basis, string? Fingerprint)
{
    public static StoredTag Parse(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return default;
        var p = stored.Split('|');
        return new StoredTag(p[0].Length == 0 ? null : p[0], p.Length > 1 && p[1].Length > 0 ? p[1] : null, p.Length > 2 && p[2].Length > 0 ? p[2] : null);
    }

    public const string AdHoc = "ad-hoc SQL";

    public override string ToString() => $"{Tag}|{Basis}|{Fingerprint}";

    public static string For(string entity, string operation, string? correlation, string basis, string? fingerprint) =>
        new StoredTag($"vishai:entity={entity};op={operation}" + (string.IsNullOrEmpty(correlation) ? "" : ";corr=" + correlation), basis, fingerprint).ToString();
}
