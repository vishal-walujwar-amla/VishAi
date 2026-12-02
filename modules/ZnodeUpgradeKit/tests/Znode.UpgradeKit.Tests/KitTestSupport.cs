using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.Integration;
using Xunit;

namespace Znode.UpgradeKit.Tests;

/// <summary>LocalDB as a sysadmin; tests that need it return early when it is not installed.</summary>
internal static class LocalDbAudit
{
    public const string Master = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=20";
    public static readonly bool Available = Probe();

    private static bool Probe()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var c = new SqlConnection(Master); c.Open();
            using var cmd = new SqlCommand("SELECT IS_SRVROLEMEMBER('sysadmin')", c);
            return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
        }
        catch { return false; }
    }
}

/// <summary>Hangfire client that records jobs instead of running them.</summary>
public sealed class FakeJobs : IBackgroundJobClient
{
    public List<Job> Created { get; } = new();
    public List<IState> States { get; } = new();
    public Action<Job>? OnCreate { get; set; }
    public string Create(Job job, IState state) { Created.Add(job); States.Add(state); OnCreate?.Invoke(job); return Created.Count.ToString(); }
    public bool ChangeState(string jobId, IState state, string expectedState) => true;
}

[CollectionDefinition("LocalDb", DisableParallelization = true)]
public sealed class LocalDbCollection { }

/// <summary>The kit's services as <see cref="ZukServiceCollectionExtensions.AddZnodeUpgradeKit"/> wires them, minus Hangfire and pages, on a scratch database.</summary>
internal static class KitServices
{
    /// <summary>Configured connections every fixture gets: <c>s:local</c> (Allow changes on) and <c>s:locked</c> (off), both LocalDB.</summary>
    public static List<ZukConfiguredConnection> Connections() => new()
    {
        new() { Key = "local", Name = "LocalDB", ConnectionString = LocalDbAudit.Master, AllowChanges = true },
        new() { Key = "locked", Name = "LocalDB read-only", ConnectionString = LocalDbAudit.Master, AllowChanges = false },
    };

    public static ServiceCollection Base(string appCs, IBackgroundJobClient jobs, ConnectionProtector protector)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.Configure<ZukOptions>(o => { o.ConnectionString = appCs; o.Connections = Connections(); });
        s.AddDbContext<ZukDbContext>(o => o.UseSqlServer(appCs, sql => sql.EnableRetryOnFailure(5)));   // a transaction must go through the execution strategy
        s.AddSingleton(protector);
        s.AddSingleton(jobs);
        s.AddSingleton<OperationTracker>();
        s.AddScoped<IZukConnectionSource, ZukConnectionStore>();
        s.AddScoped<EndpointResolver>();
        s.AddScoped<ZukAuditor>();
        s.AddScoped<IZukMailer, EmailSender>();
        s.AddSingleton<IZukUserDirectory, ZukUserDirectory>();
        return s;
    }

    public static ConnectionProtector NewProtector() => new(new EphemeralDataProtectionProvider());
}
