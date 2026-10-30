using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Audit;

/// <summary>Creates, executes and reads back change-audit runs. A run is a background job because reading a big log can take minutes.</summary>
public sealed class ChangeAuditRunner
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };

    private readonly AppDbContext _db;
    private readonly MonitorTargets _targets;
    private readonly ChangeAuditService _service;
    private readonly ConnectionProtector _protector;
    private readonly MonitorAuditor _audit;
    private readonly ILogger<ChangeAuditRunner> _log;

    public ChangeAuditRunner(AppDbContext db, MonitorTargets targets, ChangeAuditService service, ConnectionProtector protector, MonitorAuditor audit, ILogger<ChangeAuditRunner> log)
    {
        _db = db; _targets = targets; _service = service; _protector = protector; _audit = audit; _log = log;
    }

    public async Task<ChangeAuditRun> CreateAsync(string? user, MonitorTarget t, string database, AuditOptions o, CancellationToken ct)
    {
        ChangeAuditService.Validate(o);
        var run = new ChangeAuditRun
        {
            TargetId = t.Id, TargetName = t.Name, DatabaseName = database, FromTime = o.From, ToTime = o.To, TriggeredBy = user,
            OptionsJson = JsonSerializer.Serialize(o, Json), Status = "Queued"
        };
        _db.ChangeAuditRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        return run;
    }

    public async Task ExecuteAsync(long runId, CancellationToken ct)
    {
        var run = await _db.ChangeAuditRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        MonitorTarget? target = null;
        try
        {
            run.Status = "Running"; await _db.SaveChangesAsync(ct);
            target = await _targets.GetAsync(run.TargetId, ct) ?? throw new InvalidOperationException("The server no longer exists.");
            var options = JsonSerializer.Deserialize<AuditOptions>(run.OptionsJson ?? "{}", Json) ?? new AuditOptions();
            var report = await _service.RunAsync(target, run.DatabaseName ?? target.Connection.InitialCatalog, options, ct);

            run.Summary = report.Headline();
            run.ReportProtected = _protector.Protect(JsonSerializer.Serialize(report, Json));   // contains deleted row values: encrypted at rest
            run.Status = "Completed"; run.Error = null; run.FinishedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            await _audit.WriteAsync(run.TriggeredBy, target, run.DatabaseName, "ChangeAudit", null, true, (int)sw.ElapsedMilliseconds,
                $"{run.FromTime:yyyy-MM-dd HH:mm} → {run.ToTime:yyyy-MM-dd HH:mm}: {run.Summary}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Status = "Failed"; run.Error = "Cancelled."; run.FinishedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Change audit run {RunId} failed.", runId);
            run.Status = "Failed"; run.FinishedUtc = DateTime.UtcNow;
            run.Error = ex is ArgumentException or InvalidOperationException ? ex.Message : MonitorService.FriendlyError(ex);
            await _db.SaveChangesAsync(CancellationToken.None);
            await _audit.WriteAsync(run.TriggeredBy, target, run.DatabaseName, "ChangeAudit", null, false, (int)sw.ElapsedMilliseconds, run.Error);
        }
    }

    public ChangeAuditReport? ReadReport(ChangeAuditRun run)
    {
        if (string.IsNullOrEmpty(run.ReportProtected)) return null;
        try { return JsonSerializer.Deserialize<ChangeAuditReport>(_protector.Unprotect(run.ReportProtected), Json); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            _log.LogWarning(ex, "Change audit run {RunId} could not be read back.", run.Id);
            return null;
        }
    }
}

/// <summary>Hangfire entry point for a change-audit run.</summary>
public sealed class ChangeAuditJob
{
    private readonly ChangeAuditRunner _runner;
    private readonly ReportScheduler.Services.Operations.OperationTracker _tracker;
    private readonly AppDbContext _db;
    public ChangeAuditJob(ChangeAuditRunner runner, ReportScheduler.Services.Operations.OperationTracker tracker, AppDbContext db) { _runner = runner; _tracker = tracker; _db = db; }

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(long runId, CancellationToken ct)
    {
        var owner = await _db.ChangeAuditRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.TriggeredBy).FirstOrDefaultAsync(ct);
        using var op = _tracker.Begin("audit:" + runId, "audit", "Change and delete audit", owner, "audit");
        op.Report(message: "Reading the transaction log, audit file, Query Store and schema history…");
        await _runner.ExecuteAsync(runId, ct);
    }
}

/// <summary>Builds the consolidated Excel report of a run.</summary>
public static class ChangeAuditExporter
{
    private static readonly XLColor Header = XLColor.FromHtml("#1E3A8A");

    public static byte[] Build(ChangeAuditReport r)
    {
        using var wb = new XLWorkbook();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---- Summary
        var s = wb.Worksheets.Add(Name("Summary", used));
        var line = 1;
        void Kv(string k, string? v) { s.Cell(line, 1).Value = k; s.Cell(line, 1).Style.Font.Bold = true; s.Cell(line, 2).Value = Clip(v); line++; }
        Kv("Server", r.Server); Kv("Database", r.Database); Kv("Platform", r.Platform);
        Kv("Range (server time)", $"{r.Options.From:yyyy-MM-dd HH:mm} to {r.Options.To:yyyy-MM-dd HH:mm}");
        Kv("Generated (UTC)", r.GeneratedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        Kv("Result", r.Headline());
        if (r.Options.TableLike is { Length: > 0 }) Kv("Table filter", r.Options.TableLike);
        if (r.Options.UserLike is { Length: > 0 }) Kv("User filter", r.Options.UserLike);
        Kv("Transaction log", r.LogAvailable ? $"read ({r.TransactionCount:N0} transactions, {r.RolledBackTransactions:N0} rolled back)" : r.LogMessage);
        if (r.Coverage?.Earliest is { } e) Kv("Log covers", $"{e:yyyy-MM-dd HH:mm:ss} to {r.Coverage.Latest:yyyy-MM-dd HH:mm:ss}");
        line++;
        foreach (var n in r.Notes) { s.Cell(line, 1).Value = "Note"; s.Cell(line, 2).Value = Clip(n); line++; }
        line++;
        Row(s, line++, true, "User", "Table", "Operation", "Rows", "Transactions", "First", "Last");
        foreach (var l in r.Summary) Row(s, line++, false, l.User, l.Table, l.Operation, l.Rows, l.Transactions, l.First, l.Last);
        s.Columns(1, 7).AdjustToContents(1, Math.Min(line, 200)); Cap(s, 7);

        // ---- Deleted rows (flat) + one sheet per table with real columns
        if (r.DeletedRows.Count > 0)
        {
            var d = wb.Worksheets.Add(Name("Deleted rows", used));
            Row(d, 1, true, "Deleted at (server time)", "Deleted by", "Table", "Transaction", "Values", "Note");
            var i = 2;
            foreach (var x in r.DeletedRows)
                Row(d, i++, false, x.Time, x.User, x.Table, x.TransactionId,
                    x.Values.Count > 0 ? string.Join("; ", x.Values.Select(v => $"{v.Name}={v.Value ?? "NULL"}")) : x.Raw, x.Note);
            Finish(d, 6, i - 1);

            foreach (var g in r.DeletedRows.Where(x => x.Values.Count > 0).GroupBy(x => x.Table).OrderByDescending(g => g.Count()).Take(25))
            {
                var ws = wb.Worksheets.Add(Name("Del " + g.Key, used));
                var cols = g.SelectMany(x => x.Values.Select(v => v.Name)).Distinct().ToList();
                Row(ws, 1, true, new object?[] { "Deleted at", "Deleted by", "Transaction" }.Concat(cols).ToArray());
                var rr = 2;
                foreach (var x in g)
                {
                    var map = x.Values.ToDictionary(v => v.Name, v => v.Value);
                    Row(ws, rr++, false, new object?[] { x.Time, x.User, x.TransactionId }.Concat(cols.Select(c => (object?)(map.TryGetValue(c, out var v) ? v : null))).ToArray());
                }
                Finish(ws, cols.Count + 3, rr - 1);
            }
        }

        // ---- Transactions
        if (r.Transactions.Count > 0)
        {
            var t = wb.Worksheets.Add(Name("Transactions", used));
            Row(t, 1, true, "Begin", "End", "User", "Status", "Kind", "Transaction", "Table", "Operation", "Rows");
            var i = 2;
            foreach (var x in r.Transactions)
                foreach (var op in x.Ops.DefaultIfEmpty(new AuditOp()))
                    Row(t, i++, false, x.Begin, x.End, x.User, x.Status, x.Name, x.Id, op.Table, op.Operation, op.Rows);
            Finish(t, 9, i - 1);
        }

        // ---- Other sources
        if (r.Schema.Rows.Count > 0)
        {
            var w = wb.Worksheets.Add(Name("Schema changes", used));
            Row(w, 1, true, "Time", "Source", "Event", "Object type", "Object", "User", "Host", "Application");
            var i = 2; foreach (var x in r.Schema.Rows) Row(w, i++, false, x.Time, x.Source, x.Event, x.ObjectType, x.ObjectName, x.User, x.Host, x.Application);
            Finish(w, 8, i - 1);
        }
        void Statements(string name, AuditSection<StatementRow> sec)
        {
            if (sec.Rows.Count == 0) return;
            var w = wb.Worksheets.Add(Name(name, used));
            Row(w, 1, true, "Last seen", "First seen", "Kind", "Table", "User", "Host", "Application", "Executions", "Rows affected", "Succeeded", "Statement");
            var i = 2; foreach (var x in sec.Rows) Row(w, i++, false, x.Last, x.First, x.Kind, x.Table, x.User, x.Host, x.Application, x.Executions, x.Rows, x.Succeeded, x.Text);
            Finish(w, 11, i - 1);
        }
        Statements("Statements (Query Store)", r.Statements);
        Statements("Audit file", r.AuditFile);
        if (r.RowActivity.Rows.Count > 0)
        {
            var w = wb.Worksheets.Add(Name("Row activity", used));
            Row(w, 1, true, "Table", "Kind", "By (id)", "By (name)", "Rows", "First", "Last");
            var i = 2; foreach (var x in r.RowActivity.Rows) Row(w, i++, false, x.Table, x.Kind, x.ById, x.ByName, x.Rows, x.First, x.Last);
            Finish(w, 7, i - 1);
        }

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static string Clip(string? s) => s is null ? "" : s.Length > 32000 ? s[..32000] : s;

    private static void Row(IXLWorksheet ws, int row, bool header, params object?[] values)
    {
        for (var c = 0; c < values.Length; c++)
        {
            var cell = ws.Cell(row, c + 1);
            switch (values[c])
            {
                case null: break;
                case string str: cell.Value = Clip(str); break;       // assigned as text, never as a formula
                case DateTime dt: cell.Value = dt; cell.Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss"; break;
                case bool b: cell.Value = b; break;
                case long or int or short or byte: cell.Value = Convert.ToDouble(values[c], CultureInfo.InvariantCulture); break;
                default: cell.Value = Clip(Convert.ToString(values[c], CultureInfo.InvariantCulture)); break;
            }
            if (header)
            {
                cell.Style.Font.Bold = true; cell.Style.Font.FontColor = XLColor.White; cell.Style.Fill.BackgroundColor = Header;
            }
        }
    }

    private static void Finish(IXLWorksheet ws, int cols, int lastRow)
    {
        ws.Range(1, 1, Math.Max(1, lastRow), cols).SetAutoFilter();
        ws.SheetView.FreezeRows(1);
        ws.Columns(1, cols).AdjustToContents(1, Math.Min(lastRow, 300));
        Cap(ws, cols);
    }

    private static void Cap(IXLWorksheet ws, int cols)
    {
        foreach (var col in ws.Columns(1, cols)) if (col.Width > 60) col.Width = 60;
    }

    private static string Name(string raw, HashSet<string> used)
    {
        var clean = new string(raw.Where(ch => ch is not (':' or '\\' or '/' or '?' or '*' or '[' or ']')).ToArray()).Trim();
        if (clean.Length == 0) clean = "Sheet";
        if (clean.Length > 28) clean = clean[..28];
        var name = clean; var i = 2;
        while (!used.Add(name)) name = $"{clean} {i++}";
        return name;
    }
}
