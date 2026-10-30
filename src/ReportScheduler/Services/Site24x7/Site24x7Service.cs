using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Site24x7;

/// <summary>Where a Site24x7 account lives. The API host and the Zoho accounts host (for the OAuth token) differ per data center.</summary>
public sealed record DataCenter(string Key, string Label, string ApiRoot, string AccountsRoot)
{
    public static readonly DataCenter[] All =
    {
        new("us", "United States (.com)", "https://www.site24x7.com", "https://accounts.zoho.com"),
        new("eu", "Europe (.eu)", "https://www.site24x7.eu", "https://accounts.zoho.eu"),
        new("in", "India (.in)", "https://www.site24x7.in", "https://accounts.zoho.in"),
        new("au", "Australia (.net.au)", "https://www.site24x7.net.au", "https://accounts.zoho.com.au"),
        new("cn", "China (.cn)", "https://www.site24x7.cn", "https://accounts.zoho.com.cn"),
        new("jp", "Japan (.jp)", "https://app.site24x7.jp", "https://accounts.zoho.jp"),
        new("ca", "Canada (.ca)", "https://www.site24x7.ca", "https://accounts.zohocloud.ca"),
        new("uk", "United Kingdom (.uk)", "https://app.site24x7.uk", "https://accounts.zoho.uk"),
        new("ae", "UAE (.ae)", "https://app.site24x7.ae", "https://accounts.zoho.ae"),
        new("sa", "Saudi Arabia (.sa)", "https://www.site24x7.sa", "https://accounts.zoho.sa"),
    };
    public static DataCenter Find(string? key) => All.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}

/// <summary>Report periods of the Site24x7 API (its "period constants").</summary>
public static class Periods
{
    public static readonly (int Id, string Label)[] All =
    {
        (0, "Last 1 hour"), (17, "Last 6 hours"), (18, "Last 12 hours"), (1, "Last 24 hours"), (3, "Today"), (4, "Yesterday"), (2, "Last 7 days"), (11, "This week"),
        (12, "Last week"), (5, "Last 30 days"), (13, "This month"), (7, "Last month"), (25, "Last 3 months"),
    };
    public static string Label(int id) => All.FirstOrDefault(p => p.Id == id).Label ?? "Period " + id;
}

/// <summary>One monitor in a collected report.</summary>
public sealed class MonitorRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    /// <summary>Up, Down, Trouble, Critical, Suspended, Maintenance or Unknown.</summary>
    public string Status { get; set; } = "Unknown";
    public string? Group { get; set; }
    public double? Availability { get; set; }
    public int? Outages { get; set; }
    public string? Downtime { get; set; }
    public double? ResponseMs { get; set; }
    public string? Error { get; set; }
    /// <summary>The raw per-monitor summary from Site24x7, so nothing is lost if a field is not mapped.</summary>
    public string? Raw { get; set; }
}

public sealed class Site24x7Report
{
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    public int Period { get; set; } = 1;
    public string PeriodLabel => Periods.Label(Period);
    public List<MonitorRow> Monitors { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public int Up => Monitors.Count(m => m.Status == "Up");
    public int Down => Monitors.Count(m => m.Status is "Down" or "Critical");
    public int Trouble => Monitors.Count(m => m.Status == "Trouble");
    public double? AvgAvailability => Monitors.Where(m => m.Availability is not null).Select(m => m.Availability!.Value).DefaultIfEmpty(double.NaN).Average() is var a && !double.IsNaN(a) ? Math.Round(a, 3) : null;
}

/// <summary>
/// Talks to the Site24x7 REST API v2 (OAuth 2.0 with a refresh token) and turns what it returns into a report. Every field is read tolerantly: Site24x7 versions
/// its responses, and one monitor that cannot be summarised is reported on its row instead of failing the whole collection.
/// </summary>
public sealed partial class Site24x7Service
{
    private const int MaxMonitors = 150;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IHttpClientFactory _http;
    private readonly IServiceScopeFactory _scopes;
    private readonly ConnectionProtector _protector;
    private (string Key, string Token, DateTime Expires)? _token;

    private readonly string? _accountsOverride, _apiOverride;

    public Site24x7Service(IHttpClientFactory http, IServiceScopeFactory scopes, ConnectionProtector protector, IConfiguration? config = null)
    {
        _http = http; _scopes = scopes; _protector = protector;
        _accountsOverride = config?["Site24x7:AccountsRoot"]; _apiOverride = config?["Site24x7:ApiRoot"];   // automated tests point these at a fake Zoho; empty in real use
    }

    /// <summary>The data center, with the addresses replaced only when the test overrides are set.</summary>
    private DataCenter Dc(string? key)
    {
        var d = DataCenter.Find(key);
        return string.IsNullOrWhiteSpace(_accountsOverride) && string.IsNullOrWhiteSpace(_apiOverride) ? d
            : d with { AccountsRoot = string.IsNullOrWhiteSpace(_accountsOverride) ? d.AccountsRoot : _accountsOverride.TrimEnd('/'), ApiRoot = string.IsNullOrWhiteSpace(_apiOverride) ? d.ApiRoot : _apiOverride.TrimEnd('/') };
    }

    // ---------------------------------------------------------------- settings

    public async Task<Site24x7Settings> GetSettingsAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Site24x7Settings.AsNoTracking().FirstOrDefaultAsync(ct) ?? new Site24x7Settings();
    }

    public record SettingsInput(string? DataCenter, string? ClientId, string? ClientSecret, string? RefreshToken, bool Enabled, int PollMinutes, int Period, string? ReportEmails, bool EmailDaily);

    public async Task SaveSettingsAsync(SettingsInput i, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var s = await db.Site24x7Settings.FirstOrDefaultAsync(ct);
        if (s is null) { s = new Site24x7Settings { Id = 1 }; db.Site24x7Settings.Add(s); }
        s.DataCenter = DataCenter.Find(i.DataCenter).Key;
        if (!string.IsNullOrWhiteSpace(i.ClientId)) s.ClientId = i.ClientId.Trim();   // blank keeps the saved id (saving the schedule must not wipe the login)
        if (!string.IsNullOrWhiteSpace(i.ClientSecret)) s.ClientSecretProtected = _protector.Protect(i.ClientSecret.Trim());     // blank = keep the saved one
        if (!string.IsNullOrWhiteSpace(i.RefreshToken)) s.RefreshTokenProtected = _protector.Protect(i.RefreshToken.Trim());
        s.Enabled = i.Enabled; s.PollMinutes = Math.Clamp(i.PollMinutes, 5, 1440);
        s.Period = Periods.All.Any(p => p.Id == i.Period) ? i.Period : 1;
        s.ReportEmails = string.IsNullOrWhiteSpace(i.ReportEmails) ? null : i.ReportEmails.Trim()[..Math.Min(500, i.ReportEmails.Trim().Length)];
        s.EmailDaily = i.EmailDaily; s.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        _token = null;
    }

    public static bool IsConfigured(Site24x7Settings s) => !string.IsNullOrEmpty(s.ClientId) && !string.IsNullOrEmpty(s.ClientSecretProtected) && !string.IsNullOrEmpty(s.RefreshTokenProtected);

    // ---------------------------------------------------------------- OAuth + calls

    private async Task<string> AccessTokenAsync(Site24x7Settings s, bool force, CancellationToken ct)
    {
        var key = s.DataCenter + "|" + s.ClientId + "|" + s.UpdatedUtc.Ticks;
        if (!force && _token is { } t && t.Key == key && t.Expires > DateTime.UtcNow.AddMinutes(2)) return t.Token;
        var dc = Dc(s.DataCenter);
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = s.ClientId!, ["client_secret"] = _protector.Unprotect(s.ClientSecretProtected!),
            ["refresh_token"] = _protector.Unprotect(s.RefreshTokenProtected!), ["grant_type"] = "refresh_token"
        });
        using var http = _http.CreateClient("site24x7");
        using var resp = await http.PostAsync(dc.AccountsRoot + "/oauth/v2/token", form, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        if (!doc.RootElement.TryGetProperty("access_token", out var at) || at.ValueKind != JsonValueKind.String)
        {
            var why = doc.RootElement.TryGetProperty("error", out var e) ? e.ToString() : $"HTTP {(int)resp.StatusCode}";
            throw new InvalidOperationException($"Site24x7 refused the credentials ({why}). Check the data center, client id, client secret and refresh token (the refresh token must belong to this client and this data center).");
        }
        var life = doc.RootElement.TryGetProperty("expires_in", out var ex) && ex.TryGetInt32(out var sec) ? sec : 3600;
        _token = (key, at.GetString()!, DateTime.UtcNow.AddSeconds(life));
        return _token.Value.Token;
    }

    private async Task<JsonDocument> GetAsync(Site24x7Settings s, string path, CancellationToken ct)
    {
        var dc = Dc(s.DataCenter);
        for (var attempt = 0; ; attempt++)
        {
            var token = await AccessTokenAsync(s, attempt > 0, ct);
            using var req = new HttpRequestMessage(HttpMethod.Get, dc.ApiRoot + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", token);
            req.Headers.TryAddWithoutValidation("Accept", "application/json; version=2.0");
            using var http = _http.CreateClient("site24x7");
            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0) continue;   // the token may have just expired: get a new one once
            if (!resp.IsSuccessStatusCode)
            {
                var msg = TryMessage(body) ?? $"HTTP {(int)resp.StatusCode}";
                throw new InvalidOperationException($"Site24x7 {path.Split('?')[0]}: {msg}" + (resp.StatusCode == System.Net.HttpStatusCode.Forbidden || msg.Contains("1100") ? " (the refresh token needs the scopes Site24x7.Admin.Read, Site24x7.Reports.Read, Site24x7.Account.Read and Site24x7.Operations.Read)" : ""));
            }
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
    }

    private static string? TryMessage(string body)
    {
        try { using var d = JsonDocument.Parse(body); return d.RootElement.TryGetProperty("message", out var m) ? m.ToString() + (d.RootElement.TryGetProperty("code", out var c) ? " (code " + c + ")" : "") : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Checks the credentials and returns how many monitors the account has.</summary>
    public async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        var s = await GetSettingsAsync(ct);
        if (!IsConfigured(s)) return (false, "Enter the client id, client secret and refresh token first.");
        try
        {
            using var doc = await GetAsync(s, "/api/monitors", ct);
            var n = FindMonitorArrays(doc.RootElement, "monitors").Sum(a => a.GetArrayLength());
            return (true, $"Connected to Site24x7 ({Dc(s.DataCenter).Label}). The account has {n} monitor(s).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return (false, ex.GetBaseException().Message); }
    }

    // ---------------------------------------------------------------- collection

    public async Task<Site24x7Report> CollectAsync(int? period, CancellationToken ct)
    {
        var s = await GetSettingsAsync(ct);
        if (!IsConfigured(s)) throw new InvalidOperationException("Site24x7 is not configured yet.");
        var p = period ?? s.Period;
        var report = new Site24x7Report { Period = p };

        // 1) every monitor with its current status (current_status also lists them by group), 2) the monitor list for names and types.
        var rows = new Dictionary<string, MonitorRow>();
        try
        {
            using var doc = await GetAsync(s, "/api/monitors", ct);
            foreach (var (m, grp) in FindMonitors(doc.RootElement)) { var r = RowOf(m); r.Group ??= grp; if (r.Id.Length > 0) rows[r.Id] = r; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { report.Notes.Add("Monitor list: " + ex.GetBaseException().Message); }
        try
        {
            using var doc = await GetAsync(s, "/api/current_status", ct);
            foreach (var (m, grp) in FindMonitors(doc.RootElement))
            {
                var r = RowOf(m); r.Group ??= grp; if (r.Id.Length == 0) continue;
                if (rows.TryGetValue(r.Id, out var have)) { have.Status = r.Status != "Unknown" ? r.Status : have.Status; have.Group ??= r.Group; if (have.ResponseMs is null) have.ResponseMs = r.ResponseMs; if (have.Name.Length == 0) have.Name = r.Name; }
                else rows[r.Id] = r;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { report.Notes.Add("Current status: " + ex.GetBaseException().Message); }

        var list = rows.Values.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count > MaxMonitors) { report.Notes.Add($"Only the first {MaxMonitors} of {list.Count} monitors were summarised."); list = list.Take(MaxMonitors).ToList(); }

        // 3) the summary report of each monitor for the period (availability, outages, response time), a few at a time.
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(list.Select(async r =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var doc = await GetAsync(s, $"/api/reports/summary/{Uri.EscapeDataString(r.Id)}?period={p}", ct);
                ApplySummary(r, doc.RootElement);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { r.Error = ex.GetBaseException().Message; }
            finally { gate.Release(); }
        }));
        report.Monitors = list;
        if (list.Count > 0 && list.All(r => r.Error is not null)) report.Notes.Add("No monitor could be summarised. The first error: " + list[0].Error);
        return report;
    }

    // ---------------------------------------------------------------- tolerant parsing (public for tests)

    private static IEnumerable<JsonElement> FindMonitorArrays(JsonElement root, string name)
    {
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var p in root.EnumerateObject())
            {
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array) yield return p.Value;
                else foreach (var x in FindMonitorArrays(p.Value, name)) yield return x;
            }
        else if (root.ValueKind == JsonValueKind.Array)
            foreach (var e in root.EnumerateArray()) foreach (var x in FindMonitorArrays(e, name)) yield return x;
    }

    /// <summary>Every object that looks like a monitor (has a monitor id), wherever it sits in the response (plain list, or nested under monitor groups), with the name of the group it sits in.</summary>
    public static IEnumerable<(JsonElement Monitor, string? Group)> FindMonitors(JsonElement root, string? group = null)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (Str(root, "monitor_id") is { Length: > 0 }) { yield return (root, group); yield break; }
            var g = Str(root, "group_name", "monitor_group_name") ?? group;
            foreach (var p in root.EnumerateObject()) foreach (var x in FindMonitors(p.Value, g)) yield return x;
        }
        else if (root.ValueKind == JsonValueKind.Array)
            foreach (var e in root.EnumerateArray()) foreach (var x in FindMonitors(e, group)) yield return x;
    }

    private static string? Str(JsonElement o, params string[] names)
    {
        if (o.ValueKind != JsonValueKind.Object) return null;
        foreach (var n in names)
            foreach (var p in o.EnumerateObject())
                if (p.Name.Equals(n, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number) return p.Value.ToString();
        return null;
    }

    public static string StatusName(string? raw) => raw switch
    {
        "0" => "Down", "1" => "Up", "2" => "Trouble", "3" => "Critical", "5" => "Suspended", "7" => "Maintenance", "9" => "Unknown",
        null or "" => "Unknown",
        var t => t.ToLowerInvariant() switch { "up" => "Up", "down" => "Down", "trouble" => "Trouble", "critical" => "Critical", "suspended" => "Suspended", "maintenance" => "Maintenance", _ => "Unknown" }
    };

    public static MonitorRow RowOf(JsonElement m) => new()
    {
        Id = Str(m, "monitor_id") ?? "",
        Name = Str(m, "display_name", "name", "monitor_name") ?? "",
        Type = Str(m, "type", "monitor_type") ?? "",
        Status = StatusName(Str(m, "status", "state")),
        Group = Str(m, "group_name", "monitor_group_name"),
        ResponseMs = Num(Str(m, "attribute_value", "response_time", "average_response_time")),
    };

    private static double? Num(string? s) => double.TryParse(s?.Replace("ms", "").Replace(",", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>Reads the summary of one monitor. The response is searched by key name (availability, outage count, downtime, response time) wherever it sits, and kept raw too.</summary>
    public static void ApplySummary(MonitorRow r, JsonElement root)
    {
        var flat = new List<(string Key, JsonElement Val, string Parent)>();
        void Walk(JsonElement e, int depth, string parent)
        {
            if (depth > 6) return;
            if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject()) { flat.Add((p.Name, p.Value, parent)); Walk(p.Value, depth + 1, p.Name.ToLowerInvariant()); }
            else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray().Take(20)) Walk(x, depth + 1, parent);
        }
        Walk(root, 0, "");
        string? Pick(Func<string, bool> key, Func<string, bool>? parent = null) =>
            flat.Where(f => key(f.Key.ToLowerInvariant()) && (parent is null || parent(f.Parent)) && f.Val.ValueKind is JsonValueKind.String or JsonValueKind.Number).Select(f => f.Val.ToString()).FirstOrDefault(v => v.Length > 0);

        r.Availability = Num(Pick(k => k.Contains("availability") && !k.Contains("duration") && !k.Contains("count"))?.Replace("%", ""));
        var outages = Pick(k => k is "outage_count" or "downtime_count" or "outages" or "no_of_outages" or "down_count" || (k.Contains("outage") && k.Contains("count")));
        r.Outages = Num(outages) is { } n ? (int)n : null;
        r.Downtime = Pick(k => k.Contains("downtime") && !k.Contains("count") || k.Contains("unavailable") && !k.Contains("count") || k is "total_outage_duration" or "outage_duration");
        r.ResponseMs ??= Num(Pick(k => k.Contains("response") && (k.Contains("avg") || k.Contains("average") || k == "response_time"))
            ?? Pick(k => k is "average" or "avg" or "average_value" or "avg_response_time", p => p.Contains("response")));
        var raw = root.GetRawText();
        r.Raw = raw.Length > 6000 ? raw[..6000] + "…" : raw;
    }

    // ---------------------------------------------------------------- stored snapshots

    public async Task<Site24x7Snapshot> CollectAndStoreAsync(int? period, CancellationToken ct)
    {
        var snap = new Site24x7Snapshot { Period = period ?? (await GetSettingsAsync(ct)).Period };
        try
        {
            var rep = await CollectAsync(period, ct);
            snap.Json = JsonSerializer.Serialize(rep, Json); snap.Ok = true;
            snap.MonitorCount = rep.Monitors.Count; snap.DownCount = rep.Down; snap.AvgAvailability = rep.AvgAvailability;
            snap.Error = rep.Notes.Count > 0 ? string.Join(" | ", rep.Notes).Left(1000) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { snap.Ok = false; snap.Error = ex.GetBaseException().Message.Left(1000); }
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Site24x7Snapshots.Add(snap);
        var old = await db.Site24x7Snapshots.Where(x => x.CollectedUtc < DateTime.UtcNow.AddDays(-45)).ToListAsync(ct);
        db.Site24x7Snapshots.RemoveRange(old);
        await db.SaveChangesAsync(ct);
        return snap;
    }

    public static Site24x7Report? Parse(Site24x7Snapshot? s) => s is { Ok: true } && !string.IsNullOrEmpty(s.Json) ? JsonSerializer.Deserialize<Site24x7Report>(s.Json, Json) : null;

    // ---------------------------------------------------------------- report output

    public static string ToCsv(Site24x7Report r)
    {
        static string C(object? v) { var s = Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""; return s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s; }
        var sb = new StringBuilder("Monitor,Type,Group,Status,Availability %,Outages,Downtime,Avg response (ms),Period,Collected (UTC),Note\r\n");
        foreach (var m in r.Monitors)
            sb.Append(string.Join(',', C(m.Name), C(m.Type), C(m.Group), C(m.Status), C(m.Availability), C(m.Outages), C(m.Downtime), C(m.ResponseMs), C(r.PeriodLabel), C(r.CollectedUtc.ToString("u")), C(m.Error))).Append("\r\n");
        return sb.ToString();
    }

    public static string ToHtml(Site24x7Report r)
    {
        static string H(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        string Color(string st) => st switch { "Up" => "#15803d", "Down" or "Critical" => "#b91c1c", "Trouble" => "#b45309", _ => "#6b7280" };
        var sb = new StringBuilder($"<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px\"><h3>Site24x7 report · {H(r.PeriodLabel)}</h3>" +
            $"<p>{r.Monitors.Count} monitors · <b style=\"color:#15803d\">{r.Up} up</b> · <b style=\"color:#b91c1c\">{r.Down} down</b> · <b style=\"color:#b45309\">{r.Trouble} trouble</b>" +
            (r.AvgAvailability is { } a ? $" · average availability <b>{a:0.###}%</b>" : "") + $"<br><small>Collected {r.CollectedUtc:yyyy-MM-dd HH:mm} UTC</small></p>" +
            "<table cellpadding=\"5\" cellspacing=\"0\" style=\"border-collapse:collapse;border:1px solid #e5e7eb\"><tr style=\"background:#f3f4f6;text-align:left\"><th>Monitor</th><th>Type</th><th>Status</th><th>Availability</th><th>Outages</th><th>Downtime</th><th>Avg response</th></tr>");
        foreach (var m in r.Monitors.OrderByDescending(x => x.Status is "Down" or "Critical").ThenBy(x => x.Availability ?? 101))
            sb.Append($"<tr style=\"border-top:1px solid #e5e7eb\"><td>{H(m.Name)}</td><td>{H(m.Type)}</td><td style=\"color:{Color(m.Status)}\"><b>{H(m.Status)}</b></td><td>{(m.Availability is { } av ? av.ToString("0.###", CultureInfo.InvariantCulture) + "%" : "–")}</td><td>{m.Outages?.ToString() ?? "–"}</td><td>{H(m.Downtime ?? "–")}</td><td>{(m.ResponseMs is { } ms ? ms.ToString("0") + " ms" : "–")}</td></tr>");
        sb.Append("</table>");
        if (r.Notes.Count > 0) sb.Append("<p style=\"color:#b45309\">" + H(string.Join(" | ", r.Notes)) + "</p>");
        return sb.Append("<p style=\"color:#6b7280;font-size:12px\">Sent by the VishAi console from your Site24x7 account.</p></div>").ToString();
    }
}

internal static class StringExt
{
    public static string Left(this string s, int n) => s.Length <= n ? s : s[..n];
}
