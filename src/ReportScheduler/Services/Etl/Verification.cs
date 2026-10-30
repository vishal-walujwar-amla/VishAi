using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Migration;

namespace ReportScheduler.Services.Etl;

public sealed class CountRow
{
    public string Table { get; set; } = "";
    public string DestTable { get; set; } = "";
    public long? SourceCount { get; set; }
    public long? DestinationCount { get; set; }
    public long? ScopedSource { get; set; }
    public long? ScopedDestination { get; set; }
    public long? Difference { get; set; }
    /// <summary>match, mismatch, missing-table, error</summary>
    public string Status { get; set; } = "";
    public string Mode { get; set; } = "metadata";
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;
    public string? Note { get; set; }
    public ReconcileTable? Rows { get; set; }
    public long? ForeignKeyOrphans { get; set; }
    public List<string> ForeignKeyNotes { get; set; } = new();
}

public sealed class VerificationRequest
{
    public PlanEndpoint? Source { get; set; }
    public PlanEndpoint? Destination { get; set; }
    public List<string> Tables { get; set; } = new();
    /// <summary>metadata (fast, from partition statistics) or exact (COUNT_BIG)</summary>
    public string Mode { get; set; } = "metadata";
    /// <summary>Also compare row by row and column by column (slower, reads both tables).</summary>
    public bool RowLevel { get; set; }
    /// <summary>Check that every foreign key on the destination tables points at an existing row.</summary>
    public bool ForeignKeys { get; set; }
    /// <summary>Optional: a migration plan, so the scoped counts and the mapping (renamed tables and columns) are used.</summary>
    public MigrationPlan? Plan { get; set; }
}

/// <summary>
/// Row count and data verification. Counts are labelled for what they are (fast statistics or exact COUNT_BIG). Matching counts are not proof:
/// the row-level check compares every row by key and every column by hash, and the foreign-key check finds rows that point at nothing.
/// </summary>
public static class VerificationService
{
    public static async Task<List<CountRow>> RunAsync(VerificationRequest req, ResolvedEndpoint src, ResolvedEndpoint dst, Action<string>? progress, CancellationToken ct)
    {
        await using var sc = await EndpointResolver.OpenAsync(src, ct); await using var dc = await EndpointResolver.OpenAsync(dst, ct);
        var s = await SchemaSnapshot.ReadAsync(sc, false, ct); var d = await SchemaSnapshot.ReadAsync(dc, false, ct);
        var tables = req.Tables.Count > 0 ? req.Tables : (req.Plan?.Tables.Select(t => t.Table).ToList() ?? s.Tables.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());
        var byName = req.Plan?.Tables.ToDictionary(t => s.Find(t.Table)?.Full ?? t.Table, StringComparer.OrdinalIgnoreCase);
        var rows = new List<CountRow>();
        foreach (var name in tables.Take(2000))
        {
            ct.ThrowIfCancellationRequested();
            var st = s.Find(name); var tp = byName is not null && st is not null && byName.TryGetValue(st.Full, out var x) ? x : null;
            var dt = d.Find(tp?.DestTable ?? name);
            var row = new CountRow { Table = st?.Full ?? name, DestTable = dt?.Full ?? (tp?.DestTable ?? name), Mode = req.Mode };
            progress?.Invoke(row.Table);
            if (st is null || dt is null) { row.Status = "missing-table"; row.Note = st is null ? "Not on the source." : "Not on the destination."; rows.Add(row); continue; }
            try
            {
                row.SourceCount = req.Mode == "exact" ? await CountAsync(sc, st, ct) : st.Rows;
                row.DestinationCount = req.Mode == "exact" ? await CountAsync(dc, dt, ct) : dt.Rows;
                row.Difference = row.DestinationCount - row.SourceCount;
                if (tp is { Mode: Incremental.Keys })
                {
                    row.ScopedSource = tp.Keys.Count;
                    var job = JobBuilder.Build(tp, s, d, byName!);
                    if (job.Job is not null)
                    {
                        var x2 = new MigrationContext { Source = src, Destination = dst, Options = new PlanOptions { CommandTimeoutSeconds = 600 } };
                        var rec = await Reconciler.RunAsync(job.Job, x2, null, null, ct);
                        row.ScopedSource = rec.SourceRowsInScope; row.ScopedDestination = rec.DestinationMatched + rec.Different; row.Rows = req.RowLevel ? rec : null;
                        row.Status = rec.Ok ? "match" : "mismatch";
                        row.Note = rec.Ok ? "Every selected row is on the destination with the same values." : $"{rec.MissingOnDestination:N0} selected row(s) missing, {rec.Different:N0} different.";
                    }
                }
                else
                {
                    row.Status = row.SourceCount == row.DestinationCount ? "match" : "mismatch";
                    if (req.Mode != "exact") row.Note = "Counts from statistics (fast, approximate). Use exact counts before signing off.";
                    if (req.RowLevel)
                    {
                        var tplan = tp ?? new TablePlan { Table = st.Full, DestTable = dt.Full, Strategy = Strategies.Insert, Identity = IdentityModes.Preserve };
                        var job = JobBuilder.Build(tplan, s, d, new Dictionary<string, TablePlan>(StringComparer.OrdinalIgnoreCase) { [st.Full] = tplan });
                        if (job.Job is null) row.Note = (row.Note + " Row-level check not possible: " + job.Error).Trim();
                        else
                        {
                            var x2 = new MigrationContext { Source = src, Destination = dst, Options = new PlanOptions { CommandTimeoutSeconds = 1800 } };
                            var rec = await Reconciler.RunAsync(job.Job, x2, null, null, ct);
                            row.Rows = rec; if (!rec.Ok) row.Status = "mismatch";
                            row.Note = (rec.Ok ? "Rows and columns match." : $"{rec.MissingOnDestination:N0} missing, {rec.DestinationOnly:N0} extra on the destination, {rec.Different:N0} different.") + (rec.Error is null ? "" : " " + rec.Error);
                        }
                    }
                }
                if (req.ForeignKeys)
                {
                    foreach (var fk in d.ForeignKeys.Where(f => f.Table.Equals(dt.Full, StringComparison.OrdinalIgnoreCase)))
                    {
                        var n = await OrphansAsync(dc, d, fk, ct); row.ForeignKeyOrphans = (row.ForeignKeyOrphans ?? 0) + n;
                        if (n > 0) { row.ForeignKeyNotes.Add($"{fk.Name}: {n:N0} row(s) point at a missing {fk.RefTable} row."); row.Status = "mismatch"; }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { row.Status = "error"; row.Note = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message; }
            row.CheckedUtc = DateTime.UtcNow; rows.Add(row);
        }
        return rows;
    }

    private static async Task<long> CountAsync(SqlConnection c, TableInfo t, CancellationToken ct)
    {
        await using var cmd = new SqlCommand($"SELECT COUNT_BIG(*) FROM {SchemaSnapshot.Q(t.Schema, t.Name)}", c) { CommandTimeout = 1800 };
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    /// <summary>Rows whose foreign key value has no parent row. Constraints that are trusted cannot have any; untrusted or disabled ones and relationships without constraints can.</summary>
    public static async Task<long> OrphansAsync(SqlConnection c, SchemaSnapshot s, ForeignKeyInfo fk, CancellationToken ct)
    {
        var child = s.Find(fk.Table); var parent = s.Find(fk.RefTable); if (child is null || parent is null) return 0;
        var notNull = string.Join(" AND ", fk.Columns.Select(x => "c." + SchemaSnapshot.Q(x) + " IS NOT NULL"));
        var on = string.Join(" AND ", fk.Columns.Select((x, i) => $"p.{SchemaSnapshot.Q(fk.RefColumns[i])} = c.{SchemaSnapshot.Q(x)}"));
        await using var cmd = new SqlCommand($"SELECT COUNT_BIG(*) FROM {SchemaSnapshot.Q(child.Schema, child.Name)} c WHERE {notNull} AND NOT EXISTS (SELECT 1 FROM {SchemaSnapshot.Q(parent.Schema, parent.Name)} p WHERE {on})", c) { CommandTimeout = 1800 };
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }
}

/// <summary>CSV export that is safe to open in a spreadsheet: a cell starting with =, +, -, @, tab or carriage return is prefixed with an apostrophe so it is never run as a formula.</summary>
public static class SafeCsv
{
    public static string Cell(object? v)
    {
        var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r') s = "'" + s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    public static string Write(IEnumerable<string> header, IEnumerable<IEnumerable<object?>> rows)
    {
        var sb = new StringBuilder(); sb.AppendLine(string.Join(",", header.Select(Cell)));
        foreach (var r in rows) sb.AppendLine(string.Join(",", r.Select(Cell)));
        return sb.ToString();
    }

    public static byte[] Excel(string sheet, IEnumerable<string> header, IEnumerable<IEnumerable<object?>> rows)
    {
        using var wb = new ClosedXML.Excel.XLWorkbook(); var ws = wb.Worksheets.Add(sheet.Length > 31 ? sheet[..31] : sheet);
        var c = 1; foreach (var h in header) ws.Cell(1, c++).Value = h;
        var r = 2;
        foreach (var row in rows)
        {
            c = 1;
            foreach (var v in row)
            {
                var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                if (v is long or int or double or decimal) ws.Cell(r, c).Value = Convert.ToDouble(v);
                else ws.Cell(r, c).Value = s.Length > 0 && s[0] is '=' or '+' or '-' or '@' ? "'" + s : s;      // typed as text: Excel never evaluates it
                c++;
            }
            r++;
        }
        using var ms = new MemoryStream(); wb.SaveAs(ms); return ms.ToArray();
    }
}
