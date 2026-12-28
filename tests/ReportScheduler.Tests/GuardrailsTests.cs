using System.Security.Claims;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReportScheduler.Data;
using ReportScheduler.Services.Guardrails;
using ReportScheduler.Services.Monitoring.Actions;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Guardrails: the SQL risk classifier, the write gate's decision, abuse limits, AI scrubbing and the audit chain (pure parts).</summary>
public class GuardrailsTests
{
    // ---------------------------------------------------------------- SqlRisk

    [Theory]
    [InlineData("EXEC xp_cmdshell 'dir'", "xp_cmdshell")]
    [InlineData("EXEC master..[xp_cmdshell] 'whoami'", "xp_cmdshell")]
    [InlineData("EXEC('xp_cmd' + 'shell ''dir''')", "xp_cmdshell")]
    [InlineData("DECLARE @s nvarchar(100) = N'EXEC xp_cmdshell ''dir'''; EXEC sp_executesql @s;", "xp_cmdshell")]
    [InlineData("DROP DATABASE Sales", "drop_database")]
    [InlineData("EXEC(N'DROP DATABASE Sales')", "drop_database")]
    [InlineData("EXEC sp_executesql N'DROP   DATABASE [Sales]'", "drop_database")]
    [InlineData("EXEC('DROP DATA' + 'BASE Sales')", "drop_database")]
    [InlineData("SHUTDOWN WITH NOWAIT", "shutdown")]
    [InlineData("EXEC('SHUTDOWN')", "shutdown")]
    [InlineData("DECLARE @o int; EXEC sp_OACreate 'WScript.Shell', @o OUT", "ole_automation")]
    [InlineData("EXEC sp_configure 'Ole Automation Procedures', 1", "ole_automation")]
    [InlineData("EXEC xp_regwrite 'HKEY_LOCAL_MACHINE', 'x', 'y', 'REG_SZ', 'z'", "registry")]
    [InlineData(":setvar X 1\nEXEC xp_cmdshell 'dir'", "xp_cmdshell")]
    public void Forbidden_commands_are_found_wherever_they_hide(string sql, string code)
    {
        var r = SqlRisk.Assess(sql);
        Assert.True(r.Forbidden, sql);
        Assert.Contains(r.Hits, h => h.Code == code && h.Kind == SqlRiskKind.Forbidden);
    }

    [Theory]
    [InlineData("DELETE FROM dbo.Orders", "delete_all")]
    [InlineData("UPDATE dbo.Orders SET Total = 0", "update_all")]
    [InlineData("TRUNCATE TABLE dbo.Orders", "truncate")]
    [InlineData("DROP TABLE dbo.Orders", "drop_table")]
    [InlineData("ALTER TABLE dbo.Orders DROP COLUMN Note", "drop_column")]
    [InlineData("ALTER DATABASE Sales SET SINGLE_USER WITH ROLLBACK IMMEDIATE", "db_state")]
    [InlineData("RESTORE DATABASE Sales FROM DISK = 'x.bak' WITH REPLACE", "restore")]
    [InlineData("DBCC CHECKDB (Sales, REPAIR_ALLOW_DATA_LOSS)", "repair_loss")]
    [InlineData("MERGE dbo.T AS t USING dbo.S AS s ON t.Id = s.Id WHEN NOT MATCHED BY SOURCE THEN DELETE;", "merge_delete")]
    [InlineData("EXEC('DELETE FROM dbo.Orders')", "delete_all")]
    [InlineData("EXEC('TRUNC' + 'ATE TABLE dbo.Orders')", "truncate")]
    public void Destructive_statements_need_a_confirmation(string sql, string code)
    {
        var r = SqlRisk.Assess(sql);
        Assert.False(r.Forbidden, sql);
        Assert.True(r.Destructive, sql);
        Assert.Contains(r.Hits, h => h.Code == code);
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Orders WHERE Id = 5")]
    [InlineData("UPDATE dbo.Orders SET Total = 0 WHERE Id = 5")]
    [InlineData("DELETE FROM dbo.Orders WHERE CreatedUtc < '2020-01-01'")]
    [InlineData("INSERT INTO dbo.Log (Text) VALUES (N'Database dropped from the list')")]
    [InlineData("CREATE INDEX IX_Orders_Customer ON dbo.Orders (CustomerId)")]
    [InlineData("-- never use xp_cmd shell here\nSELECT 1")]
    [InlineData("SELECT IsDropDatabaseAllowed FROM dbo.Settings")]
    [InlineData("")]
    public void Ordinary_statements_are_not_flagged(string sql)
    {
        var r = SqlRisk.Assess(sql);
        Assert.Empty(r.Hits);
    }

    [Fact]
    public void A_script_the_parser_cannot_read_falls_back_to_patterns()
    {
        var r = SqlRisk.Assess(":r other.sql\nUPDATE dbo.T SET A = 1 WHERE Id = 2");
        Assert.False(r.Parsed);
        Assert.True(r.Destructive);   // changes in an unreadable script are treated as destructive
    }

    [Fact]
    public void Hits_carry_the_line()
    {
        var r = SqlRisk.Assess("SELECT 1;\nGO\nDROP TABLE dbo.X;");
        Assert.Equal(3, Assert.Single(r.Hits, h => h.Code == "drop_table").Line);
    }

    // ---------------------------------------------------------------- WriteGate.Decide

    private static GuardTarget Target(bool allow = true, bool prod = false, bool granted = true, bool exists = true) =>
        new("m:5", "SQL-PROD-01", exists, allow, prod, false, granted, null);
    private static WriteRequest Req(string sql = "UPDATE dbo.T SET A = 1 WHERE Id = 1", string? db = "Sales", string? confirm = null, bool confirmed = false, string reference = "m:5") =>
        new("Console", reference, db, sql, null, "alice", confirm, confirmed);
    private static GateDecision Decide(WriteRequest r, GuardTarget t, bool locked = false, bool appDb = false) =>
        WriteGate.Decide(r, t, SqlRisk.Assess(r.Sql), locked, "maintenance", appDb);

    [Fact]
    public void A_backup_needs_neither_allow_changes_nor_an_unlocked_app_but_stays_checked()
    {
        var backup = Req("BACKUP DATABASE [Sales] TO DISK = N'D:\\Backups\\Sales.bak' WITH COPY_ONLY, CHECKSUM;") with { NoDataChange = true };
        Assert.True(Decide(backup, Target(allow: false, prod: true)).Allowed);                       // changes off, production, no confirmation needed
        Assert.True(Decide(backup, Target(allow: false), locked: true).Allowed);                     // the global lock is about changes
        Assert.True(Decide(backup with { Ref = "m:0" }, Target(allow: false), appDb: true).Allowed); // backing up VishAi's own database is fine
        Assert.Equal("not_granted", Decide(backup, Target(allow: false, granted: false)).Code);
        Assert.Equal("unknown_target", Decide(backup, Target(exists: false)).Code);
        Assert.Equal("forbidden", Decide(Req("BACKUP DATABASE [Sales] TO DISK = N'x.bak'; EXEC xp_cmdshell 'dir';") with { NoDataChange = true }, Target(allow: false)).Code);
        Assert.Equal("not_read_only", Decide(Req("TRUNCATE TABLE dbo.T;") with { NoDataChange = true }, Target(allow: false)).Code);   // the flag cannot smuggle a change through
        Assert.Equal("not_allowed", Decide(Req("BACKUP DATABASE [Sales] TO DISK = N'x.bak';"), Target(allow: false)).Code);           // without the flag nothing changes
        var verified = Req("BACKUP DATABASE [Sales] TO DISK = N'x.bak' WITH CHECKSUM;\nRESTORE VERIFYONLY FROM DISK = N'x.bak' WITH CHECKSUM;") with { NoDataChange = true };
        Assert.True(Decide(verified, Target(allow: false)).Allowed);                                   // verifying the file reads it, it restores nothing
        Assert.False(SqlRisk.Assess("RESTORE HEADERONLY FROM DISK = N'x.bak';").Destructive);
        Assert.True(SqlRisk.Assess("RESTORE DATABASE [Sales] FROM DISK = N'x.bak' WITH REPLACE;").Destructive);
        Assert.True(SqlRisk.Assess("RESTORE LOG [Sales] FROM DISK = N'x.trn';").Destructive);
    }

    [Fact]
    public void Only_backup_and_backup_verification_count_as_changing_no_data()
    {
        Assert.False(DbaActions.Find("backup")!.ChangesData);
        Assert.False(DbaActions.Find("restore_verify")!.ChangesData);
        Assert.All(DbaActions.Catalog.Where(a => a.Key is not ("backup" or "restore_verify")), a => Assert.True(a.ChangesData, a.Key));
    }

    [Fact]
    public void Gate_allows_an_ordinary_change_on_an_allowed_non_production_server()
    {
        var d = Decide(Req(), Target());
        Assert.True(d.Allowed); Assert.Equal("ok", d.Code);
    }

    [Fact]
    public void Gate_refuses_in_order_lock_then_app_db_then_grant_then_allow_then_forbidden()
    {
        Assert.Equal("locked", Decide(Req(), Target(), locked: true).Code);
        Assert.Contains("maintenance", Decide(Req(), Target(), locked: true).Message);
        Assert.Equal("unknown_target", Decide(Req(), Target(exists: false)).Code);
        Assert.Equal("app_db", Decide(Req(), Target(), appDb: true).Code);
        Assert.Equal("app_db", Decide(Req(reference: "m:0"), Target()).Code);
        Assert.Equal("not_granted", Decide(Req(), Target(granted: false)).Code);
        Assert.Equal("not_allowed", Decide(Req(), Target(allow: false)).Code);
        Assert.Equal("forbidden", Decide(Req("EXEC('xp_' + 'cmdshell ''dir''')"), Target()).Code);
        // a forbidden command is refused even with every confirmation
        Assert.Equal("forbidden", Decide(Req("DROP DATABASE Sales", confirm: "Sales", confirmed: true), Target()).Code);
    }

    [Fact]
    public void Production_and_destructive_changes_need_the_database_typed()
    {
        var d = Decide(Req(), Target(prod: true));
        Assert.False(d.Allowed); Assert.Equal("confirm", d.Code); Assert.True(d.NeedsConfirm); Assert.Equal("Sales", d.ConfirmTarget);
        Assert.True(Decide(Req(confirm: " sales "), Target(prod: true)).Allowed);
        Assert.False(Decide(Req(confirm: "Sale"), Target(prod: true)).Allowed);

        var del = Decide(Req("DELETE FROM dbo.Orders"), Target());
        Assert.Equal("confirm", del.Code); Assert.Contains("DELETE without WHERE", del.Message);
        Assert.True(Decide(Req("DELETE FROM dbo.Orders", confirm: "Sales"), Target()).Allowed);
        // modules with their own typed confirmation pass Confirmed
        Assert.True(Decide(Req("TRUNCATE TABLE dbo.T", confirmed: true), Target(prod: true)).Allowed);
        // no database: the server name is typed
        Assert.Equal("SQL-PROD-01", Decide(Req(db: null), Target(prod: true)).ConfirmTarget);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("Production", true)]
    [InlineData("prod-eu", true)]
    [InlineData("Live", true)]
    [InlineData("Customer A", true)]
    [InlineData("Dev", false)]
    [InlineData("QA", false)]
    [InlineData("UAT", false)]
    [InlineData("Staging", false)]
    [InlineData("Test 2", false)]
    [InlineData("non-production", false)]
    public void Vault_entries_are_production_unless_clearly_labelled_otherwise(string? env, bool production) =>
        Assert.Equal(production, WriteGate.VaultLooksProduction(env));

    [Fact]
    public void Same_database_recognises_aliases_of_one_server()
    {
        static SqlConnectionStringBuilder B(string ds, string db) => new() { DataSource = ds, InitialCatalog = db };
        Assert.True(WriteGate.SameDatabase(B("tcp:ACL-417,1433", "VishAiDB"), B("acl-417", "vishaidb")));
        Assert.True(WriteGate.SameDatabase(B("(local)", "VishAiDB"), B(Environment.MachineName, "VishAiDB")));
        Assert.True(WriteGate.SameDatabase(B(".\\SQLEXPRESS", "A"), B("localhost\\sqlexpress", "a")));
        Assert.False(WriteGate.SameDatabase(B("ACL-417", "VishAiDB"), B("ACL-417", "Other")));
        Assert.False(WriteGate.SameDatabase(B("ACL-417", "VishAiDB"), B("ACL-418", "VishAiDB")));
        Assert.False(WriteGate.SameDatabase(B("ACL-417", ""), B("ACL-417", "")));
    }

    [Fact]
    public void Decision_json_names_the_guard_and_what_to_type()
    {
        var d = Decide(Req(), Target(prod: true));
        var json = System.Text.Json.JsonSerializer.Serialize(d.ToJson());
        Assert.Contains("\"guard\":\"confirm\"", json); Assert.Contains("\"confirmTarget\":\"Sales\"", json); Assert.Contains("\"needsConfirm\":true", json);
    }

    // ---------------------------------------------------------------- abuse limits

    [Theory]
    [InlineData("POST", "/Login", "signin")]
    [InlineData("POST", "/Account/Forgot", "signin")]
    [InlineData("GET", "/Login", null)]
    [InlineData("POST", "/api/vishai/chat", "ai")]
    [InlineData("POST", "/api/insights/assistant", "ai")]
    [InlineData("POST", "/api/monitor/tuning/analyze", "ai")]
    [InlineData("POST", "/api/monitor/console", "console")]
    [InlineData("POST", "/api/toolkit/run-many", "console")]
    [InlineData("GET", "/api/monitor/traffic", "heavy")]
    [InlineData("POST", "/api/monitor/changes/investigate", "heavy")]
    [InlineData("POST", "/api/monitor/settings/alerts/test-email", "mail")]
    [InlineData("GET", "/api/monitor/fleet", "api")]
    [InlineData("GET", "/Dashboard", null)]
    [InlineData("GET", "/js/site.js", null)]
    public void Each_request_gets_its_limit(string method, string path, string? rule) =>
        Assert.Equal(rule, AbuseLimits.RuleFor(method, path)?.Name);

    [Theory]
    [InlineData("POST", "/api/monitor/console", false, true)]
    [InlineData("DELETE", "/api/prefs/x", false, true)]
    [InlineData("POST", "/api/monitor/console", true, false)]
    [InlineData("GET", "/api/monitor/fleet", false, false)]
    [InlineData("POST", "/Login", false, false)]          // Razor pages use antiforgery tokens
    [InlineData("POST", "/_local/unlock-login", false, false)]
    public void Changing_api_calls_need_the_request_header(string method, string path, bool has, bool refused) =>
        Assert.Equal(refused, AbuseLimits.MissingRequestHeader(method, path, has));

    // ---------------------------------------------------------------- AI scrubbing

    [Fact]
    public void Ai_text_loses_secrets_and_sql_loses_literals()
    {
        var q = AiScrub.Secrets("why does Server=x;User Id=sa;Password=Sup3rS3cret!; fail?");
        Assert.DoesNotContain("Sup3rS3cret", q);
        var sql = AiScrub.Sql("SELECT * FROM dbo.Customers WHERE Email = 'jane@example.com' AND Id = 4711");
        Assert.DoesNotContain("jane@example.com", sql); Assert.DoesNotContain("4711", sql); Assert.Contains("dbo.Customers", sql);
        var err = AiScrub.Sql("Conversion failed when converting the varchar value 'ACME-0042' to data type int.", 300);
        Assert.DoesNotContain("ACME-0042", err);
        Assert.Equal("", AiScrub.Sql(null));
    }

    // ---------------------------------------------------------------- audit chain (pure)

    [Fact]
    public void Chain_hash_depends_on_every_value_and_on_the_previous_row()
    {
        var key = new byte[32]; key[0] = 7;
        object?[] row = { 1L, new DateTime(2026, 12, 23, 10, 0, 0), "alice", 5, "SQL01", "Sales", "GuardAllowed", "UPDATE x", true, 0, "ok" };
        var h1 = AuditChain.Seal(key, null, row);
        Assert.Equal(h1, AuditChain.Seal(key, null, (object?[])row.Clone()));
        var changed = (object?[])row.Clone(); changed[2] = "mallory";
        Assert.NotEqual(h1, AuditChain.Seal(key, null, changed));
        Assert.NotEqual(h1, AuditChain.Seal(key, new byte[32], row));
        var other = (byte[])key.Clone(); other[0] = 8;
        Assert.NotEqual(h1, AuditChain.Seal(other, null, row));
        // null and empty text, and split values, are different rows
        Assert.NotEqual(AuditChain.Canonical(new object?[] { null }), AuditChain.Canonical(new object?[] { "" }));
        Assert.NotEqual(AuditChain.Canonical(new object?[] { "ab", "c" }), AuditChain.Canonical(new object?[] { "a", "bc" }));
    }

    [Fact]
    public void Protect_trigger_covers_every_sealed_column()
    {
        foreach (var t in AuditChain.Tables)
        {
            var sql = AuditChain.TriggerSql(t);
            foreach (var c in t.Columns.Skip(1)) Assert.Contains($"UPDATE([{c}])", sql);
            Assert.Contains("THROW 51001", sql); Assert.Contains("THROW 51002", sql);
        }
    }
}

/// <summary>The audit trail on a real database: the triggers refuse changes, sealing chains the rows, and tampering is found.</summary>
[Collection("LocalDb")]
public class GuardrailsLocalDbTests : IAsyncLifetime
{
    private readonly string _db = "VishAiGuardTest_" + Guid.NewGuid().ToString("N")[..8];
    private string Cs => LocalDbAudit.Master + ";Initial Catalog=" + _db;
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    public async Task InitializeAsync()
    {
        await using (var c = new SqlConnection(LocalDbAudit.Master)) { await c.OpenAsync(); await using var cmd = new SqlCommand($"CREATE DATABASE [{_db}]", c); await cmd.ExecuteNonQueryAsync(); }
        await DbBootstrapper.EnsureSchemaAsync(Cs, NullLogger.Instance);
    }

    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        await using var cmd = new SqlCommand($"ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}];", c);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<SqlConnection> OpenAsync() { var c = new SqlConnection(Cs); await c.OpenAsync(); return c; }
    private static async Task<int> ExecAsync(SqlConnection c, string sql) { await using var cmd = new SqlCommand(sql, c); return await cmd.ExecuteNonQueryAsync(); }

    private async Task AddRowsAsync(SqlConnection c, int n)
    {
        for (var i = 0; i < n; i++)
            await ExecAsync(c, $"INSERT INTO rpt.MonitorAudit (WhenUtc, UserName, Action, Statement, Success, DurationMs, Detail) VALUES (DATEADD(MINUTE, -5, SYSUTCDATETIME()), N'u{i}', N'Console', N'SELECT {i}', 1, {i}, N'd{i}');");
    }

    [Fact]
    public async Task Sealing_stops_at_a_row_that_is_still_too_new()
    {
        await using var c = await OpenAsync();
        await ExecAsync(c, "INSERT INTO rpt.MonitorAudit (WhenUtc, Action, Success, DurationMs) VALUES (SYSUTCDATETIME(), N'Console', 1, 0);");
        await AddRowsAsync(c, 2);   // older timestamps but higher ids
        var sealedNow = await AuditChain.SealAsync(c, Key, default);
        Assert.Equal(0, sealedNow);   // the oldest rows (by id) are the migration's and this one: both too new
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM rpt.MonitorAudit WHERE RowHash IS NOT NULL AND Id > (SELECT MIN(Id) FROM rpt.MonitorAudit WHERE RowHash IS NULL)", c);
        Assert.Equal(0, Convert.ToInt32(await cmd.ExecuteScalarAsync()));   // nothing after a young row was sealed
        Assert.All(await AuditChain.VerifyAsync(c, Key, default), r => Assert.True(r.Ok, r.Verdict));
    }

    [Fact]
    public async Task The_app_still_writes_every_audit_table_through_EF_despite_the_triggers()
    {
        // EF uses OUTPUT for inserts unless it knows about the trigger (HasTrigger); without it every audit write failed.
        await using var sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs)).BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await new ReportScheduler.Services.Monitoring.MonitorAuditor(db, NullLogger<ReportScheduler.Services.Monitoring.MonitorAuditor>.Instance)
            .WriteRequiredAsync("alice", null, "Sales", "GuardAllowed", "UPDATE x", true, 0, "test");
        db.AzsAudit.Add(new AzsAuditEntry { UserName = "alice", Operation = "Delete", Success = true });
        db.ProfilerFixEvents.Add(new ProfilerFixEvent { FixId = 1, Utc = DateTime.UtcNow, UserName = "alice", Action = "created" });
        await db.SaveChangesAsync();
        Assert.True(await db.MonitorAudit.AnyAsync(a => a.Action == "GuardAllowed" && a.UserName == "alice"));
        Assert.True(await db.AzsAudit.AnyAsync(a => a.UserName == "alice"));
        Assert.True(await db.ProfilerFixEvents.AnyAsync(a => a.UserName == "alice"));
    }

    [Fact]
    public async Task Migration_locks_every_server_and_installs_the_settings_row()
    {
        await using var c = await OpenAsync();
        await using var cmd = new SqlCommand("SELECT ChangesLocked FROM rpt.GuardSettings WHERE Id = 1; SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action = N'GuardInstalled';", c);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync()); Assert.False(r.GetBoolean(0));
        Assert.True(await r.NextResultAsync()); Assert.True(await r.ReadAsync()); Assert.Equal(1, r.GetInt32(0));
    }

    [Fact]
    public async Task Audit_rows_cannot_be_changed_deleted_or_truncated()
    {
        await using var c = await OpenAsync();
        await AddRowsAsync(c, 2);
        var upd = await Assert.ThrowsAsync<SqlException>(() => ExecAsync(c, "UPDATE rpt.MonitorAudit SET UserName = N'mallory'"));
        Assert.Contains("cannot be changed", upd.Message);
        var del = await Assert.ThrowsAsync<SqlException>(() => ExecAsync(c, "DELETE FROM rpt.MonitorAudit"));
        Assert.Contains("cannot be deleted", del.Message);
        await Assert.ThrowsAsync<SqlException>(() => ExecAsync(c, "TRUNCATE TABLE rpt.MonitorAudit"));
        await ExecAsync(c, "INSERT INTO rpt.AzsAudit (WhenUtc, Operation, Success) VALUES (SYSUTCDATETIME(), N'Delete', 1);");
        await Assert.ThrowsAsync<SqlException>(() => ExecAsync(c, "DELETE FROM rpt.AzsAudit"));
    }

    [Fact]
    public async Task Sealing_chains_rows_and_verification_finds_tampering()
    {
        await using var c = await OpenAsync();
        await AddRowsAsync(c, 5);
        Assert.True(await AuditChain.SealAsync(c, Key, default, minAgeSeconds: -3600) >= 5);   // test: every row counts as old enough
        var ok = await AuditChain.VerifyAsync(c, Key, default);
        Assert.All(ok, r => Assert.True(r.Ok, r.Verdict));
        Assert.Equal("Intact.", ok.Single(r => r.Table == "rpt.MonitorAudit").Verdict);

        // a sealed row cannot be sealed again through the trigger
        await Assert.ThrowsAsync<SqlException>(() => ExecAsync(c, "UPDATE rpt.MonitorAudit SET RowHash = 0x00 WHERE UserName = N'u1'"));

        // someone with ALTER rights switches the trigger off and edits a row: the chain breaks there
        await ExecAsync(c, "DISABLE TRIGGER rpt.TR_MonitorAudit_Protect ON rpt.MonitorAudit; UPDATE rpt.MonitorAudit SET Detail = N'edited' WHERE UserName = N'u2';");
        var broken = (await AuditChain.VerifyAsync(c, Key, default)).Single(r => r.Table == "rpt.MonitorAudit");
        Assert.False(broken.Ok); Assert.NotNull(broken.FirstBrokenId); Assert.Contains("breaks at row", broken.Verdict);

        // restore the text, then remove the newest rows: the stored head no longer matches
        await ExecAsync(c, "UPDATE rpt.MonitorAudit SET Detail = N'd2' WHERE UserName = N'u2'; DELETE FROM rpt.MonitorAudit WHERE UserName = N'u4';");
        var cut = (await AuditChain.VerifyAsync(c, Key, default)).Single(r => r.Table == "rpt.MonitorAudit");
        Assert.False(cut.Ok); Assert.Contains("missing at the end", cut.Verdict);

        // a different key never verifies
        var wrong = (await AuditChain.VerifyAsync(c, new byte[32], default)).Single(r => r.Table == "rpt.MonitorAudit");
        Assert.False(wrong.Ok);
    }
}

public sealed class ConfirmTextTests
{
    [Theory]
    [InlineData("9x-MVSport | Clarkwire CWAC |Munro | Dexko", "9x-MVSport | Clarkwire CWAC |Munro | Dexko")]
    [InlineData("9x-mvsport|clarkwire cwac|munro|dexko", "9x-MVSport | Clarkwire CWAC |Munro | Dexko")]
    [InlineData("  9x-MVSport  |  Clarkwire CWAC | Munro | Dexko ", "9x-MVSport | Clarkwire CWAC |Munro | Dexko")]
    [InlineData("ACL-417", "acl-417")]
    public void Matches_ignoring_spaces_and_case(string typed, string name) => Assert.True(ConfirmText.Matches(typed, name));

    [Theory]
    [InlineData("9x-MVSport Clarkwire CWAC Munro Dexko", "9x-MVSport | Clarkwire CWAC |Munro | Dexko")]
    [InlineData("9x-MVSport", "9x-MVSport | Clarkwire CWAC |Munro | Dexko")]
    [InlineData("", "")]
    [InlineData(null, "ACL-417")]
    public void Refuses_anything_else(string? typed, string name) => Assert.False(ConfirmText.Matches(typed, name));
}
