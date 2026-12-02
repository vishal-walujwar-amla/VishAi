using Hangfire;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.PostMigration;
using Znode.UpgradeKit.ScriptJobs;
using Znode.UpgradeKit.ZnodeUpgrade;

namespace Znode.UpgradeKit.Integration;

/// <summary>
/// Plugging the kit into an ASP.NET Core application:
/// <code>
/// builder.Services.AddZnodeUpgradeKit(builder.Configuration);           // services, database, Hangfire, pages
/// ...
/// app.UseAuthentication(); app.UseAuthorization();
/// app.MapRazorPages();                                                   // the kit's pages are Razor Pages in area "ZnodeUpgrade"
/// app.MapZnodeUpgradeKit();                                              // the JSON APIs
/// </code>
/// </summary>
public static class ZukServiceCollectionExtensions
{
    public static IServiceCollection AddZnodeUpgradeKit(this IServiceCollection services, IConfiguration configuration, Action<ZukOptions>? configure = null)
    {
        var section = configuration.GetSection(ZukOptions.Section);
        services.Configure<ZukOptions>(section);
        if (configure is not null) services.PostConfigure(configure);
        services.Configure<ZupOptions>(section.GetSection("Upgrade"));

        // The values needed while registering (connection string, Hangfire mode, schema) are read once here.
        var o = section.Get<ZukOptions>() ?? new ZukOptions();
        configure?.Invoke(o);
        if (string.IsNullOrWhiteSpace(o.ConnectionString)) o.ConnectionString = configuration.GetConnectionString("ZnodeUpgradeKit");
        if (string.IsNullOrWhiteSpace(o.ConnectionString))
            throw new InvalidOperationException("ZnodeUpgradeKit:ConnectionString (or ConnectionStrings:ZnodeUpgradeKit) is not set: the kit needs a SQL Server database for its tables.");
        ZukMigrations.CheckSchema(o.Schema);
        var cs = o.ConnectionString;
        services.PostConfigure<ZukOptions>(x => { if (string.IsNullOrWhiteSpace(x.ConnectionString)) x.ConnectionString = cs; });

        // Startup work (migrations, recurring job sync) is registered first, so it runs before Data Protection loads its keys
        // and before Hangfire's server takes jobs (hosted services start in registration order).
        services.AddHostedService<ZukStartup>();

        services.AddDbContext<ZukDbContext>(db => db.UseSqlServer(cs, sql => sql.EnableRetryOnFailure()));

        // ---- integration points (a host may register its own before or after this call; TryAdd keeps the host's)
        services.TryAddScoped<IZukConnectionSource, ZukConnectionStore>();
        services.TryAddScoped<IZukMailer, EmailSender>();
        services.TryAddSingleton<IZukUserDirectory, ZukUserDirectory>();
        services.TryAddSingleton<OperationTracker>();
        services.AddScoped<ConnectionProtector>();
        services.AddScoped<EndpointResolver>();
        services.AddScoped<ZukAuditor>();

        var dp = services.AddDataProtection();
        if (o.PersistDataProtectionKeys) dp.PersistKeysToDbContext<ZukDbContext>();

        // ---- the three modules (same registrations as in VishAi)
        services.AddScoped<ZupService>();
        services.AddScoped<ZupJob>();
        services.AddScoped<ZupDbOps>();
        services.AddScoped<ZupDbOpJob>();
        services.AddScoped<ZupProjects>();
        services.AddSingleton<PmMenuCache>();
        services.AddScoped<PmService>();
        services.AddScoped<PmJob>();
        services.AddScoped<SjService>();
        services.AddScoped<SjRunner>();

        if (string.Equals(o.Hangfire, "Own", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHangfire(h => h
                .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                .UseSimpleAssemblyNameTypeSerializer()
                .UseRecommendedSerializerSettings()
                .UseSqlServerStorage(cs, new SqlServerStorageOptions { SchemaName = o.HangfireSchema, PrepareSchemaIfNecessary = true, QueuePollInterval = TimeSpan.FromSeconds(5) }));
            services.AddHangfireServer(s => { s.WorkerCount = Math.Max(1, o.HangfireWorkers); s.ServerName = "ZnodeUpgradeKit-" + Environment.MachineName; });
        }

        // Every kit page needs a signed-in person; each page and API then checks the exact right.
        services.AddRazorPages(p => p.Conventions.AuthorizeAreaFolder("ZnodeUpgrade", "/"));
        return services;
    }

    /// <summary>Maps the kit's JSON APIs (/api/znode-upgrade, /api/post-migration, /api/script-jobs, /api/zuk). The host maps the Razor Pages itself (app.MapRazorPages()).</summary>
    public static WebApplication MapZnodeUpgradeKit(this WebApplication app)
    {
        ZukAccess.Configure(app.Services.GetRequiredService<IOptions<ZukOptions>>().Value);
        app.MapZnodeUpgradeApi();
        app.MapPostMigrationApi();
        app.MapScriptJobsApi();
        app.MapZukApi();
        return app;
    }
}

/// <summary>Applies the kit's migrations and registers the approved scheduled script jobs with Hangfire.</summary>
internal sealed class ZukStartup : IHostedService
{
    private readonly IServiceProvider _sp; private readonly ILogger<ZukStartup> _log; private readonly ZukOptions _o;
    public ZukStartup(IServiceProvider sp, ILogger<ZukStartup> log, IOptions<ZukOptions> o) { _sp = sp; _log = log; _o = o.Value; }

    public async Task StartAsync(CancellationToken ct)
    {
        ZukAccess.Configure(_o);
        if (_o.ApplyMigrationsOnStart) await ZukMigrations.ApplyAsync(_o.ConnectionString!, _o.Schema, _log, ct);
        try
        {
            using var scope = _sp.CreateScope();
            await scope.ServiceProvider.GetRequiredService<SjService>().SyncAllAsync(ct);
        }
        catch (Exception ex) { _log.LogWarning(ex, "ZnodeUpgradeKit: scheduled script jobs could not be registered with Hangfire at start."); }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
