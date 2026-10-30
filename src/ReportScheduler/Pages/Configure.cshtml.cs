using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Pages;

public class ConfigureModel : PageModel
{
    private const int ConfigurationId = 1;
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    private readonly EmailSender _email;
    private readonly ILogger<ConfigureModel> _logger;

    public ConfigureModel(AppDbContext db, ConnectionProtector protector, EmailSender email, ILogger<ConfigureModel> logger)
    {
        _db = db;
        _protector = protector;
        _email = email;
        _logger = logger;
    }

    public sealed class InputModel
    {
        /// <summary>Smtp | SendGridApi</summary>
        [Required] public string Provider { get; set; } = "Smtp";
        [StringLength(255)] public string? Host { get; set; }
        [Range(1, 65535)] public int Port { get; set; } = 587;
        [Required] public string Security { get; set; } = "StartTls";
        [StringLength(255)] public string? Username { get; set; }
        /// <summary>SMTP password, or the SendGrid API key when Provider = SendGridApi.</summary>
        [StringLength(4000)] public string? Password { get; set; }
        [Required, EmailAddress, StringLength(320)] public string FromAddress { get; set; } = "";
        [Required, StringLength(200)] public string FromName { get; set; } = "Report Scheduler";
        [EmailAddress, StringLength(320)] public string? FailureNotificationEmail { get; set; }
        [EmailAddress, StringLength(320)] public string? TestRecipient { get; set; }
    }

    [BindProperty] public InputModel Input { get; set; } = new();
    public bool PasswordConfigured { get; private set; }
    public string? TestResult { get; private set; }
    public bool TestOk { get; private set; }
    public string SchedulerDatabaseLocation => GetSchedulerDatabaseLocation();

    public async Task OnGetAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        ValidateProvider();
        var hasSecret = false;
        try
        {
            var existing = await _db.SmtpConfigurations.SingleOrDefaultAsync(x => x.Id == ConfigurationId, ct);
            hasSecret = !string.IsNullOrWhiteSpace(existing?.PasswordProtected);
            var isApi = Input.Provider == "SendGridApi";

            if (string.IsNullOrWhiteSpace(Input.Password) && !hasSecret && (isApi || !string.IsNullOrWhiteSpace(Input.Username)))
            {
                ModelState.AddModelError("Input.Password", isApi
                    ? "A SendGrid API key is required."
                    : "A password is required when SMTP authentication is enabled.");
            }

            if (!ModelState.IsValid)
            {
                PasswordConfigured = hasSecret;
                return Page();
            }

            var row = existing ?? new SmtpConfiguration { Id = ConfigurationId };
            row.Provider = Input.Provider;
            // The API provider needs no SMTP server settings; keep the columns populated but unused.
            row.Host = isApi ? "" : Input.Host!.Trim();
            row.Port = isApi ? 443 : Input.Port;
            row.Security = isApi ? "None" : Input.Security;
            row.Username = isApi || string.IsNullOrWhiteSpace(Input.Username) ? null : Input.Username.Trim();
            row.FromAddress = Input.FromAddress.Trim();
            row.FromName = Input.FromName.Trim();
            row.FailureNotificationEmail = string.IsNullOrWhiteSpace(Input.FailureNotificationEmail)
                ? null : Input.FailureNotificationEmail.Trim();
            row.UpdatedUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(Input.Password))
                row.PasswordProtected = _protector.Protect(Input.Password.Trim());

            if (existing is null) _db.SmtpConfigurations.Add(row);
            await _db.SaveChangesAsync(ct);

            if (!await _db.SmtpConfigurations.AsNoTracking()
                    .AnyAsync(x => x.Id == ConfigurationId, ct))
            {
                throw new InvalidOperationException(
                    $"The scheduler database did not return the SMTP configuration after saving ({SchedulerDatabaseLocation}).");
            }

            _logger.LogInformation(
                "Saved email configuration to scheduler database {DatabaseLocation}.",
                SchedulerDatabaseLocation);
            TempData["Ok"] = "Email configuration saved. You won't need to enter it again.";
            return RedirectToPage();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not save email configuration to scheduler database {DatabaseLocation}.", SchedulerDatabaseLocation);
            ModelState.AddModelError("",
                $"Could not save the configuration to scheduler database {SchedulerDatabaseLocation}: {ex.GetBaseException().Message}");
            PasswordConfigured = hasSecret;
            return Page();
        }
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        ModelState.Clear();
        ValidateProvider();
        if (!new EmailAddressAttribute().IsValid(Input.TestRecipient) || string.IsNullOrWhiteSpace(Input.TestRecipient))
            ModelState.AddModelError("Input.TestRecipient", "Enter a valid test recipient email address.");
        if (!ModelState.IsValid)
        {
            await LoadExistingSecretStatusAsync(ct);
            return Page();
        }

        try
        {
            var password = Input.Password;
            if (string.IsNullOrEmpty(password))
            {
                var existing = await _db.SmtpConfigurations.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == ConfigurationId, ct);
                if (!string.IsNullOrEmpty(existing?.PasswordProtected))
                    password = _protector.Unprotect(existing.PasswordProtected);
            }

            var isApi = Input.Provider == "SendGridApi";
            await _email.TestAsync(new SmtpOptions
            {
                Provider = Input.Provider,
                Host = isApi ? "" : Input.Host ?? "",
                Port = Input.Port,
                Security = Input.Security,
                Username = isApi ? null : Input.Username,
                FromAddress = Input.FromAddress,
                FromName = Input.FromName
            }, password?.Trim() ?? "", Input.TestRecipient!, ct);
            TestOk = true;
            TestResult = "Test email sent successfully.";
        }
        catch (Exception ex)
        {
            TestResult = "Test failed: " + ex.GetBaseException().Message;
        }

        await LoadExistingSecretStatusAsync(ct);
        return Page();
    }

    private void ValidateProvider()
    {
        if (Input.Provider is not ("Smtp" or "SendGridApi"))
        {
            ModelState.AddModelError("Input.Provider", "Choose a supported provider.");
            return;
        }
        if (Input.Provider == "SendGridApi")
        {
            // SMTP-only fields are irrelevant here; don't let them block the form.
            ModelState.Remove("Input.Host");
            ModelState.Remove("Input.Port");
            ModelState.Remove("Input.Security");
            return;
        }
        if (string.IsNullOrWhiteSpace(Input.Host))
            ModelState.AddModelError("Input.Host", "SMTP host is required.");
        if (Input.Security is not ("StartTls" or "SslOnConnect" or "Auto" or "None"))
            ModelState.AddModelError("Input.Security", "Choose a supported SMTP security mode.");
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var row = await _db.SmtpConfigurations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == ConfigurationId, ct);
        if (row is null) return;
        Input = new InputModel
        {
            Provider = row.Provider,
            Host = row.Host,
            Port = row.Port,
            Security = row.Security,
            Username = row.Username,
            FromAddress = row.FromAddress,
            FromName = row.FromName,
            FailureNotificationEmail = row.FailureNotificationEmail
        };
        PasswordConfigured = !string.IsNullOrWhiteSpace(row.PasswordProtected);
    }

    private async Task LoadExistingSecretStatusAsync(CancellationToken ct)
    {
        PasswordConfigured = await _db.SmtpConfigurations.AsNoTracking()
            .AnyAsync(x => x.Id == ConfigurationId && x.PasswordProtected != null, ct);
    }

    private string GetSchedulerDatabaseLocation()
    {
        var connection = _db.Database.GetDbConnection();
        return $"{connection.DataSource} / {connection.Database}";
    }
}
