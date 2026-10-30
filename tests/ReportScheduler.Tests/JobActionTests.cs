using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Actions;
using Xunit;

namespace ReportScheduler.Tests;

public class JobCreateActionTests
{
    private static ActionPlan Plan(params (string, string?)[] kv) =>
        DbaActions.Find("job_create")!.Build(new ActionInput { Platform = SqlPlatform.OnPrem, ContextDatabase = "master", Values = kv.ToDictionary(x => x.Item1, x => x.Item2) });

    [Fact]
    public void A_manual_job_has_a_step_and_a_server_but_no_schedule()
    {
        var p = Plan(("job", "Nightly load"), ("command", "EXEC dbo.usp_Load;\nSELECT 1;"));
        Assert.Contains("sp_add_job @job_name = N'Nightly load'", p.Sql); Assert.Contains("sp_add_jobstep", p.Sql); Assert.Contains("sp_add_jobserver", p.Sql);
        Assert.DoesNotContain("sp_add_jobschedule", p.Sql);
        Assert.Contains("N'EXEC dbo.usp_Load;\nSELECT 1;'", p.Sql.Replace("\r\n", "\n"));   // multi-line step text survives
        Assert.Equal("msdb", p.Database); Assert.Contains("BEGIN CATCH", p.Sql);              // a failure removes the half-made job
    }

    [Theory]
    [InlineData("Daily", "03:30", 4, 1, 1, 0, 33000)]
    [InlineData("Every N minutes", "00:00", 4, 1, 4, 15, 0)]
    [InlineData("Every N hours", "22:05", 4, 1, 8, 15, 220500)]
    public void Schedules_map_to_the_agent_frequency_codes(string kind, string start, int type, int interval, int subType, int every, int time)
    {
        var p = Plan(("job", "j"), ("command", "SELECT 1"), ("schedule", kind), ("start_time", start), ("every", "15"));
        Assert.Contains($"@freq_type = {type}, @freq_interval = {interval}, @freq_subday_type = {subType}, @freq_subday_interval = {(kind == "Daily" ? 0 : every)}", p.Sql);
        Assert.Contains($"@active_start_time = {time}", p.Sql);
    }

    [Fact]
    public void Weekly_days_become_the_agent_bit_mask()
    {
        var p = Plan(("job", "j"), ("command", "SELECT 1"), ("schedule", "Weekly"), ("days", "Mon,Wed,Fri"), ("start_time", "01:00"));
        Assert.Contains("@freq_type = 8, @freq_interval = 42", p.Sql);   // Mon 2 + Wed 8 + Fri 32
        Assert.Contains("@freq_recurrence_factor = 1", p.Sql);
        var sun = Plan(("job", "j"), ("command", "SELECT 1"), ("schedule", "Weekly"), ("days", "Sunday, Saturday"));
        Assert.Contains("@freq_interval = 65", sun.Sql);
    }

    [Fact]
    public void Bad_input_is_refused_and_quotes_cannot_escape()
    {
        Assert.Throws<ActionValidationException>(() => Plan(("job", "j")));                                                              // no command
        Assert.Throws<ActionValidationException>(() => Plan(("command", "SELECT 1")));                                                  // no name
        Assert.Throws<ActionValidationException>(() => Plan(("job", "j"), ("command", "SELECT 1"), ("schedule", "Daily"), ("start_time", "25:00")));
        Assert.Throws<ActionValidationException>(() => Plan(("job", "j"), ("command", "SELECT 1"), ("schedule", "Weekly"), ("days", "Funday")));
        Assert.Throws<ActionValidationException>(() => Plan(("job", "j"), ("command", "SELECT 1"), ("schedule", "Hourly-ish")));
        Assert.Throws<ActionValidationException>(() => Plan(("job", "j"), ("command", new string('x', 4001))));
        Assert.Throws<ActionValidationException>(() => Plan(("job", "j"), ("command", "SELECT 1\0")));
        var p = Plan(("job", "o'brien'; DROP TABLE x;--"), ("command", "SELECT 'a'';'"), ("description", "it's"));
        Assert.Contains("N'o''brien''; DROP TABLE x;--'", p.Sql);
        Assert.Contains("N'SELECT ''a'''';'''", p.Sql);
    }

    [Fact]
    public void Delete_and_set_online_build_exact_statements()
    {
        var d = DbaActions.Find("job_delete")!.Build(new ActionInput { Platform = SqlPlatform.OnPrem, Values = new Dictionary<string, string?> { ["job"] = "old job" } });
        Assert.Equal("EXEC msdb.dbo.sp_delete_job @job_name = N'old job', @delete_unused_schedule = 1;", d.Sql);
        Assert.True(DbaActions.Find("job_delete")!.Destructive);
        var o = DbaActions.Find("set_online")!.Build(new ActionInput { Platform = SqlPlatform.OnPrem, ContextDatabase = "Sales" });
        Assert.Equal("ALTER DATABASE [Sales] SET ONLINE;", o.Sql);
        Assert.False(DbaActions.Find("job_create")!.Supports(SqlPlatform.AzureDb));      // Azure SQL Database has no Agent
    }
}
