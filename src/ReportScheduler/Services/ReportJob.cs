using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services;

/// <summary>The Hangfire job: run query → build email → send → log history.</summary>
public sealed class ReportJob
{
    private readonly AppDbContext _db;
    private readonly ReportExecutor _executor;
    private readonly ReportRenderer _renderer;
    private readonly EmailSender _email;
    private readonly ReportingOptions _opt;
    private readonly ILogger<ReportJob> _log;

    public ReportJob(AppDbContext db, ReportExecutor executor, ReportRenderer renderer, EmailSender email,
        IOptions<ReportingOptions> opt, ILogger<ReportJob> log)
    {
        _db = db; _executor = executor; _renderer = renderer; _email = email; _opt = opt.Value; _log = log;
    }

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("Report #{0} ({1})")]
    public async Task RunAsync(int reportId, string triggeredBy, CancellationToken ct)
    {
        var report = await _db.Reports.Include(r => r.TargetDatabase).FirstOrDefaultAsync(r => r.Id == reportId, ct);
        if (report is null)
        {
            _log.LogWarning("Report {ReportId} no longer exists; skipping.", reportId);
            return;
        }
        if (triggeredBy == "schedule" && !report.IsEnabled)
        {
            _log.LogInformation("Report {ReportId} is disabled; skipping scheduled run.", reportId);
            return;
        }

        var run = new ReportRun { ReportId = report.Id, StartedUtc = DateTime.UtcNow, TriggeredBy = triggeredBy };
        var sw = Stopwatch.StartNew();
        try
        {
            var target = report.TargetDatabase!;
            if (!target.IsActive) throw new InvalidOperationException($"Target database '{target.Name}' is inactive.");

            var tables = await _executor.ExecuteAsync(target, report.SqlQuery, report.CommandTimeoutSeconds, null, ct);
            var totalRows = tables.Sum(t => t.Rows.Count);
            run.RowsReturned = totalRows;

            if (totalRows == 0 && report.SkipIfEmpty)
            {
                run.Status = "Skipped";
                _log.LogInformation("Report {Name}: no rows, email skipped.", report.Name);
                return;
            }

            var tz = SafeZone(report.TimeZoneId);
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
            var subject = ApplyTokens(report.Subject, report.Name, target.Name, local, totalRows);

            var stamp = local.ToString("yyyyMMdd_HHmm");
            var baseName = SafeFileName(report.Name);
            var attachments = new List<EmailAttachment>();
            if (report.AttachExcel)
                attachments.Add(new($"{baseName}_{stamp}.xlsx", _renderer.BuildExcel(tables),
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"));
            if (report.AttachCsv)
                for (var i = 0; i < tables.Count; i++)
                    attachments.Add(new($"{baseName}_{stamp}{(tables.Count > 1 ? $"_{i + 1}" : "")}.csv",
                        _renderer.BuildCsv(tables[i]), "text/csv"));

            var html = _renderer.BuildHtml(report.Name, target.Name, report.BodyIntro, tables, local, tz.StandardName,
                report.IncludeHtmlTable, _opt.MaxHtmlRows, attachments.Select(a => a.FileName));

            await _email.SendAsync(EmailListHelper.Split(report.Recipients), EmailListHelper.Split(report.Cc),
                subject, html, attachments, ct);

            run.Status = "Success";
        }
        catch (Exception ex)
        {
            run.Status = "Failed";
            var err = $"{ex.GetType().Name}: {ex.GetBaseException().Message}\n\n{ex}";
            run.Error = err.Length > 8000 ? err[..8000] : err;
            _log.LogError(ex, "Report {Name} (#{Id}) failed.", report.Name, report.Id);
            await NotifyFailureAsync(report, ex);
            throw;   // mark the Hangfire job as Failed so it is visible in the dashboard
        }
        finally
        {
            sw.Stop();
            run.DurationMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);
            report.LastRunUtc = run.StartedUtc;
            report.LastStatus = run.Status;
            _db.ReportRuns.Add(run);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task NotifyFailureAsync(ReportDefinition report, Exception ex)
    {
        try
        {
            var alertTo = await _email.GetFailureNotificationEmailAsync(CancellationToken.None);
            if (string.IsNullOrWhiteSpace(alertTo)) alertTo = _opt.FailureNotificationEmail;
            if (string.IsNullOrWhiteSpace(alertTo)) return;

            var html = ReportRenderer.BuildFailureHtml(
                report.Name, report.TargetDatabase?.Name ?? "?", ex.GetBaseException().Message, DateTime.UtcNow);
            await _email.SendAsync(EmailListHelper.Split(alertTo), Array.Empty<string>(),
                $"[FAILED] {report.Name}", html, Array.Empty<EmailAttachment>(), CancellationToken.None);
        }
        catch (Exception notifyEx)
        {
            _log.LogWarning(notifyEx, "Could not send failure notification for report {Id}.", report.Id);
        }
    }

    private TimeZoneInfo SafeZone(string id)
    {
        try { return TimeZoneHelper.Find(id); }
        catch { _log.LogWarning("Unknown time zone '{Tz}', using UTC.", id); return TimeZoneInfo.Utc; }
    }

    public static string ApplyTokens(string template, string reportName, string dbName, DateTime local, int rows) =>
        template.Replace("{ReportName}", reportName, StringComparison.OrdinalIgnoreCase)
                .Replace("{Database}", dbName, StringComparison.OrdinalIgnoreCase)
                .Replace("{DateTime}", local.ToString("dd MMM yyyy HH:mm"), StringComparison.OrdinalIgnoreCase)
                .Replace("{Date}", local.ToString("dd MMM yyyy"), StringComparison.OrdinalIgnoreCase)
                .Replace("{RowCount}", rows.ToString("N0"), StringComparison.OrdinalIgnoreCase);

    private static string SafeFileName(string name)
    {
        var clean = Regex.Replace(name, @"[^\w\-]+", "_").Trim('_');
        return clean.Length == 0 ? "report" : clean.Length > 60 ? clean[..60] : clean;
    }
}
