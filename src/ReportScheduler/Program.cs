using ReportScheduler.Services.Toolkit;
using Hangfire;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Performance;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;
using ReportScheduler.Services.Monitoring.Audit;
using ReportScheduler.Services.Monitoring.Alerts;
using ReportScheduler.Services.Monitoring.Actions;
using ReportScheduler.Services.Insights;
using ReportScheduler.Services.Users;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);   // do not advertise the server software
builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(_ => { });
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);   // a malformed request is a plain 400, never a page of stack trace

// Account administration from the command line (provision / reset-password / verify / hash-password), then exit. See AdminCli.
if (AdminCli.Handles(args)) return await AdminCli.RunAsync(args, builder.Configuration.GetConnectionString("SchedulerDb"));

var schedulerDb = builder.Configuration.GetConnectionString("SchedulerDb")
    ?? throw new InvalidOperationException("ConnectionStrings:SchedulerDb is not configured.");
// The app's own sessions carry the name "VishAi" so monitoring (Database traffic, sessions, open transactions) can leave them out.
// A name someone configured is kept.
schedulerDb = ReportScheduler.Services.Monitoring.Traffic.TrafficPlaces.WithAppName(schedulerDb, "VishAi");
builder.Configuration["ConnectionStrings:SchedulerDb"] = schedulerDb;

// ---- Options ----
builder.Services.Configure<ReportingOptions>(builder.Configuration.GetSection("Reporting"));
builder.Services.Configure<BackupOptions>(builder.Configuration.GetSection("Backup"));
builder.Services.Configure<MonitorOptions>(builder.Configuration.GetSection("Monitor"));
builder.Services.Configure<ReportScheduler.Services.Monitoring.Traffic.TrafficOptions>(builder.Configuration.GetSection("Traffic"));
builder.Services.Configure<ReportScheduler.Services.Monitoring.Web.WebOptions>(builder.Configuration.GetSection("WebTraffic"));

// ---- Data (scheduler's own Azure SQL database) ----
builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseSqlServer(schedulerDb, sql => sql.EnableRetryOnFailure(5)));

// Encryption keys for stored connection strings are kept in the scheduler DB,
// so they survive restarts, redeploys and scale-out.
builder.Services.AddDataProtection()
    .SetApplicationName("ReportScheduler")
    .PersistKeysToDbContext<AppDbContext>();

// ---- Hangfire (job storage lives in the same Azure SQL database, schema [HangFire]) ----
builder.Services.AddHangfire(cfg => cfg
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(
        () => new Microsoft.Data.SqlClient.SqlConnection(schedulerDb),
        new SqlServerStorageOptions
        {
            SchemaName = "HangFire",
            PrepareSchemaIfNecessary = true,
            QueuePollInterval = TimeSpan.FromSeconds(15),
            CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
            SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),   // a job whose server died is picked up again after ~5 min
            UseRecommendedIsolationLevel = true,
            DisableGlobalLocks = true
        }));

builder.Services.AddHangfireServer(o =>
{
    o.WorkerCount = Math.Max(1, builder.Configuration.GetValue("Reporting:WorkerCount", 5));
    o.ServerName = $"{Environment.MachineName}-reports";
    o.ShutdownTimeout = TimeSpan.FromSeconds(35);
});
// Azure Storage runs have their own workers: a bulk delete can take hours and must never hold the workers reports, backups and upgrades need,
// and a dry run must not wait behind deletes either.
builder.Services.AddHangfireServer(o =>
{
    o.Queues = new[] { ReportScheduler.Services.AzureStorage.AzsJobService.ScanQueue };
    o.WorkerCount = Math.Clamp(builder.Configuration.GetValue("AzureStorage:ScanWorkers", 6), 1, 32);
    o.ServerName = $"{Environment.MachineName}-storage";
    o.ShutdownTimeout = TimeSpan.FromSeconds(35);
});
builder.Services.AddHangfireServer(o =>
{
    o.Queues = new[] { ReportScheduler.Services.AzureStorage.AzsJobService.DeleteQueue };
    o.WorkerCount = Math.Clamp(builder.Configuration.GetValue("AzureStorage:DeleteWorkers", 8), 1, 32);
    o.ServerName = $"{Environment.MachineName}-storage-delete";
    o.ShutdownTimeout = TimeSpan.FromSeconds(35);
});

// ---- App services ----
builder.Services.AddSingleton<ConnectionProtector>();
builder.Services.AddSingleton<ReportRenderer>();
builder.Services.AddScoped<ReportExecutor>();
builder.Services.AddScoped<EmailSender>();
builder.Services.AddScoped<ReportJob>();
builder.Services.AddSingleton<ISqlBackupRunner, SqlBackupRunner>();
builder.Services.AddScoped<BackupJob>();
builder.Services.AddScoped<ScheduleManager>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddMemoryCache();
builder.Services.AddVishAiPerformance();   // compression, static-file caching, slow-request log (Services/Performance)
// Every account, admin included, is a row in rpt.AppUsers; there is no configuration sign-in path (see AdminProvisioner / AdminCli).
builder.Services.AddScoped<UserService>();
builder.Services.AddScoped<AccountLinks>();
builder.Services.AddSingleton<VishAi.Brain.WebFetcher>(_ => new VishAi.Brain.WebFetcher());
builder.Services.AddSingleton<VishAi.Brain.IVishAiModel, ReportScheduler.Services.VishAiHost.AnthropicChatModel>();
builder.Services.AddSingleton<ReportScheduler.Services.VishAiHost.VishAiService>();
builder.Services.AddHttpClient("site24x7", c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<ReportScheduler.Services.Site24x7.Site24x7Service>();
// registered first: it listens to SqlClient, so it must exist before the pollers send their first statements
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Audit.OwnStatementLog>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReportScheduler.Services.Monitoring.Audit.OwnStatementLog>());
builder.Services.AddHostedService<ReportScheduler.Services.Site24x7.Site24x7Collector>();

// ---- Monitoring: fleet health polling, DBA panels, guarded query console, AI performance tuning ----
builder.Services.AddHttpClient("claude", c => c.Timeout = TimeSpan.FromSeconds(180));
builder.Services.AddSingleton<ClaudeClient>();
builder.Services.AddSingleton<OtherAiClient>();
builder.Services.AddSingleton<IClaudeClient, AiRouter>();
builder.Services.AddScoped<ReportScheduler.Services.Mcp.McpTokenService>();
builder.Services.AddSingleton<ReportScheduler.Services.Mcp.InternalApi>();   // Claude Desktop connector: runs VishAi endpoints for a token's owner   // Claude, Gemini or ChatGPT, by the model of the chosen service
builder.Services.AddSingleton<NetworkZones>();
builder.Services.AddSingleton<MonitorTargets>();
builder.Services.AddSingleton<MonitorService>();
builder.Services.AddSingleton<FleetState>();
builder.Services.AddSingleton<MonitorSettingsService>();
builder.Services.AddSingleton<MetricsStore>();
builder.Services.AddSingleton<AlertEngine>();
builder.Services.AddScoped<AlertNotifier>();
builder.Services.AddSingleton<AlertFixService>();
builder.Services.AddSingleton<ReportScheduler.Services.Sage.SageCatalog>();
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.ConnectionChecker>();
builder.Services.AddScoped<DbaActionService>();
builder.Services.AddScoped<DbaActionJob>();
builder.Services.AddSingleton<HealthCheckService>();
builder.Services.AddSingleton<DatabaseHealthService>();
builder.Services.AddScoped<DatabaseCpuService>();
builder.Services.Configure<ReportScheduler.Services.Dba.DbaOptions>(builder.Configuration.GetSection(ReportScheduler.Services.Dba.DbaOptions.Section));
builder.Services.AddScoped<ReportScheduler.Services.Dba.DbaPolicyService>();
builder.Services.AddScoped<ReportScheduler.Services.Dba.DbaStatusService>();
builder.Services.AddScoped<ReportScheduler.Services.Dba.DbaCollectionService>();
builder.Services.AddScoped<ReportScheduler.Services.Dba.DbaIncidentManager>();
builder.Services.AddScoped<ReportScheduler.Services.Dba.DbaEvaluationService>();
builder.Services.AddScoped<ReportScheduler.Services.Dba.DbaOutboxDispatcher>();
builder.Services.AddScoped<ReportScheduler.Services.Dba.DbaDigestService>();
builder.Services.AddScoped<ReportScheduler.Services.Dba.INotificationProvider, ReportScheduler.Services.Dba.EmailNotificationProvider>();
builder.Services.AddHttpClient("dba-notify", c => c.Timeout = TimeSpan.FromSeconds(30)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,   // a redirect could point at the internal network
    // The address is checked again when the connection is opened (after DNS), so a public-looking name that resolves to an internal address is refused.
    ConnectCallback = async (ctx, ct) =>
    {
        var ok = (await System.Net.Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct)).Where(VishAi.Brain.UrlGuard.IsPublic).ToArray();
        if (ok.Length == 0) throw new HttpRequestException("Blocked: that address points into a private or internal network.");
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
        try { await socket.ConnectAsync(ok, ctx.DnsEndPoint.Port, ct); return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true); } catch { socket.Dispose(); throw; }
    }
});
builder.Services.AddScoped<ReportScheduler.Services.Dba.INotificationProvider, ReportScheduler.Services.Dba.WhatsAppNotificationProvider>();
builder.Services.AddScoped<ReportScheduler.Services.Dba.INotificationProvider, ReportScheduler.Services.Dba.SmsNotificationProvider>();
builder.Services.AddSingleton<ReportScheduler.Services.Dba.DbaScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReportScheduler.Services.Dba.DbaScheduler>());
builder.Services.AddHostedService<ReportScheduler.Services.Dba.DbaDispatcherService>();
builder.Services.AddSingleton<FleetCollector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FleetCollector>());
// Database traffic: who connects to every monitored server, from where, and how much (Monitoring > Database traffic)
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Traffic.TrafficGeo>();
builder.Services.AddScoped<ReportScheduler.Services.Monitoring.Traffic.TrafficAnalyzer>();
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Traffic.TrafficCollector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReportScheduler.Services.Monitoring.Traffic.TrafficCollector>());
// Website traffic: the production webstores of every client (wbst_<client>_pr), their browsing hits and security findings.
builder.Services.AddHttpClient("web-traffic", c => c.Timeout = TimeSpan.FromSeconds(90));
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Web.WebSiteCache>();
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Web.WebHostPlaces>();
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Web.WebBeaconBuffer>();
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Web.WebIngestor>();
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Web.WebTrafficService>();
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Web.WebCollector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReportScheduler.Services.Monitoring.Web.WebCollector>());
builder.Services.AddHttpClient("traffic-geoip", c => c.Timeout = TimeSpan.FromMinutes(3));
builder.Services.AddScoped<MonitorAuditor>();
ReportScheduler.Services.Guardrails.AbuseLimits.AddAbuseLimits(builder.Services);
builder.Services.AddSingleton<ReportScheduler.Services.Guardrails.GuardState>();
builder.Services.AddScoped<ReportScheduler.Services.Guardrails.WriteGate>();
builder.Services.AddHostedService<ReportScheduler.Services.Guardrails.AuditSealer>();
builder.Services.AddScoped<QueryConsole>();
builder.Services.AddScoped<ReportScheduler.Services.Toolkit.ServerVault>();
builder.Services.AddScoped<ReportScheduler.Services.Toolkit.ToolkitStore>();
builder.Services.AddScoped<ReportScheduler.Services.Migration.MigrationStore>();
builder.Services.Configure<ReportScheduler.Services.Migration.MigrationOptions>(builder.Configuration.GetSection("Migration"));
builder.Services.AddScoped<ReportScheduler.Services.Migration.MigrationConnectionStore>();
builder.Services.AddScoped<ReportScheduler.Services.Migration.EndpointResolver>();
builder.Services.AddScoped<ReportScheduler.Services.Migration.MigrationService>();
builder.Services.AddScoped<ReportScheduler.Services.Migration.MigrationRecoveryService>();
builder.Services.AddScoped<ReportScheduler.Services.Migration.MigrationJob>();
builder.Services.AddScoped<ReportScheduler.Services.Etl.EtlStore>();
builder.Services.AddScoped<ReportScheduler.Services.Etl.CsvImportService>();
builder.Services.AddScoped<ReportScheduler.Services.Etl.CsvImportJob>();
builder.Services.AddScoped<ReportScheduler.Services.Etl.EtlScheduleService>();
builder.Services.AddScoped<ReportScheduler.Services.Etl.EtlScheduleJob>();
builder.Services.AddSingleton<ReportScheduler.Services.Operations.OperationTracker>(_ => new ReportScheduler.Services.Operations.OperationTracker());
builder.Services.AddScoped<AiConfig>();
builder.Services.AddScoped<TuningAdvisor>();
builder.Services.AddScoped<TuningJob>();
builder.Services.AddSingleton<ChangeAuditService>();
builder.Services.AddScoped<SecurityInvestigator>();
builder.Services.AddScoped<ReportScheduler.Services.Monitoring.Audit.InvestigationJob>();
builder.Services.AddSingleton<ReportScheduler.Services.Monitoring.Maintenance.MaintenanceScanner>();
builder.Services.AddScoped<ReportScheduler.Services.Monitoring.Maintenance.MaintenanceScanJob>();
builder.Services.AddScoped<ChangeAuditRunner>();
builder.Services.AddScoped<ChangeAuditJob>();

// ---- Insights: AI query assistant, data quality monitor, performance advisor ----
builder.Services.AddScoped<QueryAssistant>();
builder.Services.AddScoped<DataQualityService>();
builder.Services.AddScoped<PerformanceAdvisor>();
builder.Services.AddScoped<InsightJob>();

// ---- SQL Profiler, SP Diagnostics and reviewed fixes (deterministic, no AI) ----
builder.Services.Configure<ReportScheduler.Services.Profiler.ProfilerOptions>(builder.Configuration.GetSection("Profiler"));
builder.Services.AddScoped<ReportScheduler.Services.Profiler.ProfilerConnections>();
builder.Services.AddScoped<ReportScheduler.Services.Profiler.CaptureService>();
builder.Services.AddScoped<ReportScheduler.Services.Profiler.DiagnosticsService>();
builder.Services.AddScoped<ReportScheduler.Services.Profiler.FixService>();
builder.Services.AddScoped<ReportScheduler.Services.Profiler.FixTestRunner>();
builder.Services.AddScoped<ReportScheduler.Services.Profiler.ProfilerTestJob>();
builder.Services.AddHostedService<ReportScheduler.Services.Profiler.ProfilerCollector>();

// ---- ZnodeUpgrade from 9x to 10x: supplied upgrade scripts run in place, verified against ZnodeMultifront ----
builder.Services.Configure<ReportScheduler.Services.ZnodeUpgrade.ZupOptions>(builder.Configuration.GetSection("ZnodeUpgrade"));
builder.Services.AddScoped<ReportScheduler.Services.ZnodeUpgrade.ZupService>();
builder.Services.AddScoped<ReportScheduler.Services.ZnodeUpgrade.ZupJob>();
builder.Services.AddScoped<ReportScheduler.Services.ZnodeUpgrade.ZupDbOps>();
builder.Services.AddScoped<ReportScheduler.Services.ZnodeUpgrade.ZupDbOpJob>();
builder.Services.AddScoped<ReportScheduler.Services.ZnodeUpgrade.ZupProjects>();
// ---- Post 10x Migration: named menus of uploaded scripts, run on a chosen target (and source) database ----
builder.Services.AddSingleton<ReportScheduler.Services.PostMigration.PmMenuCache>();
builder.Services.AddScoped<ReportScheduler.Services.PostMigration.PmService>();
builder.Services.AddScoped<ReportScheduler.Services.PostMigration.PmJob>();
// ---- Scheduled script jobs (Migration menu): sequential T-SQL steps on added instances, cron or on demand ----
builder.Services.AddScoped<ReportScheduler.Services.ScriptJobs.SjService>();
builder.Services.AddScoped<ReportScheduler.Services.ScriptJobs.SjRunner>();
// ---- Azure Storage Command Center: storage accounts, explorer, backup retention, storage jobs (Hangfire), audit ----
builder.Services.Configure<ReportScheduler.Services.AzureStorage.AzureStorageOptions>(builder.Configuration.GetSection("AzureStorage"));
builder.Services.AddSingleton<ReportScheduler.Services.AzureStorage.IAzsStoreFactory, ReportScheduler.Services.AzureStorage.AzsStoreFactory>();
builder.Services.AddScoped<ReportScheduler.Services.AzureStorage.AzsService>();
builder.Services.AddScoped<ReportScheduler.Services.AzureStorage.AzsJobService>();
builder.Services.AddScoped<ReportScheduler.Services.AzureStorage.AzsMaintenance>();
builder.Services.AddScoped<ReportScheduler.Services.AzureStorage.AzsInsights>();
builder.Services.AddScoped<ReportScheduler.Services.Operations.JobMaintenance>();
builder.Services.AddScoped<ReportScheduler.Services.AzureStorage.AzsRunner>();

// Behind a reverse proxy (Azure App Service, Container Apps, nginx...) trust X-Forwarded-* so HTTPS detection and client IPs are correct.
// Opt-in on purpose: when the app faces clients directly (e.g. IIS with a public binding) a client could forge these headers
// to dodge the sign-in lockout. App Service for Linux sets ASPNETCORE_FORWARDEDHEADERS_ENABLED=true by itself.
var behindProxy = builder.Configuration.GetValue("Hosting:BehindProxy", false) ||
                  string.Equals(builder.Configuration["ASPNETCORE_FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase);
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
    // Hosting:KnownProxies (comma separated IPs) limits whose X-Forwarded-* headers are believed; without it any caller that can reach the app is
    // trusted, which is only safe when the app port is reachable by the proxy alone (e.g. the container bound to 127.0.0.1).
    foreach (var p in (builder.Configuration["Hosting:KnownProxies"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        if (System.Net.IPAddress.TryParse(p, out var ip)) o.KnownProxies.Add(ip);
});
// Outside Development every page and API call must arrive over HTTPS (directly, or through a proxy that says so in X-Forwarded-Proto).
// Hosting:RequireHttps=false turns it off, e.g. for a test rig without certificates. /healthz stays reachable for load-balancer probes.
var requireHttps = builder.Configuration.GetValue("Hosting:RequireHttps", !builder.Environment.IsDevelopment());
builder.Services.AddHsts(o => { o.MaxAge = TimeSpan.FromDays(365); });
builder.Services.AddAntiforgery(o =>
{
    o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
});
// Give a running backup time to record "Interrupted" when the host shuts down (Hangfire then re-queues it).
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(40));

// ---- Auth: simple admin login protects the panel and the Hangfire dashboard ----
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/Login";
        o.AccessDeniedPath = "/AccessDenied";
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        // A disabled, deleted or re-roled account is signed out within about 30 seconds, not when its cookie expires.
        o.Events.OnValidatePrincipal = async ctx =>
        {
            // Every cookie must name a database account; one without (issued to the old configuration administrator) is rejected.
            var uid = ctx.Principal?.FindFirst("uid")?.Value;
            var role = ctx.Principal?.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "";
            var stamp = ctx.Principal?.FindFirst("stamp")?.Value;
            var users = ctx.HttpContext.RequestServices.GetRequiredService<UserService>();
            if (!int.TryParse(uid, out var id) || !await users.IsStillValidAsync(id, role, stamp, ctx.HttpContext.RequestAborted))
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync();
                return;
            }
            // A custom role's permissions are re-read every half minute, so editing a role applies to people who are already signed in.
            if (ctx.Principal?.FindFirst("kind")?.Value == "custom")
            {
                var perms = await users.PermissionsOfAsync(role, ctx.HttpContext.RequestAborted);
                if (Permissions.Join(perms) != (ctx.Principal.FindFirst("perm")?.Value ?? ""))
                {
                    ctx.ReplacePrincipal(UserService.CustomPrincipal(id, ctx.Principal.Identity?.Name ?? "", ctx.Principal.FindFirst("display")?.Value ?? "", role, perms, stamp));
                    ctx.ShouldRenew = true;
                }
            }
        };
        // Pages are sent to the sign-in / access-denied pages; API calls get a plain 401 / 403 so the browser script can react (session.js).
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
        o.SlidingExpiration = true;
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.Name = "vishai.auth";
    });
builder.Services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole(Roles.Admin)));

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizeFolder("/");
    o.Conventions.AllowAnonymousToPage("/Index");        // only redirects: to /Login when signed out, to /Dashboard when signed in
    o.Conventions.AllowAnonymousToPage("/Login");
    o.Conventions.AllowAnonymousToPage("/Error");
    o.Conventions.AllowAnonymousToPage("/AccessDenied");
    o.Conventions.AllowAnonymousToPage("/Account/SetPassword");
    o.Conventions.AllowAnonymousToPage("/Account/Forgot");
    o.Conventions.AuthorizeFolder("/Admin", "Admin");
});

var app = builder.Build();

// Create the scheduler tables (idempotent) and register all enabled reports with Hangfire.
await DbBootstrapper.EnsureSchemaAsync(schedulerDb, app.Logger);
await AdminProvisioner.MigrateLegacyAsync(app.Services, builder.Configuration, app.Environment.IsDevelopment(), app.Logger);
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<ScheduleManager>().SyncAllAsync();
    try { await scope.ServiceProvider.GetRequiredService<ReportScheduler.Services.Etl.EtlScheduleService>().SyncAllAsync(CancellationToken.None); } catch (Exception ex) { app.Logger.LogWarning(ex, "ETL schedules could not be synchronised."); }
    try { await scope.ServiceProvider.GetRequiredService<ReportScheduler.Services.ScriptJobs.SjService>().SyncAllAsync(CancellationToken.None); } catch (Exception ex) { app.Logger.LogWarning(ex, "Script job schedules could not be synchronised."); }
    try { await scope.ServiceProvider.GetRequiredService<ReportScheduler.Services.AzureStorage.AzsJobService>().SyncAllAsync(CancellationToken.None); } catch (Exception ex) { app.Logger.LogWarning(ex, "Storage job schedules could not be synchronised."); }
}

if (behindProxy) app.UseForwardedHeaders();
app.UseVishAiTiming();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

if (requireHttps)
{
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.IsHttps || ctx.Request.Path.Equals("/healthz", StringComparison.OrdinalIgnoreCase)) { await next(); return; }
        // a call made on this machine itself (no proxy in between) never crosses a network, e.g. the local sign-in unlock
        if (ctx.Connection.RemoteIpAddress is { } rip && System.Net.IPAddress.IsLoopback(rip) && !ctx.Request.Headers.ContainsKey("X-Forwarded-For") && !ctx.Request.Headers.ContainsKey("X-Original-For")) { await next(); return; }
        // A page asked for over http is sent to the same address over https (the default port: an http port is never an https port).
        // Anything else is refused, so a form post or an API call is never accepted unencrypted.
        if ((HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) && ctx.Request.Host.HasValue)
        {
            ctx.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
            ctx.Response.Headers.Location = "https://" + ctx.Request.Host.Host + ctx.Request.PathBase + ctx.Request.Path + ctx.Request.QueryString;
            return;
        }
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsync("HTTPS is required.");
    });
}

app.Use(async (ctx, next) =>
{
    // Only the methods this app uses. TRACE/CONNECT and friends are not needed and only help an attacker probe.
    if (!(HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method) || HttpMethods.IsPost(ctx.Request.Method) || HttpMethods.IsPut(ctx.Request.Method)
          || HttpMethods.IsDelete(ctx.Request.Method) || HttpMethods.IsPatch(ctx.Request.Method) || HttpMethods.IsOptions(ctx.Request.Method)))
    { ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed; return; }
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "same-origin";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    h["Cross-Origin-Opener-Policy"] = "same-origin";
    h["X-Permitted-Cross-Domain-Policies"] = "none";
    // Where the browser may load things from. The pages use some inline script, so scripts cannot be locked to 'self' alone, but everything else is:
    // no plug-ins, no framing, no foreign forms or base tags, and data may only be sent back to this site.
    h["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; img-src 'self' data:; font-src 'self' https://cdn.jsdelivr.net data:; " +
        "connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; worker-src 'self'; manifest-src 'self'";
    // The Database traffic globe loads map tiles (NASA GIBS, OpenStreetMap or the configured tile server): only that page may reach
    // those hosts, and it sends its origin (never the path) as referrer, which the OpenStreetMap tile servers require.
    if (ctx.Request.Path.StartsWithSegments(ReportScheduler.Services.Monitoring.Traffic.TrafficMap.PagePath, StringComparison.OrdinalIgnoreCase)
        || ctx.Request.Path.StartsWithSegments(ReportScheduler.Services.Monitoring.Web.WebApi.PagePath, StringComparison.OrdinalIgnoreCase))
    {
        var map = ctx.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReportScheduler.Services.Monitoring.Traffic.TrafficOptions>>().Value;
        h["Content-Security-Policy"] = ReportScheduler.Services.Monitoring.Traffic.TrafficMap.Csp(h["Content-Security-Policy"].ToString(), ReportScheduler.Services.Monitoring.Traffic.TrafficMap.Hosts(map));
        h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    }
    if (!ctx.Request.Path.StartsWithSegments("/api")) h.CacheControl = ctx.Request.Path.StartsWithSegments("/css") || ctx.Request.Path.StartsWithSegments("/js") || ctx.Request.Path.StartsWithSegments("/img") || ctx.Request.Path.Value == "/sw.js" ? h.CacheControl : "no-store";
    await next();
});

// Local recovery: clears the sign-in lock of the running app. Only answers a request that really comes from this machine (no proxy header, loopback address).
app.MapPost("/_local/unlock-login", (HttpContext ctx, LoginThrottle throttle) =>
{
    // X-Original-For: the forwarded-headers middleware already replaced the address with one a proxy (or a client posing as one) supplied
    var local = ctx.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip) && !ctx.Request.Headers.ContainsKey("X-Forwarded-For") && !ctx.Request.Headers.ContainsKey("X-Original-For") && ctx.Request.Headers.ContainsKey(ReportScheduler.Services.Monitoring.MonitorApi.CsrfHeader);
    return local ? Results.Ok(new { cleared = throttle.Clear() }) : Results.NotFound();
}).AllowAnonymous();

app.UseHttpsRedirection();
app.UseVishAiCompression();
app.UseStaticFiles(Performance.StaticFiles());
app.UseRouting();
app.UseAuthentication();
// Guardrails: per-person rate limits, then the request header on every changing API call (one place for every API).
app.UseRateLimiter();
ReportScheduler.Services.Guardrails.AbuseLimits.UseRequestHeaderCheck(app);
// Viewers are read-only: the rules live in ViewerAccess (unit-tested). Checked for every request before any page or endpoint runs.
app.Use(async (ctx, next) =>
{
    var isOperator = ctx.User.IsInRole(Roles.Operator);
    var custom = ctx.User.FindFirst("kind")?.Value == "custom";
    var reqPath = ctx.Request.Path.Value ?? "/";
    var denied = custom ? !RoleAccess.IsAllowed(Permissions.Split(ctx.User.FindFirst("perm")?.Value), ctx.Request.Method, reqPath)
        : !(isOperator ? ViewerAccess.IsAllowedForOperator(ctx.Request.Method, reqPath) : ViewerAccess.IsAllowed(ctx.Request.Method, reqPath));
    if (ctx.User.Identity?.IsAuthenticated == true && (custom || ctx.User.IsInRole(Roles.Viewer) || isOperator) && denied)
    {
        if (ctx.Request.Path.StartsWithSegments("/api") || !HttpMethods.IsGet(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "Your account does not allow this action. Ask an administrator." });
        }
        else ctx.Response.Redirect("/AccessDenied");
        return;
    }
    await next();
});
app.UseAuthorization();

app.MapRazorPages();
// Health probe for the hosting platform (anonymous, no secrets): 200 when the scheduler database is reachable.
app.MapGet("/healthz", async (AppDbContext db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Ok(new { status = "ok" }) : Results.Json(new { status = "database unreachable" }, statusCode: 503))
    .AllowAnonymous();
app.MapBackupApi();
app.MapDashboardApi();
ReportScheduler.Services.Profiler.ProfilerApi.MapProfilerApi(app);
ReportScheduler.Services.ZnodeUpgrade.ZupApi.MapZnodeUpgradeApi(app);
ReportScheduler.Services.PostMigration.PmApi.MapPostMigrationApi(app);
app.MapMonitorApi();
ReportScheduler.Services.Mcp.McpApi.MapMcpApi(app);
ReportScheduler.Services.Monitoring.Traffic.TrafficApi.MapTrafficApi(app);
ReportScheduler.Services.Monitoring.Web.WebApi.MapWebApi(app);
ReportScheduler.Services.VishAiHost.VishAiApi.MapVishAiApi(app);
ReportScheduler.Services.Sage.SageApi.MapSageApi(app);
app.MapInsightsApi();
ReportScheduler.Services.Dba.DbaIntelApi.MapDbaIntelApi(app);
app.MapPrefsApi();
ReportScheduler.Services.Operations.JobMaintenanceApi.MapJobMaintenanceApi(app);
ReportScheduler.Services.Guardrails.GuardrailsApi.MapGuardrailsApi(app);
app.MapToolkitApi();
ReportScheduler.Services.Migration.MigrationApi.MapMigrationApi(app);
ReportScheduler.Services.Migration.MigrationRunApi.MapMigrationRunApi(app);
ReportScheduler.Services.ScriptJobs.SjApi.MapScriptJobsApi(app);
ReportScheduler.Services.AzureStorage.AzsApi.MapAzureStorageApi(app);
// Scheduled script jobs moved from the Migration menu to the ZnodeUpgrade menu: old links keep working (path only, never another host)
app.MapGet("/Migration/Jobs/{**rest}", (string? rest) => Results.Redirect("/ScriptJobs" + (string.IsNullOrEmpty(rest) ? "" : "/" + Uri.EscapeDataString(rest).Replace("%2F", "/")))).RequireAuthorization();
ReportScheduler.Services.Etl.EtlApi.MapEtlApi(app);
ReportScheduler.Services.Operations.OperationsApi.MapOperationsApi(app);
// slow requests (over 800 ms) since the last start, for administrators: what to tune next
var perf = app.MapGroup("/api/admin/slow-requests").RequireAuthorization("Admin");
perf.MapGet("", (SlowRequestLog log) => Results.Ok(new { thresholdMs = SlowRequestLog.ThresholdMs, summary = log.Summary(), recent = log.Recent().Take(100) }));
perf.MapDelete("", (HttpContext http, SlowRequestLog log) =>
{
    if (!http.Request.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
    log.Clear(); return Results.Ok(new { ok = true });
});
app.MapHangfireDashboard("/hangfire", new DashboardOptions
{
    DashboardTitle = "Report Scheduler · Jobs",
    AppPath = "/",
    Authorization = new[] { new HangfireDashboardAuthFilter() },
    // Guardrails: the job monitor only shows jobs. Deleting, re-queueing or triggering a job there would skip the app's audit trail and
    // approvals (a script job or upgrade must only run through its page); Admin › Background jobs offers the audited maintenance.
    IsReadOnlyFunc = _ => true
}).RequireAuthorization();

await app.RunAsync();
return 0;





