using System.Text.Json;
using System.Text.Json.Serialization;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Ai;

public sealed class TuningRecommendation
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>index | statistics | query | plan | configuration | maintenance | capacity</summary>
    public string Category { get; set; } = "";
    /// <summary>high | medium | low</summary>
    public string Priority { get; set; } = "medium";
    public string Rationale { get; set; } = "";
    public string Evidence { get; set; } = "";
    public string ExpectedBenefit { get; set; } = "";
    public string Risk { get; set; } = "";
    public string Script { get; set; } = "";
    public string Rollback { get; set; } = "";

    // Set by this application, never by the model:
    public bool Applicable { get; set; }
    public string? ScriptKind { get; set; }
    public string? ValidationNote { get; set; }
    public bool Applied { get; set; }
    public DateTime? AppliedUtc { get; set; }
    public string? ApplyResult { get; set; }
}

public sealed class TuningReport
{
    public string Summary { get; set; } = "";
    public string OverallRisk { get; set; } = "";
    public List<TuningRecommendation> Recommendations { get; set; } = new();
}

/// <summary>Collects performance evidence from a database, asks Claude for a diagnosis, and applies approved fixes safely.</summary>
public sealed class TuningAdvisor
{
    internal const string SystemPrompt = """
        You are a senior SQL Server and Azure SQL performance engineer doing a production review. You receive JSON evidence collected from DMVs
        and Query Store (query text has literal values replaced by ?). Diagnose the biggest performance problems and recommend fixes.

        Rules:
        - Use only objects (schemas, tables, indexes, columns, statistics, query ids, plan ids) that appear in the evidence. Never invent names.
        - Base every recommendation on numbers in the evidence and quote them in "evidence". If the evidence is thin, say so in the summary instead of guessing.
        - Order recommendations by expected impact, at most 12. Prefer a few high-value changes over many small ones.
        - "script" must be EMPTY unless it is exactly ONE statement of these kinds, with every identifier in [brackets] and TWO-part names [schema].[object] (no database part):
            CREATE [UNIQUE] NONCLUSTERED INDEX [name] ON [schema].[table] ([col1], [col2]) INCLUDE ([col3]) WITH (ONLINE = ON, SORT_IN_TEMPDB = ON)
            UPDATE STATISTICS [schema].[table] [stats_name] WITH FULLSCAN
            ALTER INDEX [name] ON [schema].[table] REBUILD WITH (ONLINE = ON)     (or REORGANIZE)
            EXEC sp_query_store_force_plan @query_id = 1, @plan_id = 2
            EXEC sp_recompile N'[schema].[table]'
          No comments, no semicolons inside, no other statements. Use ONLINE = ON for index builds on Azure SQL and Enterprise/Developer editions.
        - For anything else (query rewrites, parameter sniffing fixes, configuration, dropping unused indexes, capacity changes) leave "script" empty and put the exact
          recommended change in "rationale". Never recommend dropping an index or table as an automatic step.
        - "rollback" should be the statement that undoes the change (for example DROP INDEX for a new index) or empty.
        - Merge duplicate or overlapping missing-index suggestions into one index. Check existing indexes in the evidence before suggesting a new one.
        - Be honest about risk (blocking while building, log growth, plan changes) in "risk".

        Respond with ONLY a JSON object, no markdown fences, in this shape:
        {"summary":"2-4 sentences","overallRisk":"low|medium|high","recommendations":[{"id":"r1","title":"","category":"index|statistics|query|plan|configuration|maintenance|capacity","priority":"high|medium|low","rationale":"","evidence":"","expectedBenefit":"","risk":"","script":"","rollback":""}]}
        """;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    private readonly AppDbContext _db;
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly AiConfig _ai;
    private readonly IClaudeClient _claude;
    private readonly MonitorAuditor _audit;
    private readonly MonitorOptions _opt;
    private readonly ILogger<TuningAdvisor> _log;

    public TuningAdvisor(AppDbContext db, MonitorTargets targets, MonitorService monitor, AiConfig ai, IClaudeClient claude,
        MonitorAuditor audit, IOptions<MonitorOptions> opt, ILogger<TuningAdvisor> log, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    {
        _db = db; _targets = targets; _monitor = monitor; _ai = ai; _claude = claude; _audit = audit; _opt = opt.Value; _log = log; _gate = gate;
    }
    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;

    // ---------------------------------------------------------------- queueing

    /// <summary>Creates the run row (visible immediately in the UI) and returns it. The caller enqueues <see cref="TuningJob"/>.</summary>
    public async Task<TuningRun> CreateRunAsync(string? user, MonitorTarget t, string? database, CancellationToken ct)
    {
        var run = new TuningRun
        {
            TargetId = t.Id, TargetName = t.Name, DatabaseName = string.IsNullOrWhiteSpace(database) ? t.Connection.InitialCatalog : database.Trim(),
            Status = "Queued", TriggeredBy = user, CreatedUtc = DateTime.UtcNow
        };
        _db.TuningRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        return run;
    }

    // ---------------------------------------------------------------- analysis

    public async Task ExecuteRunAsync(long runId, CancellationToken ct)
    {
        var run = await _db.TuningRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            run.Status = "Running";
            await _db.SaveChangesAsync(ct);

            var cfg = await _ai.GetAsync(ct);
            if (string.IsNullOrWhiteSpace(cfg.ApiKey)) throw new InvalidOperationException($"The {AiProviders.Short(cfg.Provider)} API key is not set. Add it on Monitoring → Monitor & AI settings.");
            var target = await _targets.GetAsync(run.TargetId, ct) ?? throw new InvalidOperationException("The server no longer exists.");

            var evidence = await BuildEvidenceAsync(target, run.DatabaseName, cfg.RedactLiterals, ct);
            var text = await _claude.CompleteAsync(cfg.ApiKey!, cfg.Model,
                SystemPrompt, "Review this evidence and return the JSON described.\n\n" + evidence, 8000, ct);

            var report = ParseReport(text);
            run.Summary = report.Summary;
            run.RecommendationsJson = JsonSerializer.Serialize(report.Recommendations, Json);
            run.Model = cfg.Model;
            run.Status = "Completed";
            run.Error = null;
            await _db.SaveChangesAsync(ct);
            await _audit.WriteAsync(run.TriggeredBy, target, run.DatabaseName, "AiAnalyze", null, true, (int)sw.ElapsedMilliseconds,
                $"{report.Recommendations.Count} recommendation(s), {report.Recommendations.Count(r => r.Applicable)} applicable; model {cfg.Model}; literals {(cfg.RedactLiterals ? "redacted" : "NOT redacted")}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Status = "Failed"; run.Error = "Cancelled.";
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "AI tuning run {RunId} failed.", runId);
            run.Status = "Failed";
            run.Error = ex is ClaudeApiException or InvalidOperationException or JsonException ? ex.Message : MonitorService.FriendlyError(ex);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>Builds the JSON the model sees. Only metadata and (redacted) query text, never table data.</summary>
    public async Task<string> BuildEvidenceAsync(MonitorTarget t, string? database, bool redact, CancellationToken ct)
    {
        var none = new Dictionary<string, string?>();
        async Task<PanelResult> Run(string panel, Dictionary<string, string?>? args = null) =>
            await _monitor.RunPanelAsync(t, panel, database, args ?? none, ct);

        var platform = await _monitor.DetectPlatformAsync(t, ct);
        var panels = new (string Name, PanelResult Result, int Take, Func<object?[], List<string>, bool>? Filter)[]
        {
            ("serverInfo", await Run("serverInfo"), 1, null),
            ("topWaits", await Run("waits"), 10, null),
            ("topQueriesByCpu", await Run("topQueries", new() { ["top"] = "25", ["sort"] = "cpu" }), 15, null),
            ("topQueriesByReads", await Run("topQueries", new() { ["top"] = "25", ["sort"] = "reads" }), 10, null),
            ("missingIndexes", await Run("missingIndexes"), 15, null),
            ("queryStoreRegressedQueries", await Run("queryStoreRegressed"), 10, null),
            ("fragmentedIndexes", await Run("indexFragmentation"), 15, (row, cols) => !string.Equals(Cell(row, cols, "recommendation"), "OK", StringComparison.OrdinalIgnoreCase)),
            ("unusedIndexes", await Run("indexUsage"), 15, (row, cols) => !string.IsNullOrEmpty(Cell(row, cols, "note"))),
            ("staleStatistics", await Run("statistics"), 15, null),
            ("fileIoLatency", await Run("ioLatency"), 6, null),
        };

        for (var scale = 1.0; ; scale /= 2)
        {
            var doc = new Dictionary<string, object?>
            {
                ["platform"] = platform.Label(),
                ["database"] = database ?? t.Connection.InitialCatalog,
                ["collectedUtc"] = DateTime.UtcNow.ToString("u"),
                ["literalsRedacted"] = redact,
            };
            foreach (var (name, result, take, filter) in panels)
                doc[name] = Slim(result, Math.Max(1, (int)(take * scale)), redact, database, filter);
            var json = JsonSerializer.Serialize(doc, Json);
            if (json.Length <= _opt.AiMaxEvidenceChars || scale < 0.2) return json.Length <= _opt.AiMaxEvidenceChars ? json : json[.._opt.AiMaxEvidenceChars];
        }
    }

    private static string? Cell(object?[] row, List<string> cols, string name)
    {
        var i = cols.FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? null : Convert.ToString(row[i], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static readonly string[] TextColumns = { "query_text", "statement_text", "batch_text" };

    private static object Slim(PanelResult r, int take, bool redact, string? database, Func<object?[], List<string>, bool>? filter)
    {
        if (r.Error is not null) return new { unavailable = r.Error };
        if (r.NotApplicable is not null) return new { unavailable = r.NotApplicable };
        var cols = r.Data.Columns;
        var dbIdx = cols.FindIndex(c => c == "database_name");
        var textIdx = cols.Select((c, i) => (c, i)).Where(x => TextColumns.Contains(x.c)).Select(x => x.i).ToHashSet();

        var rows = r.Data.Rows
            .Where(row => database is null || dbIdx < 0 || row[dbIdx] is null || string.Equals(row[dbIdx]?.ToString(), database, StringComparison.OrdinalIgnoreCase))
            .Where(row => filter is null || filter(row, cols))
            .Take(take)
            .Select(row =>
            {
                var o = new object?[row.Length];
                for (var i = 0; i < row.Length; i++)
                    o[i] = textIdx.Contains(i) && row[i] is string s ? (redact ? LiteralRedactor.Redact(s) : LiteralRedactor.Compact(s)) : row[i];
                return o;
            }).ToList();
        return new { columns = cols, rows };
    }

    // ---------------------------------------------------------------- parsing

    /// <summary>Turns the model's reply into recommendations and decides, itself, which ones may be applied with one click.</summary>
    public static TuningReport ParseReport(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) throw new JsonException("The AI reply did not contain a JSON result. Try again.");

        TuningReport report;
        try { report = JsonSerializer.Deserialize<TuningReport>(text[start..(end + 1)], Json) ?? new TuningReport(); }
        catch (JsonException) { throw new JsonException("The AI reply was not valid JSON. Try again."); }

        var n = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in report.Recommendations)
        {
            n++;
            if (string.IsNullOrWhiteSpace(r.Id) || !seen.Add(r.Id)) r.Id = "r" + n;
            r.Script ??= ""; r.Rollback ??= "";
            r.Applied = false; r.AppliedUtc = null; r.ApplyResult = null;   // never trust these from the model
            if (string.IsNullOrWhiteSpace(r.Script)) { r.Applicable = false; r.ScriptKind = null; continue; }
            var check = TuningScriptValidator.Validate(r.Script);
            r.Applicable = check.Ok;
            r.ScriptKind = check.Ok ? check.Kind : null;
            r.ValidationNote = check.Ok ? null : check.Reason;
        }
        report.Recommendations = report.Recommendations.Take(12).ToList();
        return report;
    }

    public static List<TuningRecommendation> ReadRecommendations(TuningRun run) =>
        string.IsNullOrEmpty(run.RecommendationsJson) ? new() : JsonSerializer.Deserialize<List<TuningRecommendation>>(run.RecommendationsJson, Json) ?? new();

    // ---------------------------------------------------------------- apply

    public async Task<(bool Ok, string Message)> ApplyAsync(string? user, long runId, string recId, bool confirmed, CancellationToken ct)
    {
        var run = await _db.TuningRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null) return (false, "That analysis no longer exists.");
        var recs = ReadRecommendations(run);
        var rec = recs.FirstOrDefault(r => string.Equals(r.Id, recId, StringComparison.OrdinalIgnoreCase));
        if (rec is null) return (false, "Recommendation not found.");
        if (!confirmed) return (false, "Confirm that you reviewed the script before applying it.");
        if (rec.Applied) return (false, "This recommendation was already applied.");

        // Re-validate here: the stored text is what runs, and it must still pass the whitelist.
        var check = TuningScriptValidator.Validate(rec.Script);
        if (!check.Ok) return (false, check.Reason ?? "This script cannot be applied automatically.");

        var target = await _targets.GetAsync(run.TargetId, ct);
        if (target is null) return (false, "The server no longer exists.");
        if (!target.AllowChanges)
        {
            await _audit.WriteAsync(user, target, run.DatabaseName, "AiApply", check.Normalized, false, 0, "Refused: changes are switched off for this server.");
            return (false, $"Changes are switched off for '{target.Name}'. An admin can allow them on the Databases page (Allow changes).");
        }
        if (_gate is not null)
        {
            // AI output only runs after the validator above; the gate adds the lock switch, the application-database rule and the forbidden check.
            var d = await _gate.CheckAsync(new("AiApply", ReportScheduler.Services.Guardrails.WriteGate.RefOf(target), run.DatabaseName, check.Normalized, null, user, Confirmed: true, Summary: rec.Title), ct);
            if (!d.Allowed) return (false, d.Message);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? error = null;
        try
        {
            await using var conn = await _targets.OpenAsync(target, run.DatabaseName, ct);
            await using var cmd = new SqlCommand(check.Normalized, conn) { CommandTimeout = 1800 };
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { error = MonitorService.FriendlyError(ex); }

        var ms = (int)sw.ElapsedMilliseconds;
        await _audit.WriteAsync(user, target, run.DatabaseName, "AiApply", check.Normalized, error is null, ms, error ?? $"Applied recommendation {rec.Id}: {rec.Title}");
        if (error is not null) return (false, "The server rejected the statement: " + error);

        rec.Applied = true; rec.AppliedUtc = DateTime.UtcNow; rec.ApplyResult = $"Applied by {user ?? "admin"} in {ms / 1000.0:0.0}s";
        run.RecommendationsJson = JsonSerializer.Serialize(recs, Json);
        await _db.SaveChangesAsync(ct);
        return (true, rec.ApplyResult);
    }
}

/// <summary>Hangfire entry point: one AI analysis per run row (several can run in parallel, one per database).</summary>
public sealed class TuningJob
{
    private readonly TuningAdvisor _advisor;
    private readonly ReportScheduler.Services.Operations.OperationTracker _tracker;
    private readonly AppDbContext _db;
    public TuningJob(TuningAdvisor advisor, ReportScheduler.Services.Operations.OperationTracker tracker, AppDbContext db) { _advisor = advisor; _tracker = tracker; _db = db; }

    [AutomaticRetry(Attempts = 0)]
    [Queue("default")]
    public async Task RunAsync(long runId, CancellationToken ct)
    {
        var owner = await _db.TuningRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.TriggeredBy).FirstOrDefaultAsync(ct);
        using var op = _tracker.Begin("tuning:" + runId, "tuning", "AI tuning analysis", owner, "tuning");
        op.Report(message: "Collecting evidence and asking the model…");
        await _advisor.ExecuteRunAsync(runId, ct);
    }
}
