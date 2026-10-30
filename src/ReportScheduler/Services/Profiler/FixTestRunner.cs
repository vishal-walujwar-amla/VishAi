using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Insights;

namespace ReportScheduler.Services.Profiler;

/// <summary>What one execution of a test case produced. <see cref="Signature"/> is what correctness is compared on.</summary>
public sealed class RunOutcome
{
    public List<string> Columns { get; set; } = new();
    public int ResultSets { get; set; }
    public long Rows { get; set; }
    public string? ReturnValue { get; set; }
    public Dictionary<string, string?> Outputs { get; set; } = new();
    public int? ErrorNumber { get; set; }
    public string? Error { get; set; }
    public string? CheckResult { get; set; }
    public int TranCountAfter { get; set; }
    public double ElapsedMs { get; set; }
    public long CpuMs { get; set; }
    public long Reads { get; set; }
    public long Writes { get; set; }
    public string Signature { get; set; } = "";
}

/// <summary>
/// Compares the original procedure and a candidate on an explicitly selected non-production database. Each version runs every reviewed test case
/// once to warm up and then N times; CPU, reads and writes come from the session's own counters (sys.dm_exec_sessions), elapsed time is measured by
/// the client. Correctness (result sets, return code, output parameters, error number, check query) must be identical; performance must stay within
/// the configured regression limits. The original is restored afterwards and its hash checked, which also exercises the rollback script.
/// Wrapping a run in a rolled-back transaction limits changes to the test database; it does not undo external side effects
/// (e-mail, linked servers, sequences, identity values, file writes).
/// </summary>
public sealed class FixTestRunner
{
    private readonly AppDbContext _db; private readonly ProfilerConnections _conns; private readonly ProfilerOptions _opt; private readonly ILogger<FixTestRunner> _log;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public FixTestRunner(AppDbContext db, ProfilerConnections conns, IOptions<ProfilerOptions> opt, ILogger<FixTestRunner> log) { _db = db; _conns = conns; _opt = opt.Value; _log = log; }

    public async Task RunAsync(long runId, CancellationToken ct)
    {
        var run = await _db.ProfilerTestRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null || run.Status != "Queued") return;
        run.Status = "Running"; await _db.SaveChangesAsync(ct);
        var fix = await _db.ProfilerFixes.FirstAsync(f => f.Id == run.FixId, ct);
        var result = new Dictionary<string, object?>();
        bool passed = false;
        try { passed = await ExecuteAsync(run, fix, result, ct); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or JsonException or FormatException)
        {
            result["error"] = ex.Message; passed = false;
        }
        run.Status = "Finished"; run.Passed = passed; run.FinishedUtc = DateTime.UtcNow; run.Result = JsonSerializer.Serialize(result, Json);
        await _db.SaveChangesAsync(CancellationToken.None);
        var svcFix = await _db.ProfilerFixes.FirstAsync(f => f.Id == run.FixId, CancellationToken.None);
        if (svcFix.State == FixState.Testing && svcFix.CandidateId == run.CandidateId)
        {
            var next = FixWorkflow.Next(svcFix.State, passed ? FixWorkflow.TestPassed : FixWorkflow.TestFailedAction)!;
            _db.ProfilerFixEvents.Add(new ProfilerFixEvent { FixId = svcFix.Id, CandidateId = run.CandidateId, Utc = DateTime.UtcNow, UserName = run.By, Action = passed ? FixWorkflow.TestPassed : FixWorkflow.TestFailedAction, FromState = svcFix.State, ToState = next, Environment = svcFix.Environment, Note = passed ? $"Test run #{run.Id} passed." : $"Test run #{run.Id} failed: " + ProfilerText.Clip(result.GetValueOrDefault("summary") as string ?? result.GetValueOrDefault("error") as string, 1500) });
            svcFix.State = next; svcFix.UpdatedUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<bool> ExecuteAsync(ProfilerTestRun run, ProfilerFix fix, Dictionary<string, object?> result, CancellationToken ct)
    {
        var cand = await _db.ProfilerCandidates.AsNoTracking().FirstAsync(x => x.Id == run.CandidateId, ct);
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == run.TestTargetId, ct);
        if (target.Environment == "Production") throw new InvalidOperationException("Tests never run against a database labelled Production.");
        var cases = await _db.ProfilerTestCases.AsNoTracking().Where(x => x.FixId == fix.Id).OrderBy(x => x.Id).ToListAsync(ct);
        if (cases.Count == 0) throw new InvalidOperationException("Add at least one reviewed test case.");
        var n = Math.Clamp(_opt.TestRuns, 1, 50);
        result["testDatabase"] = target.DatabaseName; result["environment"] = target.Environment; result["runsPerCase"] = n; result["candidate"] = cand.Version;
        result["conditions"] = "Same database, same connection, same test cases; original measured first, then the candidate; one warm-up run per case and version is discarded. Elapsed time is client-measured; CPU, reads and writes come from sys.dm_exec_sessions of the test connection. Caches and server settings are not touched.";

        await using var c = await _conns.OpenAsync(target, ct, ProfilerText.AppName + " Test");
        var proc = await SpEvidenceLoader.ProcAsync(c, fix.SchemaName, fix.ProcName, ct) ?? throw new InvalidOperationException($"{fix.SchemaName}.{fix.ProcName} does not exist in the test database.");
        if (proc.Hash != cand.OriginalHash)
            throw new InvalidOperationException("Baseline mismatch: the procedure in the test database is not the version the candidate was made from. Restore or deploy the original version there first.");
        var meta = await ParamMetaAsync(c, proc.ObjectId, ct);
        var before = await FixService.SnapshotAsync(c, proc.ObjectId, ct);

        var original = await PhaseAsync(c, fix, cases, meta, n, ct);
        var planA = new List<string>(); var planB = new List<string>(); string? planError = null;
        try { await RunOnceAsync(c, fix, cases[0], meta, ct, showplan: true, plans: planA); } catch (SqlException ex) { planError = ex.Message; }
        var deployed = false; var restored = false; string? restoreError = null;
        Dictionary<long, List<RunOutcome>> candidate;
        FixService.Snapshot after;
        try
        {
            await FixService.DeployDefinitionAsync(c, cand.ProposedDefinition, cand.AnsiNulls, cand.QuotedIdentifier, fix.SchemaName, fix.ProcName, cand.ProposedHash, ct);
            deployed = true;
            after = await FixService.SnapshotAsync(c, proc.ObjectId, ct);
            candidate = await PhaseAsync(c, fix, cases, meta, n, ct);
            if (planError is null) try { await RunOnceAsync(c, fix, cases[0], meta, ct, showplan: true, plans: planB); } catch (SqlException ex) { planError = ex.Message; }
        }
        finally
        {
            if (deployed)
            {
                try { await FixService.DeployDefinitionAsync(c, cand.OriginalDefinition, cand.AnsiNulls, cand.QuotedIdentifier, fix.SchemaName, fix.ProcName, cand.OriginalHash, CancellationToken.None); restored = true; }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException) { restoreError = ex.Message; }
            }
        }
        result["rollbackTested"] = restored;
        if (!restored) result["rollbackError"] = restoreError ?? "The candidate was not deployed.";

        var caseResults = new List<object>(); var failures = new List<string>();
        foreach (var tc in cases)
        {
            var o = original[tc.Id]; var k = candidate[tc.Id];
            var origStable = o.Select(x => x.Signature).Distinct().Count() == 1;
            var same = origStable && k.All(x => x.Signature == o[0].Signature);
            string Med(Func<RunOutcome, double> f, List<RunOutcome> l) => Median(l.Select(f)).ToString("0.###", CultureInfo.InvariantCulture);
            double mo = Median(o.Select(x => x.ElapsedMs)), mk = Median(k.Select(x => x.ElapsedMs));
            double co = Median(o.Select(x => (double)x.CpuMs)), ck = Median(k.Select(x => (double)x.CpuMs));
            double ro = Median(o.Select(x => (double)x.Reads)), rk = Median(k.Select(x => (double)x.Reads));
            var perf = new List<string>();
            if (Worse(mo, mk, _opt.MaxDurationRegressionPct, 2)) perf.Add($"elapsed {mo:0.##} → {mk:0.##} ms");
            if (Worse(co, ck, _opt.MaxCpuRegressionPct, 2)) perf.Add($"CPU {co:0} → {ck:0} ms");
            if (Worse(ro, rk, _opt.MaxReadsRegressionPct, 10)) perf.Add($"reads {ro:0} → {rk:0}");
            if (!origStable) failures.Add($"'{tc.Name}': the original gives different results on repeated runs (non-deterministic); correctness cannot be proven. Make the test case deterministic (order, data).");
            else if (!same) failures.Add($"'{tc.Name}': results differ between original and candidate.");
            if (perf.Count > 0) failures.Add($"'{tc.Name}': slower than allowed ({string.Join(", ", perf)}).");
            caseResults.Add(new
            {
                id = tc.Id, name = tc.Name, correct = same, deterministic = origStable, rolledBack = tc.RollbackAfterRun,
                original = new { elapsedMedianMs = Med(x => x.ElapsedMs, o), elapsedP95Ms = P95(o.Select(x => x.ElapsedMs)), cpuMedianMs = Med(x => x.CpuMs, o), readsMedian = Med(x => x.Reads, o), writesMedian = Med(x => x.Writes, o), sample = Describe(o[0]) },
                candidate = new { elapsedMedianMs = Med(x => x.ElapsedMs, k), elapsedP95Ms = P95(k.Select(x => x.ElapsedMs)), cpuMedianMs = Med(x => x.CpuMs, k), readsMedian = Med(x => x.Reads, k), writesMedian = Med(x => x.Writes, k), sample = Describe(k[0]) },
                regressions = perf
            });
        }
        result["cases"] = caseResults;
        result["contract"] = new { parametersSame = before.Parameters == after.Parameters, resultShapeSame = before.ResultShape == after.ResultShape, resultShapeNote = before.ResultShape is null ? "not determinable statically (checked by the result comparison)" : null };
        if (before.Parameters != after.Parameters) failures.Add("The parameter list changed.");
        if (before.ResultShape is not null && before.ResultShape != after.ResultShape) failures.Add("The first result set shape changed.");
        if (!restored) failures.Add("The original could not be restored in the test database: " + restoreError);
        result["plans"] = planError is not null ? new { error = "Plans not captured: " + planError }
            : new { testCase = cases[0].Name, kind = "actual plans (SET STATISTICS XML) from the test database", original = Summarize(planA), candidate = Summarize(planB) };
        result["thresholds"] = new { _opt.MaxDurationRegressionPct, _opt.MaxCpuRegressionPct, _opt.MaxReadsRegressionPct };
        result["summary"] = failures.Count == 0 ? $"All {cases.Count} case(s) identical; no regression beyond the limits; original restored." : string.Join(" ", failures);
        return failures.Count == 0;
    }

    private static bool Worse(double before, double after, double pct, double floor) => after > before * (1 + pct / 100.0) && after - before > floor;
    private static double Median(IEnumerable<double> v) { var l = v.OrderBy(x => x).ToList(); return l.Count == 0 ? 0 : l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2; }
    private static string P95(IEnumerable<double> v) { var l = v.OrderBy(x => x).ToList(); return l.Count == 0 ? "0" : l[Math.Clamp((int)Math.Ceiling(0.95 * l.Count) - 1, 0, l.Count - 1)].ToString("0.###", CultureInfo.InvariantCulture); }
    private static object Describe(RunOutcome o) => new { o.ResultSets, o.Rows, o.Columns, o.ReturnValue, o.Outputs, o.ErrorNumber, error = o.Error, check = o.CheckResult is null ? null : ProfilerText.Clip(o.CheckResult, 300) };

    public sealed record ParamMeta(string Name, string Type, int MaxLength, byte Precision, byte Scale, bool Output);

    private static async Task<List<ParamMeta>> ParamMetaAsync(SqlConnection c, int objectId, CancellationToken ct)
    {
        var list = new List<ParamMeta>();
        await using var cmd = new SqlCommand("SELECT p.name, TYPE_NAME(p.system_type_id), p.max_length, p.precision, p.scale, p.is_output, t.is_table_type FROM sys.parameters p JOIN sys.types t ON t.user_type_id = p.user_type_id WHERE p.object_id = @id AND p.parameter_id > 0 ORDER BY p.parameter_id", c);
        cmd.Parameters.AddWithValue("@id", objectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (r.GetBoolean(6)) throw new InvalidOperationException($"Parameter {r.GetString(0)} is a table type; table-valued parameters are not supported by the test runner.");
            list.Add(new ParamMeta(r.GetString(0), r.GetString(1), r.GetInt16(2), r.GetByte(3), r.GetByte(4), r.GetBoolean(5)));
        }
        return list;
    }

    private async Task<Dictionary<long, List<RunOutcome>>> PhaseAsync(SqlConnection c, ProfilerFix fix, List<ProfilerTestCase> cases, List<ParamMeta> meta, int n, CancellationToken ct)
    {
        var d = new Dictionary<long, List<RunOutcome>>();
        foreach (var tc in cases)
        {
            await RunOnceAsync(c, fix, tc, meta, ct);                       // warm-up, discarded
            var list = new List<RunOutcome>();
            for (var i = 0; i < n; i++) list.Add(await RunOnceAsync(c, fix, tc, meta, ct));
            d[tc.Id] = list;
        }
        return d;
    }

    private async Task<(long Cpu, long Reads, long Writes)> CountersAsync(SqlConnection c, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT cpu_time, logical_reads, writes FROM sys.dm_exec_sessions WHERE session_id = @@SPID", c, tx);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (Convert.ToInt64(r.GetValue(0)), Convert.ToInt64(r.GetValue(1)), Convert.ToInt64(r.GetValue(2))) : (0, 0, 0);
    }

    public async Task<RunOutcome> RunOnceAsync(SqlConnection c, ProfilerFix fix, ProfilerTestCase tc, List<ParamMeta> meta, CancellationToken ct, bool showplan = false, List<string>? plans = null)
    {
        var o = new RunOutcome();
        SqlTransaction? tx = tc.RollbackAfterRun ? (SqlTransaction)await c.BeginTransactionAsync(ct) : null;
        try
        {
            if (showplan) { await using var s = new SqlCommand("SET STATISTICS XML ON;", c, tx); await s.ExecuteNonQueryAsync(ct); }
            var (cpu0, r0, w0) = await CountersAsync(c, tx, ct);
            await using var cmd = new SqlCommand(ProfilerText.Quote(fix.SchemaName, fix.ProcName), c, tx) { CommandType = CommandType.StoredProcedure, CommandTimeout = _opt.TestTimeoutSeconds };
            BindParameters(cmd, meta, tc.ParamsJson);
            var ret = cmd.Parameters.Add(new SqlParameter("@__return", SqlDbType.Int) { Direction = ParameterDirection.ReturnValue });
            var sig = new StringBuilder();
            var sw = Stopwatch.StartNew();
            try
            {
                await using var r = await cmd.ExecuteReaderAsync(ct);
                do
                {
                    var cols = Enumerable.Range(0, r.FieldCount).Select(i => r.GetName(i) + ":" + r.GetDataTypeName(i)).ToList();
                    if (cols.Count == 1 && cols[0].StartsWith("Microsoft SQL Server 2005 XML Showplan", StringComparison.Ordinal))
                    { while (await r.ReadAsync(ct)) plans?.Add(r.GetString(0)); continue; }
                    o.ResultSets++; if (o.Columns.Count == 0) o.Columns = cols;
                    var rows = new List<string>();
                    while (await r.ReadAsync(ct)) { rows.Add(RowText(r)); o.Rows++; }
                    if (!tc.OrderSensitive) rows.Sort(StringComparer.Ordinal);
                    sig.Append("RS[").Append(string.Join(",", cols)).Append("]\n").Append(string.Join("\n", rows)).Append('\n');
                } while (await r.NextResultAsync(ct));
            }
            catch (SqlException ex) { o.ErrorNumber = ex.Number; o.Error = ex.Message; sig.Append("ERR ").Append(ex.Number).Append('\n'); }
            sw.Stop();
            o.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            o.ReturnValue = ret.Value is null or DBNull ? null : Convert.ToString(ret.Value, CultureInfo.InvariantCulture);
            foreach (SqlParameter p in cmd.Parameters) if (p.Direction is ParameterDirection.InputOutput or ParameterDirection.Output) o.Outputs[p.ParameterName] = p.Value is DBNull or null ? null : Convert.ToString(p.Value, CultureInfo.InvariantCulture);
            sig.Append("RET ").Append(o.ReturnValue).Append('\n').Append("OUT ").Append(JsonSerializer.Serialize(o.Outputs)).Append('\n');
            if (showplan) { await using var s = new SqlCommand("SET STATISTICS XML OFF;", c, tx); await s.ExecuteNonQueryAsync(ct); }
            var (cpu1, r1, w1) = await CountersAsync(c, tx, ct);
            o.CpuMs = Math.Max(0, cpu1 - cpu0); o.Reads = Math.Max(0, r1 - r0); o.Writes = Math.Max(0, w1 - w0);
            await using (var tcmd = new SqlCommand("SELECT @@TRANCOUNT", c, tx)) o.TranCountAfter = Convert.ToInt32(await tcmd.ExecuteScalarAsync(ct));
            if (!string.IsNullOrWhiteSpace(tc.CheckQuery))
            {
                var (ok, why) = QueryAssistant.CheckReadOnly(tc.CheckQuery);
                if (!ok) throw new InvalidOperationException($"Check query of '{tc.Name}' is not read-only: {why}");
                await using var q = new SqlCommand(tc.CheckQuery, c, tx) { CommandTimeout = _opt.TestTimeoutSeconds };
                await using var r = await q.ExecuteReaderAsync(ct);
                var rows = new List<string>(); while (await r.ReadAsync(ct)) rows.Add(RowText(r));
                rows.Sort(StringComparer.Ordinal);
                o.CheckResult = string.Join("\n", rows);
                sig.Append("CHECK\n").Append(o.CheckResult).Append('\n');
            }
            sig.Append("TRAN ").Append(o.TranCountAfter - (tx is null ? 0 : 1));
            o.Signature = ProfilerText.Sha256(sig.ToString());
            return o;
        }
        finally
        {
            if (tx is not null) { try { await tx.RollbackAsync(CancellationToken.None); } catch (InvalidOperationException) { /* the procedure ended the transaction itself */ } await tx.DisposeAsync(); }
            else { await using var x = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK;", c); await x.ExecuteNonQueryAsync(CancellationToken.None); }
        }
    }

    private static string RowText(SqlDataReader r)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < r.FieldCount; i++)
        {
            if (i > 0) sb.Append('\u001f');
            if (r.IsDBNull(i)) { sb.Append('∅'); continue; }
            var v = r.GetValue(i);
            sb.Append(v switch
            {
                byte[] b => Convert.ToHexString(b),
                double d => d.ToString("R", CultureInfo.InvariantCulture),
                float f => f.ToString("R", CultureInfo.InvariantCulture),
                DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
                IFormattable fo => fo.ToString(null, CultureInfo.InvariantCulture),
                _ => v.ToString()
            });
        }
        return sb.ToString();
    }

    /// <summary>Binds JSON parameter values ({"@Year": 2024, "@Name": "x"}) with the procedure's own types. Unknown names are refused.</summary>
    public static void BindParameters(SqlCommand cmd, List<ParamMeta> meta, string? json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Test parameters must be a JSON object such as {\"@Id\": 5}.");
        var given = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name.StartsWith('@') ? p.Name : "@" + p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var k in given.Keys) if (!meta.Any(m => string.Equals(m.Name, k, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException($"The procedure has no parameter {k}.");
        foreach (var m in meta)
        {
            var has = given.TryGetValue(m.Name, out var v);
            if (!has && !m.Output) continue;   // the procedure's default applies
            var p = new SqlParameter(m.Name, DbType(m.Type)) { Direction = m.Output ? ParameterDirection.InputOutput : ParameterDirection.Input };
            if (m.Type is "nvarchar" or "nchar") p.Size = m.MaxLength < 0 ? -1 : m.MaxLength / 2;
            else if (m.Type is "varchar" or "char" or "varbinary" or "binary") p.Size = m.MaxLength;
            if (m.Type is "decimal" or "numeric") { p.Precision = m.Precision; p.Scale = m.Scale; }
            p.Value = has ? Value(m.Type, v) : DBNull.Value;
            cmd.Parameters.Add(p);
        }
    }

    private static SqlDbType DbType(string t) => t switch
    {
        "numeric" => SqlDbType.Decimal, "sysname" => SqlDbType.NVarChar, "rowversion" or "timestamp" => SqlDbType.Timestamp,
        _ => Enum.TryParse<SqlDbType>(t, true, out var x) ? x : throw new InvalidOperationException($"Parameter type {t} is not supported by the test runner.")
    };

    private static object Value(string type, JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Null) return DBNull.Value;
        var s = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
        return type switch
        {
            "int" => int.Parse(s, CultureInfo.InvariantCulture), "bigint" => long.Parse(s, CultureInfo.InvariantCulture), "smallint" => short.Parse(s, CultureInfo.InvariantCulture), "tinyint" => byte.Parse(s, CultureInfo.InvariantCulture),
            "bit" => v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : s is "1" || bool.Parse(s),
            "decimal" or "numeric" or "money" or "smallmoney" => decimal.Parse(s, CultureInfo.InvariantCulture),
            "float" => double.Parse(s, CultureInfo.InvariantCulture), "real" => float.Parse(s, CultureInfo.InvariantCulture),
            "date" or "datetime" or "datetime2" or "smalldatetime" => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            "datetimeoffset" => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture), "time" => TimeSpan.Parse(s, CultureInfo.InvariantCulture),
            "uniqueidentifier" => Guid.Parse(s), "varbinary" or "binary" => Convert.FromHexString(s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s),
            _ => s
        };
    }

    public static object Summarize(List<string> plans)
    {
        var ops = new Dictionary<string, int>(); var warnings = new HashSet<string>();
        foreach (var x in plans)
        {
            XDocument doc; try { doc = XDocument.Parse(x); } catch (System.Xml.XmlException) { continue; }
            foreach (var e in doc.Descendants().Where(e => e.Name.LocalName == "RelOp"))
            {
                var op = (string?)e.Attribute("PhysicalOp") ?? "?";
                ops[op] = ops.GetValueOrDefault(op) + 1;
            }
            foreach (var w in doc.Descendants().Where(e => e.Name.LocalName == "Warnings").SelectMany(e => e.Elements()))
                warnings.Add(w.Name.LocalName);
        }
        return new { operators = ops.OrderByDescending(k => k.Value).ToDictionary(k => k.Key, k => k.Value), warnings = warnings.OrderBy(x => x).ToList() };
    }
}

/// <summary>Hangfire entry point for a test run.</summary>
public sealed class ProfilerTestJob
{
    private readonly FixTestRunner _runner;
    public ProfilerTestJob(FixTestRunner runner) => _runner = runner;
    [Hangfire.AutomaticRetry(Attempts = 0)]
    public Task RunAsync(long runId, CancellationToken ct) => _runner.RunAsync(runId, ct);
}
