using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Dba;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Tests;

/// <summary>Notification provider whose outcome the test controls.</summary>
public sealed class FakeNotificationProvider : INotificationProvider
{
    public FakeNotificationProvider(string kind = "Email") => Kind = kind;
    public string Kind { get; }
    public Func<DbaOutbox, SendResult> Behavior { get; set; } = _ => new SendResult(true);
    public List<DbaOutbox> Sent { get; } = new();
    public Task<SendResult> SendAsync(DbaNotificationChannel channel, string? secret, DbaOutbox message, CancellationToken ct)
    {
        var r = Behavior(message);
        if (r.Success) Sent.Add(message);
        return Task.FromResult(r);
    }
}

/// <summary>A scratch application database with the real schema and the real DBA services wired up.</summary>
public sealed class DbaKit : IAsyncLifetime
{
    public static readonly DateTime Now = new(2026, 10, 26, 10, 0, 0, DateTimeKind.Utc);          // Monday
    public static readonly DateTime SunFull = new(2026, 10, 25, 2, 0, 0, DateTimeKind.Utc);
    public string DbName { get; } = "VishAiDbaTest_" + Guid.NewGuid().ToString("N")[..8];
    public string Cs => LocalDbAudit.Master + ";Initial Catalog=" + DbName;
    public ServiceProvider Sp = null!;
    public FakeNotificationProvider Fake { get; } = new();
    public FakeNotificationProvider FakePhone { get; } = new("WhatsApp");
    public ConnectionProtector Protector { get; } = new(new EphemeralDataProtectionProvider());

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await using (var c = new SqlConnection(LocalDbAudit.Master)) { await c.OpenAsync(); await using var cmd = new SqlCommand($"CREATE DATABASE [{DbName}]", c); await cmd.ExecuteNonQueryAsync(); }
        await DbBootstrapper.EnsureSchemaAsync(Cs, NullLogger.Instance);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = Cs }).Build();
        var s = new ServiceCollection();
        s.AddSingleton<IConfiguration>(cfg);
        s.AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs));
        s.Configure<DbaOptions>(_ => { });
        s.Configure<MonitorOptions>(_ => { });
        s.AddSingleton(Protector);
        s.AddSingleton<MonitorTargets>();
        s.AddScoped<DbaStatusService>(); s.AddScoped<DbaDigestService>(); s.AddScoped<DbaPolicyService>(); s.AddScoped<DbaCollectionService>(); s.AddScoped<DbaIncidentManager>(); s.AddScoped<DbaEvaluationService>(); s.AddScoped<DbaOutboxDispatcher>();
        s.AddSingleton<INotificationProvider>(Fake);
        s.AddSingleton<INotificationProvider>(FakePhone);
        Sp = s.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        Sp?.Dispose();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        try { await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync(); await using var cmd = new SqlCommand($"ALTER DATABASE [{DbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DbName}];", c); await cmd.ExecuteNonQueryAsync(); } catch { }
    }

    public AsyncServiceScope Scope() => Sp.CreateAsyncScope();

    public async Task<int> SeedTargetAsync(string platform = PlatformClass.OnPrem, string env = "Production", bool enabled = true, string? connectionString = null, string name = "TestSrv")
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var t = new TargetDatabase { Name = name, ConnectionStringProtected = Protector.Protect(connectionString ?? "Server=nowhere.invalid;Database=master;User ID=x;Password=y;Connect Timeout=3"), IsActive = true };
        db.TargetDatabases.Add(t); await db.SaveChangesAsync();
        db.DbaTargetProfiles.Add(new DbaTargetProfile { TargetId = t.Id, MonitoringEnabled = enabled, Environment = env, ScheduleTimeZoneId = "UTC" });
        db.DbaTargetInfos.Add(new DbaTargetInfo { TargetId = t.Id, PlatformClass = platform, ServerUtcOffsetMinutes = 0, ProductMajor = 15, ServerName = name });
        await db.SaveChangesAsync();
        return t.Id;
    }

    public async Task SeedRunAsync(int tid, string collector, DateTime at, string status = "Ok", string? error = null)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.DbaCollectorRuns.Add(new DbaCollectorRun { TargetId = tid, Collector = collector, StartedUtc = at, Status = status, Completeness = status == "Ok" ? "Full" : "None", Error = error });
        await db.SaveChangesAsync();
    }

    public async Task SeedDatabaseAsync(int tid, string name = "Sales", string rm = "FULL", bool horizon = true)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.DbaDatabases.Add(new DbaDatabase { TargetId = tid, Name = name, State = "ONLINE", RecoveryModel = rm, CreateDateServer = new DateTime(2026, 1, 1), IsSystem = false, Included = true });
        if (horizon && !await db.DbaMetricSamples.AnyAsync(m => m.TargetId == tid && m.Metric == "backup.history_horizon"))
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "backup.history_horizon", Scope = "", Value = new DateTimeOffset(new DateTime(2026, 10, 18, 0, 0, 0, DateTimeKind.Utc)).ToUnixTimeSeconds(), CollectedUtc = Now });
        await db.SaveChangesAsync();
    }

    /// <summary>Previous Sunday's full, optionally this Sunday's, diffs every 3 h since, logs every 5 min until <paramref name="logsUntil"/>.</summary>
    public async Task SeedBackupsAsync(int tid, string dbName = "Sales", bool thisSundayFull = true, DateTime? logsUntil = null)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = 0;
        DbaBackupObservation O(string type, DateTime start, int mins, decimal first, decimal last, decimal ckpt = 0, decimal diffBase = 0) => new()
        {
            TargetId = tid, DatabaseName = dbName, BackupSetId = ++id, Type = type, StartUtc = start, FinishUtc = start.AddMinutes(mins), StartLocal = start, FinishLocal = start.AddMinutes(mins),
            FirstLsn = first, LastLsn = last, CheckpointLsn = ckpt, DatabaseBackupLsn = ckpt, DifferentialBaseLsn = diffBase == 0 ? null : diffBase, PhysicalDevice = "D:\\Backup\\" + dbName + ".bak"
        };
        db.DbaBackupObservations.Add(O("D", new DateTime(2026, 10, 18, 2, 0, 0, DateTimeKind.Utc), 30, 100, 200, 90));
        if (thisSundayFull) db.DbaBackupObservations.Add(O("D", SunFull, 30, 100, 200, 190));
        for (var t = new DateTime(2026, 10, 25, 3, 0, 0, DateTimeKind.Utc); t <= Now; t = t.AddHours(3)) db.DbaBackupObservations.Add(O("I", t, 3, 210, 250, 240, thisSundayFull ? 190m : 90m));
        decimal lsn = 300;
        for (var t = new DateTime(2026, 10, 25, 2, 35, 0, DateTimeKind.Utc); t <= (logsUntil ?? Now); t = t.AddMinutes(5)) { db.DbaBackupObservations.Add(O("L", t, 1, lsn, lsn + 10)); lsn += 10; }
        await db.SaveChangesAsync();
    }

    public async Task<int> SeedRouteAsync(string minSeverity = "Warning", string recipients = "dba@example.test", int escalateAfter = 0)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ch = new DbaNotificationChannel { Kind = "Email", Name = "Test email", ConfigJson = "{\"UseAppSmtp\":true}" };
        db.DbaNotificationChannels.Add(ch); await db.SaveChangesAsync();
        db.DbaRoutingRules.Add(new DbaRoutingRule { Name = "all", MinSeverity = minSeverity, ChannelId = ch.Id, Recipients = recipients, EscalateAfterMinutes = escalateAfter, EscalationRecipients = "oncall@example.test" });
        await db.SaveChangesAsync();
        return ch.Id;
    }

    public async Task Eval(int tid, string family, DateTime now)
    {
        using var scope = Scope();
        await scope.ServiceProvider.GetRequiredService<DbaEvaluationService>().EvaluateAsync(tid, family, now, default);
    }

    public async Task<T> Q<T>(Func<AppDbContext, Task<T>> f) { using var scope = Scope(); return await f(scope.ServiceProvider.GetRequiredService<AppDbContext>()); }
}
