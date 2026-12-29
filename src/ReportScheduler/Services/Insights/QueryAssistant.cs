using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Insights;

public sealed class AssistantResult
{
    public string Sql { get; set; } = "";
    public string Explanation { get; set; } = "";
    public List<string> Assumptions { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    /// <summary>high | medium | low (the model's own estimate)</summary>
    public string Confidence { get; set; } = "medium";
    public List<string> TablesUsed { get; set; } = new();

    // Decided by this application, never by the model:
    public bool Safe { get; set; }
    public string? SafetyNote { get; set; }
    public bool? Valid { get; set; }
    public string? ValidationMessage { get; set; }
    public List<string> Columns { get; set; } = new();
    public string? Model { get; set; }
    public int TablesSeen { get; set; }
}

/// <summary>
/// Turns a plain-English question into read-only T-SQL for one database. The model sees table and column names, never data.
/// The application, not the model, decides whether the result is safe (read-only) and whether it compiles against the live schema.
/// </summary>
public sealed class QueryAssistant
{
    internal const string SystemPrompt = """
        You are a senior SQL Server / Azure SQL developer who writes precise, efficient, READ-ONLY T-SQL for business users and DBAs.
        You receive a database schema (table and column names with types, primary keys, foreign keys, approximate row counts) and a request.

        Rules:
        - Output exactly ONE statement: a SELECT (optionally starting with WITH ... for CTEs). Never INSERT, UPDATE, DELETE, MERGE, DDL, EXEC, temp tables, variables or multiple statements.
        - Use ONLY tables and columns that appear in the schema, spelled exactly as given, with [schema].[table] two-part names and [brackets] around identifiers. Never invent names.
        - Join along the listed foreign keys. Prefer INNER JOIN unless missing rows matter. Alias every table.
        - Add TOP (200) to row-level listings unless the user asked for an exact count or an aggregate. Aggregates need no TOP.
        - Be efficient on big tables (see row counts): filter early, avoid SELECT *, avoid functions on indexed columns in WHERE, prefer sargable date ranges.
        - Dates: use SYSDATETIME()/GETDATE() relative to now; state the interpretation of ambiguous periods in "assumptions".
        - If the request cannot be answered from the schema, return an empty "sql" and explain what is missing in "explanation".
        - If the request asks to change data, return an empty "sql" and say this assistant is read-only.
        - When fixing an error or refining a previous query, keep what already works and change only what is needed.
        - When asked to explain a query, put the explanation in "explanation" and return the query unchanged in "sql".

        Respond with ONLY a JSON object, no markdown fences:
        {"sql":"","explanation":"2-5 plain-English sentences describing what the query returns and how","assumptions":["..."],"warnings":["performance or data caveats"],"confidence":"high|medium|low","tablesUsed":["schema.table"]}
        """;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    private static readonly Regex StartsWithSelect = new(@"^\s*(SELECT|WITH)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly MonitorTargets _targets;
    private readonly AiConfig _ai;
    private readonly IClaudeClient _claude;
    private readonly MonitorAuditor _audit;
    private readonly MonitorOptions _opt;

    public QueryAssistant(MonitorTargets targets, AiConfig ai, IClaudeClient claude, MonitorAuditor audit, Microsoft.Extensions.Options.IOptions<MonitorOptions> opt)
    {
        _targets = targets; _ai = ai; _claude = claude; _audit = audit; _opt = opt.Value;
    }

    /// <summary>mode: generate | refine | explain | fix</summary>
    public async Task<AssistantResult> AskAsync(string? user, int targetId, string? database, string mode, string? request, string? currentSql, string? error, CancellationToken ct)
    {
        mode = (mode ?? "generate").ToLowerInvariant();
        if (mode is not ("generate" or "refine" or "explain" or "fix")) throw new InvalidOperationException("Unknown mode.");
        if (mode is "generate" or "refine" && string.IsNullOrWhiteSpace(request)) throw new InvalidOperationException("Describe what you want to find out.");
        if (mode is "refine" or "explain" or "fix" && string.IsNullOrWhiteSpace(currentSql)) throw new InvalidOperationException("There is no query to work on yet.");
        if ((request?.Length ?? 0) > 4000 || (currentSql?.Length ?? 0) > 50_000) throw new InvalidOperationException("The request or the query is too long.");

        var cfg = await _ai.GetAsync(ct);
        if (string.IsNullOrWhiteSpace(cfg.ApiKey)) throw new InvalidOperationException($"The {AiProviders.Short(cfg.Provider)} API key is not set. Add it on Monitoring → Monitor & AI settings.");
        var target = await _targets.GetAsync(targetId, ct) ?? throw new InvalidOperationException("Server not found.");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        SchemaSnapshot schema;
        await using (var conn = await _targets.OpenAsync(target, database, ct))
            schema = await SchemaCatalog.ReadAsync(conn, _opt.PanelTimeoutSeconds, ct);
        if (schema.Tables.Count == 0) throw new InvalidOperationException("No user tables were found in this database.");

        // Guardrails: the request loses secrets; the current SQL and the server's error text also lose their literal values (customer data).
        var prompt = BuildUserMessage(mode, ReportScheduler.Services.Guardrails.AiScrub.Secrets(request), currentSql is null ? null : ReportScheduler.Services.Guardrails.AiScrub.Sql(currentSql),
            error is null ? null : ReportScheduler.Services.Guardrails.AiScrub.Sql(error, 2000), SchemaCatalog.ToPromptText(schema, 40_000));
        var text = await _claude.CompleteAsync(cfg.ApiKey!, cfg.Model, SystemPrompt, prompt, 3000, ct);
        var result = Parse(text);
        result.Model = cfg.Model;
        result.TablesSeen = schema.Tables.Count;
        if (schema.Truncated) result.Warnings.Add("The database is large: only part of the schema was shown to the assistant.");

        Classify(result);
        if (result.Safe) await ValidateAsync(target, database, result, ct);

        await _audit.WriteAsync(user, target, database, "AiAssist", result.Sql, result.Safe && result.Valid != false, (int)sw.ElapsedMilliseconds,
            $"{mode}: {Shorten(request ?? error ?? "", 300)}");
        return result;
    }

    internal static string BuildUserMessage(string mode, string? request, string? currentSql, string? error, string schemaText) => mode switch
    {
        "refine" => $"SCHEMA\n{schemaText}\n\nCURRENT QUERY\n{currentSql}\n\nCHANGE REQUESTED\n{request}\n\nReturn the updated query as JSON.",
        "explain" => $"SCHEMA\n{schemaText}\n\nEXPLAIN THIS QUERY (return it unchanged in \"sql\")\n{currentSql}",
        "fix" => $"SCHEMA\n{schemaText}\n\nTHIS QUERY FAILED\n{currentSql}\n\nSQL SERVER ERROR\n{error}\n\nReturn the corrected query as JSON.",
        _ => $"SCHEMA\n{schemaText}\n\nREQUEST\n{request}\n\nReturn the query as JSON."
    };

    public static AssistantResult Parse(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) throw new JsonException("The AI reply did not contain a JSON result. Try again.");
        AssistantResult r;
        try { r = JsonSerializer.Deserialize<AssistantResult>(text[start..(end + 1)], Json) ?? new AssistantResult(); }
        catch (JsonException) { throw new JsonException("The AI reply was not valid JSON. Try again."); }
        r.Sql = StripFences(r.Sql ?? "").Trim();
        r.Explanation ??= ""; r.Assumptions ??= new(); r.Warnings ??= new(); r.TablesUsed ??= new();
        r.Confidence = r.Confidence is "high" or "medium" or "low" ? r.Confidence : "medium";
        // These are decided by the application:
        r.Safe = false; r.SafetyNote = null; r.Valid = null; r.ValidationMessage = null; r.Columns = new();
        return r;
    }

    private static string StripFences(string s)
    {
        var t = s.Trim();
        if (!t.StartsWith("```")) return t;
        var nl = t.IndexOf('\n');
        t = nl < 0 ? "" : t[(nl + 1)..];
        return t.EndsWith("```") ? t[..^3] : t;
    }

    /// <summary>Marks the result safe only when it is one read-only SELECT. Everything else is shown but cannot be run.</summary>
    public static void Classify(AssistantResult r)
    {
        var (ok, reason) = CheckReadOnly(r.Sql);
        r.Safe = ok;
        r.SafetyNote = ok ? null : reason;
    }

    public static (bool Ok, string? Reason) CheckReadOnly(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return (false, "No query was produced.");
        if (ConsoleGuard.SplitBatches(sql).Count > 1) return (false, "More than one batch (GO) is not allowed.");
        if (ConsoleGuard.FindForbidden(sql) is { } forbidden) return (false, forbidden);
        if (ConsoleGuard.FindWriteKeyword(sql) is { } kw) return (false, $"The query contains '{kw}'. The assistant only produces read-only SELECT queries.");
        if (!StartsWithSelect.IsMatch(ConsoleGuard.Clean(sql))) return (false, "The query must start with SELECT or WITH.");
        var body = ConsoleGuard.Clean(sql).Trim().TrimEnd(';').Trim();
        if (body.Contains(';')) return (false, "Only a single statement is allowed.");
        return (true, null);
    }

    /// <summary>Compiles the query against the live schema without running it (sp_describe_first_result_set) and reports its columns.</summary>
    private async Task ValidateAsync(MonitorTarget target, string? database, AssistantResult r, CancellationToken ct)
    {
        try
        {
            await using var conn = await _targets.OpenAsync(target, database, ct);
            await using var cmd = new SqlCommand("EXEC sys.sp_describe_first_result_set @tsql = @t, @params = NULL, @browse_information_mode = 0;", conn) { CommandTimeout = 30 };
            cmd.Parameters.Add(new SqlParameter("@t", System.Data.SqlDbType.NVarChar, -1) { Value = r.Sql });
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            var nameOrd = rd.GetOrdinal("name");
            var typeOrd = rd.GetOrdinal("system_type_name");
            while (await rd.ReadAsync(ct))
                r.Columns.Add($"{(rd.IsDBNull(nameOrd) ? "(no name)" : rd.GetString(nameOrd))} {(rd.IsDBNull(typeOrd) ? "" : rd.GetString(typeOrd))}".Trim());
            r.Valid = true;
            r.ValidationMessage = "Compiles against the live schema.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            r.Valid = false;
            r.ValidationMessage = MonitorService.FriendlyError(ex);
        }
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
