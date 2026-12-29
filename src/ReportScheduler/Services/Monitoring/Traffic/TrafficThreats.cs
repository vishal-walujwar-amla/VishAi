using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ReportScheduler.Services.Monitoring.Audit;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>Failed sign-ins of one address to one server in the period, summed per login and reason.</summary>
public sealed record LoginFailureRow(int TargetId, string ClientAddr, string Login, string Reason, int Failures, DateTime FirstUtc, DateTime LastUtc);

/// <summary>One suspicious pattern found in the traffic or the failed sign-ins, with what to do about it.</summary>
public sealed class ThreatDto
{
    /// <summary>Stable across refreshes: TRF- + 8 hex of the technique, address, server and subject.</summary>
    public string Id { get; set; } = "";
    /// <summary>critical | high | medium | low</summary>
    public string Severity { get; set; } = "low";
    public int Rank { get; set; }
    /// <summary>MITRE ATT&amp;CK technique id (T1110.001...), or "Policy" for a blocked network.</summary>
    public string Technique { get; set; } = "";
    public string TechniqueName { get; set; } = "";
    public string Tactic { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Advice { get; set; } = "";
    public string? Addr { get; set; }
    /// <summary>The map source key of the address (cc:US, net:3, private, local...), so the map can mark it.</summary>
    public string? SourceKey { get; set; }
    /// <summary>local | private | network | geo | unknown</summary>
    public string? PlaceKind { get; set; }
    public string? Iso { get; set; }
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public int? TargetId { get; set; }
    public string? Database { get; set; }
    public string? Login { get; set; }
    public string? Program { get; set; }
    public DateTime FirstUtc { get; set; }
    public DateTime LastUtc { get; set; }
    public long Count { get; set; }
    public List<string> Evidence { get; set; } = new();
    /// <summary>A single public or private address a person can put on the blocked list.</summary>
    public bool CanBlock { get; set; }
}

public sealed class SecuritySummaryDto
{
    public int Critical { get; set; }
    public int High { get; set; }
    public int Medium { get; set; }
    public int Low { get; set; }
    public int Total { get; set; }
    public long FailedSignIns { get; set; }
    public int SuspiciousAddresses { get; set; }
    /// <summary>clear | review | suspicious | attack</summary>
    public string Level { get; set; } = "clear";
    public string Verdict { get; set; } = "";
    /// <summary>False when no history exists before the period, so "new source" findings could not be judged.</summary>
    public bool BaselineAvailable { get; set; }
    /// <summary>Findings left out because their address is on the trusted list.</summary>
    public int Trusted { get; set; }
}

/// <summary>
/// Finds attack patterns in Database traffic: attack tools, scanners, password guessing and spraying (with or without a successful
/// connection afterwards), default accounts and hands-on tools used from the internet, application logins used interactively,
/// first traffic from a new country, connection floods without work, large transfers, hidden or changing client names, and any
/// traffic from a network marked "blocked". Pure: everything comes in as arguments, so each rule is unit-tested.
/// The database sees only who opens the connection; a finding names that address, never the end user behind an application.
/// </summary>
public static class TrafficThreats
{
    public const int MaxThreats = 200;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(250);

    private static Regex R(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, Limit);

    /// <summary>Offensive tools that announce themselves in the application name.</summary>
    private static readonly Regex OffensiveTools = R(@"sqlmap|havij|sqlninja|bbqsql|metasploit|\bmsf|meterpreter|\bhydra\b|\bmedusa\b|ncrack|patator|crackmapexec|netexec|\bnxc\b|impacket|mssqlclient|PowerUpSQL|SQLRecon|mssqlpwner|cobalt ?strike|\bsliver\b");
    /// <summary>Port and service scanners.</summary>
    private static readonly Regex Scanners = R(@"\bnmap\b|masscan|zgrab|\bzmap\b|shodan|censys");
    /// <summary>Vulnerability scanners: often authorised, always worth confirming.</summary>
    private static readonly Regex VulnScanners = R(@"nessus|openvas|greenbone|qualys|acunetix|nikto|burp|\bw3af\b|owasp ?zap|nexpose|rapid7|invicti|netsparker");

    /// <summary>Default and administrative account names attackers try first.</summary>
    public static readonly HashSet<string> PrivilegedLogins = new(StringComparer.OrdinalIgnoreCase) { "sa", "admin", "administrator", "root", "sysadmin", "dbadmin", "dba", "sql", "mssql" };

    private const long MB = 1024L * 1024;

    private sealed record Technique(string Id, string Name, string Tactic);
    private static readonly Technique ExploitApp = new("T1190", "Exploit Public-Facing Application", "Initial access");
    private static readonly Technique ServiceDiscovery = new("T1046", "Network Service Discovery", "Discovery");
    private static readonly Technique VulnScan = new("T1595.002", "Active Scanning: Vulnerability Scanning", "Reconnaissance");
    private static readonly Technique Guessing = new("T1110.001", "Brute Force: Password Guessing", "Credential access");
    private static readonly Technique Spraying = new("T1110.003", "Brute Force: Password Spraying", "Credential access");
    private static readonly Technique ValidAccounts = new("T1078", "Valid Accounts", "Initial access");
    private static readonly Technique DefaultAccounts = new("T1078.001", "Valid Accounts: Default Accounts", "Initial access");
    private static readonly Technique ExternalServices = new("T1133", "External Remote Services", "Initial access");
    private static readonly Technique Exfiltration = new("T1048", "Exfiltration Over Alternative Protocol", "Exfiltration");
    private static readonly Technique Repository = new("T1213", "Data from Information Repositories", "Collection");
    private static readonly Technique Masquerading = new("T1036", "Masquerading", "Defense evasion");
    private static readonly Technique Blocked = new("Policy", "Blocked network", "Policy");

    public static string SeverityName(Sev s) => s switch { Sev.Critical => "critical", Sev.High => "high", Sev.Medium => "medium", _ => "low" };

    public static (List<ThreatDto> Threats, SecuritySummaryDto Summary) Detect(
        IReadOnlyList<TrafficRow> rows, IReadOnlyList<LoginFailureRow> failures, Func<string, GeoPlace> placeOf,
        ISet<string>? knownBefore, int stepMinutes, Func<string?, string>? countryName = null, DateTime? untilUtc = null)
    {
        var places = new Dictionary<string, GeoPlace>(StringComparer.OrdinalIgnoreCase);
        GeoPlace Place(string a) { if (!places.TryGetValue(a, out var p)) places[a] = p = placeOf(a); return p; }
        string Country(string? iso) => iso is null ? "an unknown country" : countryName?.Invoke(iso) ?? iso;
        string Where(GeoPlace p) => p.Kind switch
        {
            PlaceKind.Geo => Country(p.Iso2),
            PlaceKind.Network => p.Label,
            PlaceKind.Local => "the server itself",
            PlaceKind.Private => "a private network",
            _ => "an unknown location",
        };
        var step = TimeSpan.FromMinutes(Math.Max(1, stepMinutes));
        var found = new Dictionary<string, ThreatDto>(StringComparer.Ordinal);

        void Add(Sev sev, Technique tq, string subject, string title, string detail, string advice, string? addr, int? target, string? db, string? login, string? program,
            DateTime first, DateTime last, long count, IEnumerable<string>? evidence = null)
        {
            var id = "TRF-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{tq.Id}|{addr}|{target}|{subject}".ToLowerInvariant())))[..8];
            var p = addr is null ? null : Place(addr);
            var t = new ThreatDto
            {
                Id = id, Severity = SeverityName(sev), Rank = (int)sev, Technique = tq.Id, TechniqueName = tq.Name, Tactic = tq.Tactic,
                Title = title, Detail = detail, Advice = advice, Addr = addr, SourceKey = p?.Key, PlaceKind = p?.Kind.ToString().ToLowerInvariant(),
                Iso = p?.Iso2, Lat = p?.Lat, Lon = p?.Lon, TargetId = target, Database = NullIfEmpty(db), Login = NullIfEmpty(login), Program = NullIfEmpty(program),
                FirstUtc = first, LastUtc = last, Count = count, Evidence = evidence?.Where(e => !string.IsNullOrWhiteSpace(e)).Take(12).ToList() ?? new(),
                CanBlock = addr is not null && IpMath.TryParse(addr, out var v) && v != 0 && v != ((UInt128)0xFFFF << 32) && !IpMath.IsLoopback(v),
            };
            if (!found.TryGetValue(id, out var old) || old.Rank < t.Rank) found[id] = t;
        }

        static bool IsTool(string p) => OffensiveTools.IsMatch(p) || Scanners.IsMatch(p) || VulnScanners.IsMatch(p);
        bool Interactive(string p) => !IsTool(p) && SuspicionRules.IsInteractiveTool(p);
        // the end of the last step can lie in the future (an hourly step that started 20 minutes ago): never report a time after now
        DateTime End(IEnumerable<TrafficRow> g) { var e = g.Max(r => r.T) + step; return untilUtc is { } u && e > u ? u : e; }
        static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
        static string Bytes(long v) => v >= 1024 * MB ? (v / (1024.0 * MB)).ToString("0.#", CultureInfo.InvariantCulture) + " GB" : (v / (double)MB).ToString("0", CultureInfo.InvariantCulture) + " MB";
        var live = rows.Where(r => r.PacketsIn > 0 || r.Connects > 0 || r.Sessions > 0).ToList();

        // 1. Attack tools and scanners: they name themselves in the application name.
        foreach (var g in live.Where(r => r.Program.Length > 0 && IsTool(r.Program)).GroupBy(r => (Addr: r.ClientAddr, r.TargetId, r.Program)))
        {
            var (addr, target, program) = g.Key; var p = Place(addr);
            var logins = string.Join(", ", g.Select(r => r.Login).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
            var dbs = string.Join(", ", g.Select(r => r.Database).Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
            var req = g.Sum(r => r.PacketsIn); var con = g.Sum(r => r.Connects);
            var detail = $"\"{program}\" connected from {addr} ({Where(p)}){(dbs.Length > 0 ? " to " + dbs : "")}{(logins.Length > 0 ? " as " + logins : "")}: {N(req)} requests over {N(Math.Max(con, 1))} connection(s).";
            if (OffensiveTools.IsMatch(program))
                Add(Sev.Critical, ExploitApp, program, $"Attack tool connected: {program}", detail,
                    $"Treat this as an active attack. Block {addr} at the firewall now, disable the login{(logins.Length > 0 ? " " + logins : "")}, rotate its password, and run a Security investigation of this server for what it read or changed.",
                    addr, target, dbs, logins, program, g.Min(r => r.T), End(g), req);
            else if (Scanners.IsMatch(program))
                Add(Sev.High, ServiceDiscovery, program, $"Port scanner connected: {program}", detail,
                    $"Someone is mapping your database servers. If this was not your own security team, block {addr} and check the failed sign-ins that follow.",
                    addr, target, dbs, logins, program, g.Min(r => r.T), End(g), req);
            else
                Add(Sev.Medium, VulnScan, program, $"Vulnerability scanner connected: {program}", detail,
                    $"Confirm the scan was authorised (who runs {program}, and from {addr}). An unexpected scanner is reconnaissance before an attack.",
                    addr, target, dbs, logins, program, g.Min(r => r.T), End(g), req);
        }

        // 2. Failed sign-ins: guessing, spraying, and guessing that ended in a working connection.
        long failedTotal = 0;
        foreach (var g in failures.GroupBy(f => (Addr: f.ClientAddr, f.TargetId)))
        {
            var (addr, target) = g.Key; var p = Place(addr);
            var n = g.Sum(f => (long)f.Failures); failedTotal += n;
            var blocked = p.NetworkKind == TrafficPlaces.BlockedKind;
            if (n < 3 && !blocked) continue;
            var logins = g.Where(f => f.Login.Length > 0).GroupBy(f => f.Login, StringComparer.OrdinalIgnoreCase).Select(x => (Login: x.Key, N: x.Sum(f => (long)f.Failures))).OrderByDescending(x => x.N).ToList();
            var reasons = g.GroupBy(f => f.Reason).Select(x => (Reason: x.Key, N: x.Sum(f => (long)f.Failures))).OrderByDescending(x => x.N).ToList();
            var first = g.Min(f => f.FirstUtc); var last = g.Max(f => f.LastUtc);
            var spraying = logins.Count >= 5;
            var unknownUsers = reasons.Where(r => r.Reason.StartsWith("Login does not exist", StringComparison.Ordinal)).Sum(r => r.N);
            var privileged = logins.Where(l => PrivilegedLogins.Contains(l.Login)).Select(l => l.Login).ToList();
            var internet = PlaceResolver.IsInternet(p);
            var sev = n >= 50 || spraying ? Sev.High : n >= 10 ? Sev.Medium : Sev.Low;
            if (n >= 10 && (internet || privileged.Count > 0)) sev = Sev.High;
            // One internal address failing on one login with a wrong password is usually an application still using an old password.
            var misconfigured = !internet && !blocked && logins.Count <= 1 && !spraying && unknownUsers == 0;
            if (misconfigured && sev > Sev.Medium) sev = Sev.Medium;
            // A later working connection counts only when it is plainly the guesser's: one of the guessed logins, or (names unknown) an address that is one
            // client. The server's own machine and an unreported address are shared by every local program, so they never count without a login match.
            var shared = p.Kind == PlaceKind.Local || p.Key == PlaceResolver.HiddenKey || addr.StartsWith('<');
            var tried = new HashSet<string>(logins.Select(l => l.Login), StringComparer.OrdinalIgnoreCase);
            var success = live.Where(r => r.TargetId == target && r.ClientAddr.Equals(addr, StringComparison.OrdinalIgnoreCase) && r.T + step >= first
                && (tried.Count > 0 ? tried.Contains(r.Login) : !shared)).ToList();
            var evidence = new List<string> { $"{N(n)} failed sign-in(s) between {first:yyyy-MM-dd HH:mm} and {last:yyyy-MM-dd HH:mm} UTC" };
            evidence.AddRange(reasons.Take(4).Select(r => $"{r.Reason}: {N(r.N)}"));
            if (logins.Count > 0) evidence.Add("Logins tried: " + string.Join(", ", logins.Take(8).Select(l => $"{l.Login} ({N(l.N)})")) + (logins.Count > 8 ? $" and {logins.Count - 8} more" : ""));
            else evidence.Add("Login names are not known: the monitoring login can read only the connectivity ring buffer, not the error log.");
            var loginText = logins.Count == 1 ? logins[0].Login : null;
            if (success.Count > 0 && n >= 10 && !misconfigured)
            {
                var ok = success.Select(r => r.Login).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToList();
                evidence.Add($"The same address then connected successfully{(ok.Count > 0 ? " as " + string.Join(", ", ok) + (tried.Count > 0 ? ", a login it had been guessing" : "") : "")} ({N(success.Sum(r => r.PacketsIn))} requests).");
                Add(Sev.Critical, ValidAccounts, "success", $"Password guessing followed by a successful connection from {addr}",
                    $"{addr} ({Where(p)}) failed to sign in {N(n)} times and then connected. The guessed password probably worked.",
                    $"Disable{(ok.Count > 0 ? " " + string.Join(", ", ok) : " the login it used")} now and rotate its password, block {addr}, and run a Security investigation of this server for what the session read or changed.",
                    addr, target, null, ok.FirstOrDefault(), null, first, last, n, evidence);
                continue;
            }
            if (spraying)
                Add(sev, Spraying, "spray", $"Password spraying: {logins.Count} logins tried from {addr}",
                    $"{addr} ({Where(p)}) tried {logins.Count} different logins ({N(n)} failures). Trying many logins with a few common passwords is password spraying.",
                    $"Block {addr} at the firewall, make sure none of the tried logins has a weak password, and disable the logins that should not exist.",
                    addr, target, null, null, null, first, last, n, evidence);
            else if (misconfigured)
                Add(sev, Guessing, "fail:" + loginText, $"{N(n)} failed sign-ins from {addr}{(loginText is null ? "" : " for " + loginText)}",
                    $"An address on your own network keeps failing to sign in{(loginText is null ? "" : " as " + loginText)}. This is usually an application or job still using an old password, sometimes a person guessing.",
                    "Find the program on that machine (Top clients show its host name and application) and fix its password. If nobody recognises it, treat it as password guessing.",
                    addr, target, null, loginText, null, first, last, n, evidence);
            else
                Add(sev, Guessing, "guess", $"Password guessing: {N(n)} failed sign-ins from {addr}" + (privileged.Count > 0 ? $" (tries {string.Join(", ", privileged)})" : ""),
                    $"{addr} ({Where(p)}) failed to sign in {N(n)} times{(unknownUsers > 0 ? $", {N(unknownUsers)} of them with logins that do not exist (guessing names)" : "")}.",
                    privileged.Count > 0
                        ? $"Block {addr}. Disable or rename {string.Join(", ", privileged)} if possible (an attacker always tries sa first) and use long, unique passwords."
                        : $"Block {addr} if it is not yours, and check the tried logins have strong passwords. Repeated failures can also lock out a real user.",
                    addr, target, null, loginText, null, first, last, n, evidence);
        }

        // 3. A network someone marked as blocked: any traffic or sign-in from it.
        foreach (var g in live.Where(r => Place(r.ClientAddr).NetworkKind == TrafficPlaces.BlockedKind).GroupBy(r => (Addr: r.ClientAddr, r.TargetId)))
        {
            var p = Place(g.Key.Addr);
            var logins = string.Join(", ", g.Select(r => r.Login).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
            Add(Sev.Critical, Blocked, "traffic", $"Traffic from blocked network \"{p.Label}\"",
                $"{g.Key.Addr} is in a network marked as blocked and is connected{(logins.Length > 0 ? " as " + logins : "")}: {N(g.Sum(r => r.PacketsIn))} requests.",
                "The address should not reach this server at all: check the firewall rule, disable the logins it used, and review what it did.",
                g.Key.Addr, g.Key.TargetId, null, logins, null, g.Min(r => r.T), End(g), g.Sum(r => r.PacketsIn));
        }
        foreach (var g in failures.Where(f => Place(f.ClientAddr).NetworkKind == TrafficPlaces.BlockedKind).GroupBy(f => (Addr: f.ClientAddr, f.TargetId)))
            Add(Sev.Critical, Blocked, "signin", $"Sign-in attempts from blocked network \"{Place(g.Key.Addr).Label}\"",
                $"{g.Key.Addr} is in a network marked as blocked and tried to sign in {N(g.Sum(f => (long)f.Failures))} time(s).",
                "The address can still reach the server: close it at the firewall.", g.Key.Addr, g.Key.TargetId, null, null, null,
                g.Min(f => f.FirstUtc), g.Max(f => f.LastUtc), g.Sum(f => (long)f.Failures));

        // 4. Default and administrative accounts used from the internet.
        foreach (var g in live.Where(r => PrivilegedLogins.Contains(r.Login) && PlaceResolver.IsInternet(Place(r.ClientAddr))).GroupBy(r => (Addr: r.ClientAddr, r.TargetId, Login: r.Login.ToLowerInvariant())))
        {
            var p = Place(g.Key.Addr); var programs = string.Join(", ", g.Select(r => r.Program).Where(x => x.Length > 0).Distinct().Take(3));
            Add(Sev.High, DefaultAccounts, g.Key.Login, $"\"{g.First().Login}\" signed in from the internet ({g.Key.Addr})",
                $"The administrative login {g.First().Login} is used from {g.Key.Addr} ({Where(p)}){(programs.Length > 0 ? " with " + programs : "")}. Default accounts are the first target of password guessing.",
                $"Confirm who this is. Use a named login with only the rights it needs instead of {g.First().Login}, and limit the server firewall to known addresses.",
                g.Key.Addr, g.Key.TargetId, null, g.First().Login, programs, g.Min(r => r.T), End(g), g.Sum(r => r.PacketsIn));
        }

        // 5. Hands-on tools (SSMS, sqlcmd, python...) from the internet.
        foreach (var g in live.Where(r => r.Program.Length > 0 && Interactive(r.Program) && PlaceResolver.IsInternet(Place(r.ClientAddr)) && !PrivilegedLogins.Contains(r.Login))
                     .GroupBy(r => (Addr: r.ClientAddr, r.TargetId, r.Program)))
        {
            var p = Place(g.Key.Addr); var logins = string.Join(", ", g.Select(r => r.Login).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
            Add(Sev.Medium, ExternalServices, g.Key.Program, $"{g.Key.Program} used from the internet ({g.Key.Addr})",
                $"A hands-on tool connected from {g.Key.Addr} ({Where(p)}){(logins.Length > 0 ? " as " + logins : "")}. People normally reach a database through a VPN or a jump host, not straight from the internet.",
                "Confirm who this is. Limit the server firewall to your VPN and application addresses.",
                g.Key.Addr, g.Key.TargetId, null, logins, g.Key.Program, g.Min(r => r.T), End(g), g.Sum(r => r.PacketsIn));
        }

        // 6. An application's login used from a hands-on tool (someone reusing the application's password).
        foreach (var lg in live.Where(r => r.Login.Length > 0 && !r.Login.Contains('\\')).GroupBy(r => (r.TargetId, Login: r.Login.ToLowerInvariant())))
        {
            var appReq = lg.Where(r => !Interactive(r.Program)).Sum(r => r.PacketsIn); var all = lg.Sum(r => r.PacketsIn);
            if (appReq < 100 || all == 0 || appReq * 10 < all * 8) continue;
            foreach (var g in lg.Where(r => Interactive(r.Program)).GroupBy(r => (Addr: r.ClientAddr, r.Program)))
            {
                var p = Place(g.Key.Addr); var host = g.Select(r => r.Host).FirstOrDefault(h => h.Length > 0);
                Add(PlaceResolver.IsInternet(p) ? Sev.Medium : Sev.Low, ValidAccounts, "app-login:" + lg.Key.Login + "|" + g.Key.Program,
                    $"Application login \"{g.First().Login}\" used from {g.Key.Program}",
                    $"{g.First().Login} normally connects from an application, but here it was used from {g.Key.Program} on {(host ?? g.Key.Addr)} ({Where(p)}). Someone is reusing the application's password by hand.",
                    "Ask who did this. People should sign in with their own login; rotate the application's password if it is shared.",
                    g.Key.Addr, lg.Key.TargetId, null, g.First().Login, g.Key.Program, g.Min(r => r.T), End(g), g.Sum(r => r.PacketsIn));
            }
        }

        // 7. New internet sources: a country (medium) or addresses (low) never seen before this period.
        var baseline = knownBefore is not null;
        if (knownBefore is not null)
        {
            var knownIso = knownBefore.Select(a => Place(a)).Where(p => p.Iso2 is not null).Select(p => p.Iso2!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var fresh = live.Where(r => !knownBefore.Contains(r.ClientAddr) && PlaceResolver.IsInternet(Place(r.ClientAddr))).ToList();
            foreach (var g in fresh.GroupBy(r => Place(r.ClientAddr).Iso2 ?? "??"))
            {
                var addrs = g.Select(r => r.ClientAddr).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var iso = g.Key == "??" ? null : g.Key;
                var targets = g.Select(r => r.TargetId).Distinct().ToList();
                var ev = g.GroupBy(r => r.ClientAddr, StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x.Sum(r => r.PacketsIn)).Take(8)
                    .Select(x => $"{x.Key}: {N(x.Sum(r => r.PacketsIn))} requests as {string.Join(", ", x.Select(r => r.Login).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(3))}");
                if (iso is not null && !knownIso.Contains(iso))
                    Add(Sev.Medium, ExternalServices, "country:" + iso, $"First traffic from {Country(iso)}",
                        $"{addrs.Count} address(es) in {Country(iso)} connected for the first time in the kept history ({N(g.Sum(r => r.PacketsIn))} requests).",
                        $"Confirm these are yours (a new application server, a new office, a cloud region). If not, block them and check the logins they used.",
                        addrs.Count == 1 ? addrs[0] : null, targets.Count == 1 ? targets[0] : null, null, null, null, g.Min(r => r.T), End(g), g.Sum(r => r.PacketsIn), ev);
                else
                    Add(Sev.Low, ExternalServices, "new:" + (iso ?? "unknown"), $"{addrs.Count} new internet address(es) from {Country(iso)}",
                        $"These addresses were not seen before this period. Usually an application moved or scaled out; worth a glance if nothing changed.",
                        "Name your own networks under Places & networks so known addresses are not reported again.",
                        addrs.Count == 1 ? addrs[0] : null, targets.Count == 1 ? targets[0] : null, null, null, null, g.Min(r => r.T), End(g), g.Sum(r => r.PacketsIn), ev);
            }
        }

        // 8. Many connections that do almost nothing: scanning or a connection flood.
        foreach (var g in rows.GroupBy(r => (Addr: r.ClientAddr, r.TargetId)))
        {
            long con = g.Sum(r => r.Connects), req = g.Sum(r => r.PacketsIn);
            if (con < 30 || req >= con * 2) continue;
            var p = Place(g.Key.Addr); if (p.Kind == PlaceKind.Local) continue;
            var internet = PlaceResolver.IsInternet(p);
            Add(internet ? Sev.Medium : Sev.Low, ServiceDiscovery, "flood", $"{N(con)} connections with almost no requests from {g.Key.Addr}",
                $"{g.Key.Addr} ({Where(p)}) opened {N(con)} connections but sent only {N(req)} requests. Opening and dropping connections is how scanners and connection floods look.",
                internet ? $"If {g.Key.Addr} is not a known health check, block it." : "Usually a health check or a misconfigured connection pool; find the program on that host.",
                g.Key.Addr, g.Key.TargetId, null, null, g.Select(r => r.Program).FirstOrDefault(x => x.Length > 0), g.Min(r => r.T), End(g), con);
        }

        // 9. Large transfers: to the internet, or pulled with a hands-on tool.
        foreach (var g in live.GroupBy(r => (Addr: r.ClientAddr, r.TargetId, r.Database)))
        {
            var p = Place(g.Key.Addr); long outB = g.Sum(r => r.BytesOut);
            var tool = g.Where(r => Interactive(r.Program)).Sum(r => r.BytesOut);
            var program = g.OrderByDescending(r => r.BytesOut).Select(r => r.Program).FirstOrDefault(x => x.Length > 0);
            if (PlaceResolver.IsInternet(p) && outB >= 500 * MB)
                Add(outB >= 5 * 1024 * MB ? Sev.High : Sev.Medium, Exfiltration, "out:" + g.Key.Database, $"{Bytes(outB)} sent to {g.Key.Addr} ({Where(p)})",
                    $"Up to {Bytes(outB)} left {g.Key.Database} for an internet address in this period (packets × packet size, an upper bound).",
                    "Confirm this is an expected export or sync. Large unexpected transfers to the internet are how stolen data leaves.",
                    g.Key.Addr, g.Key.TargetId, g.Key.Database, g.Select(r => r.Login).FirstOrDefault(l => l.Length > 0), program, g.Min(r => r.T), End(g), outB);
            else if (tool >= 1024 * MB)
                Add(Sev.Medium, Repository, "bulk:" + g.Key.Database, $"{Bytes(tool)} pulled from {g.Key.Database} with a hands-on tool",
                    $"A person's tool ({program}) read up to {Bytes(tool)} from {g.Key.Database} via {g.Key.Addr} ({Where(p)}).",
                    "Confirm the export was approved; bulk reads by hand are how data is copied out.",
                    g.Key.Addr, g.Key.TargetId, g.Key.Database, g.Select(r => r.Login).FirstOrDefault(l => l.Length > 0), program, g.Min(r => r.T), End(g), tool);
        }

        // 10. Clients that hide or keep changing their name.
        foreach (var g in live.GroupBy(r => r.ClientAddr, StringComparer.OrdinalIgnoreCase))
        {
            var p = Place(g.Key); if (p.Kind == PlaceKind.Local) continue;
            var internet = PlaceResolver.IsInternet(p);
            if (internet && g.Any(r => r.Host.Length == 0 && r.Program.Length == 0))
            {
                var anon = g.Where(r => r.Host.Length == 0 && r.Program.Length == 0).ToList();
                Add(Sev.Low, Masquerading, "anonymous", $"Unnamed client from the internet ({g.Key})",
                    $"{g.Key} ({Where(p)}) connects without a computer name or an application name. Normal drivers send both; custom attack scripts often do not.",
                    "Identify the program; if nobody owns it, block the address.", g.Key, anon[0].TargetId, null, anon[0].Login, null, anon.Min(r => r.T), End(anon), anon.Sum(r => r.PacketsIn));
            }
            var hosts = g.Select(r => r.Host).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (hosts.Count >= 4 && internet)
                Add(Sev.Low, Masquerading, "hosts", $"{hosts.Count} different computer names from {g.Key}",
                    $"One internet address presented {hosts.Count} computer names ({string.Join(", ", hosts.Take(5))}{(hosts.Count > 5 ? "…" : "")}). Normal behind a shared office or cloud NAT, otherwise a sign of forged client names.",
                    "If the address is your office or cloud NAT, name it under Places & networks.", g.Key, null, null, null, null, g.Min(r => r.T), End(g), hosts.Count);
        }

        var list = found.Values.OrderByDescending(t => t.Rank).ThenByDescending(t => t.LastUtc).ThenBy(t => t.Id, StringComparer.Ordinal).Take(MaxThreats).ToList();
        return (list, Summarize(list, failedTotal, baseline));
    }

    /// <summary>Counts and the one-line verdict of a list of findings (also used after trusted addresses were taken out).</summary>
    public static SecuritySummaryDto Summarize(List<ThreatDto> list, long failedTotal, bool baseline)
    {
        var s = new SecuritySummaryDto
        {
            Critical = list.Count(t => t.Rank == (int)Sev.Critical), High = list.Count(t => t.Rank == (int)Sev.High),
            Medium = list.Count(t => t.Rank == (int)Sev.Medium), Low = list.Count(t => t.Rank == (int)Sev.Low),
            Total = list.Count, FailedSignIns = failedTotal, BaselineAvailable = baseline,
            SuspiciousAddresses = list.Where(t => t.Rank >= (int)Sev.Medium && t.Addr is not null).Select(t => t.Addr!).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
        };
        (s.Level, s.Verdict) = s.Critical > 0 ? ("attack", "Signs of an attack: act on the critical findings now.")
            : s.High > 0 ? ("suspicious", "Suspicious activity found: review the high findings today.")
            : s.Medium > 0 ? ("review", "Nothing alarming, a few things worth a look.")
            : ("clear", "No suspicious activity found in this period.");
        return s;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
