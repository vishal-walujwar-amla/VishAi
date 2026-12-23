namespace ReportScheduler.Services.Monitoring;

/// <summary>
/// One judgement of a database's backups, shared by the database list, the Health check and the upgrade advice.
/// A full backup is judged against how often fulls are taken (<see cref="Alerts.AlertThresholds.FullBackupDays"/>, weekly by default) plus a day of grace,
/// never against a day: with a weekly full, a differential every few hours and a log backup every few minutes the database can be restored to any
/// minute, so a five-day-old full is normal. How current the restore point is comes from the newest backup of any kind.
/// </summary>
public static class BackupCadence
{
    /// <summary>Extra time after the interval before a full backup counts as missed (the job may run late or take hours).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromDays(1);

    /// <summary>The full backup age that is still on time.</summary>
    public static TimeSpan FullLimit(int fullBackupDays) => TimeSpan.FromDays(Math.Max(1, fullBackupDays)) + Grace;

    /// <summary>
    /// Findings about the backups (severity 1 warning, 2 critical), empty when the strategy is being followed.
    /// <paramref name="maxHours"/> is how long a database may go without a full or differential backup.
    /// </summary>
    public static List<(int Severity, string Text)> Judge(DateTime? lastFull, DateTime? lastDiff, DateTime? lastLog, DateTime now, int fullBackupDays, int maxHours)
    {
        var list = new List<(int, string)>();
        if (lastFull is null) { list.Add((2, "No full backup recorded")); return list; }

        var fullAge = now - lastFull.Value;
        var lastBase = lastDiff is { } d && d > lastFull.Value ? d : lastFull.Value;
        var baseAge = now - lastBase;
        var recentChain = baseAge.TotalHours <= maxHours || (lastLog is { } l && l > lastFull.Value && (now - l).TotalHours <= maxHours);

        if (fullAge > FullLimit(fullBackupDays))
        {
            // The scheduled full was missed. Still restorable while differentials/logs on top of the old full keep coming, so that is a warning, not critical.
            var expected = fullBackupDays == 7 ? "weekly" : $"every {fullBackupDays} day(s)";
            list.Add(recentChain
                ? (1, $"Last full backup {Days(fullAge)} ago, later than the {expected} full backup (differential and log backups are current)")
                : (2, $"Last full backup {Days(fullAge)} ago, later than the {expected} full backup"));
        }
        else if (baseAge.TotalHours > maxHours)
            list.Add((1, $"No full or differential backup for {baseAge.TotalHours:0} h"));
        return list;
    }

    private static string Days(TimeSpan t) => t.TotalDays >= 2 ? $"{t.TotalDays:0} days" : $"{t.TotalHours:0} h";
}
