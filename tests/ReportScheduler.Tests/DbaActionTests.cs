using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Actions;

namespace ReportScheduler.Tests;

public class DbaActionPlanTests
{
    private static ActionInput In(SqlPlatform p, string? db = "Sales", params (string, string?)[] kv) =>
        new() { Platform = p, ContextDatabase = db, Values = kv.ToDictionary(x => x.Item1, x => x.Item2) };

    private static ActionPlan Plan(string key, SqlPlatform p, params (string, string?)[] kv) => DbaActions.Find(key)!.Build(In(p, "Sales", kv));

    [Fact]
    public void The_catalog_loads_has_unique_keys_and_every_action_is_documented()
    {
        var keys = DbaActions.Catalog.Select(a => a.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(keys.Count >= 25);
        Assert.All(DbaActions.Catalog, a => { Assert.False(string.IsNullOrWhiteSpace(a.Label)); Assert.False(string.IsNullOrWhiteSpace(a.Description)); Assert.NotEmpty(a.Platforms); Assert.NotEmpty(a.Category); });
        Assert.Contains("max server memory (MB)", DbaActions.ServerConfigs.Keys);
    }

    [Theory]
    [InlineData("checkdb", "DBCC CHECKDB (N'Sales') WITH NO_INFOMSGS, PHYSICAL_ONLY;")]
    [InlineData("update_stats_all", "EXEC sys.sp_updatestats;")]
    [InlineData("flush_plan_cache", "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;")]
    public void Simple_actions_build_the_expected_statement(string key, string sql) => Assert.Equal(sql, Plan(key, SqlPlatform.OnPrem).Sql);

    [Fact]
    public void Index_actions_quote_every_identifier()
    {
        var rebuild = Plan("index_rebuild", SqlPlatform.OnPrem, ("schema", "dbo"), ("table", "Order Line"), ("index", "IX_a"), ("online", "true"), ("maxdop", "4"), ("sort_in_tempdb", "true"));
        Assert.Equal("ALTER INDEX [IX_a] ON [dbo].[Order Line] REBUILD WITH (ONLINE = ON, MAXDOP = 4, SORT_IN_TEMPDB = ON);", rebuild.Sql);
        Assert.Null(rebuild.Warnings);
        var all = Plan("index_rebuild", SqlPlatform.OnPrem, ("schema", "dbo"), ("table", "T"));
        Assert.Equal("ALTER INDEX ALL ON [dbo].[T] REBUILD;", all.Sql);
        Assert.NotNull(all.Warnings);                                                                  // offline rebuild warns
        Assert.Equal("ALTER INDEX [IX] ON [s].[t] REORGANIZE;", Plan("index_reorganize", SqlPlatform.OnPrem, ("schema", "s"), ("table", "t"), ("index", "IX")).Sql);
        Assert.Equal("UPDATE STATISTICS [dbo].[T] [st] WITH SAMPLE 25 PERCENT;", Plan("update_statistics", SqlPlatform.OnPrem, ("schema", "dbo"), ("table", "T"), ("stats", "st"), ("mode", "SAMPLE 25 PERCENT")).Sql);
        Assert.Equal("UPDATE STATISTICS [dbo].[T];", Plan("update_statistics", SqlPlatform.OnPrem, ("schema", "dbo"), ("table", "T"), ("mode", "DEFAULT")).Sql);
    }

    [Theory]
    [InlineData("x]; DROP DATABASE prod; --", "[x]]; DROP DATABASE prod; --]")]
    [InlineData("a]]b", "[a]]]]b]")]
    public void A_hostile_identifier_can_never_break_out_of_its_brackets(string name, string quoted)
    {
        Assert.Equal(quoted, Sql.Q(name));
        var sql = Plan("index_reorganize", SqlPlatform.OnPrem, ("schema", name), ("table", name), ("index", name)).Sql;
        Assert.Equal($"ALTER INDEX {quoted} ON {quoted}.{quoted} REORGANIZE;", sql);
    }

    [Fact]
    public void A_hostile_string_is_literal_escaped_and_a_hostile_database_name_is_bracketed()
    {
        Assert.Equal("N'it''s'", Sql.Lit("it's"));
        Assert.Equal("DBCC CHECKDB (N'x'') ; DROP TABLE t;--') WITH NO_INFOMSGS, PHYSICAL_ONLY;", DbaActions.Find("checkdb")!.Build(In(SqlPlatform.OnPrem, "x') ; DROP TABLE t;--")).Sql);
        Assert.Equal("EXEC msdb.dbo.sp_start_job @job_name = N'a''b';", Plan("job_start", SqlPlatform.OnPrem, ("job", "a'b")).Sql);
        Assert.Equal("ALTER LOGIN [bob]]; DROP LOGIN sa;--] DISABLE;", Plan("login_state", SqlPlatform.OnPrem, ("login", "bob]; DROP LOGIN sa;--"), ("state", "DISABLE")).Sql);
    }

    [Fact]
    public void Choices_are_whitelisted_so_free_text_never_reaches_the_sql()
    {
        Assert.Throws<ActionValidationException>(() => Plan("checkdb", SqlPlatform.OnPrem, ("mode", "FULL; DROP DATABASE x")));
        Assert.Throws<ActionValidationException>(() => Plan("set_recovery", SqlPlatform.OnPrem, ("model", "SIMPLE; SHUTDOWN")));
        Assert.Throws<ActionValidationException>(() => Plan("set_option", SqlPlatform.OnPrem, ("option", "AUTO_SHRINK; DROP"), ("value", "ON")));
        Assert.Throws<ActionValidationException>(() => Plan("set_option", SqlPlatform.OnPrem, ("option", "PAGE_VERIFY"), ("value", "ON")));            // valid word, wrong option
        Assert.Throws<ActionValidationException>(() => Plan("server_config", SqlPlatform.OnPrem, ("name", "xp_cmdshell"), ("value", "1")));          // not on the list
        Assert.Throws<ActionValidationException>(() => Plan("server_config", SqlPlatform.OnPrem, ("name", "max degree of parallelism"), ("value", "9999")));
        Assert.Throws<ActionValidationException>(() => Plan("scoped_config", SqlPlatform.AzureDb, ("option", "MAXDOP"), ("value", "abc")));
        Assert.Throws<ActionValidationException>(() => Plan("set_compat", SqlPlatform.AzureDb, ("level", "99")));
    }

    [Fact]
    public void Numbers_are_range_checked()
    {
        Assert.Throws<ActionValidationException>(() => Plan("index_rebuild", SqlPlatform.OnPrem, ("schema", "dbo"), ("table", "T"), ("maxdop", "0")));
        Assert.Throws<ActionValidationException>(() => Plan("index_rebuild", SqlPlatform.OnPrem, ("schema", "dbo"), ("table", "T"), ("maxdop", "1; DROP")));
        Assert.Throws<ActionValidationException>(() => Plan("shrink_file", SqlPlatform.OnPrem, ("file", "log"), ("target_mb", "-5")));
        Assert.Throws<ActionValidationException>(() => Plan("grow_file", SqlPlatform.OnPrem, ("file", "f"), ("size_mb", "0")));
        Assert.Throws<ActionValidationException>(() => Plan("index_maintenance", SqlPlatform.OnPrem, ("reorg_at", "40"), ("rebuild_at", "30")));      // reorganize must be below rebuild
        Assert.Throws<ActionValidationException>(() => Plan("index_maintenance", SqlPlatform.OnPrem, ("max_indexes", "100000")));
        Assert.Equal("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 4;", Plan("scoped_config", SqlPlatform.AzureDb, ("option", "MAXDOP"), ("value", "4")).Sql);
    }

    [Fact]
    public void Required_inputs_are_enforced_and_control_characters_refused()
    {
        Assert.Throws<ActionValidationException>(() => Plan("index_rebuild", SqlPlatform.OnPrem));                                                 // no table
        Assert.Throws<ActionValidationException>(() => DbaActions.Find("checkdb")!.Build(In(SqlPlatform.OnPrem, null)));                              // no database
        Assert.Throws<ActionValidationException>(() => Plan("job_start", SqlPlatform.OnPrem, ("job", "a\nb")));
        Assert.Throws<ActionValidationException>(() => Plan("job_start", SqlPlatform.OnPrem, ("job", new string('x', 200))));
    }

    [Fact]
    public void Backups_validate_the_target_enforce_managed_instance_rules_and_build_the_right_statement()
    {
        var full = Plan("backup", SqlPlatform.OnPrem, ("type", "Full"), ("target", @"D:\Backups\Sales.bak"), ("copy_only", "false"), ("compression", "true"), ("verify", "false"));
        Assert.Equal("IF CAST(SERVERPROPERTY('EngineEdition') AS int) = 4   -- Express: backup compression is not available\n" +
                     @"    BACKUP DATABASE [Sales] TO DISK = N'D:\Backups\Sales.bak' WITH CHECKSUM, STATS = 10;" + "\nELSE\n" +
                     @"    BACKUP DATABASE [Sales] TO DISK = N'D:\Backups\Sales.bak' WITH CHECKSUM, STATS = 10, COMPRESSION;", full.Sql);   // Express refuses COMPRESSION, so it gets the same backup uncompressed
        var log = Plan("backup", SqlPlatform.OnPrem, ("type", "Log"), ("target", @"\\fs\sql\Sales.trn"), ("copy_only", "false"), ("compression", "false"), ("verify", "true"));
        Assert.StartsWith(@"BACKUP LOG [Sales] TO DISK = N'\\fs\sql\Sales.trn' WITH CHECKSUM, STATS = 10;", log.Sql);
        Assert.Contains(@"RESTORE VERIFYONLY FROM DISK = N'\\fs\sql\Sales.trn' WITH CHECKSUM;", log.Sql);
        Assert.NotNull(log.Warnings);
        Assert.Contains("DIFFERENTIAL", Plan("backup", SqlPlatform.OnPrem, ("type", "Differential"), ("target", @"D:\d.bak"), ("copy_only", "false")).Sql);
        var url = Plan("backup", SqlPlatform.OnPrem, ("type", "Full"), ("target", "https://acct.blob.core.windows.net/bak/s.bak"));
        Assert.Contains("TO URL = N'https://acct.blob.core.windows.net/bak/s.bak'", url.Sql); Assert.Contains("COPY_ONLY", url.Sql);

        Assert.Throws<ActionValidationException>(() => Plan("backup", SqlPlatform.OnPrem, ("type", "Full"), ("target", "relative.bak")));
        Assert.Throws<ActionValidationException>(() => Plan("backup", SqlPlatform.OnPrem, ("type", "Full"), ("target", "http://insecure/x.bak")));
        Assert.Throws<ActionValidationException>(() => Plan("backup", SqlPlatform.ManagedInstance, ("type", "Full"), ("target", @"D:\x.bak")));         // MI: URL only
        Assert.Throws<ActionValidationException>(() => Plan("backup", SqlPlatform.ManagedInstance, ("type", "Full"), ("target", "https://a.blob.core.windows.net/c/x.bak"), ("copy_only", "false")));
        Assert.NotNull(Plan("backup", SqlPlatform.ManagedInstance, ("type", "Full"), ("target", "https://a.blob.core.windows.net/c/x.bak")));
    }

    [Fact]
    public void Server_configuration_reconfigures_and_warns_about_memory()
    {
        var p = Plan("server_config", SqlPlatform.OnPrem, ("name", "max server memory (MB)"), ("value", "24576"));
        Assert.Contains("EXEC sys.sp_configure N'max server memory (MB)', 24576; RECONFIGURE;", p.Sql);
        Assert.NotNull(p.Warnings);
        Assert.Equal("master", p.Database);
    }

    [Fact]
    public void Disruptive_actions_are_flagged_so_the_ui_asks_for_the_server_name()
    {
        var destructive = DbaActions.Catalog.Where(a => a.Destructive).Select(a => a.Key).ToHashSet();
        Assert.Superset(new HashSet<string> { "shrink_file", "set_recovery", "set_compat", "job_stop", "login_state" }, destructive);
        Assert.DoesNotContain("checkdb", destructive); Assert.DoesNotContain("update_statistics", destructive); Assert.DoesNotContain("job_start", destructive);
    }

    [Fact]
    public void Platform_support_matches_what_each_platform_can_do()
    {
        Assert.False(DbaActions.Find("backup")!.Supports(SqlPlatform.AzureDb));            // Azure SQL Database: use BACPAC exports
        Assert.False(DbaActions.Find("job_start")!.Supports(SqlPlatform.AzureDb));
        Assert.False(DbaActions.Find("server_config")!.Supports(SqlPlatform.ManagedInstance));
        Assert.False(DbaActions.Find("set_recovery")!.Supports(SqlPlatform.ManagedInstance));
        Assert.True(DbaActions.Find("checkdb")!.Supports(SqlPlatform.AzureDb));
        Assert.True(DbaActions.Find("index_maintenance")!.Supports(SqlPlatform.AzureDb));
        Assert.True(DbaActions.Find("query_store")!.Supports(SqlPlatform.AzureDb));
        Assert.True(DbaActions.Find("job_start")!.Supports(SqlPlatform.ManagedInstance));
    }

    [Fact]
    public void Index_maintenance_embeds_only_validated_numbers_and_loops_over_the_worst_indexes()
    {
        var p = Plan("index_maintenance", SqlPlatform.OnPrem, ("min_pages", "2000"), ("rebuild_at", "40"), ("reorg_at", "10"), ("max_indexes", "7"), ("online", "true"));
        Assert.Contains("TOP (7)", p.Sql); Assert.Contains("page_count >= 2000", p.Sql); Assert.Contains(">= 40 THEN N' REBUILD'", p.Sql); Assert.Contains("avg_fragmentation_in_percent >= 10", p.Sql);
        Assert.Contains("ONLINE = ON", p.Sql); Assert.Contains("BEGIN TRY", p.Sql); Assert.Contains("QUOTENAME", p.Sql);
        Assert.Null(ConsoleGuard.FindForbidden(p.Sql));
    }

    [Fact]
    public void No_action_can_ever_build_a_statement_the_console_would_never_allow()
    {
        var samples = new Dictionary<string, (string, string?)[]>
        {
            ["checkdb"] = new[] { ("mode", "FULL") }, ["index_rebuild"] = new[] { ("table", "T"), ("schema", "dbo") }, ["index_reorganize"] = new[] { ("table", "T"), ("schema", "dbo") }, ["update_statistics"] = new[] { ("table", "T"), ("schema", "dbo") },
            ["recompile"] = new[] { ("table", "T"), ("schema", "dbo") }, ["index_create"] = new[] { ("table", "T"), ("schema", "dbo"), ("columns", "A, B"), ("include", "C") }, ["backup"] = new[] { ("target", @"D:\a.bak") }, ["restore_verify"] = new[] { ("target", @"D:\a.bak") }, ["shrink_file"] = new[] { ("file", "f"), ("target_mb", "10") },
            ["grow_file"] = new[] { ("file", "f"), ("size_mb", "10") }, ["autogrowth"] = new[] { ("file", "f") }, ["set_recovery"] = new[] { ("model", "FULL") }, ["set_compat"] = new[] { ("level", "150") }, ["set_option"] = new[] { ("option", "AUTO_SHRINK"), ("value", "OFF") },
            ["query_store"] = new[] { ("mode", "OFF") }, ["qs_force_plan"] = new[] { ("query_id", "1"), ("plan_id", "2") }, ["scoped_config"] = new[] { ("option", "MAXDOP"), ("value", "2") }, ["server_config"] = new[] { ("name", "max degree of parallelism"), ("value", "4") },
            ["job_start"] = new[] { ("job", "j") }, ["job_create"] = new[] { ("job", "j"), ("command", "SELECT 1;") }, ["job_delete"] = new[] { ("job", "j") }, ["job_stop"] = new[] { ("job", "j") }, ["job_enable"] = new[] { ("job", "j") }, ["job_disable"] = new[] { ("job", "j") }, ["login_state"] = new[] { ("login", "l") }, ["fix_orphan"] = new[] { ("user", "u") },
            ["az_firewall_add"] = new[] { ("name", "office"), ("start_ip", "10.1.2.3") }, ["az_firewall_remove"] = new[] { ("name", "office") }, ["az_scale"] = new[] { ("value", "S3") }, ["az_max_size"] = new[] { ("size_gb", "50") },
            ["az_copy_db"] = new[] { ("new_name", "Sales_copy") }, ["az_entra_user"] = new[] { ("name", "dba@contoso.com") }, ["az_role_member"] = new[] { ("user", "u") },
            ["sec_login_create"] = new[] { ("login", "l"), ("password", "Pw-123456789") }, ["sec_login_password"] = new[] { ("login", "l"), ("password", "Pw-123456789") }, ["sec_login_drop"] = new[] { ("login", "l") },
            ["sec_server_role"] = new[] { ("login", "l") }, ["sec_user_create"] = new[] { ("user", "u") }, ["sec_user_drop"] = new[] { ("user", "u") }, ["sec_role_member"] = new[] { ("user", "u") },
            ["sec_role_create"] = new[] { ("role", "r") }, ["sec_role_drop"] = new[] { ("role", "r") }, ["sec_permission"] = new[] { ("principal", "r") }, ["sec_onboard"] = new[] { ("login", "l"), ("databases", "Sales") },
        };
        foreach (var a in DbaActions.Catalog)
        {
            var platform = a.Platforms[0];
            var plan = a.Build(In(platform, "Sales", samples.GetValueOrDefault(a.Key) ?? Array.Empty<(string, string?)>()));
            Assert.Null(ConsoleGuard.FindForbidden(plan.Sql));
            Assert.DoesNotContain("xp_cmdshell", plan.Sql, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("SHUTDOWN", plan.Sql);
            Assert.False(string.IsNullOrWhiteSpace(plan.Summary)); Assert.InRange(plan.TimeoutSeconds, 30, 12 * 3600);
        }
    }

    [Fact]
    public void Health_findings_are_parsed_into_findings_with_fix_parameters()
    {
        var f = HealthCheckService.ToFinding(new object?[] { 3, "Backups", "No full backup of Sales", "detail", "backup", "Sales", "type", "Full", null, null });
        Assert.Equal(3, f.Severity); Assert.Equal("backup", f.FixKey); Assert.Equal("Sales", f.FixParams["database"]); Assert.Equal("Full", f.FixParams["type"]);
        var none = HealthCheckService.ToFinding(new object?[] { 1, "Security", "x", null, null, "db", "k", "v", null, null });
        Assert.Empty(none.FixParams);                                                                  // no fix = no parameters
    }
}
