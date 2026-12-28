using System.Net;
using System.Text;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Actions;

namespace ReportScheduler.Services.Monitoring.Audit;

/// <summary>Start a security investigation of one or more databases in the background, and e-mail the report when it is done.</summary>
public sealed record InvestigationRunBody(BulkTarget[]? Targets, DateTime From, DateTime To, string[]? Keywords, bool? ScanData, string? EmailTo, bool EmailMe = true, bool IncludeDataAudit = false);

/// <summary>One database's part of a background investigation.</summary>
public sealed class InvestigationPart
{
    public int TargetId { get; set; }
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public string? Error { get; set; }
    public SecReport? Report { get; set; }
}

/// <summary>Pure helpers: limits, recipients and the e-mail / download HTML.</summary>
public static class InvestigationRuns
{
    public const int MaxDatabases = 50;
    public const int MaxRecipients = 10;
    public const int Parallelism = 2;
    /// <summary>Rows per finding in the e-mailed report; the page shows all.</summary>
    public const int RowsPerFinding = 25;

    /// <summary>Addresses separated by ; or , — each checked, at most <see cref="MaxRecipients"/>. Throws with a plain message.</summary>
    public static List<string> Recipients(string? text)
    {
        var list = new List<string>();
        foreach (var raw in (text ?? "").Split(new[] { ';', ',', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!MimeKit.MailboxAddress.TryParse(raw, out var mb) || mb.Address != raw || !raw.Contains('@') || raw.Length > 254)
                throw new ArgumentException($"'{raw}' is not an e-mail address.");
            if (!list.Contains(raw, StringComparer.OrdinalIgnoreCase)) list.Add(raw);
        }
        if (list.Count > MaxRecipients) throw new ArgumentException($"At most {MaxRecipients} recipients.");
        return list;
    }

    public static string? Validate(InvestigationRunBody b)
    {
        var t = b.Targets ?? Array.Empty<BulkTarget>();
        if (t.Length == 0) return "Choose at least one database.";
        if (t.Length > MaxDatabases) return $"At most {MaxDatabases} databases in one investigation.";
        if (t.Any(x => !MonitorTargets.IsValidDatabaseName(x.Database))) return "Every entry needs a valid database name.";
        if (t.Select(x => (x.TargetId, x.Database!.Trim().ToLowerInvariant())).Distinct().Count() != t.Length) return "A database is listed twice.";
        try { SecurityInvestigator.Validate(b.From, b.To, SecurityInvestigator.CleanKeywords(b.Keywords)); Recipients(b.EmailTo); }
        catch (ArgumentException ex) { return ex.Message; }
        return null;
    }

    private static readonly string[] SevOrder = { "Critical", "High", "Medium", "Low", "Info" };
    public static int Rank(string? sev) { var i = Array.IndexOf(SevOrder, sev ?? "Info"); return i < 0 ? 4 : i; }

    /// <summary>One line per database: verdict and counts. No statement text.</summary>
    public static string SummaryLine(InvestigationPart p) => p.Report is { } r
        ? $"{p.Server} / {p.Database}: {r.Verdict} ({r.Counts.GetValueOrDefault("Critical")} critical, {r.Counts.GetValueOrDefault("High")} high, {r.Counts.GetValueOrDefault("Medium")} medium)"
        : $"{p.Server} / {p.Database}: not investigated: {p.Error}";

    public static string Worst(IEnumerable<InvestigationPart> parts) =>
        parts.Where(p => p.Report is not null).Select(p => p.Report!.Verdict).OrderBy(Rank).FirstOrDefault() ?? "Unknown";

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string Color(string? sev) => sev switch { "Critical" => "#a40000", "High" => "#c0392b", "Medium" => "#b06000", "Low" => "#1f5fa8", _ => "#555" };

    /// <summary>
    /// The report as one self-contained HTML document (e-mail body and download). Statement text (<c>SecRow.Script</c>) and incident payloads
    /// are left out: they stay in VishAi, so an e-mail never carries an attack payload or a literal value.
    /// </summary>
    public static string Html(InvestigationRun run, IReadOnlyList<InvestigationPart> parts, string? appUrl, bool full)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Security investigation</title><style>")
          .Append("body{font:14px/1.45 Segoe UI,Arial,sans-serif;color:#111;margin:20px;max-width:1100px}h1{font-size:21px;margin:0 0 4px}h2{font-size:17px;margin:26px 0 6px;border-bottom:2px solid #ccc}")
          .Append("h3{font-size:14px;margin:14px 0 4px}table{border-collapse:collapse;width:100%;font-size:12px;margin:4px 0}th,td{border:1px solid #ddd;padding:3px 6px;text-align:left;vertical-align:top}th{background:#f2f2f2}")
          .Append(".m{color:#555}.sev{display:inline-block;color:#fff;border-radius:3px;padding:0 6px;font-size:11px;font-weight:600}</style></head><body>");
        sb.Append("<h1>Security investigation</h1><div class=\"m\">")
          .Append(E($"{run.FromTime:yyyy-MM-dd HH:mm} to {run.ToTime:yyyy-MM-dd HH:mm} (server time) · {parts.Count} database(s) · run #{run.Id} by {run.CreatedBy} · finished {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC"))
          .Append("</div>");
        var worst = Worst(parts);
        sb.Append("<p>Overall verdict: <span class=\"sev\" style=\"background:").Append(Color(worst)).Append("\">").Append(E(worst)).Append("</span></p>");
        if (!string.IsNullOrWhiteSpace(appUrl))
            sb.Append("<p><a href=\"").Append(E(appUrl!.TrimEnd('/') + "/Monitor/Investigate?run=" + run.Id)).Append("\">Open the full report in VishAi</a> (statements, incidents and every row).</p>");

        sb.Append("<table><thead><tr><th>Server</th><th>Database</th><th>Verdict</th><th>Critical</th><th>High</th><th>Medium</th><th>Headline</th></tr></thead><tbody>");
        foreach (var p in parts.OrderBy(p => Rank(p.Report?.Verdict ?? "Info")).ThenBy(p => p.Server).ThenBy(p => p.Database))
        {
            if (p.Report is { } r)
                sb.Append("<tr><td>").Append(E(p.Server)).Append("</td><td>").Append(E(p.Database)).Append("</td><td><span class=\"sev\" style=\"background:").Append(Color(r.Verdict)).Append("\">")
                  .Append(E(r.Verdict)).Append("</span></td><td>").Append(r.Counts.GetValueOrDefault("Critical")).Append("</td><td>").Append(r.Counts.GetValueOrDefault("High"))
                  .Append("</td><td>").Append(r.Counts.GetValueOrDefault("Medium")).Append("</td><td>").Append(E(r.Headline)).Append("</td></tr>");
            else
                sb.Append("<tr><td>").Append(E(p.Server)).Append("</td><td>").Append(E(p.Database)).Append("</td><td colspan=\"5\">Not investigated: ").Append(E(p.Error)).Append("</td></tr>");
        }
        sb.Append("</tbody></table>");

        foreach (var p in parts.Where(p => p.Report is not null).OrderBy(p => Rank(p.Report!.Verdict)).ThenBy(p => p.Server).ThenBy(p => p.Database))
        {
            var r = p.Report!;
            sb.Append("<h2>").Append(E(p.Server + " / " + p.Database)).Append(" <span class=\"sev\" style=\"background:").Append(Color(r.Verdict)).Append("\">").Append(E(r.Verdict)).Append("</span></h2>");
            sb.Append("<div class=\"m\">").Append(E(r.Platform)).Append(" · ").Append(E(r.Headline)).Append("</div>");
            if (r.NextSteps.Count > 0) sb.Append("<h3>What to do next</h3><ol>").Append(string.Concat(r.NextSteps.Select(s => "<li>" + E(s) + "</li>"))).Append("</ol>");
            var incidents = r.Findings.SelectMany(f => f.Rows).Select(x => x.Incident).Where(i => i is not null).DistinctBy(i => i!.Id).ToList();
            if (incidents.Count > 0)
                sb.Append("<p><b>").Append(incidents.Count).Append(" SQL injection incident(s):</b> ").Append(E(string.Join(", ", incidents.Select(i => i!.Id + " (" + i.Severity + ")"))))
                  .Append(". Open VishAi for where each starts, the likely sender and the data at risk.</p>");
            var findings = r.Findings.Where(f => full || !f.Checked || f.Count > 0 || Rank(f.Severity) <= 2).OrderBy(f => Rank(f.Severity)).ThenByDescending(f => f.Count).ToList();
            foreach (var f in findings)
            {
                sb.Append("<h3><span class=\"sev\" style=\"background:").Append(Color(f.Severity)).Append("\">").Append(E(f.Severity)).Append("</span> ").Append(E(f.Title))
                  .Append(f.Checked ? $" · {f.Count}" : " · not checked").Append("</h3>");
                if (!string.IsNullOrWhiteSpace(f.What)) sb.Append("<div>").Append(E(f.What)).Append("</div>");
                if (!f.Checked && !string.IsNullOrWhiteSpace(f.Message)) sb.Append("<div class=\"m\">").Append(E(f.Message)).Append("</div>");
                if (f.Count > 0 && !string.IsNullOrWhiteSpace(f.Action)) sb.Append("<div><i>").Append(E(f.Action)).Append("</i></div>");
                if (f.Rows.Count > 0 && f.Columns.Length > 0)
                {
                    var take = full ? f.Rows.Count : Math.Min(RowsPerFinding, f.Rows.Count);
                    sb.Append("<table><thead><tr><th></th>").Append(string.Concat(f.Columns.Select(c => "<th>" + E(c) + "</th>"))).Append("</tr></thead><tbody>");
                    foreach (var row in f.Rows.Take(take))
                        sb.Append("<tr><td><span class=\"sev\" style=\"background:").Append(Color(row.Severity)).Append("\">").Append(E(row.Severity)).Append("</span></td>")
                          .Append(string.Concat(row.Cells.Select(c => "<td>" + E(c is { Length: > 300 } ? c[..300] + "…" : c) + "</td>"))).Append("</tr>");
                    sb.Append("</tbody></table>");
                    if (f.Rows.Count > take) sb.Append("<div class=\"m\">").Append(f.Rows.Count - take).Append(" more row(s) in VishAi.</div>");
                }
            }
            if (r.Limits.Count > 0) sb.Append("<h3>Limits of this report</h3><ul class=\"m\">").Append(string.Concat(r.Limits.Select(s => "<li>" + E(s) + "</li>"))).Append("</ul>");
        }
        sb.Append("<p class=\"m\">Read-only investigation by VishAi: catalog views, DMVs, Query Store, the plan cache, the default trace and the error log. Statement text is not included in this document.</p></body></html>");
        return sb.ToString();
    }

    public static void MapInvestigationRuns(this RouteGroupBuilder api)
    {
        api.MapPost("/changes/investigations", async (HttpContext http, InvestigationRunBody body, AppDbContext db, MonitorTargets targets, IBackgroundJobClient jobs, CancellationToken ct) =>
        {
            if (Validate(body) is { } why) return Results.BadRequest(new { error = why });
            foreach (var t in body.Targets!)
                if (t.TargetId == MonitorTargets.SchedulerDbId || await targets.GetAsync(t.TargetId, ct) is null) return Results.BadRequest(new { error = $"Server #{t.TargetId} was not found." });
            var to = Recipients(body.EmailTo);
            if (body.EmailMe && http.User.Identity?.Name is { } me)
            {
                var mine = await db.AppUsers.AsNoTracking().Where(u => u.UserName == me).Select(u => u.Email).FirstOrDefaultAsync(ct);
                if (!string.IsNullOrWhiteSpace(mine) && !to.Contains(mine, StringComparer.OrdinalIgnoreCase)) to.Insert(0, mine.Trim());
            }
            var run = new InvestigationRun
            {
                CreatedBy = http.User.Identity?.Name, FromTime = body.From, ToTime = body.To, ScanData = body.ScanData ?? true, DataAudit = body.IncludeDataAudit,
                TargetsJson = JsonSerializer.Serialize(body.Targets.Select(t => new BulkTarget(t.TargetId, t.Database!.Trim()))),
                KeywordsJson = JsonSerializer.Serialize(SecurityInvestigator.CleanKeywords(body.Keywords)),
                EmailTo = to.Count == 0 ? null : string.Join(";", to.Take(MaxRecipients)), Total = body.Targets.Length
            };
            db.InvestigationRuns.Add(run);
            await db.SaveChangesAsync(ct);
            jobs.Enqueue<InvestigationJob>(j => j.RunAsync(run.Id, CancellationToken.None));
            return Results.Ok(new { run.Id, emailTo = to });
        });

        api.MapGet("/changes/investigations", async (int? take, AppDbContext db, CancellationToken ct) =>
            Results.Ok(await db.InvestigationRuns.AsNoTracking().OrderByDescending(r => r.Id).Take(Math.Clamp(take ?? 20, 1, 100))
                .Select(r => new { r.Id, r.Status, r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc, r.FromTime, r.ToTime, r.Done, r.Total, r.Summary, r.EmailTo, r.EmailStatus, r.Error })
                .ToListAsync(ct)));

        api.MapGet("/changes/investigations/{id:long}", async (long id, AppDbContext db, ConnectionProtector protector, CancellationToken ct) =>
        {
            var r = await db.InvestigationRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Results.NotFound(new { error = "That investigation no longer exists." });
            return Results.Ok(new
            {
                r.Id, r.Status, r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc, r.FromTime, r.ToTime, r.Done, r.Total, r.Summary, r.EmailTo, r.EmailStatus, r.Error,
                parts = Parts(r, protector)
            });
        });

        api.MapGet("/changes/investigations/{id:long}/report.html", async (long id, AppDbContext db, ConnectionProtector protector, IConfiguration config, CancellationToken ct) =>
        {
            var r = await db.InvestigationRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Results.NotFound();
            var html = Html(r, Parts(r, protector), null, full: true);
            return Results.File(Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8", $"security-investigation-{id}.html");
        });
    }

    internal static List<InvestigationPart> Parts(InvestigationRun r, ConnectionProtector protector)
    {
        if (string.IsNullOrEmpty(r.ReportProtected)) return new();
        try { return JsonSerializer.Deserialize<List<InvestigationPart>>(protector.Unprotect(r.ReportProtected), JsonDefaults) ?? new(); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException) { return new(); }
    }

    internal static readonly JsonSerializerOptions JsonDefaults = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// Runs a queued <see cref="InvestigationRun"/>: each database in its own DI scope (two at a time), every one audited like the one-click
/// investigation, then one e-mail with the combined report. Never retried; a crash marks the run failed.
/// </summary>
public sealed class InvestigationJob
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ConnectionProtector _protector;
    private readonly IConfiguration _config;
    private readonly ILogger<InvestigationJob> _log;

    public InvestigationJob(IServiceScopeFactory scopes, ConnectionProtector protector, IConfiguration config, ILogger<InvestigationJob> log)
    { _scopes = scopes; _protector = protector; _config = config; _log = log; }

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(long id, CancellationToken ct)
    {
        InvestigationRun run;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var claimed = await db.InvestigationRuns.Where(r => r.Id == id && r.Status == "Queued")
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Running").SetProperty(r => r.StartedUtc, DateTime.UtcNow), ct);
            if (claimed == 0)
            {
                await db.InvestigationRuns.Where(r => r.Id == id && r.Status == "Running").ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Failed")
                    .SetProperty(r => r.Error, "Interrupted (the application restarted). Start the investigation again.").SetProperty(r => r.FinishedUtc, DateTime.UtcNow), ct);
                return;
            }
            run = await db.InvestigationRuns.AsNoTracking().FirstAsync(r => r.Id == id, ct);
        }
        try
        {
            var targets = JsonSerializer.Deserialize<List<BulkTarget>>(run.TargetsJson) ?? new();
            var keywords = JsonSerializer.Deserialize<List<string>>(run.KeywordsJson ?? "[]") ?? new();
            var parts = new InvestigationPart[targets.Count];
            var done = 0;
            using var gate = new SemaphoreSlim(InvestigationRuns.Parallelism);
            await Task.WhenAll(targets.Select(async (t, i) =>
            {
                await gate.WaitAsync(ct);
                try { parts[i] = await OneAsync(run, t, keywords, ct); }
                finally
                {
                    gate.Release();
                    var n = Interlocked.Increment(ref done);
                    using var s = _scopes.CreateScope();
                    await s.ServiceProvider.GetRequiredService<AppDbContext>().InvestigationRuns.Where(r => r.Id == id).ExecuteUpdateAsync(u => u.SetProperty(r => r.Done, n), CancellationToken.None);
                }
            }));

            var list = parts.ToList();
            var failed = list.Count(p => p.Report is null);
            run.Status = failed == 0 ? "Succeeded" : failed == list.Count ? "Failed" : "CompletedWithErrors";
            var summary = string.Join("\n", list.Select(InvestigationRuns.SummaryLine));
            var emailStatus = await EmailAsync(run, list, ct);
            using var scope2 = _scopes.CreateScope();
            await scope2.ServiceProvider.GetRequiredService<AppDbContext>().InvestigationRuns.Where(r => r.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, run.Status).SetProperty(r => r.Summary, summary).SetProperty(r => r.Done, list.Count)
                .SetProperty(r => r.ReportProtected, _protector.Protect(JsonSerializer.Serialize(list, InvestigationRuns.JsonDefaults)))
                .SetProperty(r => r.EmailStatus, emailStatus).SetProperty(r => r.Error, failed == 0 ? null : $"{failed} database(s) could not be investigated.")
                .SetProperty(r => r.FinishedUtc, DateTime.UtcNow), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Investigation run {Id} failed.", id);
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().InvestigationRuns.Where(r => r.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, "Failed").SetProperty(r => r.Error, Clip(MonitorService.FriendlyError(ex))).SetProperty(r => r.FinishedUtc, DateTime.UtcNow), CancellationToken.None);
        }
    }

    private async Task<InvestigationPart> OneAsync(InvestigationRun run, BulkTarget t, List<string> keywords, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var targets = sp.GetRequiredService<MonitorTargets>();
        var auditor = sp.GetRequiredService<MonitorAuditor>();
        var part = new InvestigationPart { TargetId = t.TargetId, Database = t.Database ?? "" };
        var target = await targets.GetAsync(t.TargetId, ct);
        if (target is null) { part.Server = "#" + t.TargetId; part.Error = "Server not found."; return part; }
        part.Server = target.Name;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            part.Report = await sp.GetRequiredService<SecurityInvestigator>().RunAsync(target, part.Database, run.FromTime, run.ToTime, keywords, ct, null, run.ScanData);
            var r = part.Report;
            if (run.DataAudit)
            {
                var audit = await sp.GetRequiredService<ChangeAuditRunner>().CreateAsync(run.CreatedBy, target, part.Database,
                    new AuditOptions { From = run.FromTime, To = run.ToTime, IncludeInserts = true, IncludeUpdates = true, DecodeValues = true, SchemaChanges = false, Statements = false }, ct);
                sp.GetRequiredService<IBackgroundJobClient>().Enqueue<ChangeAuditJob>(j => j.RunAsync(audit.Id, CancellationToken.None));
                r.DataAuditRunId = audit.Id;
            }
            await auditor.WriteAsync(run.CreatedBy, target, part.Database, "SecurityScan", null, true, (int)sw.ElapsedMilliseconds,
                $"Investigation run #{run.Id}: {run.FromTime:yyyy-MM-dd HH:mm} to {run.ToTime:yyyy-MM-dd HH:mm}, verdict {r.Verdict}, {r.Counts.GetValueOrDefault("Critical")} critical, {r.Counts.GetValueOrDefault("High")} high");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            part.Error = MonitorService.FriendlyError(ex);
            await auditor.WriteAsync(run.CreatedBy, target, part.Database, "SecurityScan", null, false, (int)sw.ElapsedMilliseconds, $"Investigation run #{run.Id}: {part.Error}");
        }
        return part;
    }

    private async Task<string?> EmailAsync(InvestigationRun run, List<InvestigationPart> parts, CancellationToken ct)
    {
        var to = InvestigationRuns.Recipients(run.EmailTo);
        if (to.Count == 0) return "Not e-mailed (no recipient; add an e-mail address to your account or to the form).";
        try
        {
            using var scope = _scopes.CreateScope();
            var mail = scope.ServiceProvider.GetRequiredService<EmailSender>();
            var appUrl = SecureUrl.OrEmpty(_config["App:PublicBaseUrl"]) is { Length: > 0 } u ? u : null;
            var body = InvestigationRuns.Html(run, parts, appUrl, full: false);
            var file = InvestigationRuns.Html(run, parts, appUrl, full: true);
            var worst = InvestigationRuns.Worst(parts);
            var subject = parts.Count == 1
                ? $"VishAi security investigation: {parts[0].Server} / {parts[0].Database}: {worst}"
                : $"VishAi security investigation: {parts.Count} databases, worst verdict {worst}";
            await mail.SendAsync(to, Array.Empty<string>(), subject, body, new[] { new EmailAttachment($"security-investigation-{run.Id}.html", Encoding.UTF8.GetBytes(file), "text/html") }, ct);
            return $"E-mailed to {string.Join(", ", to)} at {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Investigation run {Id}: e-mail failed.", run.Id);
            return Clip("E-mail failed: " + ex.Message, 400);
        }
    }

    private static string Clip(string s, int n = 2000) => s.Length <= n ? s : s[..n];
}
