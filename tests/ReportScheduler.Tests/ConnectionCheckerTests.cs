using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;
using Xunit;

namespace ReportScheduler.Tests;

[Collection("LocalDb")]
public class ConnectionCheckerTests
{
    [Fact]
    public async Task A_working_connection_reports_version_login_and_timings()
    {
        var r = await ConnectionChecker.TestAsync(new SqlConnectionStringBuilder(@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Database=master"), default);
        Assert.True(r.Ok, r.Message); Assert.Equal("Connected", r.Message);
        Assert.False(string.IsNullOrEmpty(r.Version)); Assert.Equal("master", r.Database); Assert.False(string.IsNullOrEmpty(r.Login)); Assert.Equal(1, r.Attempts);
        Assert.Equal("SQL Server", r.Platform);
    }

    [Fact]
    public async Task A_refused_connection_fails_fast_with_a_readable_reason_after_one_retry()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await ConnectionChecker.TestAsync(new SqlConnectionStringBuilder("Server=127.0.0.1,1;User Id=x;Password=y;Encrypt=false"), default, retries: 1, pauseMs: 50);
        Assert.False(r.Ok); Assert.Contains("Could not reach the server", r.Message); Assert.Equal(2, r.Attempts);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(25));
    }

    [Fact]
    public async Task A_bad_login_is_not_retried_and_says_so()
    {
        var r = await ConnectionChecker.TestAsync(new SqlConnectionStringBuilder(@"Server=(localdb)\MSSQLLocalDB;User Id=nobody;Password=wrong1234;Encrypt=false"), default, pauseMs: 50);
        Assert.False(r.Ok); Assert.Equal(1, r.Attempts);    // a refused login will not get better by asking again
        Assert.DoesNotContain("wrong1234", r.Message);          // never echo the password
    }

    [Fact]
    public void Only_network_level_errors_count_as_transient()
    {
        Assert.False(ConnectionChecker.IsTransient(new InvalidOperationException("x")));
        Assert.True(ConnectionChecker.IsTransient(new TimeoutException()));
    }
}
