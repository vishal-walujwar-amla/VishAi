using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Site24x7;

public sealed record ConnectStep(bool Ok, string Title, string? Detail = null);
public sealed record ConnectResult(bool Ok, string Message, List<ConnectStep> Steps, string? DataCenter = null, int Monitors = 0);

/// <summary>
/// One-click setup. People paste what the Zoho console gave them and it is easy to paste the wrong thing, so this accepts what they have and works out the rest:
/// a one-time CODE or a long-lived REFRESH TOKEN (both look alike), the right DATA CENTER (it tries them), and a swapped client id / secret. Every step is
/// reported in plain words, and nothing is saved until the whole chain works.
/// </summary>
public sealed partial class Site24x7Service
{
    public const string Scopes = "Site24x7.Admin.Read,Site24x7.Reports.Read,Site24x7.Account.Read,Site24x7.Operations.Read";

    /// <summary>The Zoho API console of a data center (where the Self Client is created).</summary>
    public static string ConsoleUrl(string? dcKey) => "https://api-console." + new Uri(DataCenter.Find(dcKey).AccountsRoot).Host["accounts.".Length..];

    private static string Clean(string? s)
    {
        s = (s ?? "").Trim().Trim('"', '\'', '“', '”', '‘', '’').Trim();
        s = Regex.Replace(s, @"^(Zoho-oauthtoken|Bearer)\s+", "", RegexOptions.IgnoreCase);
        return Regex.Replace(s, @"\s+", "");
    }

    private async Task<(JsonElement Root, int Status)> PostTokenAsync(DataCenter dc, Dictionary<string, string> form, CancellationToken ct)
    {
        using var http = _http.CreateClient("site24x7");
        using var resp = await http.PostAsync(dc.AccountsRoot + "/oauth/v2/token", new FormUrlEncodedContent(form), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        try { return (JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body).RootElement.Clone(), (int)resp.StatusCode); }
        catch (JsonException) { return (JsonDocument.Parse("{\"error\":\"unreadable_response\"}").RootElement.Clone(), (int)resp.StatusCode); }
    }

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <param name="dcKey">A data center key, or null / "auto" to find it.</param>
    public async Task<ConnectResult> ConnectAsync(string? dcKey, string? clientId, string? clientSecret, string? token, CancellationToken ct)
    {
        var steps = new List<ConnectStep>();
        ConnectResult Fail(string message) => new(false, message, steps);

        clientId = Clean(clientId); clientSecret = Clean(clientSecret); token = Clean(token);
        if (clientId.Length == 0 || clientSecret.Length == 0 || token.Length == 0)
            return Fail("Fill in all three boxes: Client ID, Client Secret, and the code (or refresh token) from the Zoho API console.");

        // the two most common slips: id and secret the wrong way round
        if (Regex.IsMatch(clientId, "^[0-9a-f]{40}$", RegexOptions.IgnoreCase) && clientSecret.StartsWith("1000.", StringComparison.Ordinal))
        {
            (clientId, clientSecret) = (clientSecret, clientId);
            steps.Add(new ConnectStep(true, "Client ID and Client Secret were the wrong way round", "I swapped them for you. The Client ID starts with 1000."));
        }
        if (!clientId.StartsWith("1000.", StringComparison.Ordinal))
            steps.Add(new ConnectStep(false, "That Client ID does not look right", "Zoho Client IDs start with 1000. Copy it again from API Console → your Self Client → Client Secret tab. I will still try."));

        var explicitDc = !string.IsNullOrWhiteSpace(dcKey) && !dcKey.Equals("auto", StringComparison.OrdinalIgnoreCase);
        var candidates = explicitDc ? new[] { Dc(dcKey) }.Concat(DataCenter.All.Where(d => !d.Key.Equals(DataCenter.Find(dcKey).Key)).Select(d => Dc(d.Key))).ToList() : DataCenter.All.Select(d => Dc(d.Key)).ToList();
        // a wrong data center is reported as "invalid_client": try the others (always, because people pick the wrong one)

        string? accessToken = null, refreshToken = null; DataCenter? found = null; string? lastError = null; var clientAccepted = false;
        foreach (var dc in candidates)
        {
            try
            {
                // 1) it may already be a refresh token
                var (r1, _) = await PostTokenAsync(dc, new() { ["client_id"] = clientId, ["client_secret"] = clientSecret, ["refresh_token"] = token, ["grant_type"] = "refresh_token" }, ct);
                if (Str(r1, "access_token") is { Length: > 0 } at1) { accessToken = at1; refreshToken = token; found = dc; steps.Add(new ConnectStep(true, $"Refresh token accepted by {dc.Label}", "It does not expire, so this is only needed once.")); break; }
                var e1 = Str(r1, "error") ?? "unknown";
                if (e1 is "invalid_client" or "invalid_client_secret" or "invalid_clientid") { lastError = e1; continue; }   // wrong data center, or wrong id / secret: next
                clientAccepted = true;
                // 2) a one-time code (the usual thing to have): exchange it for a refresh token
                var (r2, _) = await PostTokenAsync(dc, new() { ["client_id"] = clientId, ["client_secret"] = clientSecret, ["code"] = token, ["grant_type"] = "authorization_code" }, ct);
                if (Str(r2, "access_token") is { Length: > 0 } at2)
                {
                    accessToken = at2; refreshToken = Str(r2, "refresh_token"); found = dc;
                    if (string.IsNullOrEmpty(refreshToken)) { steps.Add(new ConnectStep(false, "Zoho gave an access token but no refresh token", "Generate a fresh code and try again straight away.")); return Fail("Zoho did not return a refresh token. Generate a new code (Self Client → Generate Code) and press Connect within a few minutes."); }
                    steps.Add(new ConnectStep(true, $"One-time code exchanged on {dc.Label}", "I turned it into a refresh token and will keep it (encrypted)."));
                    break;
                }
                lastError = Str(r2, "error") ?? e1;
                steps.Add(new ConnectStep(true, $"Client ID and secret are valid on {dc.Label}", null));
                return Fail(lastError switch
                {
                    "invalid_code" => "Zoho says that code is not valid. A code works ONCE and only for a few minutes. Go back to Self Client → Generate Code (pick a duration of 10 minutes), copy the new code, paste it and press Connect at once.",
                    "invalid_grant" or "invalid_token" => "Zoho says that token is not valid for this client. Make sure the Client ID, Secret and token all come from the SAME Self Client, or generate a new code.",
                    _ => $"Zoho refused the code ({lastError}). Generate a new code and try again."
                });
            }
            catch (HttpRequestException ex) { steps.Add(new ConnectStep(false, $"Could not reach {dc.AccountsRoot}", ex.Message)); lastError = "network"; if (explicitDc) break; }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { steps.Add(new ConnectStep(false, $"{dc.AccountsRoot} did not answer in time", null)); lastError = "network"; if (explicitDc) break; }
        }
        if (found is null || accessToken is null || refreshToken is null)
        {
            if (lastError == "network") return Fail("This server could not reach Zoho. Check its internet access (accounts.zoho.* on port 443) and any proxy or firewall, then press Connect again.");
            if (!clientAccepted) steps.Add(new ConnectStep(false, "No Zoho data center accepted this Client ID and Secret", $"I tried all {candidates.Count}. Copy both again from API Console → Self Client → Client Secret tab (no spaces)."));
            return Fail("Zoho did not accept this Client ID and Secret in any data center. Copy them again from the API console (Self Client → Client Secret tab). Make sure the Self Client was created in the console of YOUR Site24x7 data center.");
        }
        if (explicitDc && !found.Key.Equals(DataCenter.Find(dcKey).Key, StringComparison.OrdinalIgnoreCase))
            steps.Add(new ConnectStep(true, $"Your account is in {found.Label}, not {DataCenter.Find(dcKey).Label}", "I switched to the right data center."));
        else steps.Add(new ConnectStep(true, $"Data center: {found.Label}", explicitDc ? null : "found automatically"));

        // 3) the token must really open Site24x7 (scopes!)
        int monitors = 0;
        try
        {
            using var http = _http.CreateClient("site24x7");
            using var req = new HttpRequestMessage(HttpMethod.Get, found.ApiRoot + "/api/monitors");
            req.Headers.TryAddWithoutValidation("Authorization", "Zoho-oauthtoken " + accessToken);
            req.Headers.TryAddWithoutValidation("Accept", "application/json; version=2.0");
            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var scopeProblem = (int)resp.StatusCode is 401 or 403 || body.Contains("1100") || body.Contains("scope", StringComparison.OrdinalIgnoreCase);
                steps.Add(new ConnectStep(false, "Site24x7 refused the token", $"HTTP {(int)resp.StatusCode}. " + (scopeProblem ? "The code was generated without the right scopes." : body.Length > 160 ? body[..160] : body)));
                return Fail(scopeProblem ? $"The login works, but it has no permission to read Site24x7. Generate a NEW code with exactly these scopes: {Scopes}" : $"Site24x7 answered {(int)resp.StatusCode}. Try again in a minute.");
            }
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            monitors = FindMonitors(doc.RootElement).Count();
            steps.Add(new ConnectStep(true, $"Site24x7 answered: {monitors} monitor(s) found", null));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            steps.Add(new ConnectStep(false, "Could not read the monitor list", ex.Message));
            return Fail("The login works but Site24x7 did not answer. Try again in a minute.");
        }

        // 4) save (encrypted) only now that everything works; the schedule and recipients stay as they were
        var cur = await GetSettingsAsync(ct);
        await SaveSettingsAsync(new SettingsInput(found.Key, clientId, clientSecret, refreshToken, Enabled: !IsConfigured(cur) || cur.Enabled, cur.PollMinutes is >= 5 ? cur.PollMinutes : 60, cur.Period, cur.ReportEmails, cur.EmailDaily), ct);
        steps.Add(new ConnectStep(true, "Saved (encrypted) and automatic collection is on", null));
        return new ConnectResult(true, $"Connected to Site24x7 ({found.Label}). {monitors} monitor(s) found.", steps, found.Key, monitors);
    }

    /// <summary>Forgets the stored credentials (the collected reports stay).</summary>
    public async Task DisconnectAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var s = await db.Site24x7Settings.FirstOrDefaultAsync(ct);
        if (s is null) return;
        s.ClientSecretProtected = null; s.RefreshTokenProtected = null; s.ClientId = null; s.Enabled = false; s.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct); _token = null;
    }
}
