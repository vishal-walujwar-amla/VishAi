using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace ReportScheduler.Data;

public sealed class AppDbContext : DbContext, IDataProtectionKeyContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<TargetDatabase> TargetDatabases => Set<TargetDatabase>();
    public DbSet<SmtpConfiguration> SmtpConfigurations => Set<SmtpConfiguration>();
    public DbSet<ReportDefinition> Reports => Set<ReportDefinition>();
    public DbSet<ReportRun> ReportRuns => Set<ReportRun>();
    public DbSet<BackupSettings> BackupSettings => Set<BackupSettings>();
    public DbSet<BackupStorageAccount> BackupStorageAccounts => Set<BackupStorageAccount>();
    public DbSet<BackupJobDefinition> BackupJobs => Set<BackupJobDefinition>();
    public DbSet<BackupRun> BackupRuns => Set<BackupRun>();
    public DbSet<MonitorAuditEntry> MonitorAudit => Set<MonitorAuditEntry>();
    public DbSet<AiSettings> AiSettings => Set<AiSettings>();
    public DbSet<TuningRun> TuningRuns => Set<TuningRun>();
    public DbSet<ChangeAuditRun> ChangeAuditRuns => Set<ChangeAuditRun>();
    public DbSet<MonitorSample> MonitorSamples => Set<MonitorSample>();
    public DbSet<DbaActionRun> DbaActionRuns => Set<DbaActionRun>();
    public DbSet<MonitorAlert> MonitorAlerts => Set<MonitorAlert>();
    public DbSet<MonitorSettingRow> MonitorSettings => Set<MonitorSettingRow>();
    public DbSet<DbaTargetProfile> DbaTargetProfiles => Set<DbaTargetProfile>();
    public DbSet<DbaTargetInfo> DbaTargetInfos => Set<DbaTargetInfo>();
    public DbSet<DbaCapability> DbaCapabilities => Set<DbaCapability>();
    public DbSet<DbaDatabase> DbaDatabases => Set<DbaDatabase>();
    public DbSet<DbaCollectorRun> DbaCollectorRuns => Set<DbaCollectorRun>();
    public DbSet<DbaCollectorSchedule> DbaCollectorSchedules => Set<DbaCollectorSchedule>();
    public DbSet<DbaMetricSample> DbaMetricSamples => Set<DbaMetricSample>();
    public DbSet<DbaBackupObservation> DbaBackupObservations => Set<DbaBackupObservation>();
    public DbSet<DbaRunningBackup> DbaRunningBackups => Set<DbaRunningBackup>();
    public DbSet<DbaJobOutcome> DbaJobOutcomes => Set<DbaJobOutcome>();
    public DbSet<DbaPolicy> DbaPolicies => Set<DbaPolicy>();
    public DbSet<DbaBackupGap> DbaBackupGaps => Set<DbaBackupGap>();
    public DbSet<DbaFinding> DbaFindings => Set<DbaFinding>();
    public DbSet<DbaIncident> DbaIncidents => Set<DbaIncident>();
    public DbSet<DbaIncidentEvent> DbaIncidentEvents => Set<DbaIncidentEvent>();
    public DbSet<DbaNotificationChannel> DbaNotificationChannels => Set<DbaNotificationChannel>();
    public DbSet<DbaRoutingRule> DbaRoutingRules => Set<DbaRoutingRule>();
    public DbSet<DbaOutbox> DbaOutbox => Set<DbaOutbox>();
    public DbSet<DbaDeliveryAttempt> DbaDeliveryAttempts => Set<DbaDeliveryAttempt>();
    public DbSet<DbaMaintenanceWindow> DbaMaintenanceWindows => Set<DbaMaintenanceWindow>();
    public DbSet<DbaSuppression> DbaSuppressions => Set<DbaSuppression>();
    public DbSet<DbaAuditEvent> DbaAuditEvents => Set<DbaAuditEvent>();
    public DbSet<DbaBlockingSnapshot> DbaBlockingSnapshots => Set<DbaBlockingSnapshot>();
    public DbSet<DbaDeadlockEvent> DbaDeadlockEvents => Set<DbaDeadlockEvent>();
    public DbSet<DbaQuerySample> DbaQuerySamples => Set<DbaQuerySample>();
    public DbSet<DbaRecommendation> DbaRecommendations => Set<DbaRecommendation>();
    public DbSet<DbaConfigSnapshot> DbaConfigSnapshots => Set<DbaConfigSnapshot>();
    public DbSet<DbaCounterState> DbaCounterStates => Set<DbaCounterState>();
    public DbSet<DbaWorker> DbaWorkers => Set<DbaWorker>();
    public DbSet<DbaBaseline> DbaBaselines => Set<DbaBaseline>();
    public DbSet<DbaDigest> DbaDigests => Set<DbaDigest>();
    public DbSet<ProfilerTarget> ProfilerTargets => Set<ProfilerTarget>();
    public DbSet<ProfilerSession> ProfilerSessions => Set<ProfilerSession>();
    public DbSet<ProfilerEvent> ProfilerEvents => Set<ProfilerEvent>();
    public DbSet<ProfilerCall> ProfilerCalls => Set<ProfilerCall>();
    public DbSet<ProfilerEntityMap> ProfilerEntityMaps => Set<ProfilerEntityMap>();
    public DbSet<ProfilerAnalysis> ProfilerAnalyses => Set<ProfilerAnalysis>();
    public DbSet<ProfilerFinding> ProfilerFindings => Set<ProfilerFinding>();
    public DbSet<ProfilerFix> ProfilerFixes => Set<ProfilerFix>();
    public DbSet<ProfilerCandidate> ProfilerCandidates => Set<ProfilerCandidate>();
    public DbSet<ProfilerTestCase> ProfilerTestCases => Set<ProfilerTestCase>();
    public DbSet<ProfilerTestRun> ProfilerTestRuns => Set<ProfilerTestRun>();
    public DbSet<ProfilerFixEvent> ProfilerFixEvents => Set<ProfilerFixEvent>();
    public DbSet<ProfilerDeployment> ProfilerDeployments => Set<ProfilerDeployment>();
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
    public DbSet<AzsAccount> AzsAccounts => Set<AzsAccount>();
    public DbSet<AzsClassRule> AzsClassRules => Set<AzsClassRule>();
    public DbSet<AzsPolicy> AzsPolicies => Set<AzsPolicy>();
    public DbSet<AzsJob> AzsJobs => Set<AzsJob>();
    public DbSet<AzsRun> AzsRuns => Set<AzsRun>();
    public DbSet<AzsRunItem> AzsRunItems => Set<AzsRunItem>();
    public DbSet<AzsMark> AzsMarks => Set<AzsMark>();
    public DbSet<AzsAuditEntry> AzsAudit => Set<AzsAuditEntry>();
    public DbSet<TrafficBucket> TrafficBuckets => Set<TrafficBucket>();
    public DbSet<TrafficNetwork> TrafficNetworks => Set<TrafficNetwork>();
    public DbSet<TrafficTrusted> TrafficTrusted => Set<TrafficTrusted>();
    public DbSet<McpToken> McpTokens => Set<McpToken>();
    public DbSet<TrafficSite> TrafficSites => Set<TrafficSite>();
    public DbSet<TrafficGeoDb> TrafficGeoDbs => Set<TrafficGeoDb>();
    public DbSet<TrafficLoginFailure> TrafficLoginFailures => Set<TrafficLoginFailure>();
    public DbSet<WebSite> WebSites => Set<WebSite>();
    public DbSet<MaintenanceScan> MaintenanceScans => Set<MaintenanceScan>();
    public DbSet<InvestigationRun> InvestigationRuns => Set<InvestigationRun>();
    public DbSet<WebFeed> WebSources => Set<WebFeed>();
    public DbSet<WebHit> WebHits => Set<WebHit>();
    public DbSet<WebVisit> WebVisits => Set<WebVisit>();
    public DbSet<WebEvent> WebEvents => Set<WebEvent>();
    public DbSet<WebLogCursor> WebLogCursors => Set<WebLogCursor>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<AppRole> AppRoles => Set<AppRole>();
    public DbSet<VishAiSettings> VishAiSettings => Set<VishAiSettings>();
    public DbSet<VishAiDocument> VishAiDocuments => Set<VishAiDocument>();
    public DbSet<VishAiChunk> VishAiChunks => Set<VishAiChunk>();
    public DbSet<VishAiMemory> VishAiMemories => Set<VishAiMemory>();
    public DbSet<VishAiConversation> VishAiConversations => Set<VishAiConversation>();
    public DbSet<VishAiMessage> VishAiMessages => Set<VishAiMessage>();
    public DbSet<Site24x7Settings> Site24x7Settings => Set<Site24x7Settings>();
    public DbSet<Site24x7Snapshot> Site24x7Snapshots => Set<Site24x7Snapshot>();
    public DbSet<AppUserToken> AppUserTokens => Set<AppUserToken>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<VaultServer> VaultServers => Set<VaultServer>();
    public DbSet<VaultGrant> VaultGrants => Set<VaultGrant>();
    public DbSet<ToolkitTab> ToolkitTabs => Set<ToolkitTab>();
    public DbSet<MigrationModule> MigrationModules => Set<MigrationModule>();
    public DbSet<MigrationConnection> MigrationConnections => Set<MigrationConnection>();
    public DbSet<GuardSettingsRow> GuardSettings => Set<GuardSettingsRow>();
    public DbSet<GuardTargetLabel> GuardTargetLabels => Set<GuardTargetLabel>();
    public DbSet<MigrationPlanRow> MigrationPlans => Set<MigrationPlanRow>();
    public DbSet<MigrationRun> MigrationRuns => Set<MigrationRun>();
    public DbSet<MigrationRunTable> MigrationRunTables => Set<MigrationRunTable>();
    public DbSet<MigrationRunAttempt> MigrationRunAttempts => Set<MigrationRunAttempt>();
    public DbSet<MigrationRunLog> MigrationRunLogs => Set<MigrationRunLog>();
    public DbSet<MigrationWatermark> MigrationWatermarks => Set<MigrationWatermark>();
    public DbSet<EtlRelationship> EtlRelationships => Set<EtlRelationship>();
    public DbSet<EtlKeyProfile> EtlKeyProfiles => Set<EtlKeyProfile>();
    public DbSet<EtlMappingProfile> EtlMappingProfiles => Set<EtlMappingProfile>();
    public DbSet<EtlVerificationRun> EtlVerificationRuns => Set<EtlVerificationRun>();
    public DbSet<EtlCsvImport> EtlCsvImports => Set<EtlCsvImport>();
    public DbSet<EtlSchedule> EtlSchedules => Set<EtlSchedule>();
    public DbSet<EtlSetting> EtlSettings => Set<EtlSetting>();
    public DbSet<DataQualityKeyHint> DataQualityKeyHints => Set<DataQualityKeyHint>();
    public DbSet<ToolkitQuery> ToolkitQueries => Set<ToolkitQuery>();
    public DbSet<InsightRun> InsightRuns => Set<InsightRun>();
    public DbSet<DataQualityRule> DataQualityRules => Set<DataQualityRule>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema("rpt");

        b.Entity<TargetDatabase>(e =>
        {
            e.ToTable("TargetDatabases");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Description).HasMaxLength(500);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.MonitorGroup).HasMaxLength(50);
            e.Property(x => x.LastCheckMessage).HasMaxLength(500);
        });

        b.Entity<MonitorAuditEntry>(e =>
        {
            // Guardrails: the protecting trigger (AuditChain) means EF must not use OUTPUT for inserts.
            e.ToTable("MonitorAudit", t => t.HasTrigger("TR_MonitorAudit_Protect"));
            e.Property(x => x.UserName).HasMaxLength(100);
            e.Property(x => x.TargetName).HasMaxLength(100);
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.Action).HasMaxLength(30).IsRequired();
            e.HasIndex(x => x.WhenUtc);
        });

        b.Entity<AiSettings>(e =>
        {
            e.ToTable("AiSettings");
            e.Property(x => x.WorkspaceId).HasMaxLength(100);
            e.Property(x => x.ApiKeyProtected).HasMaxLength(4000);
            e.Property(x => x.Model).HasMaxLength(100).IsRequired();
        });

        b.Entity<TuningRun>(e =>
        {
            e.ToTable("TuningRuns");
            e.Property(x => x.TargetName).HasMaxLength(100).IsRequired();
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.Model).HasMaxLength(100);
            e.Property(x => x.TriggeredBy).HasMaxLength(100);
            e.HasIndex(x => new { x.TargetId, x.CreatedUtc });
        });

        b.Entity<DbaActionRun>(e =>
        {
            e.ToTable("DbaActionRuns");
            e.Property(x => x.TargetName).HasMaxLength(100).IsRequired();
            e.Property(x => x.ActionKey).HasMaxLength(50).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(500).IsRequired();
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.TriggeredBy).HasMaxLength(100);
            e.HasIndex(x => new { x.TargetId, x.CreatedUtc });
        });

        b.Entity<MonitorSample>(e =>
        {
            e.ToTable("MonitorSamples");
            e.HasIndex(x => new { x.TargetId, x.SampledUtc });
        });

        b.Entity<MonitorAlert>(e =>
        {
            e.ToTable("MonitorAlerts");
            e.Property(x => x.TargetName).HasMaxLength(100).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(30).IsRequired();
            e.Property(x => x.AlertKey).HasMaxLength(200).IsRequired();
            e.Property(x => x.Severity).HasMaxLength(10).IsRequired();
            e.Property(x => x.Title).HasMaxLength(300).IsRequired();
            e.Property(x => x.AckedBy).HasMaxLength(100);
            e.HasIndex(x => new { x.TargetId, x.Kind, x.AlertKey, x.ClosedUtc });
            e.HasIndex(x => x.OpenedUtc);
        });

        b.Entity<MonitorSettingRow>(e =>
        {
            e.ToTable("MonitorSettings");
            e.Property(x => x.Id).ValueGeneratedNever();
        });

        b.Entity<ChangeAuditRun>(e =>
        {
            e.ToTable("ChangeAuditRuns");
            e.Property(x => x.TargetName).HasMaxLength(100).IsRequired();
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(500);
            e.Property(x => x.TriggeredBy).HasMaxLength(100);
            e.HasIndex(x => new { x.TargetId, x.CreatedUtc });
        });

        b.Entity<SmtpConfiguration>(e =>
        {
            e.ToTable("SmtpConfigurations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Provider).HasMaxLength(20).IsRequired();
            e.Property(x => x.FailureNotificationEmail).HasMaxLength(320);
            e.Property(x => x.Host).HasMaxLength(255).IsRequired();
            e.Property(x => x.Security).HasMaxLength(30).IsRequired();
            e.Property(x => x.Username).HasMaxLength(255);
            e.Property(x => x.PasswordProtected).HasMaxLength(4000);
            e.Property(x => x.FromAddress).HasMaxLength(320).IsRequired();
            e.Property(x => x.FromName).HasMaxLength(200).IsRequired();
        });

        b.Entity<ReportDefinition>(e =>
        {
            e.ToTable("Reports");
            e.Property(x => x.Name).HasMaxLength(150).IsRequired();
            e.Property(x => x.CronExpression).HasMaxLength(100).IsRequired();
            e.Property(x => x.TimeZoneId).HasMaxLength(100).IsRequired();
            e.Property(x => x.Recipients).HasMaxLength(2000).IsRequired();
            e.Property(x => x.Cc).HasMaxLength(2000);
            e.Property(x => x.Subject).HasMaxLength(300).IsRequired();
            e.Property(x => x.LastStatus).HasMaxLength(20);
            e.HasOne(x => x.TargetDatabase).WithMany()
                .HasForeignKey(x => x.TargetDatabaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ReportRun>(e =>
        {
            e.ToTable("ReportRuns");
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.TriggeredBy).HasMaxLength(100);
            e.HasOne(x => x.Report).WithMany()
                .HasForeignKey(x => x.ReportId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<BackupSettings>(e =>
        {
            e.ToTable("BackupSettings");
            e.Property(x => x.StorageConnectionProtected).HasMaxLength(4000);
            e.Property(x => x.Container).HasMaxLength(63).IsRequired();
            e.Property(x => x.TenantId).HasMaxLength(100);
            e.Property(x => x.ClientId).HasMaxLength(100);
            e.Property(x => x.ClientSecretProtected).HasMaxLength(4000);
            e.Property(x => x.SubscriptionId).HasMaxLength(100);
            e.Property(x => x.ResourceGroup).HasMaxLength(200);
            e.Property(x => x.StagingConnectionProtected).HasMaxLength(4000);
        });

        b.Entity<BackupStorageAccount>(e =>
        {
            e.ToTable("BackupStorageAccounts");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.ConnectionProtected).HasMaxLength(4000).IsRequired();
            e.Property(x => x.Container).HasMaxLength(63).IsRequired();
        });

        b.Entity<BackupJobDefinition>(e =>
        {
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.HasOne(x => x.StorageAccount).WithMany()
                .HasForeignKey(x => x.StorageAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            e.ToTable("BackupJobs");
            e.Property(x => x.Name).HasMaxLength(150).IsRequired();
            e.Property(x => x.Mode).HasMaxLength(30).IsRequired();
            e.Property(x => x.BlobFolder).HasMaxLength(200);
            e.Property(x => x.CronExpression).HasMaxLength(100).IsRequired();
            e.Property(x => x.TimeZoneId).HasMaxLength(100).IsRequired();
            e.Property(x => x.Recipients).HasMaxLength(2000).IsRequired();
            e.Property(x => x.Cc).HasMaxLength(2000);
            e.Property(x => x.Subject).HasMaxLength(300).IsRequired();
            e.Property(x => x.LastStatus).HasMaxLength(20);
            e.HasOne(x => x.TargetDatabase).WithMany()
                .HasForeignKey(x => x.TargetDatabaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<BackupRun>(e =>
        {
            e.ToTable("BackupRuns");
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.BlobName).HasMaxLength(500);
            e.Property(x => x.Phase).HasMaxLength(150);
            e.Property(x => x.HangfireJobId).HasMaxLength(30);
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.TriggeredBy).HasMaxLength(100);
            e.HasOne(x => x.Job).WithMany()
                .HasForeignKey(x => x.JobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ---- DBA Intelligence (tables are created by DbaMigrations, not by EF)
        b.Entity<DbaTargetProfile>(e => { e.ToTable("DbaTargetProfile"); e.HasKey(x => x.TargetId); e.Property(x => x.TargetId).ValueGeneratedNever(); });
        b.Entity<DbaTargetInfo>(e => { e.ToTable("DbaTargetInfo"); e.HasKey(x => x.TargetId); e.Property(x => x.TargetId).ValueGeneratedNever(); });
        b.Entity<DbaCapability>(e => { e.ToTable("DbaCapability"); e.HasIndex(x => new { x.TargetId, x.Key }).IsUnique(); });
        b.Entity<DbaDatabase>(e => { e.ToTable("DbaDatabase"); e.Property(x => x.Name).HasMaxLength(128); e.HasIndex(x => new { x.TargetId, x.Name }).IsUnique(); });
        b.Entity<DbaCollectorRun>(e => { e.ToTable("DbaCollectorRun"); });
        b.Entity<DbaCollectorSchedule>(e => { e.ToTable("DbaCollectorSchedule"); e.HasKey(x => new { x.TargetId, x.Collector }); e.Property(x => x.Collector).HasMaxLength(60); });
        b.Entity<DbaMetricSample>(e => { e.ToTable("DbaMetricSample"); });
        b.Entity<DbaBackupObservation>(e =>
        {
            e.ToTable("DbaBackupObservation"); e.HasIndex(x => new { x.TargetId, x.BackupSetId }).IsUnique();
            foreach (var p in new[] { nameof(DbaBackupObservation.FirstLsn), nameof(DbaBackupObservation.LastLsn), nameof(DbaBackupObservation.CheckpointLsn), nameof(DbaBackupObservation.DatabaseBackupLsn), nameof(DbaBackupObservation.DifferentialBaseLsn) })
                e.Property(p).HasColumnType("decimal(25,0)");   // an LSN has up to 25 digits: EF's default decimal(18,2) would corrupt it
        });
        b.Entity<DbaRunningBackup>(e => { e.ToTable("DbaRunningBackup"); });
        b.Entity<DbaJobOutcome>(e => { e.ToTable("DbaJobOutcome"); });
        b.Entity<DbaPolicy>(e => { e.ToTable("DbaPolicy"); e.HasIndex(x => new { x.Scope, x.ScopeKey, x.Key }).IsUnique(); });
        b.Entity<DbaBackupGap>(e => { e.ToTable("DbaBackupGap"); e.HasIndex(x => new { x.TargetId, x.DatabaseName, x.Kind, x.ScheduledUtc }).IsUnique(); });
        b.Entity<DbaFinding>(e => { e.ToTable("DbaFinding"); e.HasIndex(x => x.DedupeKey).IsUnique(); });
        b.Entity<DbaIncident>(e => { e.ToTable("DbaIncident"); });
        b.Entity<DbaIncidentEvent>(e => { e.ToTable("DbaIncidentEvent"); });
        b.Entity<DbaNotificationChannel>(e => { e.ToTable("DbaNotificationChannel"); });
        b.Entity<DbaRoutingRule>(e => { e.ToTable("DbaRoutingRule"); });
        b.Entity<DbaOutbox>(e => { e.ToTable("DbaOutbox"); });
        b.Entity<DbaDeliveryAttempt>(e => { e.ToTable("DbaDeliveryAttempt"); });
        b.Entity<DbaMaintenanceWindow>(e => { e.ToTable("DbaMaintenanceWindow"); });
        b.Entity<DbaSuppression>(e => { e.ToTable("DbaSuppression"); });
        b.Entity<DbaAuditEvent>(e => { e.ToTable("DbaAuditEvent"); });
        b.Entity<DbaBlockingSnapshot>(e => { e.ToTable("DbaBlockingSnapshot"); });
        b.Entity<DbaDeadlockEvent>(e => { e.ToTable("DbaDeadlockEvent"); e.HasIndex(x => new { x.TargetId, x.DeadlockKey }).IsUnique(); });
        b.Entity<DbaQuerySample>(e => { e.ToTable("DbaQuerySample"); });
        b.Entity<DbaRecommendation>(e => { e.ToTable("DbaRecommendation"); e.HasIndex(x => new { x.TargetId, x.DedupeKey }).IsUnique(); });
        b.Entity<DbaConfigSnapshot>(e => { e.ToTable("DbaConfigSnapshot"); });
        b.Entity<DbaWorker>(e => { e.ToTable("DbaWorker"); e.HasKey(x => x.WorkerId); });
        b.Entity<DbaBaseline>(e => { e.ToTable("DbaBaseline"); e.HasIndex(x => new { x.TargetId, x.Metric, x.Scope, x.Bucket }).IsUnique(); });
        b.Entity<DbaDigest>(e => { e.ToTable("DbaDigest"); });
        b.Entity<DbaCounterState>(e => { e.ToTable("DbaCounterState"); e.HasKey(x => x.TargetId); e.Property(x => x.TargetId).ValueGeneratedNever(); });

        // ---- SQL Profiler and reviewed fixes (tables are created by the "prof-001-profiler" migration, not by EF)
        b.Entity<ProfilerTarget>(e => e.ToTable("ProfilerTargets"));
        b.Entity<ProfilerSession>(e => e.ToTable("ProfilerSessions"));
        b.Entity<ProfilerEvent>(e => e.ToTable("ProfilerEvents"));
        b.Entity<ProfilerCall>(e => e.ToTable("ProfilerCalls"));
        b.Entity<ProfilerEntityMap>(e => e.ToTable("ProfilerEntityMaps"));
        b.Entity<ProfilerAnalysis>(e => e.ToTable("ProfilerAnalyses"));
        b.Entity<ProfilerFinding>(e => e.ToTable("ProfilerFindings"));
        b.Entity<ProfilerFix>(e => e.ToTable("ProfilerFixes"));
        b.Entity<ProfilerCandidate>(e => e.ToTable("ProfilerCandidates"));
        b.Entity<ProfilerTestCase>(e => e.ToTable("ProfilerTestCases"));
        b.Entity<ProfilerTestRun>(e => e.ToTable("ProfilerTestRuns"));
        b.Entity<ProfilerFixEvent>(e => e.ToTable("ProfilerFixEvents", t => t.HasTrigger("TR_ProfilerFixEvents_Protect")));
        b.Entity<ProfilerDeployment>(e => e.ToTable("ProfilerDeployments"));

        // zup-002 tables (the zup-001 tables ZupScripts/ZupRuns/... are no longer mapped)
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
        // Post 10x Migration (migration pm-001)
        b.Entity<PmMenu>(e => e.ToTable("PmMenus"));
        b.Entity<PmScript>(e => e.ToTable("PmScripts"));
        b.Entity<PmRun>(e => e.ToTable("PmRuns"));
        b.Entity<PmRunStep>(e => e.ToTable("PmRunSteps"));
        b.Entity<PmRunLog>(e => e.ToTable("PmRunLogs"));
        // Scheduled script jobs (migration sj-001)
        b.Entity<SjJob>(e => e.ToTable("SjJobs"));
        b.Entity<SjStep>(e => e.ToTable("SjSteps"));
        b.Entity<SjRun>(e => e.ToTable("SjRuns"));
        b.Entity<SjRunStep>(e => e.ToTable("SjRunSteps"));
        b.Entity<SjRunLog>(e => e.ToTable("SjRunLogs"));
        b.Entity<AzsAccount>(e => e.ToTable("AzsAccounts"));
        b.Entity<AzsClassRule>(e => e.ToTable("AzsClassRules"));
        b.Entity<AzsPolicy>(e => e.ToTable("AzsPolicies"));
        b.Entity<AzsJob>(e => e.ToTable("AzsJobs"));
        b.Entity<AzsRun>(e => e.ToTable("AzsRuns"));
        b.Entity<AzsRunItem>(e => e.ToTable("AzsRunItems"));
        b.Entity<AzsMark>(e => e.ToTable("AzsMarks"));
        b.Entity<AzsAuditEntry>(e => e.ToTable("AzsAudit", t => t.HasTrigger("TR_AzsAudit_Protect")));
        // Database traffic (migration traf-001)
        b.Entity<TrafficBucket>(e => e.ToTable("TrafficBuckets"));
        b.Entity<TrafficNetwork>(e => e.ToTable("TrafficNetworks"));
        b.Entity<TrafficTrusted>(e => e.ToTable("TrafficTrusted"));
        b.Entity<McpToken>(e => e.ToTable("McpTokens"));
        b.Entity<TrafficSite>(e => { e.ToTable("TrafficSites"); e.HasKey(x => x.TargetId); e.Property(x => x.TargetId).ValueGeneratedNever(); });
        b.Entity<TrafficGeoDb>(e => { e.ToTable("TrafficGeoDb"); e.Property(x => x.Id).ValueGeneratedNever(); });
        b.Entity<TrafficLoginFailure>(e => e.ToTable("TrafficLoginFailures"));
        b.Entity<WebSite>(e => e.ToTable("WebSites"));
        b.Entity<MaintenanceScan>(e => e.ToTable("MaintenanceScans"));
        b.Entity<InvestigationRun>(e => e.ToTable("InvestigationRuns"));
        b.Entity<WebFeed>(e => e.ToTable("WebSources"));
        b.Entity<WebHit>(e => e.ToTable("WebHits"));
        b.Entity<WebVisit>(e => e.ToTable("WebVisits"));
        b.Entity<WebEvent>(e => e.ToTable("WebEvents"));
        b.Entity<WebLogCursor>(e => e.ToTable("WebLogCursors"));

        b.Entity<AppUser>(e =>
        {
            e.ToTable("AppUsers");
            e.Property(x => x.UserName).HasMaxLength(100).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(150).IsRequired();
            e.Property(x => x.Email).HasMaxLength(200);
            e.Property(x => x.PasswordHash).HasMaxLength(500).IsRequired();
            e.Property(x => x.Role).HasMaxLength(60).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.Property(x => x.SecurityStamp).HasMaxLength(64);
            e.HasIndex(x => x.UserName).IsUnique();
        });

        b.Entity<Site24x7Settings>(e =>
        {
            e.ToTable("Site24x7Settings"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.DataCenter).HasMaxLength(10).IsRequired(); e.Property(x => x.ClientId).HasMaxLength(200);
            e.Property(x => x.ReportEmails).HasMaxLength(500);
        });
        b.Entity<Site24x7Snapshot>(e => { e.ToTable("Site24x7Snapshots"); e.Property(x => x.Error).HasMaxLength(1000); e.HasIndex(x => x.CollectedUtc); });

        b.Entity<VishAiSettings>(e => { e.ToTable("VishAiSettings"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever(); e.Property(x => x.Name).HasMaxLength(60).IsRequired(); e.Property(x => x.Organisation).HasMaxLength(120).IsRequired(); });
        b.Entity<VishAiDocument>(e => { e.ToTable("VishAiDocuments"); e.Property(x => x.Title).HasMaxLength(300).IsRequired(); e.Property(x => x.Kind).HasMaxLength(10).IsRequired(); e.Property(x => x.Url).HasMaxLength(2000); e.Property(x => x.CreatedBy).HasMaxLength(100); });
        b.Entity<VishAiChunk>(e => { e.ToTable("VishAiChunks"); e.HasIndex(x => x.DocumentId); });
        b.Entity<VishAiMemory>(e => { e.ToTable("VishAiMemories"); e.Property(x => x.Text).HasMaxLength(600).IsRequired(); e.Property(x => x.CreatedBy).HasMaxLength(100); });
        b.Entity<VishAiConversation>(e => { e.ToTable("VishAiConversations"); e.Property(x => x.UserName).HasMaxLength(100).IsRequired(); e.Property(x => x.Title).HasMaxLength(200).IsRequired(); e.HasIndex(x => new { x.UserName, x.UpdatedUtc }); });
        b.Entity<VishAiMessage>(e => { e.ToTable("VishAiMessages"); e.Property(x => x.Role).HasMaxLength(10).IsRequired(); e.HasIndex(x => x.ConversationId); });

        b.Entity<AppRole>(e =>
        {
            e.ToTable("AppRoles");
            e.Property(x => x.Name).HasMaxLength(60).IsRequired();
            e.Property(x => x.Description).HasMaxLength(300);
            e.Property(x => x.Permissions).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.HasIndex(x => x.Name).IsUnique();
        });
        b.Entity<AppUserToken>(e =>
        {
            e.ToTable("AppUserTokens");
            e.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Purpose).HasMaxLength(10).IsRequired();
            e.HasIndex(x => x.TokenHash).IsUnique();
        });

        b.Entity<UserPreference>(e =>
        {
            e.ToTable("UserPreferences");
            e.Property(x => x.UserName).HasMaxLength(100).IsRequired();
            e.Property(x => x.Key).HasMaxLength(100).IsRequired();
            e.HasIndex(x => new { x.UserName, x.Key }).IsUnique();
        });

        b.Entity<VaultServer>(e =>
        {
            e.ToTable("VaultServers");
            e.Property(x => x.Sheet).HasMaxLength(30).IsRequired();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Host).HasMaxLength(200).IsRequired();
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.UserName).HasMaxLength(128);
            e.Property(x => x.Environment).HasMaxLength(40);
            e.Property(x => x.Notes).HasMaxLength(2000);
            e.Property(x => x.UpdatedBy).HasMaxLength(100);
            e.HasIndex(x => new { x.Sheet, x.Name });
        });

        b.Entity<DataQualityKeyHint>(e =>
        {
            e.ToTable("DataQualityKeyHints");
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.TableName).HasMaxLength(300).IsRequired();
            e.Property(x => x.ColumnName).HasMaxLength(128);
            e.Property(x => x.Mode).HasMaxLength(10).IsRequired();
            e.Property(x => x.KeyColumns).HasMaxLength(600);
            e.Property(x => x.Note).HasMaxLength(500);
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.HasIndex(x => new { x.TargetId, x.DatabaseName });
        });

        b.Entity<GuardSettingsRow>(e => { e.ToTable("GuardSettings"); e.Property(x => x.Id).ValueGeneratedNever(); });
        b.Entity<GuardTargetLabel>(e => { e.ToTable("GuardTargets"); e.HasKey(x => x.Ref); e.Property(x => x.Ref).HasMaxLength(20); });

        b.Entity<MigrationConnection>(e =>
        {
            e.ToTable("MigrationConnections");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(300);
            e.Property(x => x.Note).HasMaxLength(500);
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.HasIndex(x => x.Name).IsUnique();
        });
        b.Entity<MigrationPlanRow>(e =>
        {
            e.ToTable("MigrationPlans");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.UpdatedBy).HasMaxLength(100);
            e.HasIndex(x => x.Name).IsUnique();
        });
        b.Entity<MigrationRun>(e =>
        {
            e.ToTable("MigrationRuns");
            e.Property(x => x.PlanName).HasMaxLength(100);
            e.Property(x => x.PlanHash).HasMaxLength(40);
            e.Property(x => x.Mode).HasMaxLength(10);
            e.Property(x => x.State).HasMaxLength(20);
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.Property(x => x.ApprovedBy).HasMaxLength(100);
            e.Property(x => x.ApprovedHash).HasMaxLength(40);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.Property(x => x.ScriptDir).HasMaxLength(500);
            e.Property(x => x.JobId).HasMaxLength(60);
            e.Property(x => x.PendingKind).HasMaxLength(20);
            e.Property(x => x.PendingBy).HasMaxLength(100);
            e.HasIndex(x => x.CreatedUtc);
        });
        b.Entity<MigrationRunAttempt>(e => e.ToTable("MigrationRunAttempts"));
        b.Entity<MigrationRunTable>(e =>
        {
            e.ToTable("MigrationRunTables");
            e.Property(x => x.TableName).HasMaxLength(260).IsRequired();
            e.Property(x => x.State).HasMaxLength(12);
            e.Property(x => x.LastKeyJson).HasMaxLength(2000);
            e.Property(x => x.UpperBound).HasMaxLength(200);
            e.Property(x => x.LowerBound).HasMaxLength(200);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.HasIndex(x => new { x.RunId, x.TableName }).IsUnique();
        });
        b.Entity<MigrationRunLog>(e =>
        {
            e.ToTable("MigrationRunLogs");
            e.Property(x => x.Level).HasMaxLength(10);
            e.Property(x => x.TableName).HasMaxLength(260);
            e.Property(x => x.Message).HasMaxLength(2000);
            e.HasIndex(x => new { x.RunId, x.Id });
        });
        b.Entity<MigrationWatermark>(e =>
        {
            e.ToTable("MigrationWatermarks");
            e.Property(x => x.Scope).HasMaxLength(400).IsRequired();
            e.Property(x => x.TableName).HasMaxLength(260).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(20);
            e.Property(x => x.Value).HasMaxLength(200);
            e.HasIndex(x => new { x.Scope, x.TableName }).IsUnique();
        });

        b.Entity<EtlRelationship>(e => { e.ToTable("EtlRelationships"); e.Property(x => x.Scope).HasMaxLength(256).IsRequired(); e.Property(x => x.ChildTable).HasMaxLength(260); e.Property(x => x.ChildColumns).HasMaxLength(1000); e.Property(x => x.ParentTable).HasMaxLength(260); e.Property(x => x.ParentColumns).HasMaxLength(1000); e.Property(x => x.Status).HasMaxLength(12); e.Property(x => x.Kind).HasMaxLength(12); e.Property(x => x.Note).HasMaxLength(500); e.Property(x => x.DecidedBy).HasMaxLength(100); });
        b.Entity<EtlKeyProfile>(e => { e.ToTable("EtlKeyProfiles"); e.Property(x => x.Scope).HasMaxLength(256).IsRequired(); e.Property(x => x.TableName).HasMaxLength(260); e.Property(x => x.Columns).HasMaxLength(1000); e.Property(x => x.DecidedBy).HasMaxLength(100); e.HasIndex(x => new { x.Scope, x.TableName }).IsUnique(); });
        b.Entity<EtlMappingProfile>(e => { e.ToTable("EtlMappingProfiles"); e.Property(x => x.Name).HasMaxLength(100).IsRequired(); e.Property(x => x.UpdatedBy).HasMaxLength(100); e.HasIndex(x => x.Name).IsUnique(); });
        b.Entity<EtlVerificationRun>(e => { e.ToTable("EtlVerificationRuns"); e.Property(x => x.Source).HasMaxLength(400); e.Property(x => x.Destination).HasMaxLength(400); e.Property(x => x.Mode).HasMaxLength(12); e.Property(x => x.RunBy).HasMaxLength(100); e.HasIndex(x => x.RunUtc); });
        b.Entity<EtlCsvImport>(e => { e.ToTable("EtlCsvImports"); e.Property(x => x.FileName).HasMaxLength(260); e.Property(x => x.FileSha256).HasMaxLength(64); e.Property(x => x.Destination).HasMaxLength(400); e.Property(x => x.TableName).HasMaxLength(260); e.Property(x => x.State).HasMaxLength(12); e.Property(x => x.SecurityResult).HasMaxLength(400); e.Property(x => x.TempPath).HasMaxLength(500); e.Property(x => x.ImportedBy).HasMaxLength(100); e.HasIndex(x => x.CreatedUtc); });
        b.Entity<EtlSetting>(e => { e.ToTable("EtlSettings"); e.Property(x => x.UpdatedBy).HasMaxLength(100); });
        b.Entity<EtlSchedule>(e => { e.ToTable("EtlSchedules"); e.Property(x => x.Name).HasMaxLength(100).IsRequired(); e.Property(x => x.Cron).HasMaxLength(100); e.Property(x => x.TimeZoneId).HasMaxLength(100); e.Property(x => x.ApprovedBy).HasMaxLength(100); e.Property(x => x.ApprovedHash).HasMaxLength(40); e.Property(x => x.LastState).HasMaxLength(20); });

        b.Entity<MigrationModule>(e =>
        {
            e.ToTable("MigrationModules");
            e.Property(x => x.Name).HasMaxLength(80).IsRequired();
            e.Property(x => x.UpdatedBy).HasMaxLength(100);
            e.HasIndex(x => x.Name).IsUnique();
        });

        b.Entity<ToolkitTab>(e =>
        {
            e.ToTable("ToolkitTabs");
            e.Property(x => x.Name).HasMaxLength(60).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(10).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.HasIndex(x => x.Name);
        });

        b.Entity<ToolkitQuery>(e =>
        {
            e.ToTable("ToolkitQueries");
            e.Property(x => x.Category).HasMaxLength(80).IsRequired();
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.Description).HasMaxLength(1000);
            e.Property(x => x.Url).HasMaxLength(1000);
            e.Property(x => x.Scope).HasMaxLength(10).IsRequired();
            e.Property(x => x.Source).HasMaxLength(120);
            e.Property(x => x.UpdatedBy).HasMaxLength(100);
            e.HasIndex(x => new { x.TabId, x.Title });
        });

        b.Entity<VaultGrant>(e =>
        {
            e.ToTable("VaultGrants");
            e.Property(x => x.UserName).HasMaxLength(100).IsRequired();
            e.Property(x => x.Sheets).HasMaxLength(300);
            e.Property(x => x.GrantedBy).HasMaxLength(100);
            e.HasIndex(x => x.UserName).IsUnique();
        });

        b.Entity<InsightRun>(e =>
        {
            e.ToTable("InsightRuns");
            e.Property(x => x.Kind).HasMaxLength(20).IsRequired();
            e.Property(x => x.TargetName).HasMaxLength(100).IsRequired();
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(500);
            e.Property(x => x.TriggeredBy).HasMaxLength(100);
            e.HasIndex(x => new { x.Kind, x.TargetId, x.CreatedUtc });
        });

        b.Entity<DataQualityRule>(e =>
        {
            e.ToTable("DataQualityRules");
            e.Property(x => x.DatabaseName).HasMaxLength(128);
            e.Property(x => x.Name).HasMaxLength(150).IsRequired();
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.Severity).HasMaxLength(10).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.HasIndex(x => new { x.TargetId, x.DatabaseName });
        });

        b.Entity<DataProtectionKey>().ToTable("DataProtectionKeys");
    }
}





