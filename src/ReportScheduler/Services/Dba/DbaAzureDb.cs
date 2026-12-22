using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Dba;

/// <summary>
/// Backup rules for Azure SQL Database. The service takes the backups itself (full weekly, differential every 12-24 hours, log every 5-10 minutes),
/// so there is no schedule to check against a policy: what matters is that the backups Azure lists are recent. Pure: everything is passed in.
/// </summary>
public static class AzureBackupEngine
{
    /// <summary>How far back the collector reads on its first run: one weekly full plus margin.</summary>
    public const int LookbackDays = 9;
    public const int FullEveryMinutes = 7 * 1440, DiffEveryMinutes = 1440, LogEveryMinutes = 10;
    /// <summary>Age after which the newest backup of a kind is reported. Azure's own cadence plus a wide margin: these are service-managed, so an alert means something is really off.</summary>
    public const int FullWarnMinutes = 8 * 1440, DiffWarnMinutes = 36 * 60, LogWarnMinutes = 60, LogCritMinutes = 6 * 60;

    private static DbBackupResult NotApplicable(string db, string why) => new() { Database = db, Applicable = false, NotApplicableReason = why, Verdict = DbaStatus.Unsupported };

    public static DbBackupResult Evaluate(BackupFacts db, BackupPolicy p, string platformClass, IReadOnlyList<DbaBackupObservation> observations, DateTime nowUtc, bool historyComplete)
    {
        if (db.IsSystem) return NotApplicable(db.Database, "master belongs to the logical server and is managed by Azure; it has no backups of its own to check.");
        if (!db.Included) return NotApplicable(db.Database, "Excluded by the connection's database filter.");
        if (!p.Enabled) return NotApplicable(db.Database, "Backup checks are switched off by the backup policy.");
        if (!string.Equals(db.State, "ONLINE", StringComparison.OrdinalIgnoreCase)) return NotApplicable(db.Database, $"The database is {db.State}.");

        var hyperscale = platformClass == PlatformClass.Hyperscale;
        var managed = "Managed by Azure";
        var r = new DbBackupResult { Database = db.Database, ScheduleCompliance = managed, ChainEvidence = managed + " (point-in-time restore)", DifferentialBase = managed, MediaAccessibility = managed, Verification = managed, LastRestoreTest = "NotCollected" };
        var obs = observations.Where(o => !o.IsDamaged).ToList();
        DbaBackupObservation? Last(string type) => obs.Where(o => o.Type == type).OrderByDescending(o => o.FinishUtc).FirstOrDefault();
        int? Age(DbaBackupObservation? o) => o is null ? null : (int)Math.Max(0, (nowUtc - o.FinishUtc).TotalMinutes);
        var young = db.CreatedUtc is { } c && (nowUtc - c).TotalHours < 24;

        foreach (var (kind, type, every, warn) in new[] { (BackupKind.Full, "D", FullEveryMinutes, FullWarnMinutes), (BackupKind.Differential, "I", DiffEveryMinutes, DiffWarnMinutes), (BackupKind.Log, "L", LogEveryMinutes, LogWarnMinutes) })
        {
            var last = Last(type); var age = Age(last);
            r.Freshness.Add(new Freshness(kind, last?.FinishUtc, age, every, last is null, age > warn, age > warn));
        }

        if (obs.Count == 0)
        {
            r.Verdict = DbaStatus.Unknown;
            if (!young)
                r.Issues.Add(new BackupIssue(RuleIds.BackupHistoryIncomplete, BackupKind.Full, DbaStatus.Unknown, DbaSeverity.Info, "Azure backups not visible",
                    hyperscale ? "Hyperscale backs up with storage snapshots, which sys.dm_database_backups may not list. Check Backups in the Azure portal."
                               : "Azure lists no automated backups for this database in sys.dm_database_backups. Check Backups in the Azure portal; the monitoring login needs VIEW DATABASE STATE.",
                    new() { ["Database"] = db.Database, ["History read completely"] = historyComplete ? "yes" : "no" }));
            return r;
        }
        if (hyperscale) { r.Verdict = DbaStatus.Healthy; return r; }     // snapshots: the full/differential/log cadence does not apply

        var log = Last("L"); var logAge = Age(log);
        if (logAge is { } la && la > LogWarnMinutes)
        {
            var sev = la > LogCritMinutes ? DbaSeverity.Critical : DbaSeverity.Warning;
            r.Issues.Add(new BackupIssue(RuleIds.BackupFreshness, BackupKind.Log, DbaSeverity.ToStatus(sev), sev, $"Newest Azure log backup is {Words(la)} old",
                $"Azure normally backs up the log every 5-10 minutes; the newest one it lists finished {log!.FinishUtc:yyyy-MM-dd HH:mm}Z. Point-in-time restore cannot reach past it. Check Backups and Service health in the Azure portal.",
                new() { ["Database"] = db.Database, ["Newest log backup (UTC)"] = log.FinishUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), ["Age"] = Words(la), ["Reported after"] = Words(LogWarnMinutes) }));
        }
        else if (log is null && historyComplete && !young && obs.Min(o => o.FinishUtc) < nowUtc.AddHours(-2))
            r.Issues.Add(new BackupIssue(RuleIds.BackupFreshness, BackupKind.Log, DbaStatus.Warning, DbaSeverity.Warning, "No Azure log backup listed",
                "Azure lists full or differential backups for this database but no log backup, so point-in-time restore between them is not shown as possible. Check Backups in the Azure portal.",
                new() { ["Database"] = db.Database }));

        var full = Last("D"); var fullAge = Age(full);
        if (fullAge is { } fa && fa > FullWarnMinutes)
            r.Issues.Add(new BackupIssue(RuleIds.BackupFreshness, BackupKind.Full, DbaStatus.Warning, DbaSeverity.Warning, $"Newest Azure full backup is {Words(fa)} old",
                $"Azure takes a full backup every week; the newest one it lists finished {full!.FinishUtc:yyyy-MM-dd HH:mm}Z.",
                new() { ["Database"] = db.Database, ["Newest full backup (UTC)"] = full.FinishUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), ["Age"] = Words(fa) }));

        r.Verdict = r.Issues.Count == 0 ? DbaStatus.Healthy : DbaSeverity.ToStatus(r.Issues.Select(i => i.Severity).Aggregate(DbaSeverity.Info, DbaSeverity.Max));
        return r;
    }

    public static string Words(int minutes) => minutes < 120 ? $"{minutes} min" : minutes < 2 * 1440 ? $"{minutes / 60.0:0.#} h" : $"{minutes / 1440.0:0.#} days";
}

public sealed partial class DbaCollectionService
{
    private static bool IsAzureDb(DbaCollectContext ctx) => PlatformClass.IsAzureSqlDatabaseFamily(ctx.PlatformClass);

    /// <summary>
    /// The databases an Azure SQL Database collector works in. Connected to one database: that one (null = the connection's own database).
    /// Connected to master (the logical server): every included, online user database, each on its own connection, because the views are database-scoped.
    /// </summary>
    private async Task<List<string?>> AzureScopesAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        if (!string.Equals(ctx.Info?.ConnectedDatabase, "master", StringComparison.OrdinalIgnoreCase)) return new List<string?> { null };
        var names = await _db.DbaDatabases.AsNoTracking().Where(d => d.TargetId == ctx.Target.Id && d.Included && d.State == "ONLINE" && !d.IsSystem && d.Name != "master")
            .OrderBy(d => d.Name).Select(d => d.Name).Take(_opt.MaxAdvisorDatabases).ToListAsync(ct);
        return names.Select(n => (string?)n).ToList();
    }

    /// <summary>Runs <paramref name="work"/> in each Azure database scope. A database that cannot be read is recorded and the others still run.</summary>
    private async Task<(int Done, List<string> Failed, bool PermissionOnly)> ForEachAzureDbAsync(DbaCollectContext ctx, Func<SqlConnection, string, Task> work, CancellationToken ct)
    {
        var done = 0; var failed = new List<string>(); var permission = true;
        foreach (var db in await AzureScopesAsync(ctx, ct))
        {
            var label = db ?? ctx.Info?.ConnectedDatabase ?? "database";
            try
            {
                await using var c = await OpenAsync(ctx, db, ct);
                await work(c, label);
                done++;
            }
            catch (SqlException ex)
            {
                failed.Add($"{label}: {MonitorService.FriendlyError(ex)}");
                if (!MonitorService.IsPermissionError(ex)) permission = false;
            }
        }
        return (done, failed, failed.Count > 0 && permission);
    }

    private static CollectorOutcome AzureOutcome(int done, List<string> failed, bool permissionOnly, int rows, DateTime now, string grant)
    {
        if (done == 0 && failed.Count > 0) return permissionOnly ? CollectorOutcome.Permission(grant + " " + failed[0]) : CollectorOutcome.Failed(failed[0]);
        if (failed.Count > 0) return new CollectorOutcome("Partial", rows, "Partial", "Some databases could not be read: " + string.Join("; ", failed.Take(3)), now);
        return CollectorOutcome.Ok(rows, now);
    }

    private const string AzureStateGrant = "These checks need VIEW DATABASE STATE in each database (GRANT VIEW DATABASE STATE TO [monitor_user];).";

    private static string AzKey(string db, string type, DateTime finishUtc) => db.ToLowerInvariant() + "|" + type + "|" + finishUtc.Ticks.ToString(CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- backups (Azure's automated ones)

    private async Task<CollectorOutcome> AzureBackupsAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = ctx.NowUtc;
        var lastStored = await _db.DbaBackupObservations.Where(o => o.TargetId == tid).MaxAsync(o => (DateTime?)o.FinishUtc, ct);
        var sinceUtc = lastStored is { } l ? l.AddHours(-6) : now.AddDays(-AzureBackupEngine.LookbackDays);
        var known = (await _db.DbaBackupObservations.Where(o => o.TargetId == tid && o.FinishUtc >= sinceUtc.AddHours(-1)).Select(o => new { o.DatabaseName, o.Type, o.FinishUtc }).ToListAsync(ct))
            .Select(k => AzKey(k.DatabaseName, k.Type, k.FinishUtc)).ToHashSet();
        // Azure backups have no integer id: they get negative ones, which never meet msdb's positive backup_set_id. Rows are matched by database, type and finish time.
        var nextId = Math.Min(0, await _db.DbaBackupObservations.Where(o => o.TargetId == tid).MinAsync(o => (int?)o.BackupSetId, ct) ?? 0) - 1;
        var added = 0;
        var (done, failed, perm) = await ForEachAzureDbAsync(ctx, async (c, _) =>
        {
            await using var cmd = new SqlCommand(AzureSql.Backups, c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            cmd.Parameters.Add(new SqlParameter("@since", SqlDbType.DateTime2) { Value = sinceUtc });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (r.IsDBNull(0) || r.IsDBNull(3)) continue;
                var name = r.GetString(0); var type = (Convert.ToString(r.GetValue(1), CultureInfo.InvariantCulture) ?? "?").Trim().ToUpperInvariant();
                var finish = Utc(r.GetValue(3)); var start = r.IsDBNull(2) ? finish : Utc(r.GetValue(2));
                if (!known.Add(AzKey(name, type, finish))) continue;
                _db.DbaBackupObservations.Add(new DbaBackupObservation
                {
                    TargetId = tid, BackupSetId = nextId--, DatabaseName = name, Type = type.Length == 0 ? "?" : type[..1], StartLocal = start, FinishLocal = finish, StartUtc = start, FinishUtc = finish,
                    RecoveryModel = "FULL", DeviceType = "Azure automated backup", CollectedUtc = now
                });
                added++;
            }
        }, ct);
        await _db.SaveChangesAsync(ct);
        return AzureOutcome(done, failed, perm, added, now, "Reading Azure's automated backups needs VIEW DATABASE STATE in each database (GRANT VIEW DATABASE STATE TO [monitor_user];).");
    }

    // ---------------------------------------------------------------- space (Azure SQL Database has no host disk)

    private async Task<CollectorOutcome> AzureSpaceAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var policy = await _policies.EffectiveAsync<DiskPolicy>(PolicyKeys.Disk, ctx.Target.Id, ctx.Profile.Environment, null, ct);
        var count = 0;
        var (done, failed, perm) = await ForEachAzureDbAsync(ctx, async (c, label) =>
        {
            await using var cmd = new SqlCommand(AzureSql.DbSpace, c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return;
            var name = Sn(r.GetValue(0)) ?? label;
            if (DiskEvaluator.IsExcluded(name, policy.ExcludeVolumes)) return;
            static double Gb(double? mb) => Math.Round((mb ?? 0) / 1024.0, 3);
            var dataAlloc = Gb(Dn(r.GetValue(1))); var dataUsed = Gb(Dn(r.GetValue(2))); var logAlloc = Gb(Dn(r.GetValue(3))); var max = Dn(r.GetValue(4)) is { } m && m > 0 ? Gb(m) : 0;
            var extra = JsonSerializer.Serialize(new { kind = "azure-database", label = "Azure SQL Database space", dataAllocatedGb = dataAlloc, dataUsedGb = dataUsed, logAllocatedGb = logAlloc, maxGb = max, noMaximum = max <= 0 });
            // Total = the database's maximum size, free = what it may still use. No maximum (Hyperscale) = size unknown, never judged.
            _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = ctx.Target.Id, Metric = "disk.volume", Scope = name, Value = max, Value2 = max > 0 ? Math.Round(Math.Max(0, max - dataUsed), 3) : 0, Extra = extra, CollectedUtc = now });
            count++;
        }, ct);
        await _db.SaveChangesAsync(ct);
        return AzureOutcome(done, failed, perm, count, now, AzureStateGrant);
    }
}
