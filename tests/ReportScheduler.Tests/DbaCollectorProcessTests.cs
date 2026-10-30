using System.Diagnostics;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

/// <summary>Starts the real VishAi.Collector process against a scratch application database and checks what it does and does not do.</summary>
[Collection("LocalDb")]
public class DbaCollectorProcessTests : IAsyncLifetime
{
    private readonly DbaKit _k = new();
    public Task InitializeAsync() => _k.InitializeAsync();
    public Task DisposeAsync() => _k.DisposeAsync();

    private static string CollectorDll() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "VishAi.Collector", "bin", "Debug", "net10.0", "VishAi.Collector.dll"));

    private static Process Start(string connectionString, string pools, string workerId)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{CollectorDll()}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["ConnectionStrings__SchedulerDb"] = connectionString; psi.Environment["Dba__Pools"] = pools; psi.Environment["Dba__PollSeconds"] = "2"; psi.Environment["Dba__WorkerId"] = workerId;
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0"; psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production"; psi.Environment["DOTNET_ENVIRONMENT"] = "Production";
        var p = Process.Start(psi)!;
        // Drain the output as it comes: a child whose redirected pipe fills up blocks on its next log line.
        p.OutputDataReceived += (sender, e) => { if (e.Data is not null) Output.Enqueue(e.Data); while (Output.Count > 300) Output.TryDequeue(out string? dropped); };
        p.ErrorDataReceived += (sender, e) => { if (e.Data is not null) Output.Enqueue(e.Data); while (Output.Count > 300) Output.TryDequeue(out string? dropped); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        return p;
    }

    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Output = new();
    private static string Log() => string.Join(Environment.NewLine, Output.TakeLast(40));

    [LocalDbFact]
    public async Task The_collector_process_serves_only_its_pool_and_reports_a_heartbeat()
    {
        Assert.True(File.Exists(CollectorDll()), "collector not built: " + CollectorDll());
        // connection strings must be protected with the same key store the collector reads (the application database)
        var sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseSqlServer(_k.Cs)).AddDataProtection().SetApplicationName("ReportScheduler").PersistKeysToDbContext<AppDbContext>().Services.BuildServiceProvider();
        var protector = new ConnectionProtector(sp.GetRequiredService<IDataProtectionProvider>());
        int mine, theirs;
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cs = LocalDbAudit.Master + ";Initial Catalog=master";
            var a = new TargetDatabase { Name = "in-dc2", ConnectionStringProtected = protector.Protect(cs), IsActive = true };
            var b = new TargetDatabase { Name = "in-default", ConnectionStringProtected = protector.Protect(cs), IsActive = true };
            db.TargetDatabases.AddRange(a, b); await db.SaveChangesAsync();
            db.DbaTargetProfiles.AddRange(new DbaTargetProfile { TargetId = a.Id, MonitoringEnabled = true, Environment = "Development", CollectorPool = "dc2" }, new DbaTargetProfile { TargetId = b.Id, MonitoringEnabled = true, Environment = "Development", CollectorPool = "default" });
            await db.SaveChangesAsync(); mine = a.Id; theirs = b.Id;
        }

        using var proc = Start(_k.Cs, "dc2", "test-collector-dc2");
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(100);
            DbaWorker? worker = null; int runs = 0;
            while (DateTime.UtcNow < deadline && !proc.HasExited)
            {
                await Task.Delay(2000);
                worker = await _k.Q(db => db.DbaWorkers.FirstOrDefaultAsync(w => w.WorkerId == "test-collector-dc2"));
                runs = await _k.Q(db => db.DbaCollectorRuns.CountAsync(r => r.TargetId == mine && r.Status == "Ok"));
                var inventoryDone = await _k.Q(db => db.DbaCollectorRuns.AnyAsync(r => r.TargetId == mine && r.Collector == Collectors.Inventory));
                if (worker is not null && runs >= 4 && inventoryDone) break;
            }
            Assert.False(proc.HasExited, "collector exited early: " + Log());
            Assert.True(worker is not null, "no heartbeat; collector log: " + Log());
            Assert.Equal("dc2", worker!.Pools); Assert.Equal("Collector", worker.Role); Assert.True((DateTime.UtcNow - worker.LastSeenUtc).TotalSeconds < 30);
            Assert.True(runs >= 4, "runs completed for the dc2 connection: " + runs);
            Assert.Contains(await _k.Q(db => db.DbaCollectorRuns.Where(r => r.TargetId == mine).Select(r => r.Collector).Distinct().ToListAsync()), c => c == Collectors.Inventory);
            // the connection in another pool was left alone
            Assert.Empty(await _k.Q(db => db.DbaCollectorRuns.Where(r => r.TargetId == theirs).ToListAsync()));
            Assert.NotNull(await _k.Q(db => db.DbaTargetInfos.FirstOrDefaultAsync(i => i.TargetId == mine)));       // discovery ran through the encrypted connection string
            Assert.Null(await _k.Q(db => db.DbaTargetInfos.FirstOrDefaultAsync(i => i.TargetId == theirs)));
            // no notifications are sent by a collector worker unless asked: nothing was dispatched
            Assert.Empty(await _k.Q(db => db.DbaDeliveryAttempts.ToListAsync()));
        }
        finally { try { proc.Kill(entireProcessTree: true); } catch { } SqlConnection.ClearAllPools(); }
    }

    [LocalDbFact]
    public async Task The_collector_refuses_to_start_against_a_database_that_has_not_been_migrated()
    {
        Assert.True(File.Exists(CollectorDll()));
        var name = "VishAiNoMig_" + Guid.NewGuid().ToString("N")[..8];
        await using (var c = new SqlConnection(LocalDbAudit.Master)) { await c.OpenAsync(); await using var cmd = new SqlCommand($"CREATE DATABASE [{name}]", c); await cmd.ExecuteNonQueryAsync(); }
        try
        {
            using var proc = Start(LocalDbAudit.Master + ";Initial Catalog=" + name, "default", "nomig");
            Assert.True(proc.WaitForExit(60000), "the collector should stop by itself");
            Assert.Equal(2, proc.ExitCode);
            await Task.Delay(500); Assert.Contains("not been migrated", Log());
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
            await using var cmd = new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];", c); try { await cmd.ExecuteNonQueryAsync(); } catch { }
        }
    }
}
