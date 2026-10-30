using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Alerts;
using Xunit;

namespace ReportScheduler.Tests;

public sealed class AlertEvidenceDbFixture : IAsyncLifetime
{
    public string Db { get; } = "VishAiAlertEv_" + Guid.NewGuid().ToString("N")[..10];
    public string Cs => LocalDbAudit.Master + ";Initial Catalog=" + Db;
    public SqlConnection? Holder { get; private set; }     // keeps a transaction open on purpose
    public int HolderSession { get; private set; }

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 }; await cmd.ExecuteNonQueryAsync();
    }

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{Db}];");
        // a log that can never grow, then filled by a transaction that stays open: the textbook "log full because of an open transaction"
        await Exec(Cs, $"ALTER DATABASE [{Db}] MODIFY FILE (NAME = N'{Db}_log', FILEGROWTH = 0); CREATE TABLE dbo.Orders (Id int IDENTITY PRIMARY KEY, Email nvarchar(100), Pad char(900) NOT NULL DEFAULT 'x');");
        Holder = new SqlConnection(Cs + ";Application Name=OrderService"); await Holder.OpenAsync();
        await using (var spid = new SqlCommand("SELECT @@SPID", Holder)) HolderSession = Convert.ToInt32(await spid.ExecuteScalarAsync());
        await using var cmd = new SqlCommand("""
            BEGIN TRAN;
            UPDATE dbo.Orders SET Email = N'nobody@example.com' WHERE Id = 0;
            DECLARE @i int = 0;
            WHILE (SELECT used_log_space_in_percent FROM sys.dm_db_log_space_usage) < 82 AND @i < 50000 BEGIN INSERT dbo.Orders (Email) VALUES (N'secret@customer.com'); SET @i += 1; END
            """, Holder) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();      // the transaction is left open and the log is about 82% used (filled to a level, never to the point of an error that would end the transaction)
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        try { if (Holder is not null) { await using var rb = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK;", Holder); await rb.ExecuteNonQueryAsync(); await Holder.DisposeAsync(); } } catch { }
        try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{Db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; USE master; DROP DATABASE [{Db}];"); } catch { /* best effort */ }
    }
}

[Collection("LocalDb")]
public class AlertEvidenceLocalDbTests : IClassFixture<AlertEvidenceDbFixture>
{
    private readonly AlertEvidenceDbFixture _f;
    public AlertEvidenceLocalDbTests(AlertEvidenceDbFixture f) { _f = f; }

    private static async Task<ResultSetDto> Run(string key, string? ignore = null, int graceHours = 0)
    {
        var sql = MonitorQueries.Get(key, SqlPlatform.OnPrem, ignore ?? "") ?? throw new InvalidOperationException(key);
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        var args = new Dictionary<string, string?> { ["fullHours"] = "26", ["graceHours"] = graceHours.ToString() };
        return (await SqlRunner.RunAsync(c, sql, MonitorQueries.BuildParameters(args), 60, 200, default)).First();
    }

    [LocalDbFact]
    public async Task A_database_that_was_never_backed_up_is_named_and_leaves_the_list_once_it_is_backed_up()
    {
        var gaps = AlertContextReader.BackupGaps(await Run("fleetBackupGaps"));
        var mine = Assert.Single(gaps, g => g.Database == _f.Db);
        Assert.Null(mine.LastAny); Assert.Equal(DateTime.Now.Date, mine.Created.Date); Assert.True(mine.DataGb > 0);

        var c = AlertEvidenceRules.Backup(gaps, new AlertThresholds(), new AlertContext { Now = DateTime.Now })!;
        Assert.Contains(_f.Db, c.Title + string.Join("|", c.Evidence!.Rows.Select(r => r[0])));
        Assert.Contains(c.Evidence.Rows, r => r[0] == _f.Db && r[7].Contains("No backup on record"));

        // a new database inside its grace period is not reported yet
        Assert.DoesNotContain(AlertContextReader.BackupGaps(await Run("fleetBackupGaps", graceHours: 26)), g => g.Database == _f.Db);
        // an ignored database is not reported
        Assert.DoesNotContain(AlertContextReader.BackupGaps(await Run("fleetBackupGaps", ignore: "VishAiAlertEv_*")), g => g.Database == _f.Db);

        await using (var cn = new SqlConnection(LocalDbAudit.Master)) { await cn.OpenAsync(); await using var bk = new SqlCommand($"BACKUP DATABASE [{_f.Db}] TO DISK = N'NUL' WITH COPY_ONLY;", cn) { CommandTimeout = 120 }; await bk.ExecuteNonQueryAsync(); }
        Assert.DoesNotContain(AlertContextReader.BackupGaps(await Run("fleetBackupGaps")), g => g.Database == _f.Db);
    }

    [LocalDbFact]
    public async Task The_session_holding_a_transaction_is_found_with_who_where_and_what_it_ran_and_the_values_are_hidden()
    {
        var trans = AlertContextReader.OpenTrans(await Run("fleetTranDetail"));
        var mine = Assert.Single(trans, t => t.Session == _f.HolderSession);
        Assert.Equal("OrderService", mine.Program); Assert.Equal(_f.Db, mine.Database); Assert.True(mine.Locks > 0); Assert.True(mine.LogMb > 1);
        Assert.Contains("INSERT", mine.LastSql ?? "", StringComparison.OrdinalIgnoreCase);

        var c = AlertEvidenceRules.OpenTransaction(trans, new AlertThresholds { OpenTranWarnSec = 0 })!;
        Assert.Contains($"Session {_f.HolderSession}", c.Evidence!.Rows.Select(r => r[0]).Contains(_f.HolderSession.ToString()) ? $"Session {_f.HolderSession}" : "");
        var row = c.Evidence.Rows.Single(r => r[0] == _f.HolderSession.ToString());
        Assert.Equal("OrderService", row[3]); Assert.Equal(_f.Db, row[4]);
        Assert.DoesNotContain("secret@customer.com", string.Join(" ", row));
    }

    [LocalDbFact]
    public async Task A_log_that_cannot_grow_and_is_held_by_an_open_transaction_is_found_and_explained()
    {
        var logs = AlertContextReader.Logs(await Run("fleetLogs"));
        var mine = logs.FirstOrDefault(l => l.Database == _f.Db);
        if (mine is null) { await using var dc = new SqlConnection(_f.Cs); await dc.OpenAsync(); var raw = await SqlRunner.RunAsync(dc, "SELECT used_log_space_in_percent, total_log_size_in_bytes/1048576.0 AS mb, (SELECT growth FROM sys.database_files WHERE type=1) AS growth FROM sys.dm_db_log_space_usage; SELECT RTRIM(instance_name), counter_name, cntr_value FROM sys.dm_os_performance_counters WHERE counter_name LIKE N'Log File%' AND instance_name = DB_NAME()", null, 30, 20, default); Assert.Fail("no row for " + _f.Db + ". log space: " + string.Join("|", raw[0].Rows[0]) + " counters: " + string.Join(" ; ", raw[1].Rows.Select(r => string.Join("=", r))) + " all logs: " + string.Join(",", logs.Select(l => l.Database + ":" + l.UsedPct))); }
        Assert.True(mine!.UsedPct >= 50, $"used {mine.UsedPct}%"); Assert.Equal(0, mine.GrowRoomMb); Assert.Equal("ACTIVE_TRANSACTION", mine.ReuseWait);

        var t = new AlertThresholds(); t.Normalize();
        var alert = Assert.Single(AlertEvidenceRules.Logs(logs, t), x => x.Key == "log:" + _f.Db);
        Assert.Contains("cannot grow", alert.Evidence!.Rows[0][4]); Assert.Contains("DBCC OPENTRAN", string.Join("\n", alert.Evidence.Steps.Select(s => s.Sql)));
        // the system databases of this instance are not alerts just because they are 90% of a tiny log
        Assert.DoesNotContain(AlertEvidenceRules.Logs(logs, t), x => x.Key is "log:msdb" or "log:model" or "log:master");
    }
}
