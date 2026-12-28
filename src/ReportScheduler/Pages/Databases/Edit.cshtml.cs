using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Pages.Databases;

public class EditModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    private readonly ILogger<EditModel> _logger;
    private readonly FleetCollector _fleet;

    public EditModel(AppDbContext db, ConnectionProtector protector, ILogger<EditModel> logger, FleetCollector fleet)
    {
        _db = db;
        _protector = protector;
        _logger = logger;
        _fleet = fleet;
    }

    public class InputModel
    {
        public int Id { get; set; }
        [Required, StringLength(100)] public string Name { get; set; } = "";
        [StringLength(500)] public string? Description { get; set; }
        /// <summary>How to connect. The connection string is built from these fields and stored encrypted; a blank password on edit keeps the saved one.</summary>
        public ConnectionForm Connection { get; set; } = new();
        public bool IsActive { get; set; } = true;
        /// <summary>Show this server on the Monitoring tiles.</summary>
        public bool MonitorEnabled { get; set; }
        [StringLength(50)] public string? MonitorGroup { get; set; }
        /// <summary>Network zone (EST / CST VPN, Azure). Blank = detected from the server's time zone.</summary>
        [StringLength(40), RegularExpression(@"^[A-Za-z0-9 ()+:._-]*$", ErrorMessage = "Use letters, digits, spaces and ( ) + : . _ - only.")] public string? NetworkZone { get; set; }
        /// <summary>Lets the console, session kill and AI "Apply" change this server. Off by default.</summary>
        public bool AllowChanges { get; set; }
    }

    [BindProperty] public InputModel Input { get; set; } = new();
    public string? CurrentSummary { get; private set; }
    public string? TestResult { get; private set; }
    public bool TestOk { get; private set; }
    /// <summary>What the server last reported: its time zone and the zone detected from it (shown next to the Network field).</summary>
    public string? DetectedZone { get; private set; }

    public async Task<IActionResult> OnGetAsync(int? id)
    {
        if (id is null) return Page();
        var d = await _db.TargetDatabases.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (d is null) return NotFound();
        Input = new InputModel
        {
            Id = d.Id, Name = d.Name, Description = d.Description, IsActive = d.IsActive,
            MonitorEnabled = d.MonitorEnabled, MonitorGroup = d.MonitorGroup, AllowChanges = d.AllowChanges,
            NetworkZone = d.NetworkZoneAuto ? null : d.NetworkZone
        };
        DetectedZone = d.ServerTimeZone is null ? null : $"{d.ServerTimeZone}" + (d.NetworkZoneAuto && d.NetworkZone is not null ? $" → {d.NetworkZone}" : "");
        CurrentSummary = _protector.Describe(d.ConnectionStringProtected);
        LoadSaved(d.ConnectionStringProtected);
        return Page();
    }

    /// <summary>Fills the form from the saved connection (never the password) and remembers whether one is saved.</summary>
    private void LoadSaved(string protectedConnection)
    {
        try
        {
            var plain = _protector.Unprotect(protectedConnection);
            Input.Connection = ConnectionFormMapper.Parse(plain);
            HasSavedPassword = ConnectionFormMapper.HasSavedPassword(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            Input.Connection = new ConnectionForm();   // unreadable: the user re-enters it
        }
    }

    public bool HasSavedPassword { get; private set; }

    /// <summary>Validates the dialog fields and builds the connection string. Returns null (with model errors) when invalid.</summary>
    private string? BuildConnection(TargetDatabase? existing)
    {
        string? plain = null;
        if (existing is not null && !string.IsNullOrEmpty(existing.ConnectionStringProtected))
        {
            try { plain = _protector.Unprotect(existing.ConnectionStringProtected); } catch (CryptographicException) { /* start fresh */ }
        }
        // A saved password only carries over while the sign-in method stays one that uses it.
        var hasSaved = plain is not null && ConnectionFormMapper.HasSavedPassword(plain) && ConnectionFormMapper.NeedsPassword(Input.Connection.AuthType);
        HasSavedPassword = hasSaved;
        var errors = ConnectionFormMapper.Validate(Input.Connection, hasSaved);
        foreach (var (field, message) in errors) ModelState.AddModelError("Input.Connection." + field, message);
        if (errors.Count > 0) return null;
        try
        {
            var cs = ConnectionFormMapper.Build(Input.Connection, plain);
            ConnectionProtector.Validate(cs);
            return cs;
        }
        catch (ArgumentException ex)
        {
            ModelState.AddModelError("", "These connection details are not valid: " + ex.Message);
            return null;
        }
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var existing = Input.Id > 0 ? await _db.TargetDatabases.FindAsync(Input.Id) : null;
        if (Input.Id > 0 && existing is null) return NotFound();

        var connectionString = BuildConnection(existing);
        if (await _db.TargetDatabases.AnyAsync(d => d.Name == Input.Name && d.Id != Input.Id))
            ModelState.AddModelError("Input.Name", "A database with this name already exists.");

        if (!ModelState.IsValid)
        {
            CurrentSummary = existing is null ? null : _protector.Describe(existing.ConnectionStringProtected);
            return Page();
        }


        var entity = existing ?? new TargetDatabase();
        entity.Name = Input.Name.Trim();
        entity.Description = Input.Description?.Trim();
        entity.IsActive = Input.IsActive;
        entity.MonitorEnabled = Input.MonitorEnabled;
        entity.MonitorGroup = string.IsNullOrWhiteSpace(Input.MonitorGroup) ? null : Input.MonitorGroup.Trim();
        entity.AllowChanges = Input.AllowChanges;
        // Blank = let the poller detect it from the server's time zone; a value typed here is kept and never replaced by detection.
        var zone = string.IsNullOrWhiteSpace(Input.NetworkZone) ? null : Input.NetworkZone.Trim();
        if (zone is null) { if (!entity.NetworkZoneAuto) entity.NetworkZone = null; entity.NetworkZoneAuto = true; }
        else { entity.NetworkZone = zone; entity.NetworkZoneAuto = false; }
        if (existing is null) _db.TargetDatabases.Add(entity);

        try
        {
            entity.ConnectionStringProtected = _protector.Protect(connectionString!);

            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
            var saved = await _db.TargetDatabases.AsNoTracking()
                .AnyAsync(d => d.Name == entity.Name && d.Id == entity.Id);
            if (!saved)
                throw new InvalidOperationException("The database save completed, but the saved record could not be verified.");
        }
        catch (Exception ex) when (ex is DbUpdateException or SqlException or CryptographicException or InvalidOperationException)
        {
            _logger.LogError(ex, "Could not save target database {DatabaseName}.", entity.Name);
            ModelState.AddModelError("", $"Could not save this database to the scheduler database: {ex.GetBaseException().Message}");
            CurrentSummary = existing is null ? null : _protector.Describe(existing.ConnectionStringProtected);
            return Page();
        }
        if (entity.MonitorEnabled) _fleet.RequestRefresh();   // show it on the Monitoring tiles right away
        TempData["Ok"] = $"Database '{entity.Name}' saved.";
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        var existing = Input.Id > 0 ? await _db.TargetDatabases.AsNoTracking().FirstOrDefaultAsync(x => x.Id == Input.Id, ct) : null;
        if (existing is not null) CurrentSummary = _protector.Describe(existing.ConnectionStringProtected);
        ModelState.Clear();
        var cs = BuildConnection(existing);
        if (cs is null)
        {
            TestResult = "Fix the highlighted fields first: " + string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
            return Page();
        }

        try
        {
            TestResult = await ReportExecutor.TestConnectionAsync(cs, ct);
            TestOk = true;
        }
        catch (Exception ex)
        {
            TestResult = "Connection failed: " + MonitorService.FriendlyError(ex);
        }
        return Page();
    }
}