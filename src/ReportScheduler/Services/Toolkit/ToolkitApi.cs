using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Toolkit;

public sealed record ToolkitRunBody(string? Ref, string? Database, string? Sql, bool AllowChanges, string? ConfirmText = null);
/// <summary>One server and one database to run on (null database: the server's default).</summary>
public sealed record ToolkitTarget(string? Ref, string? Database);
/// <summary>Many targets: either <see cref="Targets"/> (server and database pairs) or <see cref="Refs"/> with one <see cref="Database"/> for all.</summary>
public sealed record ToolkitRunManyBody(string[]? Refs, string? Database, string? Sql, ToolkitTarget[]? Targets = null);
/// <summary>Result tables the page already shows, turned into an Excel workbook (one sheet each).</summary>
public sealed record ToolkitExportSheet(string? Name, string[]? Columns, System.Text.Json.JsonElement[][]? Rows);
public sealed record ToolkitExportBody(ToolkitExportSheet[]? Sheets);

/// <summary>Stops reading a request body after a fixed number of bytes, so a huge upload can not fill memory.</summary>
internal sealed class LimitedStream : Stream
{
    private readonly Stream _inner; private long _left;
    public LimitedStream(Stream inner, long max) { _inner = inner; _left = max + 1; }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _left)], ct);
        _left -= n; if (_left <= 0) throw new InvalidDataException("The file is too big (10 MB at most).");
        return n;
    }
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

/// <summary>
/// JSON endpoints behind the Query Toolkit: the query library, the Server Vault and the Query window (one server or many at once).
/// Sign-in is required, writes need the CSRF header, and every handler checks the person's vault rights itself.
/// </summary>
public static class ToolkitApi
{
    public const int MaxFanOut = 25, FanOutParallel = 4;
    /// <summary>Server and database pairs per run (at most <see cref="MaxFanOut"/> different servers).</summary>
    public const int MaxTargets = 200;

    public static void MapToolkitApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/toolkit").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader))
                return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        static bool IsAdmin(HttpContext h) => h.User.IsInRole("Admin");
        static IResult Denied() => Results.Json(new { error = "You do not have access to the Query Toolkit. Ask an administrator." }, statusCode: 403);

        api.MapGet("/access", async (HttpContext http, ServerVault vault, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            return Results.Ok(new { allowed = r.CanOpen, admin = r.Admin, canRun = r.CanRun, canReveal = r.CanReveal, sheets = r.Sheets, defaultSheets = ServerVault.DefaultSheets });
        });

        api.MapGet("/queries", async (HttpContext http, ServerVault vault, ToolkitStore store, CancellationToken ct) =>
        {
            if (!(await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct)).CanOpen) return Denied();
            return Results.Ok(await store.AllAsync(ct));
        });

        // ------------------------------------------------------------ library tabs and imported scripts
        api.MapGet("/tabs", async (HttpContext http, ServerVault vault, ToolkitStore store, CancellationToken ct) =>
            (await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct)).CanOpen ? Results.Ok(await store.TabsAsync(ct)) : Denied());

        api.MapPost("/tabs", async (HttpContext http, ToolkitTabBody body, ToolkitStore store, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var (error, id) = await store.CreateTabAsync(body.Name, http.User.Identity?.Name, ct);
            if (error is not null) return Results.BadRequest(new { error });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ToolkitTab", null, true, 0, $"Added tab '{body.Name?.Trim()}'");
            return Results.Ok(new { ok = true, id });
        });

        api.MapPut("/tabs/{id:int}", async (int id, HttpContext http, ToolkitTabBody body, ToolkitStore store, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var error = await store.RenameTabAsync(id, body.Name, ct);
            if (error is not null) return Results.BadRequest(new { error });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ToolkitTab", null, true, 0, $"Renamed tab #{id} to '{body.Name?.Trim()}'");
            return Results.Ok(new { ok = true });
        });

        api.MapDelete("/tabs/{id:int}", async (int id, HttpContext http, ToolkitStore store, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var error = await store.DeleteTabAsync(id, ct);
            if (error is not null) return Results.BadRequest(new { error });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ToolkitTab", null, true, 0, $"Removed tab #{id} and its entries");
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/queries", async (HttpContext http, ToolkitSaveBody body, ToolkitStore store, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var (error, id) = await store.SaveAsync(body, http.User.Identity?.Name, ct);
            if (error is not null) return Results.BadRequest(new { error });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ToolkitScript", body.Sql, true, 0, $"{(body.Id is null ? "Added" : "Changed")} '{body.Title?.Trim()}'");
            return Results.Ok(new { ok = true, id });
        });

        api.MapDelete("/queries/{id:int}", async (int id, HttpContext http, ToolkitStore store, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            if (!await store.DeleteAsync(id, ct)) return Results.NotFound(new { error = "Not found." });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ToolkitScript", null, true, 0, $"Removed entry #{id}");
            return Results.Ok(new { ok = true });
        });

        // Import a spreadsheet (.xlsx) or CSV. The file arrives as the raw request body (no form is parsed, no macro or formula runs); secrets in it are removed
        // before anything is stored. "preview" shows what would be imported and changes nothing.
        api.MapPost("/import/{mode:regex(^(preview|commit)$)}", async (string mode, HttpContext http, ToolkitStore store, MonitorAuditor audit, ReportScheduler.Services.Operations.OperationTracker tracker, string? name, string? map, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            using var op = tracker.BeginFor(http, "toolkit-import", mode == "preview" ? "Reading the spreadsheet" : "Importing the spreadsheet", "import");
            op.Report(percent: 5, message: "Receiving the file…");
            if (http.Request.ContentLength is > ToolkitImporter.MaxFileBytes) return Results.BadRequest(new { error = "The file is too big (10 MB at most)." });
            var ms = new MemoryStream();
            try { await using var limited = new LimitedStream(http.Request.Body, ToolkitImporter.MaxFileBytes); await limited.CopyToAsync(ms, ct); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            if (ms.Length == 0) return Results.BadRequest(new { error = "No file was sent." });
            ms.Position = 0;
            var file = Path.GetFileName(name ?? "import");
            List<ImportRow> rows;
            try
            {
                var head = ms.GetBuffer();
                var isXlsx = ms.Length > 4 && head[0] == 0x50 && head[1] == 0x4B;   // an .xlsx is a zip file
                rows = isXlsx ? ToolkitImporter.ReadXlsx(ms) : ToolkitImporter.ReadCsv(System.Text.Encoding.UTF8.GetString(ms.ToArray()).TrimStart('\ufeff'), Path.GetFileNameWithoutExtension(file));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Results.BadRequest(new { error = "That file could not be read as a spreadsheet: " + ex.Message }); }
            Dictionary<string, string>? tabNames = null;
            try { if (!string.IsNullOrWhiteSpace(map)) tabNames = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(map); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "The tab names were not understood." }); }
            op.Report(percent: 40, message: $"Read {rows.Count:N0} rows. Removing secrets and sorting scripts from links…");
            var plan = ToolkitImporter.Plan(rows, sheet => tabNames is not null && tabNames.TryGetValue(sheet, out var t) && ToolkitStore.ValidName(t) is { } v ? v : sheet);
            op.Report(percent: 70, message: mode == "preview" ? "Preparing the preview…" : $"Saving {plan.Items.Count:N0} entries…");
            if (mode == "preview")
                return Results.Ok(new { sheets = plan.Sheets.Values, items = plan.Items.Count, skipped = plan.Skipped.Take(200), skippedCount = plan.Skipped.Count, redactions = plan.Items.Sum(i => i.Redactions), changes = plan.Items.Count(i => i.ChangesData) });
            var outcome = await store.ApplyAsync(plan, file, http.User.Identity?.Name, ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ToolkitImport", null, true, 0, $"Imported '{file}': {outcome.Created} added, {outcome.Updated} updated, {outcome.Skipped.Count} skipped, {outcome.Redactions} secret value(s) removed");
            return Results.Ok(outcome);
        });

        // The same import for rows another tool already has (an integration, or a spreadsheet read elsewhere). Administrators only, same scrubbing.
        api.MapPost("/import/rows", async (HttpContext http, ImportRowsBody body, ToolkitStore store, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var rows = (body.Rows ?? new()).Take(ToolkitImporter.MaxRows + 5).Select(r => new ImportRow((r.Sheet ?? "Imported").Trim(), r.Cells ?? Array.Empty<string>(), r.Truncated)).ToList();
            if (rows.Count == 0) return Results.BadRequest(new { error = "No rows were sent." });
            var names = body.TabNames;
            var plan = ToolkitImporter.Plan(rows, sheet => names is not null && names.TryGetValue(sheet, out var t) && ToolkitStore.ValidName(t) is { } v ? v : sheet);
            var source = string.IsNullOrWhiteSpace(body.Source) ? "rows" : body.Source!.Trim();
            var outcome = await store.ApplyAsync(plan, source, http.User.Identity?.Name, ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ToolkitImport", null, true, 0, $"Imported rows from '{source}': {outcome.Created} added, {outcome.Updated} updated, {outcome.Skipped.Count} skipped, {outcome.Redactions} secret value(s) removed");
            return Results.Ok(outcome);
        });

        // ------------------------------------------------------------ vault
        api.MapGet("/vault", async (HttpContext http, ServerVault vault, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            return r.CanOpen ? Results.Ok(await vault.ListAsync(r, ct)) : Denied();
        });

        api.MapPost("/vault", async (HttpContext http, VaultSaveBody body, ServerVault vault, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var (error, id) = await vault.SaveAsync(body, http.User.Identity?.Name, ct);
            if (error is not null) return Results.BadRequest(new { error });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "VaultSave", null, true, 0, $"{(body.Id is null ? "Added" : "Updated")} '{body.Name}' on sheet {body.Sheet}");
            return Results.Ok(new { ok = true, id });
        });

        api.MapDelete("/vault/{id:int}", async (int id, HttpContext http, ServerVault vault, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var s = await vault.GetAsync(id, ct);
            if (s is null || !await vault.DeleteAsync(id, ct)) return Results.NotFound(new { error = "Not found." });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "VaultDelete", null, true, 0, $"Removed '{s.Name}' from sheet {s.Sheet}");
            return Results.Ok(new { ok = true });
        });

        // Showing a password is a deliberate act: it needs the right, and it is written to the audit log with who looked at which server.
        api.MapPost("/vault/{id:int}/reveal", async (int id, HttpContext http, ServerVault vault, MonitorAuditor audit, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            var s = await vault.GetAsync(id, ct);
            if (s is null || !r.SeesSheet(s.Sheet)) return Results.NotFound(new { error = "Not found." });
            if (!r.CanReveal) return Denied();
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "VaultReveal", null, true, 0, $"Password of '{s.Name}' (sheet {s.Sheet}) was shown");
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { userName = s.UserName, password = vault.RevealPassword(s) });
        });

        api.MapPost("/vault/{id:int}/test", async (int id, HttpContext http, ServerVault vault, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            var s = await vault.GetAsync(id, ct);
            if (s is null || !r.SeesSheet(s.Sheet)) return Results.NotFound(new { error = "Not found." });
            if (!r.CanRun) return Denied();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await using var conn = new SqlConnection(vault.ToTarget(s).Connection.ConnectionString);
                await conn.OpenAsync(ct);
                var v = Convert.ToString(await SqlRunner.ScalarAsync(conn, "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)) + ' · ' + CAST(SERVERPROPERTY('Edition') AS nvarchar(100))", 15, ct));
                return Results.Ok(new { ok = true, ms = (int)sw.ElapsedMilliseconds, message = "Connected · SQL Server " + v });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return Results.Ok(new { ok = false, ms = (int)sw.ElapsedMilliseconds, message = MonitorService.FriendlyError(ex) }); }
        });

        // ------------------------------------------------------------ who may use it (administrators only)
        api.MapGet("/grants", async (HttpContext http, ServerVault vault, AppDbContext db, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var users = await db.AppUsers.AsNoTracking().Where(u => u.IsActive && u.Role != "Admin").OrderBy(u => u.UserName).Select(u => new { u.UserName, u.DisplayName, u.Role }).ToListAsync(ct);
            return Results.Ok(new { grants = await vault.GrantsAsync(ct), users });
        });

        api.MapPut("/grants", async (HttpContext http, VaultGrantBody body, ServerVault vault, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            var error = await vault.SaveGrantAsync(body, http.User.Identity?.Name, ct);
            if (error is not null) return Results.BadRequest(new { error });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "VaultGrant", null, true, 0, $"'{body.UserName}': run={body.CanRun}, reveal={body.CanReveal}, sheets={(string.IsNullOrWhiteSpace(body.Sheets) ? "all" : body.Sheets)}");
            return Results.Ok(new { ok = true });
        });

        api.MapDelete("/grants/{userName}", async (string userName, HttpContext http, ServerVault vault, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Denied();
            await vault.RemoveGrantAsync(userName, ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "VaultGrant", null, true, 0, $"Access removed for '{userName}'");
            return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------ query window
        // Everything the person may run against: vault entries on their sheets, and (administrators only) the registered servers.
        api.MapGet("/servers", async (HttpContext http, ServerVault vault, MonitorTargets targets, AppDbContext db, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            if (!r.CanRun) return Denied();
            var list = new List<object>();
            foreach (var s in await vault.ListAsync(r, ct))
                list.Add(new { @ref = "v:" + s.Id, name = s.Name, group = "Vault · " + s.Sheet, sheet = s.Sheet, host = s.Host, database = s.Database, allowChanges = s.AllowChanges });
            if (r.Admin)
            {
                if (await targets.GetAsync(MonitorTargets.SchedulerDbId, ct) is { } builtIn)
                    list.Add(new { @ref = "m:0", name = builtIn.Name, group = "Registered", sheet = "Registered", host = builtIn.Server, database = builtIn.Connection.InitialCatalog, allowChanges = false });
                foreach (var t in await db.TargetDatabases.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync(ct))
                    if (await targets.GetAsync(t.Id, ct) is { } tt)
                        list.Add(new { @ref = "m:" + t.Id, name = tt.Name, group = "Registered", sheet = "Registered", host = tt.Server, database = tt.Connection.InitialCatalog, allowChanges = tt.AllowChanges });
            }
            return Results.Ok(list);
        });

        api.MapPost("/run", async (HttpContext http, ToolkitRunBody body, ServerVault vault, MonitorTargets targets, QueryConsole console, ReportScheduler.Services.Operations.OperationTracker tracker, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            if (!r.CanRun) return Denied();
            var t = await Resolve(body.Ref, r, vault, targets, ct);
            if (t is null) return Results.NotFound(new { error = "That server is not available to you." });
            using var op = tracker.BeginFor(http, "toolkit-run:" + t.Name, $"Running your statement on {t.Name}", "query");
            op.Report(message: "The server is executing it. Results appear when the last batch finishes.");
            var result = await console.RunOnAsync(http.User.Identity?.Name, t, body.Database, body.Sql ?? "", body.AllowChanges, ct, http.User, body.ConfirmText);
            if (result.Error is not null) op.Fail(result.Error);
            return Results.Ok(result);
        });

        // The databases of one server, for the database checkboxes. Only online databases the login may open.
        api.MapGet("/servers/databases", async (string? @ref, HttpContext http, ServerVault vault, MonitorTargets targets, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            if (!r.CanRun) return Denied();
            var t = await Resolve(@ref, r, vault, targets, ct);
            if (t is null) return Results.NotFound(new { error = "That server is not available to you." });
            var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(t.Connection.ConnectionString) { ApplicationName = "VishAi Toolkit", ConnectTimeout = 15 };
            try
            {
                await using var c = new Microsoft.Data.SqlClient.SqlConnection(b.ConnectionString); await c.OpenAsync(ct);
                // Azure SQL Database connected to a user database sees only that database
                await using var cmd = new Microsoft.Data.SqlClient.SqlCommand("IF CAST(SERVERPROPERTY('EngineEdition') AS int) = 5 AND DB_NAME() <> N'master' SELECT DB_NAME() ELSE SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY CASE WHEN database_id <= 4 THEN 1 ELSE 0 END, name", c) { CommandTimeout = 30 };
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                var list = new List<string>();
                while (await rd.ReadAsync(ct)) list.Add(rd.GetString(0));
                return Results.Ok(new { databases = list, @default = string.IsNullOrEmpty(b.InitialCatalog) ? null : b.InitialCatalog });
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) { return Results.BadRequest(new { error = "Could not list the databases: " + ex.Message }); }
        });

        // Result tables as an Excel file: built from what the page already received, so nothing is run again.
        api.MapPost("/export.xlsx", async (HttpContext http, ToolkitExportBody body, ServerVault vault, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            if (!r.CanRun) return Denied();
            var sheets = (body.Sheets ?? Array.Empty<ToolkitExportSheet>()).Where(x => x.Columns is { Length: > 0 }).Take(100).ToList();
            if (sheets.Count == 0) return Results.BadRequest(new { error = "There is nothing to export." });
            using var wb = new ClosedXML.Excel.XLWorkbook();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sh in sheets)
            {
                var name = SheetName(sh.Name, used);
                var ws = wb.Worksheets.Add(name);
                for (var c = 0; c < sh.Columns!.Length; c++) ws.Cell(1, c + 1).Value = sh.Columns[c];
                var row = 2;
                foreach (var cells in (sh.Rows ?? Array.Empty<System.Text.Json.JsonElement[]>()).Take(1_000_000))
                {
                    for (var c = 0; c < cells.Length && c < sh.Columns.Length; c++) ws.Cell(row, c + 1).Value = CellValue(cells[c]);
                    row++;
                }
                ws.Row(1).Style.Font.Bold = true; ws.SheetView.FreezeRows(1);
                if (row <= 2000) ws.Columns().AdjustToContents(1, Math.Min(row, 200), 8, 60);
            }
            var ms = new MemoryStream(); wb.SaveAs(ms);
            return Results.File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"toolkit-results-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
        });

        // One statement, many servers. Always read-only (the console's read-only transaction is rolled back), so a mistake can never change a whole fleet.
        api.MapPost("/run-many", async (HttpContext http, ToolkitRunManyBody body, ServerVault vault, MonitorTargets targets, IServiceScopeFactory scopes, ReportScheduler.Services.Operations.OperationTracker tracker, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, IsAdmin(http), ct);
            if (!r.CanRun) return Denied();
            // server and database pairs: chosen per server on the page, or one database (or the default) for every server
            var pairs = (body.Targets is { Length: > 0 }
                    ? body.Targets.Where(x => !string.IsNullOrWhiteSpace(x.Ref)).Select(x => (Ref: x.Ref!, Db: string.IsNullOrWhiteSpace(x.Database) ? null : x.Database.Trim()))
                    : (body.Refs ?? Array.Empty<string>()).Select(x => (Ref: x, Db: string.IsNullOrWhiteSpace(body.Database) ? null : body.Database.Trim())))
                .Distinct().ToArray();
            if (pairs.Length == 0) return Results.BadRequest(new { error = "Pick at least one server." });
            if (pairs.Select(x => x.Ref).Distinct().Count() > MaxFanOut) return Results.BadRequest(new { error = $"Pick {MaxFanOut} servers at most." });
            if (pairs.Length > MaxTargets) return Results.BadRequest(new { error = $"Pick {MaxTargets} databases at most in one run." });
            if (pairs.Any(x => x.Db is { Length: > 128 })) return Results.BadRequest(new { error = "A database name is too long." });
            if (string.IsNullOrWhiteSpace(body.Sql)) return Results.BadRequest(new { error = "Enter a statement to run." });

            var byRef = new Dictionary<string, MonitorTarget?>();
            foreach (var rf in pairs.Select(x => x.Ref).Distinct()) byRef[rf] = await Resolve(rf, r, vault, targets, ct);
            var resolved = pairs.Select(x => (x.Ref, T: byRef[x.Ref], x.Db)).ToList();

            var user = http.User.Identity?.Name;
            using var op = tracker.BeginFor(http, "toolkit-many", $"Running one statement on {resolved.Count} database(s)", "query");
            var finished = 0;
            op.Report(step: 0, total: resolved.Count, message: "Starting…");
            using var gate = new SemaphoreSlim(FanOutParallel);
            var tasks = resolved.Select(async x =>
            {
                if (x.T is null) return new { @ref = x.Ref, name = x.Ref, group = "", database = x.Db, ok = false, error = (string?)"Not available to you.", blocked = (string?)null, ms = 0, sets = new List<ResultSetDto>() };
                await gate.WaitAsync(ct);
                try
                {
                    // each server gets its own scope: the audit writer uses a database context that is not safe to share between threads
                    using var scope = scopes.CreateScope();
                    var res = await scope.ServiceProvider.GetRequiredService<QueryConsole>().RunOnAsync(user, x.T, x.Db, body.Sql!, false, ct);
                    return new { @ref = x.Ref, name = x.T.Name, group = x.T.Group, database = x.Db, ok = res.Error is null && res.Blocked is null, error = res.Error, blocked = res.Blocked, ms = res.DurationMs, sets = res.Sets };
                }
                finally { gate.Release(); op.Report(step: Interlocked.Increment(ref finished), total: resolved.Count, message: $"{finished} of {resolved.Count} database(s) answered"); }
            }).ToArray();
            return Results.Ok(await Task.WhenAll(tasks));
        });
    }

    /// <summary>Excel sheet names: at most 31 characters, none of : \ / ? * [ ], unique in the workbook.</summary>
    internal static string SheetName(string? wanted, HashSet<string> used)
    {
        var baseName = System.Text.RegularExpressions.Regex.Replace(string.IsNullOrWhiteSpace(wanted) ? "Result" : wanted.Trim(), @"[:\\/?*\[\]]", "-").Trim('\'');
        if (baseName.Length == 0) baseName = "Result";
        if (baseName.Length > 31) baseName = baseName[..31];
        var name = baseName; var n = 2;
        while (!used.Add(name)) { var suffix = " (" + n++ + ")"; name = (baseName.Length + suffix.Length > 31 ? baseName[..(31 - suffix.Length)] : baseName) + suffix; }
        return name;
    }

    /// <summary>A JSON cell as an Excel value: numbers stay numbers, true/false booleans, null empty; a text starting with = + - @ is kept as text.</summary>
    internal static ClosedXML.Excel.XLCellValue CellValue(System.Text.Json.JsonElement e) => e.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Number => e.TryGetDouble(out var d) ? d : e.GetRawText(),
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined => ClosedXML.Excel.Blank.Value,
        System.Text.Json.JsonValueKind.String => e.GetString() ?? "",
        _ => e.GetRawText()
    };

    /// <summary>"v:12" is a vault entry (needs the sheet), "m:3" a registered server (administrators only).</summary>
    private static async Task<MonitorTarget?> Resolve(string? reference, VaultRights r, ServerVault vault, MonitorTargets targets, CancellationToken ct)
    {
        if (reference is null || reference.Length < 3 || !int.TryParse(reference.AsSpan(2), out var id)) return null;
        if (reference.StartsWith("v:"))
        {
            var s = await vault.GetAsync(id, ct);
            return s is not null && r.SeesSheet(s.Sheet) ? vault.ToTarget(s) : null;
        }
        return reference.StartsWith("m:") && r.Admin ? await targets.GetAsync(id, ct) : null;
    }
}
