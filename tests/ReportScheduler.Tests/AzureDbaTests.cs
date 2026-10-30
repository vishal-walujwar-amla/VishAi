using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Actions;
using ReportScheduler.Services.Monitoring.Alerts;

namespace ReportScheduler.Tests;

// ======================================================================= Azure SQL DBA actions

public class AzureDbaActionTests
{
    private static ActionPlan Plan(string key, params (string K, string V)[] values) =>
        DbaActions.Find(key)!.Build(new ActionInput { Platform = SqlPlatform.AzureDb, ContextDatabase = "Sales", Values = values.ToDictionary(v => v.K, v => (string?)v.V) });

    private static string Refusal(string key, params (string K, string V)[] values)
    {
        var ex = Assert.Throws<ActionValidationException>(() => Plan(key, values));
        return ex.Message;
    }

    private static readonly string[] AzureKeys = { "az_firewall_add", "az_firewall_remove", "az_auto_tuning", "az_scale", "az_max_size", "az_copy_db", "az_entra_user", "az_role_member" };

    [Fact]
    public void The_azure_actions_exist_only_for_azure_sql_database_under_their_own_category()
    {
        foreach (var k in AzureKeys)
        {
            var d = DbaActions.Find(k)!;
            Assert.Equal("Azure SQL", d.Category);
            Assert.True(d.Supports(SqlPlatform.AzureDb)); Assert.False(d.Supports(SqlPlatform.OnPrem)); Assert.False(d.Supports(SqlPlatform.ManagedInstance));
        }
        Assert.Equal(DbaActions.Catalog.Count, DbaActions.Catalog.Select(a => a.Key).Distinct().Count());
    }

    [Fact]
    public void Server_wide_changes_are_disruptive_and_need_the_server_name_typed()
    {
        foreach (var k in new[] { "az_firewall_add", "az_firewall_remove", "az_scale" }) Assert.True(DbaActions.Find(k)!.Destructive, k);
        foreach (var k in new[] { "az_auto_tuning", "az_max_size", "az_copy_db", "az_entra_user", "az_role_member" }) Assert.False(DbaActions.Find(k)!.Destructive, k);
    }

    [Fact]
    public void Server_level_actions_run_in_master_and_database_level_ones_in_the_chosen_database()
    {
        Assert.Equal("master", Plan("az_firewall_add", ("name", "x"), ("start_ip", "1.2.3.4")).Database);
        Assert.Equal("master", Plan("az_firewall_remove", ("name", "x")).Database);
        Assert.Equal("master", Plan("az_scale", ("database", "Sales"), ("value", "S3")).Database);
        Assert.Equal("master", Plan("az_max_size", ("database", "Sales"), ("size_gb", "100")).Database);
        Assert.Equal("master", Plan("az_copy_db", ("database", "Sales"), ("new_name", "SalesCopy")).Database);
        Assert.Equal("Sales", Plan("az_auto_tuning", ("database", "Sales")).Database);
        Assert.Equal("Sales", Plan("az_entra_user", ("name", "a@b.com")).Database);          // falls back to the database the user is looking at
        Assert.Equal("Sales", Plan("az_role_member", ("user", "u")).Database);
    }

    [Fact]
    public void Firewall_rules_use_the_documented_procedures_and_normalise_the_addresses()
    {
        Assert.Equal("EXEC sys.sp_set_firewall_rule @name = N'office', @start_ip_address = N'203.0.113.7', @end_ip_address = N'203.0.113.7';", Plan("az_firewall_add", ("name", "office"), ("start_ip", "203.0.113.7")).Sql);
        Assert.Contains("@end_ip_address = N'203.0.113.20'", Plan("az_firewall_add", ("name", "range"), ("start_ip", "203.0.113.10"), ("end_ip", "203.0.113.20")).Sql);
        Assert.Contains("N'10.1.1.1'", Plan("az_firewall_add", ("name", "zeros"), ("start_ip", "010.001.001.001")).Sql);
        Assert.Contains("N'O''Brien'", Plan("az_firewall_add", ("name", "O'Brien"), ("start_ip", "1.2.3.4")).Sql);                 // quotes are doubled
        Assert.Equal("EXEC sys.sp_delete_firewall_rule @name = N'office';", Plan("az_firewall_remove", ("name", "office")).Sql);
        Assert.NotEmpty(Plan("az_firewall_add", ("name", "x"), ("start_ip", "1.2.3.4")).Warnings!);
    }

    [Theory]
    [InlineData("300.1.1.1")] [InlineData("1.2.3")] [InlineData("1.2.3.4.5")] [InlineData("a.b.c.d")] [InlineData("1.2.3.-4")] [InlineData("1..3.4")] [InlineData("1.2.3.4; DROP TABLE x")] [InlineData("0x7f.0.0.1")] [InlineData(" ")]
    public void Bad_ip_addresses_are_refused(string ip)
    {
        var msg = Refusal("az_firewall_add", ("name", "x"), ("start_ip", ip));
        Assert.True(msg.Contains("IPv4") || msg.Contains("required") || msg.Contains("too long"), msg);   // blank is "required", overlong is "too long", anything else "not an IPv4 address"
    }

    [Fact]
    public void A_reversed_range_and_an_allow_everything_rule_are_refused()
    {
        Assert.Contains("lower", Refusal("az_firewall_add", ("name", "x"), ("start_ip", "10.0.0.9"), ("end_ip", "10.0.0.1")));
        Assert.Contains("every IP address", Refusal("az_firewall_add", ("name", "x"), ("start_ip", "0.0.0.0"), ("end_ip", "255.255.255.255")));
        Assert.NotNull(Plan("az_firewall_add", ("name", "azure services"), ("start_ip", "0.0.0.0")));                // the single 0.0.0.0 rule is the "Azure services" switch
    }

    [Fact]
    public void Scaling_builds_the_alter_statement_and_only_lets_plain_names_through()
    {
        Assert.Equal("ALTER DATABASE [Sales] MODIFY (SERVICE_OBJECTIVE = 'S3');", Plan("az_scale", ("database", "Sales"), ("mode", "Service objective"), ("value", "S3")).Sql);
        Assert.Contains("'GP_Gen5_4'", Plan("az_scale", ("database", "Sales"), ("value", "GP_Gen5_4")).Sql);
        Assert.Equal("ALTER DATABASE [Sales] MODIFY (SERVICE_OBJECTIVE = ELASTIC_POOL(name = [ep-batch1-pr]));", Plan("az_scale", ("database", "Sales"), ("mode", "Elastic pool"), ("value", "ep-batch1-pr")).Sql);
        Assert.Contains("[a]]b]", Plan("az_scale", ("database", "a]b"), ("value", "S3")).Sql);                       // a bracket in the name cannot break out
        foreach (var hostile in new[] { "S3'; DROP TABLE x;--", "S 3", "S-3", "", "x'", "S3;", "S3)" })
            Assert.Throws<ActionValidationException>(() => Plan("az_scale", ("database", "Sales"), ("mode", "Service objective"), ("value", hostile)));
        Assert.Throws<ActionValidationException>(() => Plan("az_scale", ("database", "Sales"), ("mode", "Elastic pool"), ("value", "pool'; --")));
        Assert.Throws<ActionValidationException>(() => Plan("az_scale", ("database", "Sales"), ("mode", "Bogus"), ("value", "S3")));
        Assert.Contains("'S3'", Plan("az_scale", ("database", "Sales"), ("value", "  S3  ")).Sql);     // surrounding whitespace is trimmed, nothing else changes
        Assert.Equal(2, Plan("az_scale", ("database", "Sales"), ("value", "S3")).Warnings!.Length);
    }

    [Theory] [InlineData("0")] [InlineData("4097")] [InlineData("abc")] [InlineData("10; DROP")]
    public void The_maximum_size_must_be_a_sensible_number(string gb) => Assert.Throws<ActionValidationException>(() => Plan("az_max_size", ("database", "Sales"), ("size_gb", gb)));

    [Fact] public void Maximum_size_builds_the_statement() => Assert.Equal("ALTER DATABASE [Sales] MODIFY (MAXSIZE = 250 GB);", Plan("az_max_size", ("database", "Sales"), ("size_gb", "250")).Sql);

    [Fact]
    public void Copying_needs_a_different_name_and_quotes_both()
    {
        Assert.Equal("CREATE DATABASE [Sales_copy] AS COPY OF [Sales];", Plan("az_copy_db", ("database", "Sales"), ("new_name", "Sales_copy")).Sql);
        Assert.Contains("different name", Refusal("az_copy_db", ("database", "Sales"), ("new_name", "SALES")));
        Assert.Contains("[x]]y]", Plan("az_copy_db", ("database", "Sales"), ("new_name", "x]y")).Sql);
    }

    [Fact]
    public void Automatic_tuning_uses_only_the_listed_options_and_warns_about_index_changes()
    {
        Assert.Equal("ALTER DATABASE CURRENT SET AUTOMATIC_TUNING ( FORCE_LAST_GOOD_PLAN = ON );", Plan("az_auto_tuning", ("database", "Sales"), ("option", "FORCE_LAST_GOOD_PLAN"), ("state", "ON")).Sql);
        Assert.Contains("CREATE_INDEX = DEFAULT", Plan("az_auto_tuning", ("database", "Sales"), ("option", "CREATE_INDEX"), ("state", "DEFAULT")).Sql);
        Assert.NotNull(Plan("az_auto_tuning", ("database", "Sales"), ("option", "DROP_INDEX"), ("state", "ON")).Warnings);
        Assert.Null(Plan("az_auto_tuning", ("database", "Sales"), ("option", "FORCE_LAST_GOOD_PLAN"), ("state", "ON")).Warnings);
        Assert.Throws<ActionValidationException>(() => Plan("az_auto_tuning", ("database", "Sales"), ("option", "FORCE_LAST_GOOD_PLAN; DROP"), ("state", "ON")));
        Assert.Throws<ActionValidationException>(() => Plan("az_auto_tuning", ("database", "Sales"), ("option", "CREATE_INDEX"), ("state", "MAYBE")));
    }

    [Fact]
    public void Entra_users_are_created_without_a_password_and_get_the_chosen_roles()
    {
        Assert.Equal("CREATE USER [jane@contoso.com] FROM EXTERNAL PROVIDER;", Plan("az_entra_user", ("database", "Sales"), ("name", "jane@contoso.com"), ("role", "(no role)")).Sql);
        var both = Plan("az_entra_user", ("database", "Sales"), ("name", "Data Team"), ("role", "db_datareader + db_datawriter")).Sql;
        Assert.Contains("ALTER ROLE db_datareader ADD MEMBER [Data Team];", both); Assert.Contains("ALTER ROLE db_datawriter ADD MEMBER [Data Team];", both);
        Assert.DoesNotContain("PASSWORD", both, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[o]]x]", Plan("az_entra_user", ("database", "Sales"), ("name", "o]x"), ("role", "(no role)")).Sql);
        Assert.Throws<ActionValidationException>(() => Plan("az_entra_user", ("database", "Sales"), ("name", "x"), ("role", "sysadmin")));
    }

    [Fact]
    public void Role_changes_only_use_the_standard_database_roles_and_warn_for_the_powerful_ones()
    {
        Assert.Equal("ALTER ROLE db_datareader ADD MEMBER [bob];", Plan("az_role_member", ("database", "Sales"), ("user", "bob"), ("role", "db_datareader"), ("operation", "ADD")).Sql);
        Assert.Equal("ALTER ROLE db_datawriter DROP MEMBER [bob];", Plan("az_role_member", ("database", "Sales"), ("user", "bob"), ("role", "db_datawriter"), ("operation", "DROP")).Sql);
        Assert.NotNull(Plan("az_role_member", ("database", "Sales"), ("user", "bob"), ("role", "db_owner"), ("operation", "ADD")).Warnings);
        Assert.Null(Plan("az_role_member", ("database", "Sales"), ("user", "bob"), ("role", "db_datareader"), ("operation", "ADD")).Warnings);
        Assert.Throws<ActionValidationException>(() => Plan("az_role_member", ("database", "Sales"), ("user", "bob"), ("role", "sysadmin"), ("operation", "ADD")));
        Assert.Throws<ActionValidationException>(() => Plan("az_role_member", ("database", "Sales"), ("user", "bob"), ("role", "db_owner"), ("operation", "GRANT")));
    }

    [Fact]
    public void None_of_the_generated_statements_is_on_the_never_allowed_list()
    {
        foreach (var plan in new[] { Plan("az_firewall_add", ("name", "x"), ("start_ip", "1.2.3.4")), Plan("az_scale", ("database", "d"), ("value", "S3")), Plan("az_copy_db", ("database", "d"), ("new_name", "e")), Plan("az_max_size", ("database", "d"), ("size_gb", "5")) })
            Assert.Null(ConsoleGuard.FindForbidden(plan.Sql));
    }

    [Theory]
    [InlineData("1.2.3.4", 16909060u)] [InlineData("0.0.0.0", 0u)] [InlineData("255.255.255.255", uint.MaxValue)] [InlineData("10.0.0.1", 167772161u)]
    public void Ip_values_compare_as_numbers(string ip, uint value) => Assert.Equal(value, ActionInput.IpValue(ip));
}

// ======================================================================= requests per minute + ignore list for the rsvr_ databases

public class RsvrIgnoreTests
{
    [Theory]
    [InlineData("rsvr_nutaTempDB", true)]
    [InlineData("rsvr_cwac_pr", true)]
    [InlineData("rsvr_wgnr_pr", true)]
    [InlineData("RSVR_SPSI_PR", true)]
    [InlineData("ReportServer", true)]
    [InlineData("ReportServerTempDB", true)]
    [InlineData("wbst_etna_pr", false)]
    [InlineData("myrsvr_x", false)]
    [InlineData("rsvr", false)]
    public void The_default_ignore_list_covers_both_naming_styles_of_the_reporting_services_catalogs(string name, bool ignored) =>
        Assert.Equal(ignored, MonitorQueries.IsIgnored(name, new AlertThresholds().IgnoredDatabases));

    [Fact]
    public void The_default_ignore_list_is_the_one_documented() => Assert.Equal("ReportServer*, rsvr_*", new AlertThresholds().IgnoredDatabases);

    [Fact]
    public void Ignored_databases_are_left_out_of_the_azure_server_queries_too()
    {
        var sql = MonitorQueries.Get("fleetCoreMaster", SqlPlatform.AzureDb, new AlertThresholds().IgnoredDatabases)!;
        Assert.Contains("N'ReportServer%'", sql); Assert.Contains("N'rsvr_%'", sql);
    }
}

// ======================================================================= syntax checks and RPM on a real SQL Server

[Collection("LocalDb")]   // one at a time: they share one SQL Server and starve each other when parallel
public class AzureDbaLocalDbTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly IOptions<MonitorOptions> _opt = Options.Create(new MonitorOptions());
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly MonitorSettingsService _settings;
    private readonly MonitorTarget _master = new(1, "LocalDB", "Test", new SqlConnectionStringBuilder(LocalDbAudit.Master + ";Initial Catalog=master"), false, false);

    public AzureDbaLocalDbTests()
    {
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString())).BuildServiceProvider();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var scopes = _sp.GetRequiredService<IServiceScopeFactory>();
        _targets = new MonitorTargets(scopes, new ConnectionProtector(new EphemeralDataProtectionProvider()), cfg, _opt);
        _monitor = new MonitorService(_targets, _opt);
        _settings = new MonitorSettingsService(scopes, _opt);
    }
    public void Dispose() => _sp.Dispose();

    private static async Task ParseOnly(SqlConnection c, string sql, string label, List<string> failures)
    {
        try { await using (var on = new SqlCommand("SET PARSEONLY ON;\n" + sql, c)) await on.ExecuteNonQueryAsync(); }
        catch (SqlException ex) { failures.Add($"{label}: {ex.Message}"); }
        finally { await using var off = new SqlCommand("SET PARSEONLY OFF;", c); await off.ExecuteNonQueryAsync(); }
    }

    [LocalDbFact]
    public async Task The_portable_azure_actions_generate_syntactically_valid_sql()
    {
        var sample = new Dictionary<string, string?> { ["database"] = "Sales", ["name"] = "jane@contoso.com", ["start_ip"] = "203.0.113.7", ["value"] = "S3", ["size_gb"] = "250", ["new_name"] = "Sales_copy", ["user"] = "bob" };
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        var failures = new List<string>();
        // Azure-only DDL (MODIFY SERVICE_OBJECTIVE / MAXSIZE, AS COPY OF, FROM EXTERNAL PROVIDER) is not valid grammar on a box SQL Server, so it cannot
        // be parsed here: those statements are pinned by exact-text tests instead. The portable ones are parsed.
        foreach (var def in DbaActions.Catalog.Where(a => a.Key is "az_firewall_add" or "az_firewall_remove" or "az_auto_tuning" or "az_role_member"))
        {
            ActionPlan plan;
            try { plan = def.Build(new ActionInput { Platform = SqlPlatform.AzureDb, ContextDatabase = "Sales", Values = sample }); }
            catch (ActionValidationException ex) { failures.Add($"{def.Key}: sample input refused: {ex.Message}"); continue; }
            await ParseOnly(c, plan.Sql, def.Key, failures);
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [LocalDbFact]
    public async Task Every_health_check_query_parses_including_the_azure_server_checks()
    {
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        var failures = new List<string>();
        foreach (var (set, name) in new[] { (HealthCheckService.ServerChecks, "server"), (HealthCheckService.AzureChecks, "azure"), (HealthCheckService.AzureServerChecks, "azure-server") })
            foreach (var (check, sql) in set) await ParseOnly(c, HealthCheckService.Prepare(sql), $"{name}/{check}", failures);
        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.DoesNotContain("__", string.Concat(HealthCheckService.AzureServerChecks.Select(x => HealthCheckService.Prepare(x.Sql))));
        Assert.Equal(6, HealthCheckService.AzureServerChecks.Length);
    }
}

public class RateTrackerTests
{
    private static readonly DateTime T0 = new(2026, 10, 22, 12, 0, 0, DateTimeKind.Utc);
    private static Dictionary<string, object?> M(object? batch, object? deadlocks = null) => new() { ["batch_requests"] = batch, ["deadlocks_total"] = deadlocks };

    [Fact]
    public void A_rate_needs_two_readings_then_requests_per_minute_is_exact()
    {
        var r = new RateTracker();
        var first = M(1000L, 5L); r.Apply(1, first, T0);
        Assert.False(first.ContainsKey("rpm")); Assert.False(first.ContainsKey("batch_req_sec"));
        var second = M(2800L, 5L); r.Apply(1, second, T0.AddSeconds(30));      // 1,800 batches in 30 s
        Assert.Equal(60.0, second["batch_req_sec"]); Assert.Equal(3600.0, second["rpm"]);
    }

    [Fact]
    public void The_minute_figure_comes_from_the_exact_rate_not_the_rounded_per_second_one()
    {
        var r = new RateTracker(); r.Apply(1, M(0L), T0);
        var m = M(100L); r.Apply(1, m, T0.AddSeconds(30));                      // 3.333.../s
        Assert.Equal(3.3, m["batch_req_sec"]); Assert.Equal(200.0, m["rpm"]);   // 3.3 x 60 would have said 198
    }

    [Fact]
    public void A_counter_that_goes_down_after_a_restart_skips_that_interval_and_recovers_on_the_next()
    {
        var r = new RateTracker(); r.Apply(1, M(5000L), T0);
        var restarted = M(40L); r.Apply(1, restarted, T0.AddSeconds(30));
        Assert.False(restarted.ContainsKey("rpm"));
        var next = M(640L); r.Apply(1, next, T0.AddSeconds(60));                // 600 in 30 s after the restart
        Assert.Equal(1200.0, next["rpm"]);
    }

    [Fact]
    public void Polls_less_than_a_second_apart_do_not_produce_a_wild_rate()
    {
        var r = new RateTracker(); r.Apply(1, M(0L), T0);
        var m = M(500L); r.Apply(1, m, T0.AddMilliseconds(400));
        Assert.False(m.ContainsKey("rpm"));
    }

    [Fact]
    public void Azure_reports_batch_requests_without_a_deadlock_counter_and_still_gets_rpm()
    {
        var r = new RateTracker(); r.Apply(7, M(100L, null), T0);
        var m = M(160L, null); r.Apply(7, m, T0.AddSeconds(60));
        Assert.Equal(60.0, m["rpm"]); Assert.False(m.ContainsKey("deadlocks_delta"));
    }

    [Fact]
    public void A_server_without_the_counter_never_gets_an_rpm_and_does_not_break_the_next_reading()
    {
        var r = new RateTracker(); r.Apply(2, M(100L), T0);
        var none = M(null, null); r.Apply(2, none, T0.AddSeconds(30));
        Assert.False(none.ContainsKey("rpm"));
        var later = M(400L); r.Apply(2, later, T0.AddSeconds(60));              // the earlier reading is still the reference
        Assert.Equal(300.0, later["rpm"]);          // 300 batches since the last real reading, 60 s earlier
    }

    [Fact]
    public void Servers_are_tracked_independently()
    {
        var r = new RateTracker(); r.Apply(1, M(0L), T0); r.Apply(2, M(0L), T0);
        var a = M(60L); var b = M(600L); r.Apply(1, a, T0.AddSeconds(60)); r.Apply(2, b, T0.AddSeconds(60));
        Assert.Equal(60.0, a["rpm"]); Assert.Equal(600.0, b["rpm"]);
    }

    [Fact]
    public void Deadlocks_are_counted_per_poll_and_over_the_last_ten_polls()
    {
        var r = new RateTracker(); r.Apply(1, M(0L, 0L), T0);
        long total = 0; Dictionary<string, object?> last = new();
        for (var i = 1; i <= 12; i++) { total += i <= 2 ? 3 : 0; last = M(i * 10L, total); r.Apply(1, last, T0.AddSeconds(30 * i)); }
        Assert.Equal(0, last["deadlocks_delta"]);
        Assert.Equal(0, last["deadlocks_recent"]);                              // the two polls with deadlocks fell out of the ten-poll window
        var hit = M(130L, total + 4); r.Apply(1, hit, T0.AddSeconds(30 * 13));
        Assert.Equal(4, hit["deadlocks_delta"]); Assert.Equal(4, hit["deadlocks_recent"]);
        var restart = M(10L, 1L); r.Apply(1, restart, T0.AddSeconds(30 * 14));  // deadlock counter reset by a restart: counted as 0, not negative
        Assert.Equal(0, restart["deadlocks_delta"]);
    }

    [Fact]
    public void Values_that_arrive_as_text_or_decimals_are_understood()
    {
        var r = new RateTracker(); r.Apply(1, M("1000"), T0);
        var m = M(1060m); r.Apply(1, m, T0.AddSeconds(60));
        Assert.Equal(60.0, m["rpm"]);
    }
}
