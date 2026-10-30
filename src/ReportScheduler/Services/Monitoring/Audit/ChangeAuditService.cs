using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace ReportScheduler.Services.Monitoring.Audit;

public sealed class AuditProbe
{
    public string Platform { get; set; } = "";
    public string Database { get; set; } = "";
    public bool CanReadLog { get; set; }
    public string LogMessage { get; set; } = "";
    public LogCoverage? Coverage { get; set; }
    public bool QueryStore { get; set; }
    public string? QueryStoreMessage { get; set; }
    public bool DefaultTrace { get; set; }
    public DateTime ServerNow { get; set; }
    public string? ServerOffset { get; set; }
}

/// <summary>
/// Finds out who deleted / changed what in a database over a time range.
/// Sources, strongest first: the transaction log (SQL Server only: Azure SQL does not expose it), SQL Audit files, Query Store, object / default-trace
/// schema history, and Znode-style CreatedBy / ModifiedBy columns. Every source reports honestly when it is unavailable.
/// </summary>
public sealed class ChangeAuditService
{
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly MonitorOptions _opt;
    private readonly ILogger<ChangeAuditService> _log;

    public ChangeAuditService(MonitorTargets targets, MonitorService monitor, IOptions<MonitorOptions> opt, ILogger<ChangeAuditService> log)
    {
        _targets = targets; _monitor = monitor; _opt = opt.Value; _log = log;
    }

    private int LongTimeout => Math.Max(60, _opt.AuditTimeoutMinutes * 60);

    // ================================================================ probe

    public async Task<AuditProbe> ProbeAsync(MonitorTarget t, string? database, CancellationToken ct)
    {
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        var p = new AuditProbe { Platform = platform.Label(), Database = database ?? t.Connection.InitialCatalog };
        await using var conn = await _targets.OpenAsync(t, database, ct);
        p.Database = conn.Database;

        var now = await SqlRunner.RunAsync(conn, "SELECT SYSDATETIME() AS now_local, CAST(SYSDATETIMEOFFSET() AS nvarchar(40)) AS now_off", null, 15, 1, ct);
        p.ServerNow = Convert.ToDateTime(now[0].Rows[0][0], CultureInfo.InvariantCulture);
        var off = Convert.ToString(now[0].Rows[0][1], CultureInfo.InvariantCulture) ?? "";
        p.ServerOffset = off.Length >= 6 ? off[^6..] : null;

        if (platform != SqlPlatform.OnPrem)
        {
            p.CanReadLog = false;
            p.LogMessage = platform == SqlPlatform.AzureDb
                ? "Azure SQL Database does not expose its transaction log (sys.fn_dblog does not exist there), so deleted rows cannot be read back. " +
                  "Use an Azure SQL Auditing log (who ran which DELETE), Query Store (what ran, how many rows), schema history and the Znode CreatedBy/ModifiedBy columns below."
                : "Azure SQL Managed Instance does not allow reading the transaction log. Use SQL Audit, Query Store, schema history and the Znode CreatedBy/ModifiedBy columns below.";
        }
        else
        {
            try
            {
                var cov = await ReadCoverageAsync(conn, ct);
                p.Coverage = cov; p.CanReadLog = true;
                p.LogMessage = cov.Earliest is null
                    ? "The log is readable but holds no user transactions right now."
                    : $"Readable. The log still holds transactions from {cov.Earliest:yyyy-MM-dd HH:mm:ss} to {cov.Latest:yyyy-MM-dd HH:mm:ss} (server time).";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                p.CanReadLog = false;
                p.LogMessage = MonitorService.IsPermissionError(ex)
                    ? "Reading the transaction log needs the sysadmin role (sys.fn_dblog). Use a connection whose login is sysadmin, or ask a DBA to run the audit."
                    : "The log could not be read: " + MonitorService.FriendlyError(ex);
            }
        }

        try
        {
            var qs = await SqlRunner.RunAsync(conn, "SELECT actual_state_desc FROM sys.database_query_store_options", null, 15, 1, ct);
            var state = qs.FirstOrDefault()?.Rows.FirstOrDefault()?[0]?.ToString();
            p.QueryStore = string.Equals(state, "READ_WRITE", StringComparison.OrdinalIgnoreCase) || string.Equals(state, "READ_ONLY", StringComparison.OrdinalIgnoreCase);
            if (!p.QueryStore) p.QueryStoreMessage = "Query Store is " + (state ?? "unavailable") + ". Turn it on (ALTER DATABASE ... SET QUERY_STORE = ON) to keep a history of statements.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { p.QueryStoreMessage = MonitorService.FriendlyError(ex); }

        if (platform == SqlPlatform.OnPrem)
        {
            try { p.DefaultTrace = Convert.ToInt32(await SqlRunner.ScalarAsync(conn, "SELECT COUNT(*) FROM sys.traces WHERE is_default = 1", 15, ct)) > 0; }
            catch (Exception ex) when (ex is not OperationCanceledException) { p.DefaultTrace = false; }
        }
        return p;
    }

    private static async Task<LogCoverage> ReadCoverageAsync(SqlConnection conn, CancellationToken ct)
    {
        var sets = await SqlRunner.RunAsync(conn, """
            SELECT MIN(__BEGIN__) AS earliest, MAX(__BEGIN__) AS latest FROM sys.fn_dblog(NULL, NULL) WHERE Operation = 'LOP_BEGIN_XACT';
            SELECT d.recovery_model_desc, d.log_reuse_wait_desc, SYSDATETIME() AS now_local, CAST(SYSDATETIMEOFFSET() AS nvarchar(40)) AS now_off FROM sys.databases d WHERE d.database_id = DB_ID();
            """.Replace("__BEGIN__", LogTime("[Begin Time]")), null, 120, 2, ct);
        var cov = new LogCoverage();
        var r0 = sets[0].Rows[0];
        cov.Earliest = r0[0] is null ? null : Convert.ToDateTime(r0[0], CultureInfo.InvariantCulture);
        cov.Latest = r0[1] is null ? null : Convert.ToDateTime(r0[1], CultureInfo.InvariantCulture);
        var r1 = sets[1].Rows[0];
        cov.RecoveryModel = r1[0]?.ToString(); cov.LogReuseWait = r1[1]?.ToString();
        cov.ServerNow = Convert.ToDateTime(r1[2], CultureInfo.InvariantCulture);
        var off = r1[3]?.ToString() ?? ""; cov.ServerOffset = off.Length >= 6 ? off[^6..] : null;
        try
        {
            var used = await SqlRunner.RunAsync(conn, "SELECT CAST(used_log_space_in_bytes / 1048576.0 AS float) FROM sys.dm_db_log_space_usage", null, 15, 1, ct);
            cov.LogUsedMb = used.FirstOrDefault()?.Rows.FirstOrDefault()?[0] is { } v ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* optional */ }
        return cov;
    }

    // ================================================================ full audit

    public async Task<ChangeAuditReport> RunAsync(MonitorTarget t, string database, AuditOptions o, CancellationToken ct)
    {
        Validate(o);
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        var report = new ChangeAuditReport { Server = t.Server, Database = database, Platform = platform.Label(), Options = o };

        await using var conn = await _targets.OpenAsync(t, database, ct);
        report.Database = conn.Database;

        // 1) transaction log (SQL Server only)
        if (platform == SqlPlatform.OnPrem)
        {
            try { await ReadLogAsync(conn, o, report, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                report.LogAvailable = false;
                report.LogMessage = MonitorService.IsPermissionError(ex)
                    ? "Reading the transaction log needs the sysadmin role (sys.fn_dblog). Use a connection whose login is sysadmin."
                    : "The log could not be read: " + MonitorService.FriendlyError(ex);
            }
        }
        else
        {
            report.LogAvailable = false;
            report.LogMessage = platform == SqlPlatform.AzureDb
                ? "Azure SQL Database does not expose its transaction log, so deleted rows and the user who deleted them cannot be read from it. The sections below use the sources Azure does provide."
                : "Azure SQL Managed Instance does not allow reading the transaction log. The sections below use the sources it does provide.";
        }

        // 2) the other sources: each one is independent and reports its own problems
        report.AuditFile = o.AuditFilePath is { Length: > 0 } ? await SafeAsync(() => ReadAuditFileAsync(conn, o, ct)) : Unavailable<StatementRow>("No audit file location was given. Enter a SQL Server Audit file pattern or an Azure SQL Auditing blob URL to include who ran which statement.");
        report.Statements = o.Statements ? await SafeAsync(() => ReadQueryStoreAsync(conn, o, ct)) : Unavailable<StatementRow>("Not requested.");
        report.Schema = o.SchemaChanges ? await SafeAsync(() => ReadSchemaChangesAsync(conn, platform, o, report, ct)) : Unavailable<SchemaChange>("Not requested.");
        report.RowActivity = o.RowActivity ? await SafeAsync(() => ReadRowActivityAsync(conn, o, ct)) : Unavailable<RowActivityLine>("Not requested. Tick \"Znode row activity\" to include it.");

        BuildNotes(report, platform);
        return report;
    }

    public static void Validate(AuditOptions o)
    {
        if (o.To <= o.From) throw new ArgumentException("The end of the range must be after its start.");
        if ((o.To - o.From).TotalDays > 92) throw new ArgumentException("Choose a range of 92 days or less.");
        if (o.TableLike is { Length: > 300 } || o.UserLike is { Length: > 256 }) throw new ArgumentException("The table / user filter is too long.");
        if (o.AuditFilePath is { Length: > 1000 }) throw new ArgumentException("The audit file location is too long.");
    }

    private static AuditSection<T> Unavailable<T>(string message) => new() { Available = false, Message = message };

    private static async Task<AuditSection<T>> SafeAsync<T>(Func<Task<AuditSection<T>>> read)
    {
        try { return await read(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Unavailable<T>(MonitorService.FriendlyError(ex)); }
    }

    // ================================================================ transaction log

    // Transactions the engine names for ordinary user work. Everything else (page splits, ghost cleanup, index maintenance, allocation) is system noise.
    private const string UserTxNames = "N'DELETE', N'INSERT', N'UPDATE', N'MERGE', N'user_transaction', N'implicit_transaction', N'INSERT EXEC', N'BULK INSERT', N'SELECT INTO'";

    private const string LogSql = """
        SET NOCOUNT ON;
        SELECT [Transaction ID] AS tid, __BEGIN__ AS begin_time, [Transaction Name] AS tname, [Transaction SID] AS sid,
               ISNULL(SUSER_SNAME([Transaction SID]), N'(unknown login ' + CONVERT(nvarchar(100), [Transaction SID], 1) + N')') AS login_name
        INTO #txall
        FROM sys.fn_dblog(NULL, NULL)
        WHERE Operation = 'LOP_BEGIN_XACT' AND __BEGIN__ >= @from AND __BEGIN__ < @to;

        SELECT * INTO #tx FROM #txall
        WHERE [tname] IN (__USERTX__) AND (@userLike IS NULL OR login_name LIKE @userLike);

        SELECT l.[Current LSN] AS lsn, l.[Transaction ID] AS tid, l.Operation AS op, l.[AllocUnitId] AS aid,
               CASE WHEN l.Operation = 'LOP_DELETE_ROWS' THEN l.[RowLog Contents 0] END AS row_bytes,
               CASE WHEN l.[End Time] IS NULL THEN NULL ELSE __END__ END AS end_time
        INTO #ops
        FROM sys.fn_dblog(NULL, NULL) l
        JOIN #tx t ON t.tid = l.[Transaction ID]
        WHERE l.Operation IN ('LOP_DELETE_ROWS', 'LOP_INSERT_ROWS', 'LOP_MODIFY_ROW', 'LOP_MODIFY_COLUMNS', 'LOP_COMMIT_XACT', 'LOP_ABORT_XACT');

        SELECT o.tid, o.op, o.lsn, o.row_bytes, p.partition_id, SCHEMA_NAME(ob.schema_id) + N'.' + ob.name AS table_name
        INTO #mapped
        FROM #ops o
        JOIN sys.allocation_units au ON au.allocation_unit_id = o.aid AND au.type IN (1, 3)
        JOIN sys.partitions p ON p.hobt_id = au.container_id AND p.index_id IN (0, 1)
        JOIN sys.objects ob ON ob.object_id = p.object_id AND ob.is_ms_shipped = 0
        WHERE o.op IN ('LOP_DELETE_ROWS', 'LOP_INSERT_ROWS', 'LOP_MODIFY_ROW', 'LOP_MODIFY_COLUMNS')
          AND (o.op = 'LOP_DELETE_ROWS' OR (o.op = 'LOP_INSERT_ROWS' AND @ins = 1) OR (o.op IN ('LOP_MODIFY_ROW', 'LOP_MODIFY_COLUMNS') AND @upd = 1))
          AND (@tableLike IS NULL OR SCHEMA_NAME(ob.schema_id) + N'.' + ob.name LIKE @tableLike OR ob.name LIKE @tableLike);

        SELECT tid, MAX(CASE op WHEN 'LOP_COMMIT_XACT' THEN 1 WHEN 'LOP_ABORT_XACT' THEN 2 END) AS outcome, MAX(end_time) AS end_time
        INTO #out FROM #ops WHERE op IN ('LOP_COMMIT_XACT', 'LOP_ABORT_XACT') GROUP BY tid;

        SELECT tid, table_name, op, COUNT_BIG(*) AS n INTO #agg FROM #mapped GROUP BY tid, table_name, op;

        -- 0: the consolidated "who changed what", committed work only
        SELECT t.login_name, a.table_name,
               CASE a.op WHEN 'LOP_DELETE_ROWS' THEN 'DELETE' WHEN 'LOP_INSERT_ROWS' THEN 'INSERT' ELSE 'UPDATE' END AS operation,
               SUM(a.n) AS rows_n, COUNT_BIG(DISTINCT a.tid) AS txs, MIN(t.begin_time) AS first_at, MAX(t.begin_time) AS last_at
        FROM #agg a JOIN #tx t ON t.tid = a.tid JOIN #out ou ON ou.tid = a.tid AND ou.outcome = 1
        GROUP BY t.login_name, a.table_name, a.op;

        -- 1: totals
        SELECT COUNT_BIG(DISTINCT a.tid) AS txs, COUNT_BIG(DISTINCT CASE WHEN ou.outcome = 2 THEN a.tid END) AS rolled_back
        FROM #agg a LEFT JOIN #out ou ON ou.tid = a.tid;

        -- 2: transactions in detail (those with deletes first), capped
        SELECT TOP (@maxTx) x.* INTO #top FROM (
            SELECT t.tid, t.begin_time, t.tname, t.login_name, ou.outcome, ou.end_time,
                   CASE WHEN EXISTS (SELECT 1 FROM #agg a WHERE a.tid = t.tid AND a.op = 'LOP_DELETE_ROWS') THEN 1 ELSE 0 END AS has_delete
            FROM #tx t LEFT JOIN #out ou ON ou.tid = t.tid
            WHERE EXISTS (SELECT 1 FROM #agg a WHERE a.tid = t.tid)) x
        ORDER BY x.has_delete DESC, x.begin_time;
        SELECT CONVERT(nvarchar(40), tid) AS tid, begin_time, tname, login_name, outcome, end_time FROM #top ORDER BY begin_time, tid;

        -- 3: what those transactions did, per table
        SELECT CONVERT(nvarchar(40), a.tid) AS tid, a.table_name,
               CASE a.op WHEN 'LOP_DELETE_ROWS' THEN 'DELETE' WHEN 'LOP_INSERT_ROWS' THEN 'INSERT' ELSE 'UPDATE' END AS operation, a.n
        FROM #agg a JOIN #top tp ON tp.tid = a.tid;

        -- 4: the deleted rows themselves (capped)
        SELECT TOP (@maxRows) CONVERT(nvarchar(40), m.tid) AS tid, m.table_name, m.partition_id, m.row_bytes, t.login_name, t.begin_time, ISNULL(ou.outcome, 0) AS outcome
        FROM #mapped m JOIN #tx t ON t.tid = m.tid LEFT JOIN #out ou ON ou.tid = m.tid
        WHERE m.op = 'LOP_DELETE_ROWS' ORDER BY m.lsn;

        -- 5: log records of objects that no longer exist
        SELECT COUNT_BIG(*) FROM #ops o
        WHERE o.op IN ('LOP_DELETE_ROWS', 'LOP_INSERT_ROWS', 'LOP_MODIFY_ROW', 'LOP_MODIFY_COLUMNS')
          AND NOT EXISTS (SELECT 1 FROM sys.allocation_units au WHERE au.allocation_unit_id = o.aid);

        -- 6: DDL transactions in the range (who ran CREATE / ALTER / DROP / TRUNCATE ...)
        SELECT t.begin_time, t.tname, t.login_name FROM #txall t
        WHERE (t.tname LIKE N'CREATE %' OR t.tname LIKE N'ALTER %' OR t.tname LIKE N'DROP%' OR t.tname LIKE N'TRUNCATE%' OR t.tname IN (N'DROPOBJ', N'sp_rename'))
          AND (@userLike IS NULL OR t.login_name LIKE @userLike)
        ORDER BY t.begin_time;
        """;

    private async Task ReadLogAsync(SqlConnection conn, AuditOptions o, ChangeAuditReport report, CancellationToken ct)
    {
        report.Coverage = await ReadCoverageAsync(conn, ct);
        var ps = new[]
        {
            new SqlParameter("@from", System.Data.SqlDbType.DateTime) { Value = o.From },
            new SqlParameter("@to", System.Data.SqlDbType.DateTime) { Value = o.To },
            new SqlParameter("@tableLike", System.Data.SqlDbType.NVarChar, 300) { Value = (object?)Nullish(o.TableLike) ?? DBNull.Value },
            new SqlParameter("@userLike", System.Data.SqlDbType.NVarChar, 256) { Value = (object?)Nullish(o.UserLike) ?? DBNull.Value },
            new SqlParameter("@ins", System.Data.SqlDbType.Bit) { Value = o.IncludeInserts },
            new SqlParameter("@upd", System.Data.SqlDbType.Bit) { Value = o.IncludeUpdates },
            new SqlParameter("@maxRows", System.Data.SqlDbType.Int) { Value = _opt.AuditMaxDeletedRows },
            new SqlParameter("@maxTx", System.Data.SqlDbType.Int) { Value = _opt.AuditMaxTransactions },
        };
        var sets = await SqlRunner.RunAsync(conn, LogSql.Replace("__USERTX__", UserTxNames).Replace("__BEGIN__", LogTime("[Begin Time]")).Replace("__END__", LogTime("l.[End Time]")), ps, LongTimeout, int.MaxValue / 4, ct, maxResultSets: 20, keepBinary: true);
        if (sets.Count < 7) throw new InvalidOperationException("The log query returned an unexpected shape.");
        report.LogAvailable = true;
        static long L(object? v) => v is null ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
        static DateTime D(object? v) => Convert.ToDateTime(v, CultureInfo.InvariantCulture);

        // 0: consolidated summary
        report.Summary = sets[0].Rows.Select(r => new ChangeSummaryLine
        {
            User = r[0]?.ToString() ?? "", Table = r[1]?.ToString() ?? "", Operation = r[2]?.ToString() ?? "", Rows = L(r[3]), Transactions = (int)L(r[4]), First = D(r[5]), Last = D(r[6])
        }).OrderBy(l => l.Operation == "DELETE" ? 0 : l.Operation == "UPDATE" ? 1 : 2).ThenByDescending(l => l.Rows).ThenBy(l => l.User).ThenBy(l => l.Table).ToList();
        report.DeletedRowCount = report.Summary.Where(s => s.Operation == "DELETE").Sum(s => s.Rows);
        report.InsertedRowCount = report.Summary.Where(s => s.Operation == "INSERT").Sum(s => s.Rows);
        report.UpdatedRowCount = report.Summary.Where(s => s.Operation == "UPDATE").Sum(s => s.Rows);

        // 1: totals
        report.TransactionCount = (int)L(sets[1].Rows[0][0]);
        report.RolledBackTransactions = (int)L(sets[1].Rows[0][1]);

        // 2 + 3: transactions in detail
        var txs = new Dictionary<string, AuditTransaction>();
        foreach (var r in sets[2].Rows)
        {
            var id = Convert.ToString(r[0], CultureInfo.InvariantCulture) ?? "";
            var outcome = r[4] is null ? 0 : (int)L(r[4]);
            txs[id] = new AuditTransaction
            {
                Id = id, Begin = D(r[1]), Name = r[2]?.ToString() ?? "", User = r[3]?.ToString() ?? "",
                End = r[5] is null ? null : D(r[5]), Status = OutcomeName(outcome)
            };
        }
        foreach (var r in sets[3].Rows)
            if (txs.TryGetValue(Convert.ToString(r[0], CultureInfo.InvariantCulture) ?? "", out var tx))
                tx.Ops.Add(new AuditOp { Table = r[1]?.ToString() ?? "", Operation = r[2]?.ToString() ?? "", Rows = (int)Math.Min(int.MaxValue, L(r[3])) });
        report.Transactions = txs.Values.OrderBy(x => x.Begin).ToList();
        report.TransactionsTruncated = report.TransactionCount > report.Transactions.Count;

        // 4: deleted row contents
        report.DeletedRowsTruncated = sets[4].Rows.Count >= _opt.AuditMaxDeletedRows;
        var metaCache = new Dictionary<long, (List<ColumnMeta>? Cols, string? Problem)>();
        foreach (var r in sets[4].Rows)
        {
            var outcome = (int)L(r[6]);
            var dr = new DeletedRow { TransactionId = r[0]?.ToString() ?? "", Table = r[1]?.ToString() ?? "", User = r[4]?.ToString() ?? "", Time = D(r[5]) };
            if (outcome != 1) dr.Note = outcome == 2 ? "Rolled back: the row was NOT actually deleted." : "Transaction still open when the log was read.";
            void Add(string? n) { if (n is not null) dr.Note = dr.Note is null ? n : dr.Note + " " + n; }

            var bytes = r[3] as byte[];
            if (!o.DecodeValues) Add("Values not decoded (switched off).");
            else if (bytes is null) Add("No row image in the log record.");
            else
            {
                var pid = L(r[2]);
                if (!metaCache.TryGetValue(pid, out var meta)) { meta = await LoadColumnsAsync(conn, pid, ct); metaCache[pid] = meta; }
                if (meta.Cols is null) Add(meta.Problem);
                else
                {
                    dr.Values = RowDecoder.Decode(bytes, meta.Cols, out var problem);
                    Add(problem);
                }
                if (dr.Values.Count == 0) dr.Raw = "0x" + Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 96))) + (bytes.Length > 96 ? "…" : "");
            }
            report.DeletedRows.Add(dr);
        }

        // 5: orphaned records
        var unmapped = L(sets[5].Rows[0][0]);
        if (unmapped > 0) report.Notes.Add($"{unmapped:N0} log record(s) belong to tables that no longer exist (dropped after the change), so they cannot be named or decoded.");

        // 6: DDL by transaction name (who ran it; the log record header does not name the object)
        if (o.SchemaChanges)
            foreach (var r in sets[6].Rows)
                report.Schema.Rows.Add(new SchemaChange { Source = "Transaction log", Time = D(r[0]), Event = r[1]?.ToString() ?? "", User = r[2]?.ToString() });
    }

    /// <summary>fn_dblog returns its timestamps as text like '2026/10/21 14:46:05:257'. Turn that into a real datetime2 inside SQL.</summary>
    internal static string LogTime(string column) =>
        $"CONVERT(datetime2(3), REPLACE(LEFT({column}, 10), '/', '-') + 'T' + SUBSTRING({column}, 12, 8) + '.' + SUBSTRING({column}, 21, 3), 126)";

    private static string OutcomeName(int outcome) => outcome == 1 ? "Committed" : outcome == 2 ? "RolledBack" : "InProgress";
    private static string? Nullish(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task<(List<ColumnMeta>? Cols, string? Problem)> LoadColumnsAsync(SqlConnection conn, long partitionId, CancellationToken ct)
    {
        try
        {
            var sets = await SqlRunner.RunAsync(conn, """
                SELECT pc.partition_column_id, c.name, pc.system_type_id, pc.max_length, pc.precision, pc.scale,
                       pc.leaf_offset, pc.leaf_bit_position, pc.leaf_null_bit,
                       ISNULL(CAST(COLLATIONPROPERTY(c.collation_name, 'CodePage') AS int), 0) AS code_page,
                       p.data_compression_desc
                FROM sys.partitions p
                JOIN sys.system_internals_partition_columns pc ON pc.partition_id = p.partition_id
                JOIN sys.columns c ON c.object_id = p.object_id AND c.column_id = pc.partition_column_id
                WHERE p.partition_id = @pid AND pc.is_dropped = 0
                ORDER BY pc.partition_column_id;
                """, new[] { new SqlParameter("@pid", System.Data.SqlDbType.BigInt) { Value = partitionId } }, 30, 5000, ct);
            var rows = sets.FirstOrDefault()?.Rows;
            if (rows is null || rows.Count == 0) return (null, "The table's column layout could not be read, so values were not decoded.");
            if (!string.Equals(rows[0][10]?.ToString(), "NONE", StringComparison.OrdinalIgnoreCase))
                return (null, $"The table uses {rows[0][10]} compression, whose row format is not decoded here. The delete is still counted.");
            var cols = rows.Select(r => new ColumnMeta(
                Convert.ToInt32(r[0], CultureInfo.InvariantCulture), r[1]?.ToString() ?? "", Convert.ToInt32(r[2], CultureInfo.InvariantCulture),
                Convert.ToInt32(r[3], CultureInfo.InvariantCulture), Convert.ToInt32(r[4], CultureInfo.InvariantCulture), Convert.ToInt32(r[5], CultureInfo.InvariantCulture),
                Convert.ToInt32(r[6], CultureInfo.InvariantCulture), Convert.ToInt32(r[7], CultureInfo.InvariantCulture), Convert.ToInt32(r[8], CultureInfo.InvariantCulture),
                Convert.ToInt32(r[9], CultureInfo.InvariantCulture))).ToList();
            return (cols, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, "Column layout not available: " + MonitorService.FriendlyError(ex));
        }
    }

    /// <summary>One line per user, table and operation, from committed transactions only. Pure, so it is unit-tested.</summary>
    public static List<ChangeSummaryLine> Summarise(IEnumerable<AuditTransaction> committed) =>
        committed.SelectMany(t => t.Ops.Select(op => (t, op)))
            .GroupBy(x => (x.t.User, x.op.Table, x.op.Operation))
            .Select(g => new ChangeSummaryLine
            {
                User = g.Key.User, Table = g.Key.Table, Operation = g.Key.Operation,
                Rows = g.Sum(x => (long)x.op.Rows), Transactions = g.Select(x => x.t.Id).Distinct().Count(),
                First = g.Min(x => x.t.Begin), Last = g.Max(x => x.t.Begin)
            })
            .OrderBy(l => l.Operation == "DELETE" ? 0 : l.Operation == "UPDATE" ? 1 : 2).ThenByDescending(l => l.Rows).ThenBy(l => l.User).ThenBy(l => l.Table)
            .ToList();

    // ================================================================ schema history

    private async Task<AuditSection<SchemaChange>> ReadSchemaChangesAsync(SqlConnection conn, SqlPlatform platform, AuditOptions o, ChangeAuditReport report, CancellationToken ct)
    {
        var section = new AuditSection<SchemaChange> { Available = true };
        section.Rows.AddRange(report.Schema.Rows);   // DDL seen in the transaction log (SQL Server)

        var sets = await SqlRunner.RunAsync(conn, """
            SELECT TOP (500) SCHEMA_NAME(o.schema_id) AS sch, o.name, o.type_desc, o.create_date, o.modify_date
            FROM sys.objects o
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF', 'TR', 'SN')
              AND ((o.create_date >= @from AND o.create_date < @to) OR (o.modify_date >= @from AND o.modify_date < @to))
              AND (@tableLike IS NULL OR SCHEMA_NAME(o.schema_id) + N'.' + o.name LIKE @tableLike OR o.name LIKE @tableLike)
            ORDER BY o.modify_date DESC;
            """, TimeParams(o), 60, 500, ct);
        foreach (var r in sets[0].Rows)
        {
            var created = Convert.ToDateTime(r[3], CultureInfo.InvariantCulture);
            var modified = Convert.ToDateTime(r[4], CultureInfo.InvariantCulture);
            var inCreate = created >= o.From && created < o.To;
            section.Rows.Add(new SchemaChange
            {
                Source = "Object dates", Time = inCreate ? created : modified, Event = inCreate ? "Object created" : "Object altered",
                ObjectType = r[2]?.ToString(), ObjectName = $"{r[0]}.{r[1]}"
            });
        }

        if (platform == SqlPlatform.OnPrem)
        {
            try
            {
                var trace = await SqlRunner.RunAsync(conn, """
                    DECLARE @path nvarchar(260) = (SELECT TOP (1) path FROM sys.traces WHERE is_default = 1);
                    IF @path IS NOT NULL
                    BEGIN
                        DECLARE @base nvarchar(260) = LEFT(@path, LEN(@path) - CHARINDEX('_', REVERSE(@path))) + N'.trc';
                        SELECT TOP (1000) t.StartTime, te.name AS event_name, t.LoginName, t.HostName, t.ApplicationName, t.ObjectType, t.ObjectName
                        FROM sys.fn_trace_gettable(@base, DEFAULT) t
                        JOIN sys.trace_events te ON te.trace_event_id = t.EventClass
                        WHERE te.name IN (N'Object:Created', N'Object:Altered', N'Object:Deleted')
                          AND t.DatabaseName = DB_NAME() AND t.StartTime >= @from AND t.StartTime < @to
                          AND t.ObjectType NOT IN (21587, 8278, 21321)   -- statistics, auto-created noise
                          AND t.ObjectName IS NOT NULL AND t.ObjectName NOT LIKE N'#%'
                          AND (@tableLike IS NULL OR t.ObjectName LIKE @tableLike)
                        ORDER BY t.StartTime DESC;
                    END
                    """, TimeParams(o), 60, 1000, ct);
                foreach (var r in trace.FirstOrDefault()?.Rows ?? new())
                    section.Rows.Add(new SchemaChange
                    {
                        Source = "Default trace", Time = Convert.ToDateTime(r[0], CultureInfo.InvariantCulture), Event = (r[1]?.ToString() ?? "").Replace("Object:", "Object "),
                        User = r[2]?.ToString(), Host = r[3]?.ToString(), Application = r[4]?.ToString(), ObjectType = r[5]?.ToString(), ObjectName = r[6]?.ToString()
                    });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                section.Message = "Default trace not readable (" + MonitorService.FriendlyError(ex) + "). Object dates are shown instead.";
            }
        }
        else
        {
            section.Message = "Object dates only: Azure SQL does not keep a default trace. Dropped objects cannot be listed from object dates; Azure SQL Auditing shows them if it is on.";
        }
        section.Rows = section.Rows.OrderByDescending(x => x.Time).ToList();
        return section;
    }

    // ================================================================ Query Store

    private static readonly string[] DmlWords = { "DELETE", "UPDATE", "INSERT", "MERGE", "TRUNCATE", "DROP", "ALTER", "CREATE" };

    private async Task<AuditSection<StatementRow>> ReadQueryStoreAsync(SqlConnection conn, AuditOptions o, CancellationToken ct)
    {
        var state = await SqlRunner.RunAsync(conn, "SELECT actual_state_desc FROM sys.database_query_store_options", null, 15, 1, ct);
        var actual = state.FirstOrDefault()?.Rows.FirstOrDefault()?[0]?.ToString();
        if (!string.Equals(actual, "READ_WRITE", StringComparison.OrdinalIgnoreCase) && !string.Equals(actual, "READ_ONLY", StringComparison.OrdinalIgnoreCase))
            return Unavailable<StatementRow>($"Query Store is {actual ?? "not available"}, so there is no statement history. Turn it on with ALTER DATABASE ... SET QUERY_STORE = ON.");

        var words = string.Join(" OR ", DmlWords.Select(w => $"qt.query_sql_text COLLATE Latin1_General_100_CI_AS LIKE N'%{w}%'"));
        var sets = await SqlRunner.RunAsync(conn, $"""
            DECLARE @fromUtc datetime2 = DATEADD(MINUTE, DATEDIFF(MINUTE, SYSDATETIME(), SYSUTCDATETIME()), @from);
            DECLARE @toUtc datetime2 = DATEADD(MINUTE, DATEDIFF(MINUTE, SYSDATETIME(), SYSUTCDATETIME()), @to);
            SELECT TOP (1500) qt.query_sql_text, SUM(rs.count_executions) AS execs, SUM(CAST(rs.avg_rowcount * rs.count_executions AS float)) AS est_rows,
                   MIN(CAST(rs.first_execution_time AS datetime2)) AS first_exec, MAX(CAST(rs.last_execution_time AS datetime2)) AS last_exec
            FROM sys.query_store_query q
            JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
            JOIN sys.query_store_plan p ON p.query_id = q.query_id
            JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
            WHERE rs.last_execution_time >= @fromUtc AND rs.first_execution_time < @toUtc AND ({words})
            GROUP BY q.query_id, qt.query_sql_text
            ORDER BY MAX(rs.last_execution_time) DESC;
            """, TimeParams(o), 90, 1500, ct);

                var section = new AuditSection<StatementRow> { Available = true };
        foreach (var r in sets[0].Rows)
        {
            var text = r[0]?.ToString() ?? "";
            var kind = StatementClassifier.Kind(text);
            if (kind is null) continue;
            if (!o.IncludeInserts && kind == "INSERT") continue;
            if (!o.IncludeUpdates && kind == "UPDATE") continue;
            var table = StatementClassifier.Table(text, kind);
            if (o.TableLike is { Length: > 0 } like && !(table is not null && StatementClassifier.LikeMatch(table, like))) continue;
            section.Rows.Add(new StatementRow
            {
                Source = "Query Store", Kind = kind, Table = table, Text = Trim(text, 2000),
                Executions = r[1] is null ? null : Convert.ToInt64(r[1], CultureInfo.InvariantCulture),
                Rows = r[2] is null ? null : (long)Math.Round(Convert.ToDouble(r[2], CultureInfo.InvariantCulture)),
                First = r[3] is null ? null : Convert.ToDateTime(r[3], CultureInfo.InvariantCulture),
                Last = r[4] is null ? null : Convert.ToDateTime(r[4], CultureInfo.InvariantCulture)
            });
        }
        section.Message = "Query Store keeps what ran and how often, with the average rows affected, but not who ran it. Times are UTC. For the user, use an audit file. " +
                          "Its default capture mode (AUTO) skips cheap or one-off statements, so a single small DELETE can be missing: set QUERY_CAPTURE_MODE = ALL to keep every statement from now on.";
        return section;
    }

    // ================================================================ audit file (SQL Server Audit / Azure SQL Auditing)

    private async Task<AuditSection<StatementRow>> ReadAuditFileAsync(SqlConnection conn, AuditOptions o, CancellationToken ct)
    {
        const string where = """
            WHERE event_time >= @fromUtc AND event_time < @toUtc
              AND (database_name = DB_NAME() OR database_name = N'' OR database_name IS NULL)
              AND (action_id IN ('DL', 'UP', 'IN', 'CR', 'AL', 'DR')
                   OR (action_id IN ('BC', 'RC') AND (statement COLLATE Latin1_General_100_CI_AS LIKE N'%DELETE%' OR statement COLLATE Latin1_General_100_CI_AS LIKE N'%UPDATE%'
                        OR statement COLLATE Latin1_General_100_CI_AS LIKE N'%INSERT%' OR statement COLLATE Latin1_General_100_CI_AS LIKE N'%MERGE%'
                        OR statement COLLATE Latin1_General_100_CI_AS LIKE N'%TRUNCATE%' OR statement COLLATE Latin1_General_100_CI_AS LIKE N'%DROP%'
                        OR statement COLLATE Latin1_General_100_CI_AS LIKE N'%ALTER%' OR statement COLLATE Latin1_General_100_CI_AS LIKE N'%CREATE%')))
            ORDER BY event_time DESC;
            """;
        const string pre = """
            DECLARE @fromUtc datetime2 = DATEADD(MINUTE, DATEDIFF(MINUTE, SYSDATETIME(), SYSUTCDATETIME()), @from);
            DECLARE @toUtc datetime2 = DATEADD(MINUTE, DATEDIFF(MINUTE, SYSDATETIME(), SYSUTCDATETIME()), @to);
            """;
        var ps = TimeParams(o).Append(new SqlParameter("@path", System.Data.SqlDbType.NVarChar, 1000) { Value = o.AuditFilePath!.Trim() }).ToArray();
        List<ResultSetDto> sets;
        try
        {
            sets = await SqlRunner.RunAsync(conn, pre + """
                SELECT TOP (3000) event_time, action_id, succeeded, COALESCE(NULLIF(server_principal_name, N''), session_server_principal_name) AS principal,
                       database_principal_name, schema_name, object_name, statement, client_ip, application_name, host_name, affected_rows
                FROM sys.fn_get_audit_file(@path, DEFAULT, DEFAULT)
                """ + where, ps, 180, 3000, ct);
        }
        catch (SqlException ex) when (ex.Number == 207)   // older audit schema without client_ip / host_name / affected_rows
        {
            sets = await SqlRunner.RunAsync(conn, pre + """
                SELECT TOP (3000) event_time, action_id, succeeded, COALESCE(NULLIF(server_principal_name, N''), session_server_principal_name) AS principal,
                       database_principal_name, schema_name, object_name, statement, CAST(NULL AS nvarchar(100)) AS client_ip, CAST(NULL AS nvarchar(200)) AS application_name,
                       CAST(NULL AS nvarchar(200)) AS host_name, CAST(NULL AS bigint) AS affected_rows
                FROM sys.fn_get_audit_file(@path, DEFAULT, DEFAULT)
                """ + where, ps, 180, 3000, ct);
        }

        var section = new AuditSection<StatementRow> { Available = true };
        foreach (var r in sets[0].Rows)
        {
            var text = r[7]?.ToString() ?? "";
            var action = r[1]?.ToString()?.Trim() ?? "";
            var kind = action switch { "DL" => "DELETE", "UP" => "UPDATE", "IN" => "INSERT", "CR" => "CREATE", "AL" => "ALTER", "DR" => "DROP", _ => StatementClassifier.Kind(text) };
            if (kind is null) continue;
            if (!o.IncludeInserts && kind == "INSERT") continue;
            if (!o.IncludeUpdates && kind == "UPDATE") continue;
            var table = r[6] is { } objRaw && objRaw.ToString() is { Length: > 0 } name ? (r[5]?.ToString() is { Length: > 0 } sch ? sch + "." + name : name) : StatementClassifier.Table(text, kind);
            if (o.UserLike is { Length: > 0 } ul && !StatementClassifier.LikeMatch(r[3]?.ToString() ?? "", ul)) continue;
            if (o.TableLike is { Length: > 0 } like && !(table is not null && StatementClassifier.LikeMatch(table, like))) continue;
            section.Rows.Add(new StatementRow
            {
                Source = "Audit file", Kind = kind, Table = table, Text = Trim(text, 2000), User = r[3]?.ToString(),
                First = Convert.ToDateTime(r[0], CultureInfo.InvariantCulture), Last = Convert.ToDateTime(r[0], CultureInfo.InvariantCulture),
                Succeeded = r[2] is null ? null : Convert.ToInt32(r[2], CultureInfo.InvariantCulture) == 1 || (r[2] is bool b && b),
                Host = r[10]?.ToString(), Application = r[9]?.ToString(), Rows = r[11] is null ? null : Convert.ToInt64(r[11], CultureInfo.InvariantCulture), Executions = 1
            });
        }
        section.Message = "Audit file times are UTC. This source names the user, host and application behind each statement.";
        return section;
    }

    // ================================================================ Znode-style row activity

    private async Task<AuditSection<RowActivityLine>> ReadRowActivityAsync(SqlConnection conn, AuditOptions o, CancellationToken ct)
    {
        var section = new AuditSection<RowActivityLine> { Available = true };
        var meta = await SqlRunner.RunAsync(conn, """
            SELECT s.name AS sch, t.name AS tbl,
                   MAX(CASE WHEN c.name = 'ModifiedDate' THEN 1 ELSE 0 END) AS has_md, MAX(CASE WHEN c.name = 'ModifiedBy' THEN 1 ELSE 0 END) AS has_mb,
                   MAX(CASE WHEN c.name = 'CreatedDate' THEN 1 ELSE 0 END) AS has_cd, MAX(CASE WHEN c.name = 'CreatedBy' THEN 1 ELSE 0 END) AS has_cb,
                   (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)) AS row_count,
                   CASE WHEN EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns cc ON cc.object_id = ic.object_id AND cc.column_id = ic.column_id
                                     WHERE ic.object_id = t.object_id AND ic.key_ordinal = 1 AND cc.name = 'ModifiedDate') THEN 1 ELSE 0 END AS md_indexed,
                   CASE WHEN EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns cc ON cc.object_id = ic.object_id AND cc.column_id = ic.column_id
                                     WHERE ic.object_id = t.object_id AND ic.key_ordinal = 1 AND cc.name = 'CreatedDate') THEN 1 ELSE 0 END AS cd_indexed
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.columns c ON c.object_id = t.object_id AND c.name IN ('ModifiedDate', 'ModifiedBy', 'CreatedDate', 'CreatedBy')
            WHERE t.is_ms_shipped = 0
            GROUP BY s.name, t.name, t.object_id
            HAVING MAX(CASE WHEN c.name IN ('ModifiedDate', 'CreatedDate') THEN 1 ELSE 0 END) = 1
            ORDER BY s.name, t.name;
            """, null, 60, 5000, ct);

        var skipped = new List<string>();
        var checkedTables = 0;
        var deadline = DateTime.UtcNow.AddMinutes(4);
        var candidates = meta[0].Rows
            .Select(r => (Sch: r[0]!.ToString()!, Tbl: r[1]!.ToString()!, Md: I(r[2]), Mb: I(r[3]), Cd: I(r[4]), Cb: I(r[5]), Rows: r[6] is null ? 0L : Convert.ToInt64(r[6], CultureInfo.InvariantCulture), MdIx: I(r[7]), CdIx: I(r[8])))
            .Where(c => o.TableLike is not { Length: > 0 } like || StatementClassifier.LikeMatch(c.Sch + "." + c.Tbl, like) || StatementClassifier.LikeMatch(c.Tbl, like))
            .Take(_opt.AuditMaxActivityTables).ToList();

        foreach (var c in candidates)
        {
            if (DateTime.UtcNow > deadline) { skipped.Add("(stopped: 4 minute limit reached)"); break; }
            foreach (var (kind, hasDate, hasBy, dateCol, byCol, indexed) in new[]
            {
                ("Modified", c.Md == 1, c.Mb == 1, "ModifiedDate", "ModifiedBy", c.MdIx == 1),
                ("Created", c.Cd == 1, c.Cb == 1, "CreatedDate", "CreatedBy", c.CdIx == 1)
            })
            {
                if (!hasDate) continue;
                // Never scan a big table that has no index on the date column: that would hurt a production server.
                if (!indexed && c.Rows > _opt.AuditActivityScanRowLimit) { skipped.Add($"{c.Sch}.{c.Tbl} ({kind}: {c.Rows:N0} rows, no index on {dateCol})"); continue; }
                var by = hasBy ? $"CONVERT(nvarchar(100), {Q(byCol)})" : "CAST(NULL AS nvarchar(100))";
                var sql = $"SELECT {by} AS by_id, COUNT_BIG(*) AS n, MIN({Q(dateCol)}) AS first_at, MAX({Q(dateCol)}) AS last_at FROM {Q(c.Sch)}.{Q(c.Tbl)} " +
                          $"WHERE {Q(dateCol)} >= @from AND {Q(dateCol)} < @to GROUP BY {(hasBy ? Q(byCol) : "(SELECT NULL)")} OPTION (MAXDOP 1);";
                try
                {
                    var rs = await SqlRunner.RunAsync(conn, sql, TimeParams(o).Take(2), 20, 500, ct);
                    checkedTables++;
                    foreach (var r in rs[0].Rows)
                        section.Rows.Add(new RowActivityLine
                        {
                            Table = c.Sch + "." + c.Tbl, Kind = kind, ById = r[0]?.ToString(), Rows = Convert.ToInt64(r[1], CultureInfo.InvariantCulture),
                            First = r[2] is null ? null : Convert.ToDateTime(r[2], CultureInfo.InvariantCulture), Last = r[3] is null ? null : Convert.ToDateTime(r[3], CultureInfo.InvariantCulture)
                        });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    skipped.Add($"{c.Sch}.{c.Tbl} ({kind}: {MonitorService.FriendlyError(ex)})");
                }
            }
        }

        await ResolveZnodeUsersAsync(conn, section, ct);
        section.Message = $"Looked at {checkedTables} table(s) that have Created/Modified date columns. Rows that were deleted leave nothing here. Dates are compared with the stored values as they are (Znode may store UTC)." +
                          (skipped.Count > 0 ? $" Skipped {skipped.Count}: " + string.Join("; ", skipped.Take(15)) + (skipped.Count > 15 ? "; …" : ".") : "");
        section.Rows = section.Rows.OrderByDescending(r => r.Rows).ToList();
        return section;

        static int I(object? v) => v is null ? 0 : Convert.ToInt32(v, CultureInfo.InvariantCulture);
    }

    /// <summary>Best effort: Znode's CreatedBy / ModifiedBy are ZnodeUser.UserId values. Show a name next to the id when that table is there.</summary>
    private static async Task ResolveZnodeUsersAsync(SqlConnection conn, AuditSection<RowActivityLine> section, CancellationToken ct)
    {
        var ids = section.Rows.Select(r => r.ById).Where(x => x is not null && int.TryParse(x, out _)).Distinct().Take(500).ToList();
        if (ids.Count == 0) return;
        try
        {
            var cols = await SqlRunner.RunAsync(conn, """
                SELECT SCHEMA_NAME(t.schema_id), c.name FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id
                WHERE t.name = 'ZnodeUser' AND c.name IN ('UserId', 'FirstName', 'LastName', 'Email', 'UserName');
                """, null, 15, 100, ct);
            if (cols[0].Rows.Count == 0) return;
            var schema = cols[0].Rows[0][0]!.ToString()!;
            var names = cols[0].Rows.Select(r => r[1]!.ToString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!names.Contains("UserId")) return;
            var parts = new List<string>();
            if (names.Contains("FirstName")) parts.Add("ISNULL([FirstName], N'')");
            if (names.Contains("LastName")) parts.Add("ISNULL([LastName], N'')");
            var nameExpr = parts.Count > 0 ? string.Join(" + N' ' + ", parts) : "N''";
            var tail = names.Contains("Email") ? " + N' <' + ISNULL([Email], N'') + N'>'" : names.Contains("UserName") ? " + N' (' + ISNULL([UserName], N'') + N')'" : "";
            var rs = await SqlRunner.RunAsync(conn,
                $"SELECT CONVERT(nvarchar(50), [UserId]), LTRIM(RTRIM({nameExpr})){tail} FROM {Q(schema)}.[ZnodeUser] WHERE [UserId] IN ({string.Join(",", ids)});", null, 30, 1000, ct);
            var map = rs[0].Rows.ToDictionary(r => r[0]?.ToString() ?? "", r => r[1]?.ToString() ?? "");
            foreach (var r in section.Rows) if (r.ById is not null && map.TryGetValue(r.ById, out var n) && !string.IsNullOrWhiteSpace(n)) r.ByName = n;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* names are a nicety; the ids are always shown */ }
    }

    /// <summary>Bracket-quote an identifier that came from the server's own catalog.</summary>
    internal static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    // ================================================================ helpers

    private static SqlParameter[] TimeParams(AuditOptions o) => new[]
    {
        new SqlParameter("@from", System.Data.SqlDbType.DateTime2) { Value = o.From },
        new SqlParameter("@to", System.Data.SqlDbType.DateTime2) { Value = o.To },
        new SqlParameter("@tableLike", System.Data.SqlDbType.NVarChar, 300) { Value = (object?)Nullish(o.TableLike) ?? DBNull.Value },
    };

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + " …";

    private static void BuildNotes(ChangeAuditReport r, SqlPlatform platform)
    {
        if (r.Coverage?.Earliest is { } earliest && r.Options.From < earliest)
            r.Notes.Add($"The transaction log only goes back to {earliest:yyyy-MM-dd HH:mm:ss}, so changes between {r.Options.From:yyyy-MM-dd HH:mm} and then are not in it. " +
                        (string.Equals(r.Coverage.RecoveryModel, "SIMPLE", StringComparison.OrdinalIgnoreCase)
                            ? "The database uses the SIMPLE recovery model, which discards log records at every checkpoint."
                            : "Take log backups less often, or restore a log backup on a scratch server and run this audit there, to reach further back."));
        if (r.LogAvailable)
        {
            r.Notes.Add("Only COMMITTED transactions count as changes; rolled-back ones are listed but not counted.");
            r.Notes.Add("Updates are counted from update log records, so a multi-column update can count more than once. Their values are not decoded.");
            r.Notes.Add("Deleted values are decoded with the table's CURRENT column layout. If the table was altered after the delete, values can be missing or shifted.");
            r.Notes.Add("User names come from the login that ran the transaction. An application connecting with one shared login shows that login, not the person behind it.");
        }
        if (platform != SqlPlatform.OnPrem && r.AuditFile.Available == false && r.Options.AuditFilePath is not { Length: > 0 })
            r.Notes.Add("To learn WHO ran a DELETE on Azure SQL, turn on Azure SQL Auditing (portal: server → Auditing → Storage) and enter the blob URL of the .xel files here. Query Store alone cannot name the user.");
    }
}

/// <summary>Reads SQL statements: which kind of change they are and which table they touch. Pure, so it is unit-tested.</summary>
public static class StatementClassifier
{
    private static readonly string[] Kinds = { "DELETE", "UPDATE", "INSERT", "MERGE", "TRUNCATE", "DROP", "ALTER", "CREATE" };
    private static readonly Regex BlockComment = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex LineComment = new(@"--[^\r\n]*", RegexOptions.Compiled);

    /// <summary>The leading verb of the statement, or null when it is not a data / schema change (a SELECT that merely mentions DELETE, for example).</summary>
    public static string? Kind(string sql)
    {
        var s = Strip(sql);
        var m = Regex.Match(s, @"^[A-Za-z]+");
        if (!m.Success) return null;
        var word = m.Value.ToUpperInvariant();
        if (word == "WITH")                      // CTE: the real verb follows the CTE definition
        {
            var after = Regex.Match(s, @"\)\s*(DELETE|UPDATE|INSERT|MERGE)\b", RegexOptions.IgnoreCase);
            return after.Success ? after.Groups[1].Value.ToUpperInvariant() : null;
        }
        return Kinds.Contains(word) ? word : null;
    }

    /// <summary>Removes comments, leading whitespace and a leading sp_executesql parameter block such as "(@p1 int, @p2 nvarchar(20))".</summary>
    public static string Strip(string sql)
    {
        var s = LineComment.Replace(BlockComment.Replace(sql ?? "", " "), " ").TrimStart();
        while (s.StartsWith('(') && s.Length > 1 && s[1] == '@')
        {
            var depth = 0; var end = -1;
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] == '(') depth++;
                else if (s[i] == ')' && --depth == 0) { end = i; break; }
            }
            if (end < 0) break;
            s = s[(end + 1)..].TrimStart();
        }
        return s;
    }

    private static readonly Regex TableAfter = new(
        @"^(?:DELETE|UPDATE|INSERT|MERGE|TRUNCATE)\s+(?:TOP\s*\(\s*\d+\s*\)\s*(?:PERCENT\s*)?)?(?:FROM\s+|INTO\s+|TABLE\s+)?(?<t>(?:\[[^\]]+\]|""[^""]+""|[\w#@$]+)(?:\s*\.\s*(?:\[[^\]]+\]|""[^""]+""|[\w#@$]+)){0,2})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? Table(string sql, string kind)
    {
        if (kind is "DROP" or "ALTER" or "CREATE")
        {
            var d = Regex.Match(Strip(sql), @"^(?:DROP|ALTER|CREATE)\s+(?:OR\s+ALTER\s+)?(?:TABLE|VIEW|PROC(?:EDURE)?|FUNCTION|TRIGGER|INDEX\s+\S+\s+ON)\s+(?:IF\s+(?:NOT\s+)?EXISTS\s+)?(?<t>(?:\[[^\]]+\]|[\w#@$]+)(?:\s*\.\s*(?:\[[^\]]+\]|[\w#@$]+))?)", RegexOptions.IgnoreCase);
            return d.Success ? Clean(d.Groups["t"].Value) : null;
        }
        var body = Strip(sql);
        if (body.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))          // CTE: the real verb follows the CTE definition
        {
            var verb = Regex.Match(body, @"\)\s*(DELETE|UPDATE|INSERT|MERGE)\b", RegexOptions.IgnoreCase);
            if (verb.Success) body = body[verb.Groups[1].Index..];
        }
        var m = TableAfter.Match(body);
        return m.Success ? Clean(m.Groups["t"].Value) : null;
    }

    private static string Clean(string t) => Regex.Replace(t, @"[\[\]""]|\s", "");

    /// <summary>SQL LIKE semantics (% and _), case-insensitive, on either "schema.table" or just "table".</summary>
    public static bool LikeMatch(string value, string pattern)
    {
        var rx = "^" + Regex.Escape(pattern).Replace("%", ".*").Replace("_", ".") + "$";
        if (Regex.IsMatch(value, rx, RegexOptions.IgnoreCase)) return true;
        var dot = value.LastIndexOf('.');
        return dot >= 0 && Regex.IsMatch(value[(dot + 1)..], rx, RegexOptions.IgnoreCase);
    }
}
