using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReportScheduler.Data;

namespace ReportScheduler.Services.AzureStorage;

/// <summary>A blob as the rules see it (no content). <see cref="AzureProtection"/> is why Azure itself would refuse a delete, or null.</summary>
public sealed record AzsFile(string Container, string Name, long Size, DateTime? LastModifiedUtc, DateTime? CreatedUtc, string? ETag,
    string? AzureProtection = null, IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>The time the retention rules use: when Azure created the blob, else when it was last modified.</summary>
    public DateTime When => CreatedUtc ?? LastModifiedUtc ?? DateTime.MinValue;
}

/// <summary>What the classifier says about a file. <see cref="Category"/> null = not a backup.</summary>
public sealed record AzsClass(string? Category, string SetKey, string Database, string Reason);

/// <summary>One file's retention decision. Decision: Delete | Keep | Protected.</summary>
public sealed record AzsDecision(AzsFile File, AzsClass Class, string Decision, string Reason);

public sealed record AzsPlan(List<AzsDecision> Items, List<string> Conflicts)
{
    public int Count(string d) => Items.Count(i => i.Decision == d);
    public long Bytes(string d) => Items.Where(i => i.Decision == d).Sum(i => i.File.Size);
}

/// <summary>Selection of a cleanup: where, which files, and whether the retention policies must also agree.</summary>
public sealed record AzsCriteria(string? Extensions = null, int? OlderThanDays = null, string? NamePattern = null, string? PathPattern = null,
    bool BackupsOnly = true, bool UsePolicies = true)
{
    public static AzsCriteria Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<AzsCriteria>(json, AzsLogic.Json) ?? new(); } catch (JsonException) { return new(); }
    }
    public string ToJson() => JsonSerializer.Serialize(this, AzsLogic.Json);
}

/// <summary>Pure rules of the Azure Storage Command Center (classification, wildcards, retention, cleanup selection, approval hash, validation).</summary>
public static class AzsLogic
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(500);

    // ---------------------------------------------------------------- names and wildcards

    public static string Extension(string name)
    {
        var file = FileName(name); var i = file.LastIndexOf('.');
        return i <= 0 || i == file.Length - 1 ? "" : file[(i + 1)..].ToLowerInvariant();
    }
    public static string FileName(string name) { var i = name.LastIndexOf('/'); return i < 0 ? name : name[(i + 1)..]; }
    public static string Folder(string name) { var i = name.LastIndexOf('/'); return i < 0 ? "" : name[..i]; }

    public static HashSet<string> ExtList(string? csv) =>
        new((csv ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant()).Where(e => e.Length > 0), StringComparer.OrdinalIgnoreCase);

    /// <summary>Case-insensitive wildcard match (* any run, ? one character). Empty pattern matches everything.</summary>
    /// <remarks>Iterative matcher with one backtrack point (the last *): O(pattern x value) at worst, no regex, so a hostile pattern cannot stall a scan.</remarks>
    /// <summary>
    /// The folders one run lists, stored in <c>AzsRun.Prefix</c> one per line (blob names cannot hold a line break in practice, and the field is
    /// shown as text). Empty = the whole container. A folder inside another chosen folder is dropped, so no blob is listed twice.
    /// </summary>
    public static List<string?> Prefixes(string? field)
    {
        var list = (field ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).OrderBy(p => p.Length).ToList();
        var keep = new List<string>();
        foreach (var p in list) if (!keep.Any(k => p.StartsWith(k, StringComparison.Ordinal))) keep.Add(p);
        return keep.Count == 0 ? new List<string?> { null } : keep.Cast<string?>().ToList();
    }

    /// <summary>Joins chosen folders for <c>AzsRun.Prefix</c> (500 characters), or explains why they do not fit.</summary>
    public static (string? Field, string? Error) JoinPrefixes(IEnumerable<string?>? folders)
    {
        var list = (folders ?? Enumerable.Empty<string?>()).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!.Trim().TrimStart('/')).Where(f => f.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0) return (null, null);
        if (list.Any(f => f.Any(char.IsControl) || f.Length > 400)) return (null, "A folder name is not valid.");
        var joined = string.Join("\n", Prefixes(string.Join("\n", list)));
        return joined.Length > 500 ? (null, "Too many folders in one container for one dry run: choose their parent folder instead.") : (joined, null);
    }

    /// <summary>How an Azure administrator releases a protection the app never bypasses (Azure portal steps and the matching Azure CLI command).</summary>
    public static (string Kind, string Portal, string? Cli) Release(string? reason, string? storageAccount, string container, string blob, DateTime? untilUtc = null)
    {
        var r = reason ?? "";
        string Q(string v) => "\"" + v.Replace("\"", "\\\"") + "\"";
        var target = $"--account-name {Q(storageAccount ?? "<account>")} --container-name {Q(container)}";
        if (r.Contains("container legal hold", StringComparison.OrdinalIgnoreCase))
            return ("Container legal hold", "Storage account › Containers › " + container + " › Access policy › Legal hold: remove the tags (needs the Storage Account Contributor role). Every blob in the container is held until then.",
                $"az storage container legal-hold clear {target} --tags <tag>");
        if (r.Contains("legal hold", StringComparison.OrdinalIgnoreCase))
            return ("Legal hold", "Storage account › Containers › " + container + " › the file › Version-level immutability (Access policy) › clear the legal hold.",
                $"az storage blob set-legal-hold --legal-hold false {target} --blob-name {Q(blob)}");
        if (r.Contains("immutable", StringComparison.OrdinalIgnoreCase) || r.Contains("retention", StringComparison.OrdinalIgnoreCase))
            return ("Immutable (time-based retention)", "Cannot be deleted before " + (untilUtc is { } u ? u.ToString("yyyy-MM-dd HH:mm") + " UTC" : "the retention period ends") +
                ". An unlocked policy can be shortened or removed in Storage account › Containers › " + container + " › Access policy; a locked policy cannot be changed by anyone, the file is deletable once it expires.", null);
        if (r.Contains("leased", StringComparison.OrdinalIgnoreCase))
            return ("Leased", "Storage account › Containers › " + container + " › the file › Break lease (first check which process holds it: a running backup or a VM disk keeps its lease on purpose).",
                $"az storage blob lease break {target} --blob-name {Q(blob)}");
        return ("Protected", r, null);
    }

    /// <summary>The ARM resource id of a storage account, when its subscription id (a GUID) and resource group are known; else null.</summary>
    public static string? ResourceId(string? subscription, string? resourceGroup, string? accountName) =>
        Guid.TryParse(subscription, out var sub) && !string.IsNullOrWhiteSpace(resourceGroup) && !string.IsNullOrWhiteSpace(accountName)
            ? $"/subscriptions/{sub}/resourceGroups/{resourceGroup.Trim()}/providers/Microsoft.Storage/storageAccounts/{accountName.Trim()}" : null;

    private const string Portal = "https://portal.azure.com/#view/Microsoft_Azure_Storage/";

    /// <summary>
    /// The file's own page in the Azure portal (properties, lease, legal hold, delete). The whole resource id and the container/blob path are each one
    /// encoded segment, as the portal writes them itself.
    /// </summary>
    public static string? PortalBlobUrl(string? resourceId, string container, string blob) =>
        resourceId is null ? null : Portal + "BlobPropertiesBladeV2/storageAccountId/" + Uri.EscapeDataString(resourceId) + "/path/" + Uri.EscapeDataString(container + "/" + blob) + "/isDeleted~/false/tabToload~/0";

    /// <summary>The container in the Azure portal.</summary>
    public static string? PortalContainerUrl(string? resourceId, string container) =>
        resourceId is null ? null : Portal + "ContainerMenuBlade/~/overview/storageAccountId/" + Uri.EscapeDataString(resourceId) + "/path/" + Uri.EscapeDataString(container);

    /// <summary>Protection kind of a stored reason: leased | hold | immutable | other.</summary>
    public static string ProtectionKind(string? reason) =>
        reason is null ? "other"
        : reason.StartsWith("leased", StringComparison.OrdinalIgnoreCase) ? "leased"
        : reason.Contains("legal hold", StringComparison.OrdinalIgnoreCase) ? "hold"
        : reason.StartsWith("immutable", StringComparison.OrdinalIgnoreCase) ? "immutable" : "other";

    public static bool Like(string? pattern, string value)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;
        var p = pattern.Trim();
        int pi = 0, vi = 0, star = -1, mark = 0;
        static bool Eq(char a, char b) => char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
        while (vi < value.Length)
        {
            if (pi < p.Length && (p[pi] == '?' || (p[pi] != '*' && Eq(p[pi], value[vi])))) { pi++; vi++; }
            else if (pi < p.Length && p[pi] == '*') { star = pi++; mark = vi; }
            else if (star >= 0) { pi = star + 1; vi = ++mark; }
            else return false;
        }
        while (pi < p.Length && p[pi] == '*') pi++;
        return pi == p.Length;
    }

    // ---------------------------------------------------------------- classification

    private static readonly Regex TypeToken = new(@"(?:^|[_\-. ])(?<t>FULL|DIFF|DIFFERENTIAL|LOG|TLOG|TRN)(?=$|[_\-. ])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Budget);
    private static readonly Regex DateTimeRun = new(@"[_\-. ]?\d{4}[_\-]?\d{2}[_\-]?\d{2}(?:[_\-T ]?\d{2}[_\-:]?\d{2}(?:[_\-:]?\d{2})?)?(?:[_\-]?\d{1,7})?", RegexOptions.CultureInvariant, Budget);
    private static readonly HashSet<string> TypeFolders = new(StringComparer.OrdinalIgnoreCase) { "FULL", "DIFF", "LOG", "TLOG", "DIFFERENTIAL", "TRN" };
    private static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase) { "zip", "7z", "gz", "tgz", "tar", "rar", "bz2" };

    /// <summary>
    /// Classifies a file. Administrator rules (in order) come first; then extensions and the usual name tokens (FULL/DIFF/LOG as written by
    /// maintenance solutions). The set key groups the copies of one backup over time: folder without FULL/DIFF/LOG folders + the name without dates.
    /// </summary>
    public static AzsClass Classify(string container, string name, IEnumerable<AzsClassRule>? rules = null, int? accountId = null)
    {
        var ext = Extension(name); var file = FileName(name);
        var stem = ext.Length > 0 ? file[..^(ext.Length + 1)] : file;
        // ".bak.gz" style double extensions: classify on the inner one, keep the archive note.
        var inner = Archives.Contains(ext) ? Extension(stem) : "";
        if (inner.Length > 0) stem = stem[..^(inner.Length + 1)];
        string? token = null;
        try { var m = TypeToken.Match(file); if (m.Success) token = m.Groups["t"].Value.ToUpperInvariant(); } catch (RegexMatchTimeoutException) { }
        var cleanStem = Clean(stem);
        var folder = string.Join("/", Folder(name).Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => !TypeFolders.Contains(p)));
        var setKey = $"{container}/{(folder.Length > 0 ? folder + "/" : "")}{cleanStem}";
        var db = cleanStem.Length > 0 ? cleanStem : file;

        foreach (var r in (rules ?? Enumerable.Empty<AzsClassRule>()).Where(r => r.Enabled).OrderBy(r => r.Seq).ThenBy(r => r.Id))
        {
            if (r.AccountId is { } a && a != accountId) continue;
            if (!Like(r.ContainerPattern, container) || !Like(r.PathPattern, name)) continue;
            var exts = ExtList(r.Extensions);
            if (exts.Count > 0 && !exts.Contains(ext) && !exts.Contains(inner)) continue;
            return r.Category == AzsCategories.NotBackup
                ? new(null, setKey, db, $"not a backup (rule \"{r.Name}\")")
                : new(r.Category, setKey, db, $"rule \"{r.Name}\"");
        }

        var e = inner.Length > 0 ? inner : ext;
        string? cat = e switch
        {
            "bak" => token is "DIFF" or "DIFFERENTIAL" ? AzsCategories.Differential : token is "LOG" or "TLOG" or "TRN" ? AzsCategories.Log : AzsCategories.Full,
            "dif" or "diff" => AzsCategories.Differential,
            "trn" => AzsCategories.Log,
            "bacpac" => AzsCategories.Export,
            _ => null
        };
        if (cat is null && (Archives.Contains(ext) || ext == "sql")) cat = AzsCategories.App;
        var why = cat is null ? "extension is not a backup type" : $".{(inner.Length > 0 ? inner + "." + ext : ext)} file" + (token is not null ? $", name says {token}" : "");
        return new(cat, setKey, db, why);
    }

    private static string Clean(string stem)
    {
        var s = stem;
        try { s = TypeToken.Replace(s, "_"); s = DateTimeRun.Replace(s, ""); } catch (RegexMatchTimeoutException) { }
        s = Regex.Replace(s, @"[_\-. ]{2,}", "_").Trim('_', '-', '.', ' ');
        s = Regex.Replace(s, @"(?i)_COPY_ONLY$", "");
        return s;
    }

    // ---------------------------------------------------------------- retention

    public static bool PolicyCovers(AzsPolicy p, int accountId, AzsFile f, AzsClass c)
    {
        if (!p.Enabled || c.Category is null) return false;
        if (p.AccountId is { } a && a != accountId) return false;
        if (!Like(p.ContainerPattern, f.Container) || !Like(p.PathPattern, f.Name)) return false;
        var exts = ExtList(p.Extensions);
        if (exts.Count > 0 && !exts.Contains(Extension(f.Name))) return false;
        var cats = ExtList(p.Categories);
        return cats.Count == 0 || cats.Contains(c.Category);
    }

    /// <summary>
    /// The retention plan for a list of files: per file Delete, Keep or Protected with the reason. A file no policy covers is kept.
    /// Several policies: Protected wins, then Keep (the most protective answer). Differential and log backups newer than the oldest kept
    /// full backup of the same set are kept, because a restore of that full backup needs them.
    /// </summary>
    public static AzsPlan Plan(IReadOnlyList<AzsFile> files, IReadOnlyList<AzsPolicy> policies, int accountId, DateTime nowUtc,
        IEnumerable<AzsClassRule>? rules = null)
    {
        var classes = files.Select(f => Classify(f.Container, f.Name, rules, accountId)).ToList();
        var votes = new Dictionary<int, List<(AzsPolicy P, bool Keep, string Why)>>();
        var active = policies.Where(p => p.Enabled).OrderBy(p => p.Priority).ThenBy(p => p.Id).ToList();

        foreach (var p in active)
        {
            var idx = Enumerable.Range(0, files.Count).Where(i => PolicyCovers(p, accountId, files[i], classes[i])).ToList();
            foreach (var group in idx.GroupBy(i => classes[i].SetKey + "|" + classes[i].Category, StringComparer.OrdinalIgnoreCase))
            {
                var ordered = group.OrderByDescending(i => files[i].When).ToList();
                var weeks = new HashSet<string>(); var months = new HashSet<string>(); var years = new HashSet<int>();
                for (var n = 0; n < ordered.Count; n++)
                {
                    var i = ordered[n]; var w = files[i].When; var age = nowUtc - w;
                    string? why = null;
                    if (p.Protect) why = $"protected by policy \"{p.Name}\"";
                    else if (n < Math.Max(1, p.KeepLatest)) why = n == 0 ? $"newest of its set (policy \"{p.Name}\")" : $"one of the {Math.Max(1, p.KeepLatest)} newest (policy \"{p.Name}\")";
                    else if (p.KeepDays > 0 && age <= TimeSpan.FromDays(p.KeepDays)) why = $"younger than {p.KeepDays} days (policy \"{p.Name}\")";
                    var wk = $"{ISOWeek.GetYear(w)}-{ISOWeek.GetWeekOfYear(w)}"; var mo = $"{w.Year}-{w.Month}";
                    if (why is null && p.KeepWeeks > 0 && !weeks.Contains(wk) && age <= TimeSpan.FromDays(7 * p.KeepWeeks + 7)) why = $"weekly copy for week {wk} (policy \"{p.Name}\")";
                    if (why is null && p.KeepMonths > 0 && !months.Contains(mo) && w >= nowUtc.AddMonths(-p.KeepMonths).AddDays(-31)) why = $"monthly copy for {w:yyyy-MM} (policy \"{p.Name}\")";
                    if (why is null && p.KeepYears > 0 && !years.Contains(w.Year) && w.Year > nowUtc.Year - p.KeepYears - 1) why = $"yearly copy for {w.Year} (policy \"{p.Name}\")";
                    weeks.Add(wk); months.Add(mo); years.Add(w.Year);
                    if (!votes.TryGetValue(i, out var list)) votes[i] = list = new();
                    list.Add((p, why is not null, why ?? $"older than policy \"{p.Name}\" keeps"));
                }
            }
        }

        var conflicts = new List<string>();
        var items = new List<AzsDecision>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            var f = files[i]; var c = classes[i];
            if (f.AzureProtection is { } ap) { items.Add(new(f, c, "Protected", ap)); continue; }
            if (c.Category is null) { items.Add(new(f, c, "Keep", "not a backup file (" + c.Reason + ")")); continue; }
            if (!votes.TryGetValue(i, out var v)) { items.Add(new(f, c, "Keep", "no retention policy covers it")); continue; }
            var prot = v.FirstOrDefault(x => x.P.Protect);
            if (prot.P is not null) { items.Add(new(f, c, "Protected", prot.Why)); continue; }
            var keep = v.FirstOrDefault(x => x.Keep);
            if (keep.P is not null)
            {
                if (v.Any(x => !x.Keep)) conflicts.Add($"{f.Container}/{f.Name}: policy \"{keep.P.Name}\" keeps it, \"{v.First(x => !x.Keep).P.Name}\" would delete it; kept.");
                items.Add(new(f, c, "Keep", keep.Why)); continue;
            }
            items.Add(new(f, c, "Delete", v[0].Why));
        }

        // Restore chains: keep differential/log backups that a kept full backup of the same set still needs.
        // Only full backups a policy keeps (or protects) anchor a chain: an unmanaged full backup would otherwise pin every later log forever.
        var oldestKeptFull = items.Select((d, i) => (d, i)).Where(x => x.d.Class.Category == AzsCategories.Full && x.d.Decision != "Delete" && votes.ContainsKey(x.i)).Select(x => x.d)
            .GroupBy(d => d.Class.SetKey, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Min(d => d.File.When), StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            var d = items[i];
            if (d.Decision != "Delete" || d.Class.Category is not (AzsCategories.Differential or AzsCategories.Log)) continue;
            if (oldestKeptFull.TryGetValue(d.Class.SetKey, out var t) && d.File.When >= t)
                items[i] = d with { Decision = "Keep", Reason = $"needed with the kept full backup of {t:yyyy-MM-dd HH:mm} UTC (restore chain)" };
        }
        return new(items, conflicts.Distinct().Take(200).ToList());
    }

    // ---------------------------------------------------------------- cleanup selection

    public static bool Selects(AzsCriteria c, AzsFile f, AzsClass cls)
    {
        if (c.BackupsOnly && cls.Category is null) return false;
        var exts = ExtList(c.Extensions);
        if (exts.Count > 0 && !exts.Contains(Extension(f.Name))) return false;
        if (!Like(c.NamePattern, FileName(f.Name)) || !Like(c.PathPattern, f.Name)) return false;
        return true;
    }

    /// <summary>
    /// Decisions for a cleanup: files outside the selection are left out; inside it, Azure protection, the retention plan (when the job
    /// respects policies) and the age limit must all allow the delete. Without policies, the newest full backup of each set is still kept.
    /// </summary>
    public static List<AzsDecision> Cleanup(AzsCriteria c, IReadOnlyList<AzsFile> files, IReadOnlyList<AzsPolicy> policies, int accountId, DateTime nowUtc,
        IEnumerable<AzsClassRule>? rules = null)
    {
        var plan = Plan(files, policies, accountId, nowUtc, rules);
        var newestFull = plan.Items.Where(d => d.Class.Category == AzsCategories.Full).GroupBy(d => d.Class.SetKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(d => d.File.When), StringComparer.OrdinalIgnoreCase);
        var result = new List<AzsDecision>();
        foreach (var d in plan.Items)
        {
            if (!Selects(c, d.File, d.Class)) continue;
            if (d.File.AzureProtection is { } ap) { result.Add(d with { Decision = "Protected", Reason = ap }); continue; }
            var age = nowUtc - d.File.When;
            if (c.OlderThanDays is { } days && age < TimeSpan.FromDays(days)) { result.Add(d with { Decision = "Keep", Reason = $"younger than {days} days" }); continue; }
            if (c.UsePolicies) { result.Add(d); continue; }
            if (d.Decision == "Protected") { result.Add(d); continue; }
            if (d.Class.Category == AzsCategories.Full && newestFull.TryGetValue(d.Class.SetKey, out var t) && d.File.When >= t)
            { result.Add(d with { Decision = "Keep", Reason = "newest full backup of its set (always kept)" }); continue; }
            result.Add(d with { Decision = "Delete", Reason = c.OlderThanDays is { } od ? $"older than {od} days" : "selected" });
        }
        return result;
    }

    public static List<string> ValidateCleanup(string? container, AzsCriteria c, string mode, int maxDeletes, int graceHours)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(container)) e.Add("Choose a container: a cleanup works on one container.");
        if (!c.UsePolicies && (c.OlderThanDays is null or < 1)) e.Add("Give an age (older than N days, at least 1) or let the retention policies decide.");
        if (c.OlderThanDays is < 0 or > 36500) e.Add("The age must be between 1 and 36500 days.");
        if (mode is not ("DryRun" or "Delete")) e.Add("Mode must be dry run or delete.");
        if (maxDeletes is < 1 or > 100_000) e.Add("The delete limit must be between 1 and 100000 files per run.");
        if (graceHours is < 0 or > 24 * 90) e.Add("The grace period must be between 0 and 2160 hours.");
        if (!c.BackupsOnly && c.UsePolicies) e.Add("Retention policies only cover backup files: switch on \"backup files only\" or give an age instead.");
        return e;
    }

    public static List<string> ValidatePolicy(AzsPolicy p)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(p.Name)) e.Add("Give the policy a name.");
        if (p.KeepDays is < 0 or > 36500 || p.KeepWeeks is < 0 or > 520 || p.KeepMonths is < 0 or > 1200 || p.KeepYears is < 0 or > 100) e.Add("Keep values are out of range.");
        if (p.KeepLatest is < 1 or > 1000) e.Add("Always keep at least 1 newest file (at most 1000).");
        if (!p.Protect && p.KeepDays == 0 && p.KeepWeeks == 0 && p.KeepMonths == 0 && p.KeepYears == 0)
            e.Add("Keep something: days, weeks, months or years (or mark the policy as protecting).");
        foreach (var cat in ExtList(p.Categories))
            if (!AzsCategories.All.Contains(cat, StringComparer.OrdinalIgnoreCase)) e.Add($"Unknown category \"{cat}\".");
        return e;
    }

    // ---------------------------------------------------------------- approval

    /// <summary>
    /// Fingerprint of the enabled retention policies and classification rules. A cleanup's decisions depend on them, so the approval of a
    /// deleting job includes it: changing a policy or a rule withdraws every deleting job's approval (fails closed).
    /// </summary>
    public static string RulesStamp(IEnumerable<AzsPolicy> policies, IEnumerable<AzsClassRule> rules)
    {
        var sb = new StringBuilder();
        foreach (var p in policies.Where(p => p.Enabled).OrderBy(p => p.Id))
            sb.Append("P|").AppendJoin("|", p.Id, p.Priority, p.AccountId, p.ContainerPattern, p.PathPattern, p.Extensions, p.Categories, p.Protect, p.KeepDays, p.KeepWeeks, p.KeepMonths, p.KeepYears, p.KeepLatest).Append(';');
        foreach (var r in rules.Where(r => r.Enabled).OrderBy(r => r.Id))
            sb.Append("R|").AppendJoin("|", r.Id, r.Seq, r.AccountId, r.ContainerPattern, r.PathPattern, r.Extensions, r.Category).Append(';');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>What an approval of a deleting job covers: target, selection, mode, limits, grace, schedule, recipients and the policies/rules in force (<paramref name="rulesStamp"/>).</summary>
    public static string Hash(AzsJob j, string rulesStamp)
    {
        var c = AzsCriteria.Parse(j.CriteriaJson);
        var text = string.Join("\u001f", j.Kind, j.AccountId, (j.Container ?? "").Trim().ToLowerInvariant(), (j.Prefix ?? "").Trim(),
            string.Join(",", ExtList(c.Extensions).OrderBy(x => x, StringComparer.Ordinal)), c.OlderThanDays, (c.NamePattern ?? "").Trim(), (c.PathPattern ?? "").Trim(),
            c.BackupsOnly, c.UsePolicies, j.Mode, j.MaxDeletes, j.GraceHours, (j.Cron ?? "").Trim(), j.TimeZoneId, (j.NotifyEmails ?? "").Trim().ToLowerInvariant(), j.NotifyOn,
            j.Kind == "Cleanup" ? rulesStamp : "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    // ---------------------------------------------------------------- accounts

    public static readonly string[] AuthKinds = { "ConnectionString", "AccountKey", "Sas", "ServicePrincipal", "ManagedIdentity" };

    /// <summary>Reads AccountName (and whether a key or SAS is present) from a storage connection string; null when it is not one.</summary>
    public static (string? Account, string? Error) ParseConnectionString(string? cs)
    {
        if (string.IsNullOrWhiteSpace(cs)) return (null, "Paste the connection string.");
        var parts = cs.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.OrdinalIgnoreCase);
        if (parts.TryGetValue("UseDevelopmentStorage", out var dev) && dev.Equals("true", StringComparison.OrdinalIgnoreCase)) return ("devstoreaccount1", null);
        if (!parts.ContainsKey("AccountKey") && !parts.ContainsKey("SharedAccessSignature")) return (null, "The connection string has no AccountKey or SharedAccessSignature.");
        if (parts.TryGetValue("AccountName", out var n) && n.Length > 0) return (n, null);
        if (parts.TryGetValue("BlobEndpoint", out var be) && Uri.TryCreate(be, UriKind.Absolute, out var u)) return (u.Host.Split('.')[0], null);
        return (null, "The connection string has no AccountName or BlobEndpoint.");
    }

    /// <summary>The blob endpoint for an account name, or a checked custom endpoint (https, or http only to this machine for the emulator).</summary>
    public static (Uri? Uri, string? Error) Endpoint(string? accountName, string? endpoint, bool allowHttp)
    {
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")) return (null, "The endpoint must be an https:// address.");
            if (!string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.UserInfo)) return (null, "Put the SAS token in its own field, not in the endpoint.");
            if (u.Scheme == "http" && !allowHttp && !u.IsLoopback) return (null, "Plain http is only allowed for the local storage emulator.");
            return (u, null);
        }
        if (string.IsNullOrWhiteSpace(accountName) || !Regex.IsMatch(accountName.Trim(), "^[a-z0-9]{3,24}$")) return (null, "A storage account name is 3 to 24 lower-case letters and digits.");
        return (new Uri($"https://{accountName.Trim()}.blob.core.windows.net"), null);
    }

    public static string Hint(string? secret) => string.IsNullOrEmpty(secret) ? "" : "…" + (secret.Length <= 8 ? "" : secret.Trim()[^4..]);

    /// <summary>Performance tier and redundancy from an Azure SKU name such as Standard_RAGRS.</summary>
    public static (string? Tier, string? Redundancy) Sku(string? sku)
    {
        if (string.IsNullOrWhiteSpace(sku)) return (null, null);
        // The SDK names them StandardRagrs; the portal Standard_RAGRS.
        var m = Regex.Match(sku.Trim(), "^(Standard|Premium)_?([A-Za-z]+)$", RegexOptions.IgnoreCase);
        var p = m.Success ? new[] { char.ToUpperInvariant(m.Groups[1].Value[0]) + m.Groups[1].Value[1..].ToLowerInvariant(), m.Groups[2].Value } : sku.Split('_', 2);
        var red = p.Length > 1 ? p[1].ToUpperInvariant() switch { "RAGRS" => "RA-GRS (read-access geo-redundant)", "GRS" => "GRS (geo-redundant)", "LRS" => "LRS (locally redundant)", "ZRS" => "ZRS (zone-redundant)", "GZRS" => "GZRS (geo-zone-redundant)", "RAGZRS" => "RA-GZRS", var x => x } : null;
        return (p[0], red);
    }

    public static string Size(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB", "PB" }; double v = bytes; var i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.##} {u[i]}";
    }

    /// <summary>A zip entry path that cannot climb out of the folder it is extracted to (no "..", no rooted or drive paths, no control characters).</summary>
    public static string SafeZipPath(string name)
    {
        var parts = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => new string(p.Where(c => !char.IsControl(c) && c != ':').ToArray()).Trim())
            .Where(p => p.Length > 0 && p != "." && p != "..").ToList();
        return parts.Count == 0 ? "file" : string.Join("/", parts);
    }

    /// <summary>Container names: 3-63 lower-case letters, digits and single hyphens (Azure's rule), or $root/$web/$logs.</summary>
    public static bool IsContainerName(string? n) =>
        n is not null && (n is "$root" or "$web" or "$logs" || (Regex.IsMatch(n, "^[a-z0-9](?:[a-z0-9]|-(?=[a-z0-9])){2,62}$")));

    /// <summary>Blob names: 1-1024 characters, no control characters, not ending in a dot or slash, no "." or ".." segments.</summary>
    public static string? CheckBlobName(string? n)
    {
        if (string.IsNullOrWhiteSpace(n) || n.Length > 1024) return "A file name is 1 to 1024 characters.";
        if (n.Any(char.IsControl)) return "The name contains control characters.";
        if (n.EndsWith('.') || n.EndsWith('/') || n.StartsWith('/')) return "A file name may not start with a slash or end with a dot or slash.";
        if (n.Split('/').Any(s => s is "" or "." or "..")) return "Empty, \".\" and \"..\" path segments are not allowed.";
        return null;
    }
}
