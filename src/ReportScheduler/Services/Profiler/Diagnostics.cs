using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Profiler;

/// <summary>A procedure as the server holds it: definition (null when encrypted or not visible), module settings and deployment-relevant facts.</summary>
public sealed class ProcInfo
{
    public int ObjectId { get; set; }
    public string Schema { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Definition { get; set; }
    public bool AnsiNulls { get; set; } = true;
    public bool QuotedIdentifier { get; set; } = true;
    public bool IsClr { get; set; }
    public bool NativelyCompiled { get; set; }
    public bool Signed { get; set; }
    public bool SchemaBoundReferenced { get; set; }
    public int Compatibility { get; set; }
    public DateTime Modified { get; set; }
    public string Hash => SpModule.Hash(Definition);

    /// <summary>Why no rewrite can be proposed, or null.</summary>
    public string? Unsupported =>
        IsClr ? "CLR procedure: no T-SQL definition."
        : NativelyCompiled ? "Natively compiled procedure: not supported by the fix workflow."
        : Definition is null ? "The definition is encrypted or not visible to this login (VIEW DEFINITION); no rewrite is attempted."
        : null;
}

/// <summary>Reads definitions, metadata and execution evidence for one procedure. Read-only.</summary>
public static class SpEvidenceLoader
{
    public static async Task<ProcInfo?> ProcAsync(SqlConnection c, string schema, string name, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("""
            SELECT o.object_id, s.name, o.name, m.definition, ISNULL(m.uses_ansi_nulls, 1), ISNULL(m.uses_quoted_identifier, 1), CAST(CASE WHEN o.type = 'PC' THEN 1 ELSE 0 END AS bit),
                   CAST(ISNULL(m.uses_native_compilation, 0) AS bit), CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.crypt_properties cp WHERE cp.major_id = o.object_id AND cp.class = 1) THEN 1 ELSE 0 END AS bit),
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.sql_expression_dependencies d JOIN sys.sql_modules rm ON rm.object_id = d.referencing_id WHERE d.referenced_id = o.object_id AND rm.is_schema_bound = 1) THEN 1 ELSE 0 END AS bit),
                   (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()), o.modify_date
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.type IN ('P','PC') AND s.name = @s AND o.name = @n
            """, c) { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@s", schema); cmd.Parameters.AddWithValue("@n", name);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new ProcInfo
        {
            ObjectId = r.GetInt32(0), Schema = r.GetString(1), Name = r.GetString(2), Definition = r.IsDBNull(3) ? null : r.GetString(3),
            AnsiNulls = Convert.ToBoolean(r.GetValue(4)), QuotedIdentifier = Convert.ToBoolean(r.GetValue(5)), IsClr = r.GetBoolean(6), NativelyCompiled = r.GetBoolean(7),
            Signed = r.GetBoolean(8), SchemaBoundReferenced = r.GetBoolean(9), Compatibility = r.IsDBNull(10) ? 0 : Convert.ToInt32(r.GetValue(10)), Modified = r.GetDateTime(11)
        };
    }

    private static async Task<List<T>> ListAsync<T>(SqlConnection c, string sql, Func<SqlDataReader, T> map, CancellationToken ct, int objectId, List<string> notEvaluated, string what)
    {
        var list = new List<T>();
        try
        {
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
            cmd.Parameters.AddWithValue("@id", objectId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(map(r));
        }
        catch (SqlException ex) { notEvaluated.Add($"{what}: not available ({ex.Message.Split('.')[0]})."); }
        return list;
    }

    private const string RefTables = """
        SELECT DISTINCT d.referenced_id FROM sys.sql_expression_dependencies d JOIN sys.objects t ON t.object_id = d.referenced_id
        WHERE d.referencing_id = @id AND t.type = 'U' AND d.referenced_database_name IS NULL
        """;

    public static async Task<SpContext> ContextAsync(SqlConnection c, ProcInfo proc, CancellationToken ct)
    {
        var ctx = new SpContext { Schema = proc.Schema, Name = proc.Name, Definition = proc.Definition, QuotedIdentifier = proc.QuotedIdentifier, Compatibility = proc.Compatibility };
        var ne = ctx.NotEvaluated; var id = proc.ObjectId;

        foreach (var (table, col, type) in await ListAsync(c, $"""
            SELECT LOWER(s.name + '.' + t.name), col.name, ty.name + CASE WHEN ty.name IN ('varchar','char','varbinary','binary') THEN '(' + CASE WHEN col.max_length = -1 THEN 'max' ELSE CAST(col.max_length AS varchar(10)) END + ')'
                                                         WHEN ty.name IN ('nvarchar','nchar') THEN '(' + CASE WHEN col.max_length = -1 THEN 'max' ELSE CAST(col.max_length / 2 AS varchar(10)) END + ')' ELSE '' END
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.columns col ON col.object_id = t.object_id JOIN sys.types ty ON ty.user_type_id = col.user_type_id
            WHERE t.object_id IN ({RefTables})
            """, r => (r.GetString(0), r.GetString(1), r.GetString(2)), ct, id, ne, "Column types"))
        {
            if (!ctx.Columns.TryGetValue(table, out var d)) ctx.Columns[table] = d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            d[col] = type;
        }

        ctx.Indexes = await ListAsync(c, $"""
            SELECT s.name + '.' + t.name, i.name, i.is_unique, i.is_primary_key, i.is_disabled,
                   STUFF((SELECT ',' + c.name FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 1, ''),
                   STUFF((SELECT ',' + c.name FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1 ORDER BY c.name FOR XML PATH('')), 1, 1, '')
            FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE i.index_id > 0 AND i.is_hypothetical = 0 AND t.object_id IN ({RefTables})
            """, r => new IndexInfo(r.GetString(0), r.IsDBNull(1) ? "(heap)" : r.GetString(1), (r.IsDBNull(5) ? "" : r.GetString(5)).Split(',', StringSplitOptions.RemoveEmptyEntries),
                (r.IsDBNull(6) ? "" : r.GetString(6)).Split(',', StringSplitOptions.RemoveEmptyEntries), r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(4)), ct, id, ne, "Indexes");

        ctx.Stats = await ListAsync(c, $"""
            SELECT s.name + '.' + t.name, st.name, ISNULL(sp.rows, 0), ISNULL(sp.modification_counter, 0), sp.last_updated
            FROM sys.stats st JOIN sys.tables t ON t.object_id = st.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id
            CROSS APPLY sys.dm_db_stats_properties(st.object_id, st.stats_id) sp
            WHERE t.object_id IN ({RefTables})
            """, r => new StatInfo(r.GetString(0), r.GetString(1), Convert.ToInt64(r.GetValue(2)), Convert.ToInt64(r.GetValue(3)), r.IsDBNull(4) ? null : r.GetDateTime(4)), ct, id, ne, "Statistics");

        ctx.MissingIndexes = await ListAsync(c, $"""
            SELECT TOP (10) OBJECT_SCHEMA_NAME(d.object_id) + '.' + OBJECT_NAME(d.object_id), ISNULL(d.equality_columns, ''), ISNULL(d.inequality_columns, ''), ISNULL(d.included_columns, ''),
                   CAST(s.avg_user_impact AS float), s.user_seeks
            FROM sys.dm_db_missing_index_details d JOIN sys.dm_db_missing_index_groups g ON g.index_handle = d.index_handle
            JOIN sys.dm_db_missing_index_group_stats s ON s.group_handle = g.index_group_handle
            WHERE d.database_id = DB_ID() AND d.object_id IN ({RefTables})
            ORDER BY s.avg_user_impact * s.user_seeks DESC
            """, r => new MissingIndexInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetDouble(4), Convert.ToInt64(r.GetValue(5))), ct, id, ne, "Missing-index DMV");

        var spills = await HasColumnAsync(c, "dm_exec_query_stats", "total_spills", ct);
        ctx.Cached = await ListAsync(c, $"""
            SELECT qs.statement_start_offset, qs.statement_end_offset,
                   SUBSTRING(st.text, qs.statement_start_offset / 2 + 1, (CASE WHEN qs.statement_end_offset = -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END - qs.statement_start_offset) / 2 + 1),
                   qs.execution_count, qs.total_worker_time, qs.total_logical_reads, {(spills ? "qs.total_spills" : "CAST(0 AS bigint)")}, ISNULL(qs.max_grant_kb, 0), ISNULL(qs.max_used_grant_kb, 0)
            FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
            WHERE st.objectid = @id AND st.dbid = DB_ID()
            """, r => new CachedStatement(r.GetInt32(0), r.GetInt32(1), LiteralRedactor.Redact(r.IsDBNull(2) ? "" : r.GetString(2), 400), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), Convert.ToInt64(r.GetValue(6)), Convert.ToInt64(r.GetValue(7)), Convert.ToInt64(r.GetValue(8))),
            ct, id, ne, "Plan cache statistics");
        if (!spills) ne.Add("Spills: this engine's plan cache statistics have no total_spills column.");

        ctx.QueryStore = await ListAsync(c, """
            IF EXISTS (SELECT 1 FROM sys.database_query_store_options WHERE actual_state IN (1, 2))
            SELECT q.query_id, p.plan_id, SUM(rs.avg_duration * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0), SUM(rs.count_executions), LEFT(qt.query_sql_text, 400)
            FROM sys.query_store_query q JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id JOIN sys.query_store_plan p ON p.query_id = q.query_id
            JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
            WHERE q.object_id = @id
            GROUP BY q.query_id, p.plan_id, qt.query_sql_text
            """, r => new QsPlan(r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? 0 : Convert.ToDouble(r.GetValue(2)), Convert.ToInt64(r.GetValue(3)), LiteralRedactor.Redact(r.GetString(4), 300)), ct, id, ne, "Query Store");
        if (ctx.QueryStore.Count == 0) ne.Add("Query Store history: off or no data for this procedure (it is never switched on by the application).");

        // Deadlocks: system_health is read, never changed. Only on SQL Server / Managed Instance.
        try
        {
            await using var cmd = new SqlCommand("""
                IF CAST(SERVERPROPERTY('EngineEdition') AS int) <> 5
                SELECT COUNT(*) FROM (
                  SELECT CAST(t.target_data AS xml) AS x FROM sys.dm_xe_session_targets t JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address
                  WHERE s.name = N'system_health' AND t.target_name = N'ring_buffer') rb
                CROSS APPLY rb.x.nodes('/RingBufferTarget/event[@name="xml_deadlock_report"]') n(e)
                WHERE n.e.value('count(.//frame[contains(@procname, sql:variable("@p"))])', 'int') > 0
                ELSE SELECT CAST(NULL AS int)
                """, c) { CommandTimeout = 30 };
            cmd.Parameters.AddWithValue("@p", proc.Schema + "." + proc.Name);
            var v = await cmd.ExecuteScalarAsync(ct);
            ctx.Deadlocks = v is int n ? n : null;
            if (ctx.Deadlocks is null) ne.Add("Deadlocks: system_health is not readable on Azure SQL Database from here.");
        }
        catch (SqlException ex) { ne.Add("Deadlocks: system_health not readable (" + ex.Message.Split('.')[0] + ")."); }
        return ctx;
    }

    private static async Task<bool> HasColumnAsync(SqlConnection c, string view, string column, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.all_columns WHERE object_id = OBJECT_ID(N'sys.' + @v) AND name = @c", c);
        cmd.Parameters.AddWithValue("@v", view); cmd.Parameters.AddWithValue("@c", column);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    /// <summary>Captured executions of this procedure from a stored capture (no database access).</summary>
    public static async Task AddCapturedAsync(AppDbContext db, SpContext ctx, long sessionId, int objectId, CancellationToken ct)
    {
        var calls = await db.ProfilerCalls.AsNoTracking().Where(c => c.SessionId == sessionId && c.ObjectId == objectId).ToListAsync(ct);
        ctx.Calls = calls.Select(c => new CapturedCall(c.Utc, c.Status, c.DurationUs, c.CpuUs, c.Reads, c.Correlation, c.Fingerprint ?? (c.SchemaName + "." + c.ProcName), c.ErrorSummary, c.MetricBasis)).ToList();
        var stIds = new List<long>();
        foreach (var c in calls.Where(c => c.DetailJson is not null))
            using (var doc = JsonDocument.Parse(c.DetailJson!)) if (doc.RootElement.TryGetProperty("statements", out var s)) stIds.AddRange(s.EnumerateArray().Select(x => x.GetInt64()));
        if (stIds.Count > 0)
            foreach (var chunk in stIds.Chunk(1000))
                ctx.Statements.AddRange((await db.ProfilerEvents.AsNoTracking().Where(e => chunk.Contains(e.Id)).ToListAsync(ct))
                    .Select(e => new CapturedStatement(e.OffsetStart ?? 0, e.Line ?? 0, e.Statement ?? "", e.CpuUs ?? 0, e.Reads ?? 0, e.DurationUs ?? 0)));
    }
}

/// <summary>Runs an analysis and stores it with its findings.</summary>
public sealed class DiagnosticsService
{
    private readonly AppDbContext _db; private readonly ProfilerConnections _conns; private readonly ProfilerOptions _opt;
    public DiagnosticsService(AppDbContext db, ProfilerConnections conns, IOptions<ProfilerOptions> opt) { _db = db; _conns = conns; _opt = opt.Value; }

    public async Task<(ProfilerAnalysis? Analysis, string? Error)> AnalyzeAsync(int targetId, string procedure, long? sessionId, string? user, CancellationToken ct)
    {
        var target = await _db.ProfilerTargets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == targetId, ct);
        if (target is null) return (null, "Choose a connection and database first.");
        var split = ProfilerText.SplitName(procedure);
        if (split is null) return (null, "Give the procedure as schema.name.");
        if (sessionId is long sid && !await _db.ProfilerSessions.AnyAsync(s => s.Id == sid && s.TargetId == targetId, ct)) return (null, "That capture belongs to another database.");
        await using var c = await _conns.OpenAsync(target, ct);
        var proc = await SpEvidenceLoader.ProcAsync(c, split.Value.Schema, split.Value.Name, ct);
        if (proc is null) return (null, $"{procedure} was not found in {target.DatabaseName}.");
        var ctx = await SpEvidenceLoader.ContextAsync(c, proc, ct);
        ctx.NPlusOneThreshold = _opt.NPlusOneThreshold;
        if (sessionId is long s) await SpEvidenceLoader.AddCapturedAsync(_db, ctx, s, proc.ObjectId, ct);
        if (proc.Unsupported is { } why) ctx.NotEvaluated.Add("Definition rules and automatic fixes: " + why);
        var drafts = SpAnalyzer.Analyze(ctx);
        if (proc.Unsupported is not null) foreach (var d in drafts.Where(d => d.FixSupport == "auto")) d.FixSupport = "manual";

        var a = new ProfilerAnalysis
        {
            TargetId = targetId, SchemaName = proc.Schema, ProcName = proc.Name, DefinitionHash = proc.Definition is null ? null : proc.Hash, EngineVersion = SpRuleCatalog.EngineVersion,
            Utc = DateTime.UtcNow, By = user, SessionId = sessionId, Unsupported = proc.Unsupported,
            Summary = JsonSerializer.Serialize(new
            {
                notEvaluated = ctx.NotEvaluated, executions = ctx.Calls.Count, statements = ctx.Statements.Count, cachedStatements = ctx.Cached.Count, queryStorePlans = ctx.QueryStore.Count,
                referencedTables = ctx.Columns.Keys, signed = proc.Signed, schemaBoundReferenced = proc.SchemaBoundReferenced, modified = proc.Modified, compatibility = proc.Compatibility
            })
        };
        _db.ProfilerAnalyses.Add(a); await _db.SaveChangesAsync(ct);
        _db.ProfilerFindings.AddRange(drafts.Select(d => new ProfilerFinding
        {
            AnalysisId = a.Id, TargetId = targetId, SchemaName = proc.Schema, ProcName = proc.Name, RuleId = d.RuleId, RuleVersion = d.RuleVersion, Severity = d.Severity, Confidence = d.Confidence,
            Title = ProfilerText.Clip(d.Title, 300), Evidence = d.Evidence, EvidenceKind = ProfilerText.Clip(d.EvidenceKind, 100), Line = d.Line, Col = d.Col, Recommendation = ProfilerText.Clip(d.Recommendation, 2000),
            Tradeoffs = ProfilerText.Clip(d.Tradeoffs, 2000), Validation = ProfilerText.Clip(d.Validation, 2000), FixSupport = d.FixSupport
        }));
        await _db.SaveChangesAsync(ct);
        return (a, null);
    }
}
