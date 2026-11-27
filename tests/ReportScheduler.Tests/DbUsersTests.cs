using System.Security.Claims;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Actions;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Users &amp; roles actions: the T-SQL they build, that a password never appears in any stored text, the refusals, and who may use them.</summary>
public class DbUsersPlanTests
{
    private const string Pw = "Qa-Secret-Pa'ss-123";
    private static ActionPlan Plan(string key, SqlPlatform p, params (string, string?)[] kv) =>
        DbaActions.Find(key)!.Build(new ActionInput { Platform = p, ContextDatabase = "Sales", Values = kv.ToDictionary(x => x.Item1, x => x.Item2) });
    private static void Refused(string key, SqlPlatform p, string text, params (string, string?)[] kv) =>
        Assert.Contains(text, Assert.Throws<ActionValidationException>(() => Plan(key, p, kv)).Message);

    [Fact]
    public void Every_users_action_is_in_its_own_category_and_documented()
    {
        var keys = DbaActions.Catalog.Where(a => a.Category == DbaActions.UsersCategory).Select(a => a.Key).ToList();
        Assert.Equal(new[] { "sec_login_create", "sec_login_password", "sec_login_drop", "sec_server_role", "sec_user_create", "sec_user_drop", "sec_role_member", "sec_role_create", "sec_role_drop", "sec_permission", "sec_onboard" }, keys);
        Assert.Equal(new[] { "password" }, DbaActionService.SecretKeys("sec_login_create"));
        Assert.Empty(DbaActionService.SecretKeys("checkdb"));
    }

    [Fact]
    public void A_password_is_only_ever_a_parameter()
    {
        foreach (var (key, kv) in new (string, (string, string?)[])[]
        {
            ("sec_login_create", new[] { ("login", "app_user"), ("kind", "SQL login"), ("password", Pw) }),
            ("sec_login_password", new[] { ("login", "app_user"), ("password", Pw), ("unlock", "true") }),
            ("sec_user_create", new[] { ("database", "Sales"), ("user", "u1"), ("kind", "Contained (with password)"), ("password", Pw), ("access", "db_datareader") }),
            ("sec_onboard", new[] { ("login", "app_user"), ("login_kind", "New SQL login"), ("password", Pw), ("databases", "Sales, Billing"), ("access", "db_datareader") }),
        })
        foreach (var p in new[] { SqlPlatform.OnPrem, SqlPlatform.AzureDb })
        {
            if (key == "sec_onboard" && p == SqlPlatform.AzureDb) continue;
            var plan = Plan(key, p, kv);
            Assert.DoesNotContain("Secret", plan.Sql);                       // not in the text that is previewed, stored and audited
            Assert.Contains("QUOTENAME(@password, N'''')", plan.Sql);
            Assert.Equal(Pw, plan.Parameters!["password"]);
        }
    }

    [Fact]
    public void Logins_are_built_for_each_platform()
    {
        var sql = Plan("sec_login_create", SqlPlatform.OnPrem, ("login", "app]user"), ("kind", "SQL login"), ("password", Pw), ("default_database", "Sales"));
        Assert.Contains("N'CREATE LOGIN [app]]user] WITH PASSWORD = ' + QUOTENAME(@password, N'''') + N', DEFAULT_DATABASE = [Sales], CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;'", sql.Sql);
        Assert.Equal("master", sql.Database);
        var az = Plan("sec_login_create", SqlPlatform.AzureDb, ("login", "app"), ("kind", "SQL login"), ("password", Pw), ("default_database", "Sales"));
        Assert.Contains("+ N';'", az.Sql); Assert.DoesNotContain("CHECK_POLICY", az.Sql);               // Azure SQL Database: password only
        Assert.Equal("CREATE LOGIN [CORP\\ana] FROM WINDOWS;", Plan("sec_login_create", SqlPlatform.OnPrem, ("login", "CORP\\ana"), ("kind", "Windows login")).Sql);
        Assert.Equal("CREATE LOGIN [ana@corp.com] FROM EXTERNAL PROVIDER;", Plan("sec_login_create", SqlPlatform.ManagedInstance, ("login", "ana@corp.com"), ("kind", "Microsoft Entra")).Sql);
        Refused("sec_login_create", SqlPlatform.AzureDb, "Windows logins exist only", ("login", "CORP\\ana"), ("kind", "Windows login"));
        Refused("sec_login_create", SqlPlatform.OnPrem, "Entra", ("login", "a@b.c"), ("kind", "Microsoft Entra"));
        Refused("sec_login_create", SqlPlatform.OnPrem, "Enter the password", ("login", "x"), ("kind", "SQL login"));
        Refused("sec_login_create", SqlPlatform.OnPrem, "needs both", ("login", "x"), ("kind", "SQL login"), ("password", Pw), ("must_change", "true"));
        Refused("sec_login_create", SqlPlatform.OnPrem, "##", ("login", "##MS_x##"), ("kind", "SQL login"), ("password", Pw));
    }

    [Fact]
    public void Dangerous_drops_are_refused_or_guarded_on_the_server()
    {
        Refused("sec_login_drop", SqlPlatform.OnPrem, "built-in", ("login", "sa"));
        Refused("sec_login_drop", SqlPlatform.OnPrem, "built-in", ("login", "NT SERVICE\\MSSQLSERVER"));
        var drop = Plan("sec_login_drop", SqlPlatform.OnPrem, ("login", "o'brien"));
        Assert.Contains("IF SUSER_SNAME() = N'o''brien' THROW", drop.Sql);                          // never itself
        Assert.Contains("sys.dm_exec_sessions WHERE login_name = N'o''brien'", drop.Sql);              // never with open sessions
        Assert.EndsWith("DROP LOGIN [o'brien];", drop.Sql);
        Assert.True(DbaActions.Find("sec_login_drop")!.Destructive && DbaActions.Find("sec_user_drop")!.Destructive && DbaActions.Find("sec_server_role")!.Destructive && DbaActions.Find("sec_role_drop")!.Destructive);
        Refused("sec_user_drop", SqlPlatform.OnPrem, "built-in", ("database", "Sales"), ("user", "dbo"));
        Assert.Contains("sys.schemas WHERE principal_id = DATABASE_PRINCIPAL_ID(N'u1')", Plan("sec_user_drop", SqlPlatform.OnPrem, ("database", "Sales"), ("user", "u1")).Sql);
        Refused("sec_role_drop", SqlPlatform.OnPrem, "fixed", ("database", "Sales"), ("role", "db_owner"));
        Refused("sec_role_create", SqlPlatform.OnPrem, "built-in", ("database", "Sales"), ("role", "db_datareader"));
        Refused("sec_role_member", SqlPlatform.OnPrem, "public", ("database", "Sales"), ("user", "u1"), ("role", "public"));
        Assert.Contains("VishAi will not remove its own login", Plan("sec_server_role", SqlPlatform.OnPrem, ("login", "x"), ("role", "sysadmin"), ("operation", "DROP")).Sql);
        Assert.NotNull(Plan("sec_server_role", SqlPlatform.OnPrem, ("login", "x"), ("role", "sysadmin"), ("operation", "ADD")).Warnings);
    }

    [Fact]
    public void Users_roles_and_permissions_build_quoted_statements()
    {
        var u = Plan("sec_user_create", SqlPlatform.OnPrem, ("database", "Sales"), ("user", "app"), ("kind", "For a login"), ("access", "db_datareader + db_datawriter"), ("extra_role", "app_exec"));
        Assert.Equal("SET XACT_ABORT ON;\nBEGIN TRANSACTION;\nCREATE USER [app] FOR LOGIN [app] WITH DEFAULT_SCHEMA = [dbo];\nALTER ROLE [db_datareader] ADD MEMBER [app];\nALTER ROLE [db_datawriter] ADD MEMBER [app];\nALTER ROLE [app_exec] ADD MEMBER [app];\nCOMMIT;", u.Sql);
        Assert.Equal("Sales", u.Database); Assert.Null(u.Parameters);
        Assert.Contains("WITHOUT LOGIN", Plan("sec_user_create", SqlPlatform.AzureDb, ("database", "Sales"), ("user", "svc"), ("kind", "Without login"), ("access", "(no role)")).Sql);
        Refused("sec_user_create", SqlPlatform.OnPrem, "Entra", ("database", "Sales"), ("user", "a@b.c"), ("kind", "Microsoft Entra"), ("access", "(no role)"));
        Assert.Equal("CREATE ROLE [app_reader] AUTHORIZATION [dbo];", Plan("sec_role_create", SqlPlatform.OnPrem, ("database", "Sales"), ("role", "app_reader")).Sql);
        Assert.Equal("ALTER ROLE [app_reader] ADD MEMBER [u1];", Plan("sec_role_member", SqlPlatform.OnPrem, ("database", "Sales"), ("user", "u1"), ("role", "app_reader"), ("operation", "ADD")).Sql);
        Assert.Equal("GRANT SELECT ON SCHEMA::[dbo] TO [app_reader];", Plan("sec_permission", SqlPlatform.OnPrem, ("database", "Sales"), ("operation", "GRANT"), ("permission", "SELECT"), ("scope", "Schema"), ("schema", "dbo"), ("principal", "app_reader")).Sql);
        Assert.Equal("GRANT EXECUTE ON OBJECT::[dbo].[usp x] TO [app] WITH GRANT OPTION;", Plan("sec_permission", SqlPlatform.OnPrem, ("database", "Sales"), ("operation", "GRANT"), ("permission", "EXECUTE"), ("scope", "Object"), ("object", "usp x"), ("principal", "app"), ("with_grant", "true")).Sql);
        Assert.Equal("REVOKE VIEW DATABASE STATE FROM [mon] CASCADE;", Plan("sec_permission", SqlPlatform.OnPrem, ("database", "Sales"), ("operation", "REVOKE"), ("permission", "VIEW DATABASE STATE"), ("scope", "Database"), ("principal", "mon")).Sql);
        Assert.NotNull(Plan("sec_permission", SqlPlatform.OnPrem, ("database", "Sales"), ("operation", "DENY"), ("permission", "DELETE"), ("scope", "Schema"), ("principal", "app")).Warnings);
        Refused("sec_permission", SqlPlatform.OnPrem, "database-wide", ("database", "Sales"), ("operation", "GRANT"), ("permission", "CREATE TABLE"), ("scope", "Schema"), ("principal", "app"));
        Refused("sec_permission", SqlPlatform.OnPrem, "must be one of", ("database", "Sales"), ("operation", "GRANT"), ("permission", "SELECT; DROP TABLE x"), ("scope", "Schema"), ("principal", "app"));
    }

    [Fact]
    public void Onboarding_checks_every_database_first_and_runs_in_each_by_name()
    {
        var p = Plan("sec_onboard", SqlPlatform.OnPrem, ("login", "app"), ("login_kind", "Existing login"), ("databases", "Sales; Bill'ing"), ("access", "db_datareader"));
        Assert.Contains("IF DB_ID(N'Bill''ing') IS NULL THROW", p.Sql);
        Assert.Contains("EXEC [Bill'ing].sys.sp_executesql N'IF DATABASE_PRINCIPAL_ID(N''app'') IS NULL CREATE USER [app] FOR LOGIN [app] WITH DEFAULT_SCHEMA = [dbo]; ALTER ROLE [db_datareader] ADD MEMBER [app];';", p.Sql);
        Assert.Contains("IF SUSER_ID(N'app') IS NULL THROW", p.Sql);
        Refused("sec_onboard", SqlPlatform.OnPrem, "System databases", ("login", "app"), ("login_kind", "Existing login"), ("databases", "msdb"), ("access", "db_datareader"));
        Refused("sec_onboard", SqlPlatform.OnPrem, "At most 30", ("login", "app"), ("login_kind", "Existing login"), ("databases", string.Join(",", Enumerable.Range(1, 31).Select(i => "d" + i))), ("access", "db_datareader"));
        Assert.DoesNotContain(SqlPlatform.AzureDb, DbaActions.Find("sec_onboard")!.Platforms);
    }

    [Fact]
    public void Only_admins_and_the_users_permission_may_use_the_users_actions()
    {
        ClaimsPrincipal Custom(params string[] perms) => UserService.CustomPrincipal(9, "dba", "DBA", "DBAs", perms);
        var admin = UserService.Principal(1, "admin", "Admin", Roles.Admin);
        Assert.True(DbaApi.MayUse(admin, "sec_login_create"));
        Assert.True(DbaApi.MayUse(Custom("view.monitor", "dba.security"), "sec_login_create"));
        Assert.False(DbaApi.MayUse(Custom("view.monitor", "dba.security"), "shrink_file"));          // the users permission does not open the other actions
        Assert.False(DbaApi.MayUse(Custom("view.monitor", "monitor.actions"), "sec_user_create"));     // and the actions permission does not open users
        Assert.True(DbaApi.MayUse(Custom("view.monitor", "monitor.actions"), "checkdb"));
        Assert.True(DbaApi.MayUse(Custom("view.monitor", "dba.security"), "login_state") && DbaApi.MayUse(Custom("view.monitor", "dba.security"), "fix_orphan"));
        Assert.True(Permissions.Exists("dba.security"));
        Assert.True(RoleAccess.IsAllowed(new[] { "dba.security" }, "GET", "/Monitor/Users"));
        Assert.True(RoleAccess.IsAllowed(new[] { "dba.security" }, "POST", "/api/monitor/actions/run"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.monitor" }, "GET", "/api/monitor/security/logins"));
        Assert.False(ViewerAccess.IsAllowed("GET", "/Monitor/Users")); Assert.False(ViewerAccess.IsAllowedForOperator("GET", "/api/monitor/security/users"));
    }
}

/// <summary>End to end on LocalDB: a login with a password, a user, a role with a grant, and that the password is stored nowhere.</summary>
[Collection("LocalDb")]
public class DbUsersLocalDbTests : IClassFixture<DbaDbFixture>
{
    private readonly DbaDbFixture _f;
    public DbUsersLocalDbTests(DbaDbFixture f) => _f = f;

    private (DbaActionService Svc, AppDbContext Db, FakeJobs Jobs, MonitorTargets Targets, IServiceScope Scope) Make()
    {
        var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var opt = Options.Create(new MonitorOptions { IncludeSchedulerDatabase = false });
        var targets = new MonitorTargets(_f.Services.GetRequiredService<IServiceScopeFactory>(), _f.Protector, cfg, opt);
        var jobs = new FakeJobs();
        return (new DbaActionService(db, targets, new MonitorService(targets, opt), new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), jobs, NullLogger<DbaActionService>.Instance, _f.Protector), db, jobs, targets, scope);
    }

    private async Task<DbaActionRun> Do((DbaActionService Svc, AppDbContext Db, FakeJobs Jobs, MonitorTargets Targets, IServiceScope Scope) r, string key, Dictionary<string, string?> values, string? db = null)
    {
        var (id, error, blocked) = await r.Svc.EnqueueAsync("tester", new ActionRequest(DbaDbFixture.TargetId, key, values, db ?? _f.Db, true, "LocalDB test"), default);
        Assert.True(id is not null, $"not queued: {error} {blocked}");
        var job = r.Jobs.Created.Last();
        var jobValues = (Dictionary<string, string?>)job.Args[2]!;                   // what Hangfire would store
        await r.Svc.ExecuteAsync(id!.Value, key, jobValues, db ?? _f.Db, default);
        return await r.Db.DbaActionRuns.AsNoTracking().FirstAsync(x => x.Id == id);
    }
    private static Dictionary<string, string?> V(params (string, string?)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);

    [LocalDbFact]
    public async Task A_login_user_role_and_grant_work_for_real_and_the_password_is_stored_nowhere()
    {
        var r = Make();
        var login = "vishai_qa_" + Guid.NewGuid().ToString("N")[..6];
        var pw = "Qa!" + Guid.NewGuid().ToString("N")[..12] + "x9'Q";               // a quote inside, to prove the quoting
        try
        {
            var created = await Do(r, "sec_login_create", V(("login", login), ("kind", "SQL login"), ("password", pw), ("default_database", _f.Db), ("check_policy", "false")));
            Assert.True(created.Status == "Succeeded", created.Error);
            // the password works...
            await using (var c = new SqlConnection(LocalDbAudit.Master.Replace("Integrated Security=true", $"User ID={login};Password={pw}") + ";Initial Catalog=master"))
            { try { await c.OpenAsync(); } catch (SqlException ex) when (ex.Number == 18456 && ex.Message.Contains("Login failed")) { /* LocalDB may run in Windows-only authentication: the login exists, which is checked below */ } }
            Assert.NotNull(await DbaDbFixture.Scalar(LocalDbAudit.Master, $"SELECT name FROM sys.sql_logins WHERE name = N'{login}'"));
            // ...and is stored nowhere: not in the run, not in the job arguments, not in the audit
            Assert.Null(created.SecretsProtected);
            Assert.DoesNotContain(pw, created.Sql);
            Assert.DoesNotContain(r.Jobs.Created, j => System.Text.Json.JsonSerializer.Serialize(j.Args.Where(x => x is not CancellationToken).ToList()).Contains(pw));
            Assert.DoesNotContain(await r.Db.MonitorAudit.AsNoTracking().ToListAsync(), a => System.Text.Json.JsonSerializer.Serialize(a).Contains(pw));

            var user = await Do(r, "sec_user_create", V(("database", _f.Db), ("user", login), ("kind", "For a login"), ("access", "db_datareader")));
            Assert.True(user.Status == "Succeeded", user.Error);
            var role = await Do(r, "sec_role_create", V(("database", _f.Db), ("role", "app_writer")));
            Assert.True(role.Status == "Succeeded", role.Error);
            Assert.Equal("Succeeded", (await Do(r, "sec_permission", V(("database", _f.Db), ("operation", "GRANT"), ("permission", "INSERT"), ("scope", "Object"), ("schema", "dbo"), ("object", "Small"), ("principal", "app_writer")))).Status);
            Assert.Equal("Succeeded", (await Do(r, "sec_role_member", V(("database", _f.Db), ("user", login), ("role", "app_writer"), ("operation", "ADD")))).Status);

            // the read queries of the page see all of it
            Assert.Equal(1, await DbaDbFixture.Scalar(_f.DbCs, $"SELECT COUNT(*) FROM ({SecurityApi.UsersSql(false).TrimEnd().TrimEnd(';').Replace("ORDER BY dp.name", "")}) x WHERE x.name = N'{login}' AND x.roles = N'app_writer, db_datareader' AND x.login_name = N'{login}'"));
            Assert.Equal(1, await DbaDbFixture.Scalar(_f.DbCs, $"SELECT COUNT(*) FROM ({SecurityApi.PermissionsSql.Replace("TOP (3000) ", "").TrimEnd().TrimEnd(';').Replace("ORDER BY pr.name, target, pe.permission_name", "")}) x WHERE x.principal = N'app_writer' AND x.permission = N'INSERT' AND x.target = N'dbo.Small'"));
            Assert.Equal(1, await DbaDbFixture.Scalar(_f.DbCs, $"SELECT COUNT(*) FROM ({SecurityApi.RolesSql.TrimEnd().TrimEnd(';').Replace("ORDER BY r.is_fixed_role, r.name", "")}) x WHERE x.name = N'app_writer' AND x.member_count = 1"));
            Assert.Equal(1, await DbaDbFixture.Scalar(LocalDbAudit.Master, $"SELECT COUNT(*) FROM ({SecurityApi.LoginsSql.TrimEnd().TrimEnd(';').Replace("ORDER BY sp.name", "")}) x WHERE x.name = N'{login}'"));

            // guarded on the server: a role with members cannot be dropped, and a login with a user stays until the user goes
            var roleDrop = await Do(r, "sec_role_drop", V(("database", _f.Db), ("role", "app_writer")));
            Assert.Equal("Failed", roleDrop.Status); Assert.Contains("still has members", roleDrop.Error);
            Assert.Equal("Succeeded", (await Do(r, "sec_role_member", V(("database", _f.Db), ("user", login), ("role", "app_writer"), ("operation", "DROP")))).Status);
            Assert.Equal("Succeeded", (await Do(r, "sec_role_drop", V(("database", _f.Db), ("role", "app_writer")))).Status);
            Assert.Equal("Succeeded", (await Do(r, "sec_user_drop", V(("database", _f.Db), ("user", login)))).Status);
            var reset = await Do(r, "sec_login_password", V(("login", login), ("password", pw + "2"), ("unlock", "false")));
            Assert.True(reset.Status == "Succeeded", reset.Error);
            var busy = await Do(r, "sec_login_drop", V(("login", login)), "master");
            if (busy.Status == "Failed") Assert.Contains("open sessions", busy.Error);   // our own pooled sign-in above is still open: the guard holds
            SqlConnection.ClearAllPools(); await Task.Delay(500);
            var dropped = await Do(r, "sec_login_drop", V(("login", login)), "master");
            Assert.True(dropped.Status == "Succeeded", dropped.Error);
            Assert.Null(await DbaDbFixture.Scalar(LocalDbAudit.Master, $"SELECT name FROM sys.sql_logins WHERE name = N'{login}'"));
        }
        finally
        {
            try { await DbaDbFixture.Exec(_f.DbCs, $"IF DATABASE_PRINCIPAL_ID(N'{login}') IS NOT NULL DROP USER [{login}]; IF DATABASE_PRINCIPAL_ID(N'app_writer') IS NOT NULL DROP ROLE [app_writer];"); } catch { /* best effort */ }
            try { await DbaDbFixture.Exec(LocalDbAudit.Master, $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];"); } catch { /* best effort */ }
            r.Scope.Dispose();
        }
    }

    [LocalDbFact]
    public async Task The_tool_cannot_drop_its_own_login()
    {
        var r = Make();
        var me = (string)(await DbaDbFixture.Scalar(LocalDbAudit.Master, "SELECT SUSER_SNAME()"))!;
        var run = await Do(r, "sec_login_drop", V(("login", me)), "master");
        Assert.Equal("Failed", run.Status); Assert.Contains("cannot drop itself", run.Error);
        r.Scope.Dispose();
    }
}
