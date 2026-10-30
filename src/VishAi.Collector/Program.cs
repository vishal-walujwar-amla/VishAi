using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Dba;
using ReportScheduler.Services.Monitoring;

// ======================================================================================================================================
// VishAI collector worker.
//
// Runs the DBA Intelligence collectors, the rules and the incident sweep for the connections in the pools named in Dba:Pools, and nothing else.
// Put it next to servers the main app cannot reach (another network, another region, behind a firewall): it only needs
//   - the same ConnectionStrings:SchedulerDb as the main app (it reads connections and writes findings there),
//   - a network path to the servers it monitors.
// Connection strings are decrypted with the Data Protection keys the main app keeps in the same database, so no secret is copied around.
// Several workers can serve one pool: each run is claimed with a lease, so none repeats work.
// ======================================================================================================================================

var builder = WebApplication.CreateBuilder(args);
var cs = builder.Configuration.GetConnectionString("SchedulerDb") ?? throw new InvalidOperationException("ConnectionStrings:SchedulerDb is not configured.");

builder.Services.Configure<MonitorOptions>(builder.Configuration.GetSection("Monitor"));
builder.Services.Configure<DbaOptions>(o =>
{
    builder.Configuration.GetSection(DbaOptions.Section).Bind(o);
    o.RunCollectors = true;
    if (builder.Configuration["Dba:RunDispatcher"] is null) o.RunDispatcher = false;      // a collector worker does not send notifications unless told to
});
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlServer(cs, sql => sql.EnableRetryOnFailure(5)));
builder.Services.AddDataProtection().SetApplicationName("ReportScheduler").PersistKeysToDbContext<AppDbContext>();   // same name and store as the main app
builder.Services.AddSingleton<ConnectionProtector>();
builder.Services.AddSingleton<MonitorTargets>();
builder.Services.AddScoped<EmailSender>();
builder.Services.AddScoped<DbaPolicyService>();
builder.Services.AddScoped<DbaStatusService>();
builder.Services.AddScoped<DbaCollectionService>();
builder.Services.AddScoped<DbaIncidentManager>();
builder.Services.AddScoped<DbaEvaluationService>();
builder.Services.AddScoped<DbaOutboxDispatcher>();
builder.Services.AddScoped<DbaDigestService>();
builder.Services.AddHttpClient("dba-notify", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<INotificationProvider, EmailNotificationProvider>();
builder.Services.AddScoped<INotificationProvider, WhatsAppNotificationProvider>();
builder.Services.AddScoped<INotificationProvider, SmsNotificationProvider>();
builder.Services.AddSingleton<DbaScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DbaScheduler>());
builder.Services.AddHostedService<DbaDispatcherService>();

var app = builder.Build();

// The main app owns the schema. A collector that starts against an older schema would fail on every run, so say so and stop.
await using (var conn = new SqlConnection(cs))
{
    await conn.OpenAsync();
    await using var cmd = new SqlCommand("IF OBJECT_ID('rpt.SchemaMigrations') IS NULL SELECT CAST(NULL AS nvarchar(100)) ELSE SELECT Id FROM rpt.SchemaMigrations", conn);
    var applied = new HashSet<string>();
    await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) if (!r.IsDBNull(0)) applied.Add(r.GetString(0));
    var missing = DbaMigrations.All.Select(m => m.Id).Where(id => !applied.Contains(id)).ToList();
    if (missing.Count > 0)
    {
        app.Logger.LogCritical("The application database has not been migrated to this version (missing: {Missing}). Start the main app (or the same version of it) once, then start this worker.", string.Join(", ", missing));
        return 2;
    }
}
var opt = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DbaOptions>>().Value;
app.Logger.LogInformation("VishAI collector worker starting. Pools: {Pools}. Dispatcher: {Dispatcher}.", string.Join(",", DbaScheduler.PoolsOf(opt.Pools)), opt.RunDispatcher);

// A health probe for the platform that hosts the worker (service, container, systemd watchdog). No secrets.
app.MapGet("/healthz", async (AppDbContext db, CancellationToken ct) =>
{
    var id = string.IsNullOrWhiteSpace(opt.WorkerId) ? $"{Environment.MachineName}:{Environment.ProcessId}" : opt.WorkerId;
    var w = await db.DbaWorkers.AsNoTracking().FirstOrDefaultAsync(x => x.WorkerId == id, ct);
    var alive = w is not null && (DateTime.UtcNow - w.LastSeenUtc).TotalSeconds < Math.Max(30, opt.WorkerDeadAfterSeconds);
    return alive ? Results.Ok(new { status = "ok", pools = DbaScheduler.PoolsOf(opt.Pools), lastSeenUtc = w!.LastSeenUtc }) : Results.Json(new { status = "no recent heartbeat" }, statusCode: 503);
});
app.Run();
return 0;
