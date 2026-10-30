using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Profiler;

/// <summary>Opens connections to a profiler target: the selected database directly (Azure SQL Database needs that), application name "VishAi Profiler".</summary>
public sealed class ProfilerConnections
{
    private readonly EndpointResolver _resolver;
    public ProfilerConnections(EndpointResolver resolver) => _resolver = resolver;

    public static bool IsValidRef(string? r) => r is not null && (r.StartsWith("m:") || r.StartsWith("c:")) && int.TryParse(r.AsSpan(2), out _);

    public async Task<SqlConnection> OpenAsync(string connRef, string? database, CancellationToken ct, string app = ProfilerText.AppName)
    {
        if (!IsValidRef(connRef)) throw new InvalidOperationException("Choose a registered server or a saved connection.");
        var e = await _resolver.ResolveAsync(connRef, database, ct) ?? throw new InvalidOperationException("That connection is not available.");
        var b = new SqlConnectionStringBuilder(e.Connection.ConnectionString) { ApplicationName = app, Pooling = false };
        if (!string.IsNullOrWhiteSpace(database)) b.InitialCatalog = database.Trim();
        var c = new SqlConnection(b.ConnectionString);
        try { await c.OpenAsync(ct); return c; } catch { await c.DisposeAsync(); throw; }
    }

    public Task<SqlConnection> OpenAsync(ProfilerTarget t, CancellationToken ct, string app = ProfilerText.AppName) => OpenAsync(t.ConnRef, t.DatabaseName, ct, app);

    public async Task<string?> ServerNameAsync(string connRef, CancellationToken ct) => (await _resolver.ResolveAsync(connRef, null, ct))?.Server;
}

/// <summary>Discovers what the engine offers for a capture: platform, scope, events, actions, fields and permissions.</summary>
public static class XeDiscovery
{
    public static async Task<XeCapabilities> DiscoverAsync(SqlConnection c, CancellationToken ct)
    {
        var cap = new XeCapabilities();
        await using (var cmd = new SqlCommand("""
            SELECT CAST(SERVERPROPERTY('EngineEdition') AS int), CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)), DB_ID(), DB_NAME(),
                   (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()),
                   CAST(DATABASEPROPERTYEX(DB_NAME(), 'Edition') AS nvarchar(64)),
                   HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY EVENT SESSION'), HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE'),
                   HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER ANY DATABASE EVENT SESSION'), HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE STATE'),
                   HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION'), HAS_PERMS_BY_NAME(NULL, NULL, 'CONTROL SERVER'), SUSER_SNAME(), USER_NAME()
            """, c) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            cap.EngineEdition = r.GetInt32(0); cap.Version = r.IsDBNull(1) ? null : r.GetString(1);
            cap.Major = int.TryParse(cap.Version?.Split('.')[0], out var mj) ? mj : 0;
            cap.DatabaseId = r.GetInt16(2); cap.DatabaseName = r.GetString(3);
            cap.Compatibility = r.IsDBNull(4) ? 0 : Convert.ToInt32(r.GetValue(4));
            var edition = r.IsDBNull(5) ? "" : r.GetString(5);
            int P(int i) => r.IsDBNull(i) ? 0 : r.GetInt32(i);
            cap.DatabaseScoped = cap.EngineEdition == 5;
            cap.Platform = cap.EngineEdition switch
            {
                5 => string.Equals(edition, "Hyperscale", StringComparison.OrdinalIgnoreCase) ? "Azure SQL Database (Hyperscale)" : "Azure SQL Database",
                8 => "Azure SQL Managed Instance",
                _ => "SQL Server"
            };
            cap.CanCreateSession = cap.DatabaseScoped ? P(8) == 1 : (P(6) == 1 || P(11) == 1);
            cap.CanReadState = cap.DatabaseScoped ? P(9) == 1 : P(7) == 1;
            cap.CanViewDefinition = P(10) == 1;
            cap.Login = r.IsDBNull(12) ? null : r.GetString(12); cap.DatabaseUser = r.IsDBNull(13) ? null : r.GetString(13);
        }
        if (cap.DatabaseId <= 4 && !cap.DatabaseScoped) cap.Problems.Add("Select a user database, not a system database.");
        if (cap.EngineEdition == 5 && string.Equals(cap.DatabaseName, "master", StringComparison.OrdinalIgnoreCase)) cap.Problems.Add("Azure SQL Database: connect to the user database itself, not master.");

        try
        {
            await using var cmd = new SqlCommand("""
                SELECT o.object_type, o.name, p.name FROM sys.dm_xe_objects o JOIN sys.dm_xe_packages p ON p.guid = o.package_guid
                WHERE (o.object_type = 'event' AND o.name IN ('rpc_completed','module_start','module_end','error_reported','attention','sp_statement_completed','sql_batch_completed'))
                   OR (o.object_type = 'action' AND o.name IN ('event_sequence','session_id','client_app_name','server_principal_name','client_hostname','database_id','context_info','query_hash','plan_handle','is_system'));
                SELECT c.object_name + '.' + c.name FROM sys.dm_xe_object_columns c
                WHERE c.column_type = 'customizable' AND c.object_name IN ('rpc_completed','sp_statement_completed','sql_batch_completed','module_end');
                """, c) { CommandTimeout = 30 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) (r.GetString(0) == "event" ? cap.Events : cap.Actions).Add(r.GetString(1));
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct)) cap.Customizable.Add(r.GetString(0));
        }
        catch (SqlException ex) { cap.Problems.Add("Could not read the Extended Events catalog: " + ex.Message); }

        var missing = XeSessionBuilder.RequiredEvents.Where(e => !cap.Has(e)).ToList();
        if (missing.Count > 0) cap.Problems.Add("Events not offered by this engine: " + string.Join(", ", missing) + ".");
        var helpful = XeSessionBuilder.HelpfulEvents.Where(e => !cap.Has(e)).ToList();
        if (helpful.Count > 0) cap.Notes.Add("Not offered here (tracing works without them, with less detail): " + string.Join(", ", helpful) + ".");
        if (!cap.CanCreateSession) cap.Problems.Add(cap.DatabaseScoped ? "The login needs ALTER ANY DATABASE EVENT SESSION on this database (see sql/profiler/azure-sql-database-setup.sql)." : "The login needs ALTER ANY EVENT SESSION on the server (see sql/profiler/sqlserver-setup.sql).");
        if (!cap.CanReadState) cap.Problems.Add(cap.DatabaseScoped ? "The login needs VIEW DATABASE STATE to read the capture." : "The login needs VIEW SERVER STATE to read the capture.");
        if (!cap.CanViewDefinition) cap.Notes.Add("Without VIEW DEFINITION procedure definitions cannot be read (diagnostics will be limited).");
        if (!cap.Has("sp_statement_completed")) cap.Notes.Add("Statement detail (focused mode) is not available on this engine.");

        try
        {
            await using var cmd = new SqlCommand("SELECT actual_state_desc FROM sys.database_query_store_options", c) { CommandTimeout = 15 };
            cap.QueryStore = (await cmd.ExecuteScalarAsync(ct)) as string;
        }
        catch (SqlException) { cap.QueryStore = null; }
        cap.Notes.Add(cap.DatabaseScoped ? "Database-scoped session (Azure SQL Database), ring_buffer target." : "Server-scoped session filtered to this database, ring_buffer target.");
        return cap;
    }

    /// <summary>Resolves schema-qualified procedure names to object ids in the connected database. Unknown names are reported, never guessed.</summary>
    public static async Task<(List<ScopedProc> Found, List<string> Missing)> ResolveProceduresAsync(SqlConnection c, IEnumerable<string> names, CancellationToken ct)
    {
        var found = new List<ScopedProc>(); var missing = new List<string>();
        foreach (var n in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var split = ProfilerText.SplitName(n);
            if (split is null) { missing.Add(n); continue; }
            await using var cmd = new SqlCommand("SELECT o.object_id, s.name, o.name FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE o.type IN ('P','PC') AND s.name = @s AND o.name = @n", c);
            cmd.Parameters.AddWithValue("@s", split.Value.Schema); cmd.Parameters.AddWithValue("@n", split.Value.Name);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) found.Add(new ScopedProc(r.GetString(1), r.GetString(2), r.GetInt32(0))); else missing.Add(n);
        }
        return (found, missing);
    }

    public static async Task<List<object>> ListProceduresAsync(SqlConnection c, string? q, CancellationToken ct)
    {
        var list = new List<object>();
        await using var cmd = new SqlCommand("""
            SELECT TOP (200) s.name, o.name, o.type, CAST(CASE WHEN m.definition IS NULL THEN 1 ELSE 0 END AS bit), o.modify_date
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.type IN ('P','PC') AND o.is_ms_shipped = 0 AND (@q = N'' OR s.name + N'.' + o.name LIKE N'%' + @q + N'%')
            ORDER BY s.name, o.name
            """, c) { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@q", (q ?? "").Trim().Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]"));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new { name = r.GetString(0) + "." + r.GetString(1), clr = r.GetString(2).Trim() == "PC", noDefinition = r.GetBoolean(3), modified = r.GetDateTime(4) });
        return list;
    }
}

/// <summary>Starts, reads, stops and cleans up the application's own capture sessions. Never touches any other event session.</summary>
public sealed class CaptureService
{
    private readonly AppDbContext _db; private readonly ProfilerConnections _conns; private readonly ConnectionProtector _protector; private readonly ProfilerOptions _opt; private readonly ILogger<CaptureService> _log;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public CaptureService(AppDbContext db, ProfilerConnections conns, ConnectionProtector protector, IOptions<ProfilerOptions> opt, ILogger<CaptureService> log)
    { _db = db; _conns = conns; _protector = protector; _opt = opt.Value; _log = log; }

    public static CaptureScope ScopeOf(ProfilerSession s) => JsonSerializer.Deserialize<CaptureScope>(s.Scope, Json) ?? new CaptureScope();

    /// <summary>Validates the scope, creates the session row and starts the XE session. Errors leave nothing behind on the server.</summary>
    public async Task<(ProfilerSession? Session, string? Error, List<string> Notes)> StartAsync(int targetId, string? name, CaptureScope scope, IReadOnlyList<string> procedureNames, string? user, CancellationToken ct)
    {
        var notes = new List<string>();
        var target = await _db.ProfilerTargets.FirstOrDefaultAsync(t => t.Id == targetId, ct);
        if (target is null) return (null, "Choose a connection and database first.", notes);
        scope.Mode = scope.Mode == "focused" ? "focused" : "standard";
        var maxMin = scope.Mode == "focused" ? Math.Min(_opt.FocusedMaxMinutes, _opt.MaxCaptureMinutes) : _opt.MaxCaptureMinutes;
        if (scope.Minutes < 1 || scope.Minutes > maxMin) return (null, $"Capture duration must be 1 to {maxMin} minutes{(scope.Mode == "focused" ? " in focused mode" : "")}.", notes);
        scope.MaxEvents = Math.Clamp(scope.MaxEvents <= 0 ? _opt.MaxEventsPerSession : scope.MaxEvents, 100, _opt.MaxEventsPerSession);
        if (procedureNames.Count > _opt.MaxSelectedProcedures) return (null, $"Select at most {_opt.MaxSelectedProcedures} procedures.", notes);
        var maps = scope.EntityMapIds.Count == 0 ? new List<ProfilerEntityMap>() : await _db.ProfilerEntityMaps.Where(m => m.TargetId == targetId && m.Enabled && scope.EntityMapIds.Contains(m.Id)).ToListAsync(ct);
        var mapProcs = maps.Where(m => m.Kind == "procedure").Select(m => m.Pattern).ToList();
        var anchors = maps.Where(m => m.Kind == "text").Select(m => m.Pattern).ToList();
        if (maps.Any(m => m.Kind == "fingerprint") && anchors.Count == 0 && !scope.EntityTags)
            notes.Add("Fingerprint mappings label calls captured through a text anchor or instrumentation tag; on their own they do not widen the capture.");
        // Nothing narrower chosen: every stored procedure of this one database (never the whole server).
        // Ad-hoc SQL, entity mappings and tags are added on top of it.
        scope.AllProcedures = procedureNames.Count == 0 && mapProcs.Count == 0;
        if (scope.AllProcedures) notes.Add("Tracing every stored procedure of this database (functions, triggers and other databases are not captured).");

        await using var c = await _conns.OpenAsync(target, ct);
        var cap = await XeDiscovery.DiscoverAsync(c, ct);
        if (cap.Problems.Count > 0) return (null, string.Join(" ", cap.Problems), notes);
        var (found, missing) = await XeDiscovery.ResolveProceduresAsync(c, procedureNames.Concat(mapProcs), ct);
        if (missing.Count > 0) return (null, "Not found in " + target.DatabaseName + ": " + string.Join(", ", missing), notes);
        scope.Procedures = found;
        scope.DerivedStarts = !cap.Has("module_start");

        var row = new ProfilerSession
        {
            TargetId = targetId, Name = ProfilerText.Clip(string.IsNullOrWhiteSpace(name) ? $"Capture {DateTime.UtcNow:yyyy-MM-dd HH:mm}" : name.Trim(), 150), XeName = "pending" + Guid.NewGuid().ToString("N")[..20],
            Mode = scope.Mode, Scope = JsonSerializer.Serialize(scope, Json), Platform = cap.Platform, XeScope = cap.DatabaseScoped ? "database" : "server", State = "Starting",
            CreatedUtc = DateTime.UtcNow, MaxEvents = scope.MaxEvents, CreatedBy = user
        };
        _db.ProfilerSessions.Add(row); await _db.SaveChangesAsync(ct);
        row.XeName = XeSessionBuilder.NewName(row.Id);
        try
        {
            var ddl = XeSessionBuilder.BuildCreate(row.XeName, cap, scope, anchors, _opt, notes);
            row.DdlText = ddl;
            await Exec(c, ddl, ct);
            try { await Exec(c, XeSessionBuilder.StartSql(row.XeName, cap.DatabaseScoped), ct); }
            catch { try { await Exec(c, XeSessionBuilder.DropSql(row.XeName, cap.DatabaseScoped), CancellationToken.None); } catch (SqlException) { } throw; }
            row.State = "Running"; row.StartedUtc = DateTime.UtcNow; row.EndsUtc = row.StartedUtc.Value.AddMinutes(scope.Minutes);
            await _db.SaveChangesAsync(ct);
            notes.AddRange(cap.Notes);
            return (row, null, notes);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            row.State = "Failed"; row.Error = ProfilerText.Clip(ex.Message, 2000); row.StoppedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            return (null, "The capture could not start: " + ex.Message, notes);
        }
    }

    private static async Task Exec(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Reads new events from the ring buffer, stores the in-scope ones, rebuilds the affected calls. Returns how many events were new.</summary>
    public async Task<int> PollAsync(ProfilerSession s, CancellationToken ct, SqlConnection? open = null)
    {
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == s.TargetId, ct);
        var own = open is null;
        var c = open ?? await _conns.OpenAsync(target, ct);
        try
        {
            string? xml = null; long dropped = 0;
            await using (var cmd = new SqlCommand(XeSessionBuilder.ReadSql(s.XeScope == "database"), c) { CommandTimeout = 60 })
            {
                cmd.Parameters.AddWithValue("@n", s.XeName);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new SessionGoneException();
                xml = r.IsDBNull(0) ? null : r.GetString(0);
                dropped = (r.IsDBNull(1) ? 0 : Convert.ToInt64(r.GetValue(1))) + (r.IsDBNull(2) ? 0 : Convert.ToInt64(r.GetValue(2)));
            }
            var (events, info) = XeEventParser.Parse(xml);
            var fresh = events.Where(e => e.Seq > s.LastSeq).OrderBy(e => e.Seq).ToList();
            s.Lost += XeEventParser.Gaps(s.LastSeq, fresh.Select(e => e.Seq));
            s.Dropped = Math.Max(s.Dropped, dropped);
            s.Truncated |= info.Truncated;
            s.LastPollUtc = DateTime.UtcNow;
            if (fresh.Count == 0) { await _db.SaveChangesAsync(ct); return 0; }

            var scope = ScopeOf(s);
            var maps = await _db.ProfilerEntityMaps.AsNoTracking().Where(m => m.TargetId == s.TargetId && scope.EntityMapIds.Contains(m.Id)).ToListAsync(ct);
            if (scope.AllProcedures && await ResolveNewProceduresAsync(c, scope, fresh, ct)) s.Scope = JsonSerializer.Serialize(scope, Json);
            var room = s.MaxEvents - s.EventsKept;
            var stored = new List<ProfilerEvent>();
            foreach (var e in fresh)
            {
                s.EventsRead++; s.LastSeq = e.Seq;
                var pe = Normalize(s.Id, e);
                // Never store this application's own work, and never store SQL that no entity mapping claims.
                if (pe.App?.StartsWith("VishAi", StringComparison.OrdinalIgnoreCase) == true) { s.EventsExcluded++; continue; }
                var raw = e.Data.GetValueOrDefault("statement") ?? e.Data.GetValueOrDefault("batch_text");
                var ctxText = XeEventParser.ContextText(e.Actions.GetValueOrDefault("context_info"));
                if (pe.Kind == "sql_batch_completed" || (pe.Kind == "rpc_completed" && string.Equals(pe.ObjectName, "sp_executesql", StringComparison.OrdinalIgnoreCase)))
                {
                    var m = EntityMatcher.Match(raw, ctxText, maps, scope.EntityTags);
                    if (m is not null) pe.Tag = StoredTag.For(m.Value.Entity, m.Value.Operation, m.Value.Correlation, m.Value.Basis, EntityMatcher.Fingerprint(EntityMatcher.QueryText(raw)));
                    else if (scope.IncludeSql) pe.Tag = StoredTag.For("SQL", pe.Kind == "sql_batch_completed" ? "Batch" : "Query", EntityMatcher.ParseTag(raw)?.Correlation, StoredTag.AdHoc, EntityMatcher.Fingerprint(EntityMatcher.QueryText(raw)));
                    else { s.EventsExcluded++; continue; }
                }
                else if (ctxText is not null && scope.EntityTags) pe.Tag = new StoredTag(ProfilerText.Clip(ctxText, 300), "instrumented", null).ToString();
                if (!string.IsNullOrEmpty(raw))
                {
                    pe.Statement = LiteralRedactor.Redact(raw, 3900);
                    pe.StatementProtected = _protector.Protect(ProfilerText.Clip(raw, 200_000));
                }
                if (room <= 0) { s.EventsExcluded++; s.Truncated = true; continue; }
                room--; stored.Add(pe);
            }
            if (stored.Count > 0)
            {
                // a crash between read and save can replay events; the unique (SessionId, Seq) index and this check keep them single
                var seqs = stored.Select(x => x.Seq).ToList();
                var known = await _db.ProfilerEvents.Where(x => x.SessionId == s.Id && seqs.Contains(x.Seq)).Select(x => x.Seq).ToListAsync(ct);
                stored = stored.Where(x => !known.Contains(x.Seq)).ToList();
                _db.ProfilerEvents.AddRange(stored);
                s.EventsKept += stored.Count;
            }
            await _db.SaveChangesAsync(ct);
            await RegroupAsync(s, stored.Select(x => x.Activity).Where(a => a is not null).Distinct().ToList()!, running: true, ct);
            return fresh.Count;
        }
        finally { if (own) await c.DisposeAsync(); }
    }

    /// <summary>All-procedures mode: names the procedures seen for the first time (schema from sys.objects of the target database).</summary>
    private static async Task<bool> ResolveNewProceduresAsync(SqlConnection c, CaptureScope scope, List<XeEvent> events, CancellationToken ct)
    {
        var known = scope.Procedures.Select(p => p.ObjectId).ToHashSet();
        var ids = events.Where(e => e.Name is "module_start" or "module_end").Select(e => e.Int("object_id")).Where(i => i is int v && !known.Contains(v)).Select(i => i!.Value).Distinct().Take(500).ToList();
        if (ids.Count == 0 || scope.Procedures.Count >= 5000) return false;
        await using var cmd = new SqlCommand($"SELECT o.object_id, s.name, o.name FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE o.object_id IN ({string.Join(",", ids)})", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var added = false;
        while (await r.ReadAsync(ct)) { scope.Procedures.Add(new ScopedProc(r.GetString(1), r.GetString(2), r.GetInt32(0))); added = true; }
        return added;
    }

    public static ProfilerEvent Normalize(long sessionId, XeEvent e)
    {
        var (act, aseq) = XeEventParser.Activity(e.Actions.GetValueOrDefault("attach_activity_id"));
        var pe = new ProfilerEvent
        {
            SessionId = sessionId, Seq = e.Seq, Utc = e.Utc == default ? DateTime.UtcNow : e.Utc, Kind = e.Name, Activity = act, ActivitySeq = aseq,
            Spid = int.TryParse(e.Actions.GetValueOrDefault("session_id"), out var sp) ? sp : 0,
            ObjectId = e.Int("object_id"), ObjectName = ProfilerText.Clip(e.Data.GetValueOrDefault("object_name"), 260) is { Length: > 0 } on ? on : null,
            DurationUs = e.Long("duration"), CpuUs = e.Long("cpu_time"), Reads = e.Long("logical_reads"), Writes = e.Long("writes"), Rows = e.Long("row_count"),
            Result = e.Text.GetValueOrDefault("result") ?? e.Data.GetValueOrDefault("result"),
            ErrorNumber = e.Int("error_number"), Severity = e.Int("severity"), Message = ProfilerText.Clip(e.Data.GetValueOrDefault("message"), 2000) is { Length: > 0 } msg ? LiteralRedactor.Redact(msg, 1990) : null,
            Line = e.Int("line_number"), OffsetStart = e.Int("offset"), OffsetEnd = e.Int("offset_end"),
            App = ProfilerText.Clip(e.Actions.GetValueOrDefault("client_app_name"), 256), Login = ProfilerText.Clip(e.Actions.GetValueOrDefault("server_principal_name"), 256),
            Host = ProfilerText.Clip(e.Actions.GetValueOrDefault("client_hostname"), 256), QueryHash = ProfilerText.Clip(e.Actions.GetValueOrDefault("query_hash"), 40),
            PlanHandle = ProfilerText.Clip(e.Actions.GetValueOrDefault("plan_handle"), 140)
        };
        if (pe.Kind == "attention" && pe.DurationUs is null) pe.DurationUs = e.Long("duration");
        // error_reported: whether a TRY/CATCH intercepted it ("true"/"false"); null when the engine does not report it
        if (pe.Kind == "error_reported") pe.Result = e.Data.GetValueOrDefault("is_intercepted") is { } ic ? (ic is "true" or "1" ? "intercepted" : "not intercepted") : null;
        return pe;
    }

    /// <summary>Rebuilds the calls of the given activities (and every call still open) from their stored events.</summary>
    public async Task RegroupAsync(ProfilerSession s, List<string> activities, bool running, CancellationToken ct)
    {
        var open = await _db.ProfilerCalls.Where(c => c.SessionId == s.Id && c.Status == CallStatus.Running).Select(c => c.Activity).ToListAsync(ct);
        var set = activities.Concat(open.Where(a => a is not null)!).Distinct().ToList();
        if (!running)
        {
            // final pass: only what is still open or was never grouped; finished calls keep their rows (and ids)
            var grouped = await _db.ProfilerCalls.Where(c => c.SessionId == s.Id && c.Activity != null).Select(c => c.Activity!).Distinct().ToListAsync(ct);
            var all = await _db.ProfilerEvents.Where(e => e.SessionId == s.Id && e.Activity != null).Select(e => e.Activity!).Distinct().ToListAsync(ct);
            set = set.Concat(all.Except(grouped)).Distinct().ToList();
        }
        if (set.Count == 0 && running) return;
        var scope = ScopeOf(s);
        var selected = scope.Procedures.ToDictionary(p => p.ObjectId);
        var maps = await _db.ProfilerEntityMaps.AsNoTracking().Where(m => m.TargetId == s.TargetId && scope.EntityMapIds.Contains(m.Id)).ToListAsync(ct);
        foreach (var chunk in set.Chunk(500))
        {
            var ev = await _db.ProfilerEvents.AsNoTracking().Where(e => e.SessionId == s.Id && e.Activity != null && chunk.Contains(e.Activity)).ToListAsync(ct);
            var result = CallGrouper.Group(ev, selected, maps, scope.EntityTags, running, DateTime.UtcNow, scope.DerivedStarts);
            var existing = await _db.ProfilerCalls.Where(c => c.SessionId == s.Id && c.Activity != null && chunk.Contains(c.Activity)).ToListAsync(ct);
            Merge(existing, result.Calls);
            await _db.SaveChangesAsync(ct);
        }
        if (!running)
        {
            // events without an activity id (should not happen with TRACK_CAUSALITY) are grouped one by one
            var loose = await _db.ProfilerEvents.AsNoTracking().Where(e => e.SessionId == s.Id && e.Activity == null).ToListAsync(ct);
            if (loose.Count > 0)
            {
                var result = CallGrouper.Group(loose, selected, maps, scope.EntityTags, false, DateTime.UtcNow, scope.DerivedStarts);
                Merge(await _db.ProfilerCalls.Where(c => c.SessionId == s.Id && c.Activity == null).ToListAsync(ct), result.Calls);
                await _db.SaveChangesAsync(ct);
            }
        }
    }

    /// <summary>
    /// Replaces the stored calls of the regrouped activities with the new grouping while keeping the id of every call that still exists, so links to a
    /// call (Analyze this call, a fix's origin) stay valid while a trace is read. A call is the same call when it starts with the same event.
    /// </summary>
    private void Merge(List<ProfilerCall> existing, List<ProfilerCall> fresh)
    {
        var byKey = new Dictionary<string, ProfilerCall>();
        foreach (var e in existing) byKey.TryAdd(KeyOf(e), e);
        foreach (var n in fresh)
        {
            if (byKey.Remove(KeyOf(n), out var old)) { n.Id = old.Id; _db.Entry(old).CurrentValues.SetValues(n); }
            else _db.ProfilerCalls.Add(n);
        }
        _db.ProfilerCalls.RemoveRange(byKey.Values);
    }

    private static string KeyOf(ProfilerCall c)
    {
        if (c.DetailJson is null) return c.Source + "|" + c.Utc.Ticks;
        using var d = JsonDocument.Parse(c.DetailJson);
        var first = d.RootElement.TryGetProperty("events", out var ev) && ev.GetArrayLength() > 0 ? ev[0].GetInt64() : 0;
        return c.Source + "|" + first;
    }

    /// <summary>Final read, then STOP and DROP of the application's session. Safe to call twice.</summary>
    public async Task StopAsync(ProfilerSession s, string reason, string? user, CancellationToken ct)
    {
        if (s.State is "Stopped" or "Failed") return;
        s.State = "Stopping"; s.StopReason = ProfilerText.Clip(reason, 300); s.StoppedBy = user;
        await _db.SaveChangesAsync(ct);
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == s.TargetId, ct);
        try
        {
            await using var c = await _conns.OpenAsync(target, ct);
            try { await PollAsync(s, ct, c); }
            catch (SessionGoneException) { s.Error = "The capture session no longer existed on the server (restarted, or removed outside the application); events read before that are kept."; }
            var db = s.XeScope == "database";
            foreach (var sql in new[] { XeSessionBuilder.StopSql(s.XeName, db), XeSessionBuilder.DropSql(s.XeName, db) })
                try { await Exec(c, sql, ct); } catch (SqlException ex) when (ex.Number is 15151 or 25704 or 25710 or 25740) { /* already stopped or gone */ }
            s.State = "Stopped";
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            s.State = "Interrupted"; s.Error = ProfilerText.Clip("Stopping failed: " + ex.Message + " The cleanup runs again automatically.", 2000);
        }
        s.StoppedUtc = DateTime.UtcNow; s.LeaseOwner = null; s.LeaseUntilUtc = null;
        await _db.SaveChangesAsync(CancellationToken.None);
        await RegroupAsync(s, new List<string>(), running: false, CancellationToken.None);
    }

    /// <summary>Drops the application's sessions on a target that the application no longer runs. Never touches sessions with another name.</summary>
    public async Task<List<string>> CleanupAsync(ProfilerTarget t, CancellationToken ct)
    {
        var dropped = new List<string>();
        await using var c = await _conns.OpenAsync(t, ct);
        var cap = await XeDiscovery.DiscoverAsync(c, ct);
        var names = new List<string>();
        await using (var cmd = new SqlCommand(XeSessionBuilder.ListOwnSql(cap.DatabaseScoped), c))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
        var running = await _db.ProfilerSessions.Where(s => s.State == "Running" || s.State == "Starting").Select(s => s.XeName).ToListAsync(ct);
        foreach (var n in names.Where(XeSessionBuilder.IsOwnSessionName).Where(n => !running.Contains(n)))
        {
            try { await Exec(c, XeSessionBuilder.StopSql(n, cap.DatabaseScoped), ct); } catch (SqlException) { }
            try { await Exec(c, XeSessionBuilder.DropSql(n, cap.DatabaseScoped), ct); dropped.Add(n); } catch (SqlException ex) { _log.LogWarning("Could not drop {Session}: {Error}", n, ex.Message); }
        }
        return dropped;
    }

    /// <summary>Deletes events and calls of unsaved captures older than the retention; sessions themselves stay as history.</summary>
    public async Task<int> ApplyRetentionAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _opt.RetentionDays));
        var old = await _db.ProfilerSessions.Where(s => !s.Saved && s.StoppedUtc != null && s.StoppedUtc < cutoff && s.EventsKept > 0).Select(s => s.Id).ToListAsync(ct);
        foreach (var id in old)
        {
            await _db.ProfilerEvents.Where(e => e.SessionId == id).ExecuteDeleteAsync(ct);
            await _db.ProfilerCalls.Where(e => e.SessionId == id).ExecuteDeleteAsync(ct);
            await _db.ProfilerSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.EventsKept, 0).SetProperty(x => x.StopReason, "Events removed by retention"), ct);
        }
        return old.Count;
    }
}

public sealed class SessionGoneException : Exception
{
    public SessionGoneException() : base("The capture session is not running on the server.") { }
}

/// <summary>
/// Background reader of running captures. Adaptive: a capture that produced events is read again after <c>PollMinSeconds</c>, an idle one backs off
/// to <c>PollMaxSeconds</c>. A lease on the row keeps two instances from reading the same capture. On start it recovers interrupted captures.
/// </summary>
public sealed class ProfilerCollector : BackgroundService
{
    private readonly IServiceScopeFactory _scopes; private readonly ProfilerOptions _opt; private readonly ILogger<ProfilerCollector> _log;
    private readonly Dictionary<long, (DateTime Next, int Delay)> _due = new();
    private readonly string _owner = Environment.MachineName + ":" + Environment.ProcessId;
    private DateTime _nextHousekeeping = DateTime.MinValue;

    public ProfilerCollector(IServiceScopeFactory scopes, IOptions<ProfilerOptions> opt, ILogger<ProfilerCollector> log) { _scopes = scopes; _opt = opt.Value; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try { await TickAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Profiler collector tick failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _opt.PollMinSeconds)), stop); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task TickAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var svc = scope.ServiceProvider.GetRequiredService<CaptureService>();
        var now = DateTime.UtcNow;
        List<ProfilerSession> sessions;
        try { sessions = await db.ProfilerSessions.Where(s => s.State == "Running" || s.State == "Stopping" || s.State == "Interrupted" || s.State == "Starting").ToListAsync(ct); }
        catch (SqlException) { return; }   // schema not there yet
        foreach (var s in sessions)
        {
            if (_due.TryGetValue(s.Id, out var d) && d.Next > now && (s.State == "Interrupted" || (s.State == "Running" && (s.EndsUtc is null || s.EndsUtc > now)))) continue;
            // lease: only one instance reads a capture
            var leased = await db.ProfilerSessions.Where(x => x.Id == s.Id && (x.LeaseOwner == null || x.LeaseOwner == _owner || x.LeaseUntilUtc < now))
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.LeaseOwner, _owner).SetProperty(x => x.LeaseUntilUtc, now.AddMinutes(2)), ct);
            if (leased == 0) continue;
            await db.Entry(s).ReloadAsync(ct);
            try
            {
                if (s.State == "Starting" && s.CreatedUtc < now.AddMinutes(-5)) { s.State = "Failed"; s.Error = "The capture never finished starting."; s.StoppedUtc = now; await db.SaveChangesAsync(ct); continue; }
                if (s.State is "Stopping" or "Interrupted")
                {
                    await svc.StopAsync(s, s.StopReason ?? "Recovered after interruption", s.StoppedBy, ct);
                    if (s.State == "Interrupted") _due[s.Id] = (DateTime.UtcNow.AddSeconds(_opt.PollMaxSeconds * 4), _opt.PollMaxSeconds * 4); else _due.Remove(s.Id);
                    continue;
                }
                if (s.State != "Running") continue;
                if (s.EndsUtc <= now) { await svc.StopAsync(s, "Capture duration reached", "system", ct); _due.Remove(s.Id); continue; }
                if (s.EventsKept >= s.MaxEvents) { await svc.StopAsync(s, "Event limit reached", "system", ct); _due.Remove(s.Id); continue; }
                var n = await svc.PollAsync(s, ct);
                var delay = n > 0 ? _opt.PollMinSeconds : Math.Min(_opt.PollMaxSeconds, Math.Max(_opt.PollMinSeconds, (d.Delay == 0 ? _opt.PollMinSeconds : d.Delay) * 2));
                _due[s.Id] = (DateTime.UtcNow.AddSeconds(delay), delay);
            }
            catch (SessionGoneException)
            {
                s.State = "Interrupted"; s.Error = "The capture session disappeared from the server (restart or failover). Events read before that are kept.";
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                _log.LogWarning("Profiler capture {Id} could not be read: {Error}", s.Id, ex.Message);
                s.Error = ProfilerText.Clip("Last read failed: " + MonitorService.FriendlyError(ex), 2000); await db.SaveChangesAsync(ct);
                _due[s.Id] = (DateTime.UtcNow.AddSeconds(_opt.PollMaxSeconds), _opt.PollMaxSeconds);
            }
        }
        if (now >= _nextHousekeeping)
        {
            _nextHousekeeping = now.AddHours(1);
            try { await svc.ApplyRetentionAsync(ct); } catch (Exception ex) when (ex is SqlException or InvalidOperationException) { _log.LogWarning("Profiler retention failed: {Error}", ex.Message); }
        }
    }
}
