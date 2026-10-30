using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Comment markers inside string literals must not hide a second statement from the guards.</summary>
public class GuardBypassTests
{
    [Theory]
    [InlineData("SELECT '--'; EXEC xp_cmdshell 'whoami'; --'")]
    [InlineData("SELECT '/*'; EXEC xp_cmdshell 'whoami'; SELECT '*/'")]
    [InlineData("SELECT [a'b]; EXEC xp_cmdshell 'x'; SELECT 'c'")]
    public void ConsoleGuard_sees_xp_cmdshell_behind_literal_tricks(string sql)
    {
        Assert.NotNull(ConsoleGuard.FindForbidden(sql));
        Assert.NotNull(ConsoleGuard.FindWriteKeyword(sql));
    }

    [Fact]
    public void ConsoleGuard_ignores_keywords_inside_real_literals_and_comments()
    {
        Assert.Null(ConsoleGuard.FindWriteKeyword("SELECT 'DELETE me', [Update Date] FROM t -- DROP\n/* EXEC */"));
    }

    [Fact]
    public void SqlSafety_blocks_the_same_payloads()
    {
        Assert.Throws<ReportQueryBlockedException>(() => SqlSafety.EnsureAllowed("SELECT '--'; EXEC xp_cmdshell 'whoami'; --'", null));
        Assert.Throws<ReportQueryBlockedException>(() => SqlSafety.EnsureAllowed("SELECT 1; DROP TABLE x; SELECT '/*' ; SELECT '*/'", null));
        SqlSafety.EnsureAllowed("SELECT 'update' AS w, [Delete Flag] FROM t -- insert", null);
    }
}
