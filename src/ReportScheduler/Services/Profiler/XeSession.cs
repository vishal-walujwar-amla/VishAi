using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ReportScheduler.Services.Profiler;

/// <summary>A procedure chosen for capture, resolved in the selected database.</summary>
public sealed record ScopedProc(string Schema, string Name, int ObjectId);

/// <summary>What one capture records. Stored as JSON on the session row; nothing outside it is ever captured.</summary>
public sealed class CaptureScope
{
    public string Mode { get; set; } = "standard";
    /// <summary>Every stored procedure of the selected database (the default when nothing narrower is chosen). Still one database only.</summary>
    public bool AllProcedures { get; set; }
    /// <summary>Also parameterised SQL (sp_executesql) and SQL batches sent to the selected database.</summary>
    public bool IncludeSql { get; set; }
    /// <summary>The engine has no module_start: call starts are derived from module_end and its duration.</summary>
    public bool DerivedStarts { get; set; }
    /// <summary>Selected procedures; in <see cref="AllProcedures"/> mode, the procedures seen so far (resolved by the collector).</summary>
    public List<ScopedProc> Procedures { get; set; } = new();
    /// <summary>Focused mode: procedures whose statements are captured (a subset of <see cref="Procedures"/>).</summary>
    public List<string> FocusProcedures { get; set; } = new();
    public List<int> EntityMapIds { get; set; } = new();
    /// <summary>Capture calls tagged by application instrumentation (<c>/*vishai:entity=...*/</c>, see <see cref="EntityTags"/>).</summary>
    public bool EntityTags { get; set; }
    public string? AppName { get; set; }
    public string? Login { get; set; }
    public int? SessionId { get; set; }
    public string? Correlation { get; set; }
    public int Minutes { get; set; } = 15;
    public int MaxEvents { get; set; } = 50_000;
    /// <summary>View threshold for successful calls only; failed, cancelled and incomplete calls are always shown.</summary>
    public long MinDurationUs { get; set; }
    /// <summary>Focused mode only: record plan handles and query hashes so cached plans can be fetched afterwards (no showplan event).</summary>
    public bool CollectPlans { get; set; }
}

/// <summary>What the engine supports, discovered on the real server before a capture is built.</summary>
public sealed class XeCapabilities
{
    public string Platform { get; set; } = "";
    public int EngineEdition { get; set; }
    public bool DatabaseScoped { get; set; }
    public int DatabaseId { get; set; }
    public string DatabaseName { get; set; } = "";
    public string? Version { get; set; }
    public int Major { get; set; }
    public int Compatibility { get; set; }
    public HashSet<string> Events { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Actions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>"event.field" for customizable fields (collect_statement, collect_output_parameters...).</summary>
    public HashSet<string> Customizable { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CanCreateSession { get; set; }
    public bool CanReadState { get; set; }
    public bool CanViewDefinition { get; set; }
    public string? QueryStore { get; set; }
    public List<string> Problems { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public string? Login { get; set; }
    public string? DatabaseUser { get; set; }

    /// <summary>The GRANT statements this login is missing, for this engine (run by an administrator). Empty when nothing is missing.</summary>
    public string GrantScript()
    {
        string Q(string? n) => "[" + (n ?? "?").Replace("]", "]]") + "]";
        var lines = new List<string>();
        if (DatabaseScoped)
        {
            if (!CanCreateSession) lines.Add($"GRANT ALTER ANY DATABASE EVENT SESSION TO {Q(DatabaseUser)};");
            if (!CanReadState) lines.Add($"GRANT VIEW DATABASE STATE TO {Q(DatabaseUser)};");
            if (!CanViewDefinition) lines.Add($"GRANT VIEW DEFINITION TO {Q(DatabaseUser)};");
            return lines.Count == 0 ? "" : $"-- Azure SQL Database: run in the database {Q(DatabaseName)} (not master) as its administrator\n" + string.Join("\n", lines);
        }
        if (!CanCreateSession) lines.Add($"GRANT ALTER ANY EVENT SESSION TO {Q(Login)};");
        if (!CanReadState) lines.Add($"GRANT VIEW SERVER STATE TO {Q(Login)};");
        var db = new List<string>();
        if (!CanViewDefinition) db.Add($"GRANT VIEW DEFINITION TO {Q(DatabaseUser)};");
        if (lines.Count == 0 && db.Count == 0) return "";
        return $"-- {Platform}: run as a sysadmin\n" + (lines.Count > 0 ? "USE [master];\n" + string.Join("\n", lines) + "\n" : "") + (db.Count > 0 ? $"USE {Q(DatabaseName)};\n" + string.Join("\n", db) : "");
    }

    public bool Has(string ev) => Events.Contains(ev);
}

/// <summary>Builds the Extended Events session for a capture. Pure, so every predicate is unit-tested.</summary>
public static class XeSessionBuilder
{
    /// <summary>The minimum: call completion with metrics, and module completion (procedures, nesting, durations).</summary>
    public static readonly string[] RequiredEvents = { "rpc_completed", "module_end" };
    /// <summary>Used when the engine offers them (not every engine/tier does, e.g. some Azure SQL Database builds have no module_start).</summary>
    public static readonly string[] HelpfulEvents = { "module_start", "error_reported", "attention" };
    public static readonly string[] OptionalEvents = { "sp_statement_completed", "sql_batch_completed" };
    /// <summary>Driver/system RPCs that are not business procedures (never captured as procedure calls).</summary>
    public static readonly string[] SystemRpcs = { "sp_executesql", "sp_reset_connection", "sp_prepexec", "sp_prepare", "sp_execute", "sp_unprepare", "sp_cursoropen", "sp_cursorfetch", "sp_cursorclose", "sp_cursorexecute", "sp_cursorprepexec", "sp_cursorprepare", "sp_cursorunprepare", "sp_cursoroption", "sp_describe_first_result_set", "sp_describe_undeclared_parameters", "sp_getapplock", "sp_releaseapplock" };
    public const string TagMarker = "vishai:entity=";

    public static bool IsOwnSessionName(string? name) =>
        name is not null && name.StartsWith(ProfilerText.SessionPrefix, StringComparison.Ordinal) && name.Length <= 128 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static string NewName(long sessionRowId) => $"{ProfilerText.SessionPrefix}{sessionRowId}_{Guid.NewGuid():N}"[..Math.Min(60, ProfilerText.SessionPrefix.Length + 30)];

    /// <summary>A string literal for an XE predicate: N'...' with quotes doubled, control characters removed, length capped.</summary>
    public static string Lit(string s)
    {
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray());
        if (clean.Length > 200) clean = clean[..200];
        return "N'" + clean.Replace("'", "''") + "'";
    }

    /// <summary>Predicate text shared by every event: not this application, optional app/login/session filters.</summary>
    public static string CommonFilter(XeCapabilities cap, CaptureScope scope)
    {
        var parts = new List<string> { "(NOT sqlserver.like_i_sql_unicode_string(sqlserver.client_app_name, N'VishAi%'))" };
        if (cap.Actions.Contains("is_system")) parts.Add("sqlserver.is_system = 0");
        if (!string.IsNullOrWhiteSpace(scope.AppName)) parts.Add($"sqlserver.like_i_sql_unicode_string(sqlserver.client_app_name, {Lit(scope.AppName.Trim())})");
        if (!string.IsNullOrWhiteSpace(scope.Login)) parts.Add($"sqlserver.like_i_sql_unicode_string(sqlserver.server_principal_name, {Lit(scope.Login.Trim())})");
        if (scope.SessionId is > 0) parts.Add($"sqlserver.session_id = {scope.SessionId.Value.ToString(CultureInfo.InvariantCulture)}");
        return string.Join(" AND ", parts);
    }

    private static string Or(IEnumerable<string> items) { var l = items.ToList(); return l.Count == 1 ? l[0] : "(" + string.Join(" OR ", l) + ")"; }

    private static string Actions(XeCapabilities cap, bool plans)
    {
        var want = new List<string> { "package0.event_sequence", "sqlserver.session_id", "sqlserver.client_app_name", "sqlserver.server_principal_name", "sqlserver.client_hostname", "sqlserver.database_id", "sqlserver.context_info" };
        if (plans) { want.Add("sqlserver.query_hash"); want.Add("sqlserver.plan_handle"); }
        var have = want.Where(a => cap.Actions.Contains(a.Split('.')[1])).ToList();
        return "ACTION (" + string.Join(", ", have) + ")";
    }

    private static string Set(XeCapabilities cap, string ev, params (string Field, int Value)[] fields)
    {
        var ok = fields.Where(f => cap.Customizable.Contains(ev + "." + f.Field)).Select(f => $"{f.Field} = ({f.Value})").ToList();
        return ok.Count == 0 ? "" : "SET " + string.Join(", ", ok) + " ";
    }

    /// <summary>
    /// The CREATE EVENT SESSION statement. Every event is filtered on the engine side to the selected database and to the selected procedures
    /// (object id for module and statement events, object name for RPC completion), or to the configured entity text anchors / instrumentation tag.
    /// </summary>
    public static string BuildCreate(string xeName, XeCapabilities cap, CaptureScope scope, IReadOnlyList<string> textAnchors, ProfilerOptions opt, List<string> notes)
    {
        if (!IsOwnSessionName(xeName)) throw new ArgumentException("Not an application-owned session name.", nameof(xeName));
        var missing = RequiredEvents.Where(e => !cap.Has(e)).ToList();
        if (missing.Count > 0) throw new InvalidOperationException("This engine does not offer the events " + string.Join(", ", missing) + ".");
        if (!cap.Actions.Contains("event_sequence")) throw new InvalidOperationException("This engine does not offer package0.event_sequence, which the profiler needs to detect lost events.");
        if (!scope.AllProcedures && !scope.IncludeSql && scope.Procedures.Count == 0 && textAnchors.Count == 0 && !scope.EntityTags) throw new InvalidOperationException("Select at least one procedure or entity mapping.");
        if (scope.Mode == "focused" && (scope.AllProcedures || scope.Procedures.Count == 0)) throw new InvalidOperationException("Statement detail (focused mode) needs the procedures it should look inside: select them.");

        var db = cap.DatabaseId.ToString(CultureInfo.InvariantCulture);
        var common = CommonFilter(cap, scope);
        var plans = scope.Mode == "focused" && scope.CollectPlans;
        var sb = new StringBuilder();
        sb.Append("CREATE EVENT SESSION [").Append(xeName).Append("] ON ").Append(cap.DatabaseScoped ? "DATABASE" : "SERVER").Append('\n');
        var events = new List<string>();

        if (scope.AllProcedures)
        {
            // every stored procedure of this database: module events filtered on the object type (not functions or triggers), RPCs without the driver's system calls
            var procType = "(object_type = 'P ' OR object_type = 'PC')";
            var notSystem = "NOT (" + string.Join(" OR ", SystemRpcs.Select(n => "object_name = " + Lit(n))) + ")";
            events.Add($"ADD EVENT sqlserver.rpc_completed ({Set(cap, "rpc_completed", ("collect_statement", 1), ("collect_output_parameters", 1), ("collect_data_stream", 0))}{Actions(cap, false)} WHERE (sqlserver.database_id = {db} AND {notSystem} AND {common}))");
            if (cap.Has("module_start")) events.Add($"ADD EVENT sqlserver.module_start ({Actions(cap, false)} WHERE (source_database_id = {db} AND {procType} AND {common}))");
            events.Add($"ADD EVENT sqlserver.module_end ({Actions(cap, false)} WHERE (source_database_id = {db} AND {procType} AND {common}))");
        }
        else if (scope.Procedures.Count > 0)
        {
            var ids = Or(scope.Procedures.Select(p => "object_id = " + p.ObjectId.ToString(CultureInfo.InvariantCulture)));
            var names = Or(scope.Procedures.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Select(n => "object_name = " + Lit(n)));
            events.Add($"ADD EVENT sqlserver.rpc_completed ({Set(cap, "rpc_completed", ("collect_statement", 1), ("collect_output_parameters", 1), ("collect_data_stream", 0))}{Actions(cap, false)} WHERE (sqlserver.database_id = {db} AND {names} AND {common}))");
            if (cap.Has("module_start")) events.Add($"ADD EVENT sqlserver.module_start ({Actions(cap, false)} WHERE (source_database_id = {db} AND {ids} AND {common}))");
            events.Add($"ADD EVENT sqlserver.module_end ({Actions(cap, false)} WHERE (source_database_id = {db} AND {ids} AND {common}))");
            if (scope.Mode == "focused")
            {
                var focus = scope.Procedures.Where(p => scope.FocusProcedures.Contains(p.Schema + "." + p.Name, StringComparer.OrdinalIgnoreCase)).ToList();
                if (focus.Count == 0) focus = scope.Procedures;
                if (cap.Has("sp_statement_completed"))
                    events.Add($"ADD EVENT sqlserver.sp_statement_completed ({Set(cap, "sp_statement_completed", ("collect_statement", 1), ("collect_object_name", 1))}{Actions(cap, plans)} WHERE (source_database_id = {db} AND {Or(focus.Select(p => "object_id = " + p.ObjectId.ToString(CultureInfo.InvariantCulture)))} AND {common}))");
                else notes.Add("sp_statement_completed is not offered by this engine: statement detail is unavailable.");
            }
        }

        // Entity calls sent as parameterised SQL: only sp_executesql RPCs / batches that contain a configured anchor or the instrumentation tag.
        var anchors = textAnchors.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => "%" + a.Trim().Replace("[", "[[]") + "%").ToList();
        if (scope.EntityTags) anchors.Add("%/*" + TagMarker + "%");
        if (scope.IncludeSql)
        {
            // all parameterised SQL and batches of this database (mapped ones are labelled by the collector)
            events.Add($"ADD EVENT sqlserver.rpc_completed ({Set(cap, "rpc_completed", ("collect_statement", 1), ("collect_output_parameters", 1), ("collect_data_stream", 0))}{Actions(cap, false)} WHERE (sqlserver.database_id = {db} AND object_name = N'sp_executesql' AND {common}))");
            if (cap.Has("sql_batch_completed"))
                events.Add($"ADD EVENT sqlserver.sql_batch_completed ({Set(cap, "sql_batch_completed", ("collect_batch_text", 1))}{Actions(cap, false)} WHERE (sqlserver.database_id = {db} AND {common}))");
        }
        else if (anchors.Count > 0)
        {
            var rpcLike = Or(anchors.Select(a => $"sqlserver.like_i_sql_unicode_string(statement, {Lit(a)})"));
            events.Add($"ADD EVENT sqlserver.rpc_completed ({Set(cap, "rpc_completed", ("collect_statement", 1), ("collect_output_parameters", 1), ("collect_data_stream", 0))}{Actions(cap, false)} WHERE (sqlserver.database_id = {db} AND object_name = N'sp_executesql' AND {rpcLike} AND {common}))");
            if (cap.Has("sql_batch_completed"))
                events.Add($"ADD EVENT sqlserver.sql_batch_completed ({Set(cap, "sql_batch_completed", ("collect_batch_text", 1))}{Actions(cap, false)} WHERE (sqlserver.database_id = {db} AND {Or(anchors.Select(a => $"sqlserver.like_i_sql_unicode_string(batch_text, {Lit(a)})"))} AND {common}))");
        }

        // An event name may appear once per session: merge the two rpc_completed definitions into one with OR'ed predicates.
        events = MergeRpc(events);

        if (cap.Has("error_reported")) events.Add($"ADD EVENT sqlserver.error_reported ({Actions(cap, false)} WHERE (sqlserver.database_id = {db} AND severity >= 11 AND {common}))");
        else notes.Add("error_reported is not offered by this engine: failures are taken from the RPC result only.");
        if (cap.Has("attention")) events.Add($"ADD EVENT sqlserver.attention ({Actions(cap, false)} WHERE (sqlserver.database_id = {db} AND {common}))");
        else notes.Add("attention is not offered by this engine: client cancellations show only through the RPC result (Abort).");
        if (!cap.Has("module_start")) notes.Add("module_start is not offered by this engine: a call's start is derived from module_end minus its duration, and calls still running are not shown until they finish.");

        sb.Append(string.Join(",\n", events)).Append('\n');
        var kb = Math.Clamp(opt.RingBufferKb, 512, 16384);
        var max = Math.Clamp(opt.RingBufferEvents, 100, 50_000);
        sb.Append($"ADD TARGET package0.ring_buffer (SET max_events_limit = {max}, max_memory = {kb})\n");
        sb.Append($"WITH (MAX_MEMORY = {kb} KB, EVENT_RETENTION_MODE = ALLOW_SINGLE_EVENT_LOSS, MAX_DISPATCH_LATENCY = 3 SECONDS, TRACK_CAUSALITY = ON, STARTUP_STATE = OFF);");
        if (scope.Mode == "focused" && plans) notes.Add("Plans: query hash and plan handle are recorded; cached (estimated) plans can be fetched afterwards. No showplan event is used.");
        return sb.ToString();
    }

    private static List<string> MergeRpc(List<string> events)
    {
        var rpc = events.Where(e => e.StartsWith("ADD EVENT sqlserver.rpc_completed (")).ToList();
        if (rpc.Count < 2) return events;
        // ADD EVENT sqlserver.rpc_completed (SET ... ACTION (...) WHERE (<pred>))
        string Pred(string e) { var i = e.IndexOf(" WHERE (", StringComparison.Ordinal); return e[(i + 8)..^2]; }
        var head = rpc[0][..(rpc[0].IndexOf(" WHERE (", StringComparison.Ordinal))];
        var merged = head + " WHERE ((" + string.Join(") OR (", rpc.Select(Pred)) + ")))";
        var result = events.Where(e => !rpc.Contains(e)).ToList();
        result.Insert(0, merged);
        return result;
    }

    public static string StartSql(string xeName, bool dbScoped) => $"ALTER EVENT SESSION [{Guard(xeName)}] ON {(dbScoped ? "DATABASE" : "SERVER")} STATE = START;";
    public static string StopSql(string xeName, bool dbScoped) => $"ALTER EVENT SESSION [{Guard(xeName)}] ON {(dbScoped ? "DATABASE" : "SERVER")} STATE = STOP;";
    public static string DropSql(string xeName, bool dbScoped) => $"DROP EVENT SESSION [{Guard(xeName)}] ON {(dbScoped ? "DATABASE" : "SERVER")};";

    private static string Guard(string xeName) => IsOwnSessionName(xeName) ? xeName : throw new ArgumentException("Only sessions created by this application may be changed.");

    /// <summary>Reads the ring buffer and the session's own drop counters.</summary>
    public static string ReadSql(bool dbScoped) => dbScoped
        ? """
          SELECT CAST(t.target_data AS NVARCHAR(MAX)), s.dropped_event_count, s.dropped_buffer_count
          FROM sys.dm_xe_database_sessions s JOIN sys.dm_xe_database_session_targets t ON t.event_session_address = s.address
          WHERE s.name = @n AND t.target_name = N'ring_buffer';
          """
        : """
          SELECT CAST(t.target_data AS NVARCHAR(MAX)), s.dropped_event_count, s.dropped_buffer_count
          FROM sys.dm_xe_sessions s JOIN sys.dm_xe_session_targets t ON t.event_session_address = s.address
          WHERE s.name = @n AND t.target_name = N'ring_buffer';
          """;

    /// <summary>Sessions this application created that still exist (defined), and whether each is running.</summary>
    public static string ListOwnSql(bool dbScoped) => dbScoped
        ? "SELECT d.name, CAST(CASE WHEN r.name IS NULL THEN 0 ELSE 1 END AS bit) FROM sys.database_event_sessions d LEFT JOIN sys.dm_xe_database_sessions r ON r.name = d.name WHERE d.name LIKE N'VishAi[_]Prof[_]%';"
        : "SELECT d.name, CAST(CASE WHEN r.name IS NULL THEN 0 ELSE 1 END AS bit) FROM sys.server_event_sessions d LEFT JOIN sys.dm_xe_sessions r ON r.name = d.name WHERE d.name LIKE N'VishAi[_]Prof[_]%';";
}

/// <summary>One event from the ring buffer.</summary>
public sealed class XeEvent
{
    public string Name { get; set; } = "";
    public DateTime Utc { get; set; }
    public Dictionary<string, string?> Data { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string?> Text { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string?> Actions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public long Seq => long.TryParse(Actions.GetValueOrDefault("event_sequence"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    public long? Long(string field) => long.TryParse(Data.GetValueOrDefault(field), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    public int? Int(string field) => int.TryParse(Data.GetValueOrDefault(field), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
}

public sealed record RingBufferInfo(bool Truncated, long DroppedCount, int EventCount, long TotalProcessed);

public static class XeEventParser
{
    public static (List<XeEvent> Events, RingBufferInfo Info) Parse(string? xml)
    {
        var list = new List<XeEvent>();
        if (string.IsNullOrWhiteSpace(xml)) return (list, new RingBufferInfo(false, 0, 0, 0));
        var doc = XDocument.Parse(xml, LoadOptions.None);
        var root = doc.Root!;
        long L(string a) => long.TryParse((string?)root.Attribute(a), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
        var info = new RingBufferInfo((string?)root.Attribute("truncated") == "1", L("droppedCount"), (int)L("eventCount"), L("totalEventsProcessed"));
        foreach (var e in root.Elements("event"))
        {
            var ev = new XeEvent { Name = (string?)e.Attribute("name") ?? "" };
            if (DateTime.TryParse((string?)e.Attribute("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ts)) ev.Utc = ts;
            foreach (var d in e.Elements("data"))
            {
                var n = (string?)d.Attribute("name"); if (n is null) continue;
                ev.Data[n] = (string?)d.Element("value");
                if (d.Element("text") is { } t) ev.Text[n] = (string?)t;
            }
            foreach (var a in e.Elements("action"))
            {
                var n = (string?)a.Attribute("name"); if (n is null) continue;
                ev.Actions[n] = (string?)a.Element("value");
            }
            list.Add(ev);
        }
        return (list, info);
    }

    /// <summary>"GUID-seq" of attach_activity_id.</summary>
    public static (string? Guid, int Seq) Activity(string? v)
    {
        if (string.IsNullOrEmpty(v)) return (null, 0);
        var i = v.LastIndexOf('-');
        if (i <= 0) return (v, 0);
        return (v[..i], int.TryParse(v[(i + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0);
    }

    /// <summary>The context_info action is hex; instrumentation writes ASCII "vishai:entity=...". Returns the decoded text or null.</summary>
    public static string? ContextText(string? hex)
    {
        if (string.IsNullOrEmpty(hex)) return null;
        try
        {
            var h = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
            if (h.Length % 2 == 1) return null;
            var bytes = Convert.FromHexString(h);
            var s = Encoding.ASCII.GetString(bytes).TrimEnd('\0', ' ');
            return s.Contains(XeSessionBuilder.TagMarker, StringComparison.Ordinal) ? s : null;
        }
        catch (FormatException) { return null; }
    }

    /// <summary>The number of events lost between polls: gaps in package0.event_sequence after the last sequence already stored.</summary>
    public static long Gaps(long lastSeq, IEnumerable<long> newSeqs)
    {
        long lost = 0, prev = lastSeq;
        foreach (var s in newSeqs.Where(s => s > lastSeq).OrderBy(s => s)) { if (s > prev + 1) lost += s - prev - 1; prev = s; }
        return lost;
    }
}
