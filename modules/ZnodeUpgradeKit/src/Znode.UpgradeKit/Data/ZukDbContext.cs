using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Znode.UpgradeKit.Integration;

namespace Znode.UpgradeKit.Data;

/// <summary>The kit's tables, all in the configured schema. The schema is created by <see cref="ZukMigrations"/>, not by EF migrations.</summary>
public sealed class ZukDbContext : DbContext, IDataProtectionKeyContext
{
    /// <summary>Schema this context maps to; part of the EF model cache key so two schemas in one process each get their own model.</summary>
    public string Schema { get; }

    public ZukDbContext(DbContextOptions<ZukDbContext> options, IOptions<ZukOptions> kit) : base(options) => Schema = ZukMigrations.CheckSchema(kit.Value.Schema);

    public DbSet<ZupScript> ZupScripts => Set<ZupScript>();
    public DbSet<ZupRun> ZupRuns => Set<ZupRun>();
    public DbSet<ZupRunStep> ZupRunSteps => Set<ZupRunStep>();
    public DbSet<ZupRunLog> ZupRunLogs => Set<ZupRunLog>();
    public DbSet<ZupRevision> ZupRevisions => Set<ZupRevision>();
    public DbSet<ZupIssue> ZupIssues => Set<ZupIssue>();
    public DbSet<ZupDbOp> ZupDbOps => Set<ZupDbOp>();
    public DbSet<ZupProject> ZupProjects => Set<ZupProject>();
    public DbSet<ZupProjectEnv> ZupProjectEnvs => Set<ZupProjectEnv>();
    public DbSet<ZupCompatScan> ZupCompatScans => Set<ZupCompatScan>();
    public DbSet<PmMenu> PmMenus => Set<PmMenu>();
    public DbSet<PmScript> PmScripts => Set<PmScript>();
    public DbSet<PmRun> PmRuns => Set<PmRun>();
    public DbSet<PmRunStep> PmRunSteps => Set<PmRunStep>();
    public DbSet<PmRunLog> PmRunLogs => Set<PmRunLog>();
    public DbSet<SjJob> SjJobs => Set<SjJob>();
    public DbSet<SjStep> SjSteps => Set<SjStep>();
    public DbSet<SjRun> SjRuns => Set<SjRun>();
    public DbSet<SjRunStep> SjRunSteps => Set<SjRunStep>();
    public DbSet<SjRunLog> SjRunLogs => Set<SjRunLog>();
    public DbSet<ZukConnection> ZukConnections => Set<ZukConnection>();
    public DbSet<ZukAudit> ZukAudit => Set<ZukAudit>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnConfiguring(DbContextOptionsBuilder b) => b.ReplaceService<IModelCacheKeyFactory, SchemaCacheKey>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<ZupScript>(e => e.ToTable("ZupLibScripts"));
        b.Entity<ZupRevision>(e => e.ToTable("ZupLibRevisions"));
        b.Entity<ZupRun>(e => e.ToTable("ZupUpgradeRuns"));
        b.Entity<ZupRunStep>(e => e.ToTable("ZupUpgradeSteps"));
        b.Entity<ZupRunLog>(e => e.ToTable("ZupUpgradeLogs"));
        b.Entity<ZupIssue>(e => e.ToTable("ZupUpgradeIssues"));
        b.Entity<ZupDbOp>(e => e.ToTable("ZupDbOps"));
        b.Entity<ZupProject>(e => e.ToTable("ZupProjects"));
        b.Entity<ZupProjectEnv>(e => e.ToTable("ZupProjectEnvs"));
        b.Entity<ZupCompatScan>(e => e.ToTable("ZupCompatScans"));
        b.Entity<PmMenu>(e => e.ToTable("PmMenus"));
        b.Entity<PmScript>(e => e.ToTable("PmScripts"));
        b.Entity<PmRun>(e => e.ToTable("PmRuns"));
        b.Entity<PmRunStep>(e => e.ToTable("PmRunSteps"));
        b.Entity<PmRunLog>(e => e.ToTable("PmRunLogs"));
        b.Entity<SjJob>(e => e.ToTable("SjJobs"));
        b.Entity<SjStep>(e => e.ToTable("SjSteps"));
        b.Entity<SjRun>(e => e.ToTable("SjRuns"));
        b.Entity<SjRunStep>(e => e.ToTable("SjRunSteps"));
        b.Entity<SjRunLog>(e => e.ToTable("SjRunLogs"));
        b.Entity<ZukConnection>(e => e.ToTable("ZukConnections"));
        b.Entity<ZukAudit>(e => e.ToTable("ZukAudit"));
        b.Entity<DataProtectionKey>(e => e.ToTable("DataProtectionKeys"));
    }

    private sealed class SchemaCacheKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context.GetType(), (context as ZukDbContext)?.Schema, designTime);
    }
}

/// <summary>A database instance saved by an administrator. The connection string is encrypted (<see cref="Protected"/>) and never sent to the browser.</summary>
public class ZukConnection
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? GroupName { get; set; }
    public string Protected { get; set; } = "";
    /// <summary>Server, authentication and encryption, without the password.</summary>
    public string? Summary { get; set; }
    /// <summary>Scheduled script jobs may write to this instance only when on. (Upgrades and post-migration runs are confirmed per run instead.)</summary>
    public bool AllowChanges { get; set; }
    public string? Note { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedUtc { get; set; }
}

/// <summary>One audited action. The kit never deletes these rows.</summary>
public class ZukAudit
{
    public long Id { get; set; }
    public DateTime WhenUtc { get; set; }
    public string? UserName { get; set; }
    public string? DatabaseName { get; set; }
    public string Action { get; set; } = "";
    public string? Statement { get; set; }
    public bool Success { get; set; }
    public int DurationMs { get; set; }
    public string? Detail { get; set; }
}
