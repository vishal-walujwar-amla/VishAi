using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring.Traffic;
using Xunit;

namespace ReportScheduler.Tests;

public sealed class TrafficAnalysisTests
{
    private static readonly DateTime T0 = new(2026, 12, 23, 11, 30, 0, DateTimeKind.Utc);
    private const long GB = 1L << 30;

    private static TrafficAnalysisRow Row(int minutes, long bytesOut, string program = "Core Microsoft SqlClient Data Provider", string login = "kzgp_pr", string db = "Shop") =>
        new(T0.AddMinutes(minutes), db, login, program, "app01", 1000, 2000, 1_000_000, bytesOut, 50, 10_000, 0, 1);

    private static TrafficAnalysisDto Dto(IReadOnlyList<TrafficAnalysisRow> rows, DateTime? firstEver = null)
    {
        var a = new TrafficAnalysisDto { Addr = "57.151.30.245", TargetId = 3, FromUtc = T0.AddHours(-1), ToUtc = T0.AddDays(2), FirstEverUtc = firstEver ?? T0.AddDays(-90) };
        TrafficAnalyzer.Summarize(a, rows);
        return a;
    }

    [Fact]
    public void Totals_peak_and_splits_come_from_the_stored_buckets()
    {
        var a = Dto(new[] { Row(0, 2 * GB), Row(5, 10 * GB), Row(10, 1 * GB, db: "Logs") });
        Assert.Equal(13 * GB, a.BytesOut); Assert.Equal(10 * GB, a.PeakBytesOut); Assert.Equal(T0.AddMinutes(5), a.PeakUtc);
        Assert.Equal("Shop", a.ByDatabase[0].Name); Assert.Equal(12 * GB, a.ByDatabase[0].BytesOut); Assert.Equal(2, a.ByDatabase.Count);
        Assert.Equal(3, a.Timeline.Count); Assert.Equal(T0.AddMinutes(15), a.ActiveToUtc);
        Assert.Single(a.Hours); Assert.Equal(11, a.Hours[0].Hour);
    }

    [Fact]
    public void A_scheduled_application_transfer_from_a_known_address_looks_expected()
    {
        // the same two hours on three days, an application program, an address known for months
        var rows = Enumerable.Range(0, 3).SelectMany(d => new[] { Row(d * 1440, 3 * GB), Row(d * 1440 + 60, 3 * GB) }).ToList();
        var a = Dto(rows);
        var (level, _, reasons) = TrafficAnalyzer.Judge(a);
        Assert.Equal("clear", level);
        Assert.Contains(reasons, r => r.Contains("same hours on 3 days"));
    }

    [Fact]
    public void A_hands_on_tool_from_a_new_address_reading_sensitive_tables_is_suspicious()
    {
        var a = Dto(new[] { Row(0, 8 * GB, program: "Microsoft SQL Server Management Studio - Query") }, firstEver: T0);
        a.Tables.Add(new TrafficAnalysisTable { Name = "dbo.Customer", Rows = 120_000, Sensitive = { "Email", "PasswordHash" } });
        a.Statements.Add(new TrafficAnalysisStatement { Text = "SELECT * FROM dbo.Customer", Tables = { "dbo.Customer" } });
        var (level, verdict, reasons) = TrafficAnalyzer.Judge(a);
        Assert.Equal("suspicious", level); Assert.Contains("possible data theft", verdict);
        Assert.Contains(reasons, r => r.Contains("hands-on tool")); Assert.Contains(reasons, r => r.Contains("never seen")); Assert.Contains(reasons, r => r.Contains("sensitive columns (dbo.Customer)"));
        a.Level = level;
        var steps = TrafficAnalyzer.StepsFor(a);
        Assert.Contains(steps, s => s.Contains("press Block for 57.151.30.245"));
        Assert.Contains(steps, s => s.Contains("data-breach procedure"));
    }

    [Fact]
    public void A_statement_a_live_session_runs_is_exact_the_others_likely_and_tables_come_from_the_parse_tree()
    {
        var a = new TrafficAnalysisDto();
        a.Sessions.Add(new TrafficAnalysisSession { Statement = "SELECT  Id, Email FROM dbo.Customer WHERE Id > ?" });
        a.Statements.Add(new TrafficAnalysisStatement { Source = "Plan cache", Text = "SELECT Id, Email FROM dbo.Customer WHERE Id > ?", Rows = 10 });
        a.Statements.Add(new TrafficAnalysisStatement { Source = "Query Store", Text = "select o.Id from Sales.[Order] o join dbo.Customer c on c.Id = o.CustomerId", Rows = 900 });
        a.Statements.Add(new TrafficAnalysisStatement { Source = "Query Store", Text = "SELECT Id, Email FROM dbo.Customer WHERE Id > ?", Rows = 5 });   // same text twice: kept once
        TrafficAnalyzer.Attribute(a);
        Assert.Equal(2, a.Statements.Count);
        Assert.Equal("exact", a.Statements[0].Match); Assert.Equal(new[] { "dbo.Customer" }, a.Statements[0].Tables);
        Assert.Equal("likely", a.Statements[1].Match); Assert.Equal(new[] { "Sales.Order", "dbo.Customer" }, a.Statements[1].Tables);
        Assert.All(a.Statements, s => Assert.Null(s.RawForParse));
    }

    [Fact]
    public void The_request_is_checked_and_the_window_is_at_most_a_week_and_never_in_the_future()
    {
        Assert.NotNull(TrafficAnalyzer.Validate(new TrafficAnalysisRequest(1, "not-an-ip", null, null, T0, T0.AddHours(1))));
        Assert.NotNull(TrafficAnalyzer.Validate(new TrafficAnalysisRequest(1, "10.0.0.1", new string('x', 129), null, T0, T0.AddHours(1))));
        Assert.NotNull(TrafficAnalyzer.Validate(new TrafficAnalysisRequest(1, "10.0.0.1", null, null, T0, T0)));
        Assert.Null(TrafficAnalyzer.Validate(new TrafficAnalysisRequest(1, "2001:db8::1", "Shop", "app", T0, T0.AddHours(1))));
        var (from, to) = TrafficAnalyzer.Window(T0.AddDays(-30), T0.AddHours(2), T0);
        Assert.Equal(T0, to); Assert.Equal(T0 - TrafficAnalyzer.MaxWindow - TimeSpan.FromMinutes(10), from);
    }

    [Fact]
    public void The_report_and_capture_script_are_plain_and_safe()
    {
        var a = Dto(new[] { Row(0, 2 * GB) });
        a.Server = "10X-Batch3"; a.Statements.Add(new TrafficAnalysisStatement { Source = "Plan cache", Match = "likely", Text = "SELECT * FROM dbo.T WHERE Code = ?", Rows = 7, Executions = 2, Tables = { "dbo.T" } });
        (a.Level, a.Verdict, a.Reasons) = TrafficAnalyzer.Judge(a); a.Steps = TrafficAnalyzer.StepsFor(a);
        var text = TrafficAnalyzer.Report(a);
        Assert.Contains("57.151.30.245 → 10X-Batch3", text); Assert.Contains("up to 2 GB", text); Assert.Contains("[likely] Plan cache: 7 rows", text); Assert.Contains("NEXT STEPS", text);
        var script = TrafficAnalyzer.CaptureScript("o'brien]; DROP");
        Assert.Contains("N'o''brien]; DROP'", script);                         // the login is a string literal, quotes doubled
        Assert.Contains("[VishAi_Capture_obrienDROP]", script);                // the session name keeps letters, digits and _ only
    }

    [Theory]
    [InlineData("(@1 tinyint)SELECT [Id] FROM [dbo].[T] WHERE [Id]>@1", "SELECT [Id] FROM [dbo].[T] WHERE [Id]>@1")]
    [InlineData("(@p nvarchar(4000),@q decimal(18,2))UPDATE dbo.T SET A = @p", "UPDATE dbo.T SET A = @p")]
    [InlineData("SELECT (1)", "SELECT (1)")]
    [InlineData("(@x int", "(@x int")]
    public void The_parameter_list_of_a_prepared_statement_is_dropped(string raw, string expected) => Assert.Equal(expected, TrafficAnalyzer.StripParameters(raw));

    [Fact]
    public void A_finding_never_ends_after_now()
    {
        var now = DateTime.UtcNow;
        var hour = TrafficReport.StepOf(now, now.AddHours(-24), 60);
        var rows = new List<TrafficRow> { new(3, hour, "57.151.30.245", "app01", "python3.12", "kzgp_pr", "Shop", 50_000, 900_000, 1, 6L * GB, 10, 10, 0, 1, 1, 1) };
        var (threats, _) = TrafficThreats.Detect(rows, new List<LoginFailureRow>(), _ => new GeoPlace(PlaceKind.Geo, "cc:US", "United States", "US", null, 38, -97), null, 60, null, now);
        Assert.NotEmpty(threats);
        Assert.All(threats, t => Assert.True(t.LastUtc <= now, $"{t.Title} ends {t.LastUtc:O}, after {now:O}"));
    }
}

/// <summary>The server reads of the analysis on a real database: Query Store and plan cache statements, tables with sensitive column names, the login's roles.</summary>
[Collection("LocalDb")]
public sealed class TrafficAnalysisLocalDbTests
{
    private static async Task Exec(string cs, string sql) { await using var c = new SqlConnection(cs); await c.OpenAsync(); await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 }; await cmd.ExecuteNonQueryAsync(); }

    [LocalDbFact]
    public async Task Statements_tables_and_sessions_are_read_from_the_server()
    {
        var db = "VishAiTrfAn_" + Guid.NewGuid().ToString("N")[..8];
        var cs = LocalDbAudit.Master + ";Initial Catalog=" + db;
        try
        {
            await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}]; ALTER DATABASE [{db}] SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, INTERVAL_LENGTH_MINUTES = 1, QUERY_CAPTURE_MODE = ALL);");
            await Exec(cs, "CREATE TABLE dbo.Customer (Id int IDENTITY PRIMARY KEY, Name nvarchar(50), Email nvarchar(100), PasswordHash varbinary(64)); " +
                           "INSERT dbo.Customer (Name, Email) SELECT TOP (500) CONCAT(N'n', ROW_NUMBER() OVER (ORDER BY (SELECT 1))), N'secret@example.com' FROM sys.all_objects;");
            var start = DateTime.UtcNow.AddMinutes(-1);
            await using (var reader = new SqlConnection(cs + ";Application Name=QA reader"))
            {
                await reader.OpenAsync();
                for (var i = 0; i < 3; i++)
                {
                    // as an application sends it: a parameterized statement (sp_executesql)
                    await using var q = new SqlCommand("SELECT Id, Name, Email FROM dbo.Customer WHERE Id > @min", reader); q.Parameters.AddWithValue("@min", 0);
                    await using var r = await q.ExecuteReaderAsync(); while (await r.ReadAsync()) { }
                }
                await Exec(cs, "EXEC sys.sp_query_store_flush_db;");

                var a = new TrafficAnalysisDto { Addr = "<named pipe>" };
                await using var c = new SqlConnection(cs); await c.OpenAsync();
                await TrafficAnalyzer.LiveSessionsAsync(c, a, "<named pipe>", default);   // LocalDB connections come over a named pipe
                await TrafficAnalyzer.QueryStoreAsync(c, a, start, DateTime.UtcNow.AddMinutes(2), default);
                await TrafficAnalyzer.PlanCacheAsync(c, a, start, default);
                TrafficAnalyzer.Attribute(a);
                await TrafficAnalyzer.TablesAsync(c, a, default);
                await TrafficAnalyzer.LoginReachAsync(c, a, Environment.UserDomainName + "\\" + Environment.UserName, db, default);

                Assert.Contains(a.Sessions, s => s.Program == "QA reader" && s.Statement.StartsWith("SELECT Id, Name, Email FROM dbo.Customer"));
                Assert.True(a.Statements.Any(s => s.Text.StartsWith("SELECT Id, Name, Email FROM dbo.Customer WHERE Id > @min")), "statements: " + string.Join(" | ", a.Statements.Select(s => s.Source + ": " + s.Text)) + " not checked: " + string.Join(" | ", a.NotChecked));
                var st = Assert.Single(a.Statements, s => s.Text.StartsWith("SELECT Id, Name, Email FROM dbo.Customer WHERE Id > @min"));   // the "(@min int)" list is dropped
                Assert.Equal("exact", st.Match); Assert.True(st.Rows >= 500, $"rows {st.Rows}"); Assert.Contains("dbo.Customer", st.Tables);
                var t = Assert.Single(a.Tables); Assert.Equal(500, t.Rows); Assert.Equal(new[] { "Email", "PasswordHash" }, t.Sensitive.OrderBy(x => x));
                Assert.Contains("sysadmin", a.LoginReach);                                        // the Windows account owns LocalDB
                Assert.NotNull(a.CaptureScript);
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            try { await Exec(LocalDbAudit.Master, $"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END"); } catch { /* best effort */ }
        }
    }
}
