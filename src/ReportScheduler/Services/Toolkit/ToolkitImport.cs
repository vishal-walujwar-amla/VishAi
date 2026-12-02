using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Toolkit;

/// <summary>One spreadsheet row: the cells of one line of one sheet. <c>Truncated</c> is set by callers that know a cell was cut short on the way in.</summary>
public sealed record ImportRow(string Sheet, string[] Cells, bool Truncated = false);

public sealed record ImportItem(string Tab, string Title, string? Sql, string? Url, string Description, string Category, int Redactions, bool ChangesData);
public sealed record ImportSkip(string Sheet, string Title, string Reason);
public sealed class SheetStat { public string Sheet { get; set; } = ""; public string Tab { get; set; } = ""; public int Queries { get; set; } public int Links { get; set; } public int Skipped { get; set; } public int Redacted { get; set; } }

public sealed class ImportPlan
{
    public List<ImportItem> Items { get; } = new();
    public List<ImportSkip> Skipped { get; } = new();
    public Dictionary<string, SheetStat> Sheets { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Turns spreadsheet rows into Toolkit entries. A DBA's own sheet often holds live passwords, API keys and tokens next to the scripts, so every cell is scrubbed
/// before anything is stored: secrets are replaced by a visible placeholder, and rows that are only credentials are dropped. Pure and unit-tested.
/// </summary>
public static class ToolkitImporter
{
    public const int MaxRows = 5000, MaxCell = 200_000, MaxFileBytes = 10 * 1024 * 1024;
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(400);
    private static Regex R(string p, RegexOptions extra = RegexOptions.None) => new(p, O | extra, Limit);

    // ------------------------------------------------------------------ secrets
    private static readonly (Regex Pattern, string Replacement)[] Secrets =
    {
        (R(@"\b(password|passwd|pwd)(\s*=\s*)N?'[^']{1,200}'"), "$1$2N'<<password>>'"),
        (R(@"\b(password|passwd|pwd)(\s*[:=]\s*)(?!<<)[^\s'"";,)]{4,}"), "$1$2<<password>>"),
        (R(@"(\s-P\s+)(?!<<)[^\s""']{3,}"), "$1<<password>>"),
        (R(@"\bSECRET\s*=\s*N?'[^']+'"), "SECRET = '<<secret>>'"),
        (R(@"\bSG\.[A-Za-z0-9_\-]{12,}\.[A-Za-z0-9_\-]{12,}"), "<<api-key>>"),
        (R(@"\bsig=[A-Za-z0-9%+/=_\-]{16,}"), "sig=<<sas-signature>>"),
        (R(@"\b(AccountKey|SharedAccessKey|AccessKey|SecretKey)\s*=\s*[^;\s'""]+"), "$1=<<key>>"),
        (R(@"(PasswordHash\]?\s*=\s*N?')[^']{16,}(')"), "$1<<password-hash>>$2"),
        (R(@"(SecurityStamp\]?\s*=\s*N?')[^']{8,}(')"), "$1<<security-stamp>>$2"),
        (R(@"(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{70,}={0,2}(?![A-Za-z0-9+/])"), "<<key>>"),
    };
    // a password left in a trailing comment: "-- Fk!#Demo$P4ss!%Q-X9zz"
    private static readonly Regex CommentToken = R(@"(--\s*)(\S{10,})(?=\s|$)");

    public static string Scrub(string? text, out int redactions)
    {
        redactions = 0;
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var t = text.Length > MaxCell ? text[..MaxCell] : text;
        var count = 0;
        foreach (var (p, rep) in Secrets)
        {
            try { t = p.Replace(t, m => { count++; return m.Result(rep); }); }
            catch (RegexMatchTimeoutException) { /* a hostile cell must not hang an import: leave it, the secret scan of the other patterns still ran */ }
        }
        try
        {
            t = CommentToken.Replace(t, m =>
            {
                var tok = m.Groups[2].Value;
                var classes = (tok.Any(char.IsUpper) ? 1 : 0) + (tok.Any(char.IsLower) ? 1 : 0) + (tok.Any(char.IsDigit) ? 1 : 0) + (tok.Any(c => !char.IsLetterOrDigit(c)) ? 1 : 0);
                if (classes < 4 || tok.StartsWith("<<") || tok.Contains('/') || tok.Contains('.')) return m.Value;
                count++; return m.Groups[1].Value + "<<removed>>";
            });
        }
        catch (RegexMatchTimeoutException) { }
        redactions = count;
        return t;
    }

    // ------------------------------------------------------------------ classification
    private static readonly Regex SqlSignal = R(@"\b(SELECT|INSERT\s+INTO|UPDATE\s+\S+\s+SET|UPDATE\s+\w+|DELETE\s+(FROM|TOP)|EXEC(UTE)?\s|CREATE\s+(OR\s+ALTER\s+)?(TABLE|PROC|PROCEDURE|LOGIN|USER|INDEX|DATABASE|VIEW|FUNCTION|CREDENTIAL)|ALTER\s+(TABLE|DATABASE|INDEX|ROLE|SERVER|AUTHORIZATION|PROCEDURE|LOGIN)|DROP\s+(TABLE|DATABASE|INDEX|USER|PROCEDURE)|TRUNCATE\s+TABLE|DECLARE\s+@|GRANT\s|REVOKE\s|MERGE\s|BACKUP\s|RESTORE\s|DBCC\s|USE\s+\[?\w|WHILE\s+\d|BEGIN\s+(TRY|TRAN)|SET\s+(NOCOUNT|IDENTITY_INSERT)|WITH\s+\w+\s*(\([^)]*\))?\s+AS\s*\(|az\s+storage|\[dbo\]\.\[|db\.\w+[.(]|sqlcmd)\b|;\s*WITH\s|^\s*--|^\s*/\*", RegexOptions.Multiline);
    public static bool LooksLikeSql(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length >= 8 && SqlSignal.IsMatch(s);

    public static bool IsHttpUrl(string? s) => Uri.TryCreate((s ?? "").Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) && (s ?? "").Trim().Length <= 1000;
    public static bool IsHttpsUrl(string? s) => IsHttpUrl(s) && (s ?? "").Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    private static bool IsOnlyUrls(string s) => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(IsHttpUrl);

    private static readonly HashSet<string> HeaderWords = new(StringComparer.OrdinalIgnoreCase) { "script", "script name", "par", "steps", "name", "title", "link", "remarks", "remark", "query", "old link", "sql", "description", "script text" };
    private static bool IsHeader(string[] cells) => cells.Count(c => HeaderWords.Contains(c.Trim())) >= 2 || (cells.Length > 0 && HeaderWords.Contains(cells[0].Trim()) && cells.Skip(1).All(c => c.Length < 25));

    private static string Cap(string s, int n) => s.Length <= n ? s : s[..n];
    private static string OneLine(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    public static ImportPlan Plan(IEnumerable<ImportRow> rows, Func<string, string>? tabFor = null)
    {
        var plan = new ImportPlan();
        var seenHeader = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var titles = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var n = 0;
        foreach (var row in rows)
        {
            if (++n > MaxRows) { plan.Skipped.Add(new ImportSkip(row.Sheet, "", $"More than {MaxRows:N0} rows: the rest was not read.")); break; }
            var sheet = (row.Sheet ?? "").Trim();
            var tab = Cap(((tabFor?.Invoke(sheet) ?? sheet) is { Length: > 0 } t ? t : "Imported").Trim(), 60);
            if (!plan.Sheets.TryGetValue(sheet, out var stat)) plan.Sheets[sheet] = stat = new SheetStat { Sheet = sheet, Tab = tab };

            var cells = (row.Cells ?? Array.Empty<string>()).Select(c => (c ?? "").Trim()).ToArray();
            if (cells.All(c => c.Length == 0)) continue;
            if (seenHeader.Add(sheet) && IsHeader(cells)) continue;   // only the first non-empty row of a sheet can be its header

            var filled = cells.Where(c => c.Length > 0).ToList();
            var title = OneLine(filled[0]);
            var rest = filled.Skip(1).ToList();
            void Skip(string reason) { plan.Skipped.Add(new ImportSkip(sheet, Cap(title, 80), reason)); stat.Skipped++; }

            if (row.Truncated) { Skip("The text was cut short when it was read, so running it could do the wrong thing. Import the original file to get it complete."); continue; }
            if (rest.Count == 0)
            {
                if (IsHttpUrl(title)) { Skip("Only a link, no title."); } else Skip("A title with no script or link.");
                continue;
            }
            var content = rest[0];
            var extra = rest.Skip(1).ToList();

            string? sql = null, url = null; var description = new List<string>(); int redactions = 0;
            if (IsOnlyUrls(content))
            {
                var urls = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                url = urls[0];
                // links are opened by people's browsers: a plain http one would travel unencrypted, so only https is kept
                if (!IsHttpsUrl(url)) { Skip("Only https:// links are accepted (this one is plain http)."); continue; }
                foreach (var more in urls.Skip(1)) description.Add("Also: " + more);
                foreach (var e in extra) { if (IsOnlyUrls(e)) description.Add("Older link: " + e.Trim()); else description.Add(ScrubRemark(e, ref redactions)); }
            }
            else if (LooksLikeSql(content) && !string.Equals(OneLine(content), title, StringComparison.OrdinalIgnoreCase))
            {
                var sb = new StringBuilder(Scrub(content, out var r0)); redactions += r0;
                foreach (var e in extra)
                {
                    if (IsOnlyUrls(e)) description.Add("Link: " + e.Trim());
                    else if (LooksLikeSql(e) && e.Length > 40) { sb.Append("\n\n-- ---- second script in the same row ----\n").Append(Scrub(e, out var r1)); redactions += r1; }
                    else description.Add(ScrubRemark(e, ref redactions));
                }
                sql = sb.ToString().Trim();
            }
            else if (Regex.IsMatch(content, @"^[\w\- .()]+\.sql$", RegexOptions.IgnoreCase)) { Skip("A file name only (" + Cap(content, 60) + "): the script itself is not in the sheet."); continue; }
            else { Skip("No script text (it looks like notes or a login, so it was not imported)."); continue; }

            if (sql is not null && redactions > 0) sql = $"-- NOTE: {redactions} secret value(s) were removed when this was imported. Fill in your own before running.\n" + sql;
            var changes = sql is not null && ConsoleGuard.FindWriteKeyword(sql) is not null;
            var category = url is not null ? "Links and documents" : changes ? "Changes data (review before running)" : "Read-only checks and reports";
            var unique = title; if (titles.TryGetValue(tab + "|" + title, out var seen)) unique = $"{title} ({seen + 1})";
            titles[tab + "|" + title] = titles.GetValueOrDefault(tab + "|" + title) + 1;
            plan.Items.Add(new ImportItem(tab, Cap(unique, 200), sql, url, Cap(string.Join(" · ", description.Where(d => d.Length > 0)), 1000), category, redactions, changes));
            if (sql is not null) stat.Queries++; else stat.Links++;
            stat.Redacted += redactions;
        }
        return plan;
    }

    /// <summary>A remark can hold a login written as plain text ("name@x.com Password1"). Anything with an address in it is dropped; the rest passes the secret scrub.</summary>
    private static string ScrubRemark(string remark, ref int redactions)
    {
        var r = OneLine(remark);
        if (r.Contains('@') && !LooksLikeSql(r)) { redactions++; return "(a remark with an e-mail address and possibly a login was left out)"; }
        var clean = Scrub(r, out var c); redactions += c;
        return clean;
    }

    // ------------------------------------------------------------------ readers
    public static List<ImportRow> ReadXlsx(Stream stream)
    {
        var rows = new List<ImportRow>();
        using var wb = new XLWorkbook(stream);
        foreach (var ws in wb.Worksheets)
        {
            var range = ws.RangeUsed(); if (range is null) continue;
            var lastCol = Math.Min(range.LastColumn().ColumnNumber(), 12);
            foreach (var r in range.Rows())
            {
                if (rows.Count > ToolkitImporter.MaxRows + 10) return rows;
                var cells = new string[lastCol];
                for (var c = 1; c <= lastCol; c++)
                {
                    var cell = r.Worksheet.Cell(r.RowNumber(), c);
                    // the text as displayed; a formula contributes its stored result, it is never evaluated for the import
                    var text = cell.HasFormula ? cell.CachedValue.ToString(CultureInfo.InvariantCulture) : cell.GetString();
                    cells[c - 1] = text.Length > MaxCell ? text[..MaxCell] : text;
                }
                rows.Add(new ImportRow(ws.Name, cells));
            }
        }
        return rows;
    }

    /// <summary>A tolerant CSV reader (quoted fields, doubled quotes, line breaks inside quotes). The whole file is one sheet named after the file.</summary>
    public static List<ImportRow> ReadCsv(string text, string sheetName)
    {
        var rows = new List<ImportRow>(); var cells = new List<string>(); var sb = new StringBuilder(); var q = false;
        void EndCell() { cells.Add(sb.ToString()); sb.Clear(); }
        void EndRow() { EndCell(); rows.Add(new ImportRow(sheetName, cells.ToArray())); cells = new List<string>(); }
        var delim = text.Split('\n').Take(5).Sum(l => l.Count(ch => ch == '\t')) > text.Split('\n').Take(5).Sum(l => l.Count(ch => ch == ',')) ? '\t' : ',';
        for (var i = 0; i < text.Length && rows.Count <= MaxRows + 10; i++)
        {
            var ch = text[i];
            if (q) { if (ch == '"') { if (i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; } else q = false; } else sb.Append(ch); }
            else if (ch == '"' && sb.Length == 0) q = true;
            else if (ch == delim) EndCell();
            else if (ch == '\n') EndRow();
            else if (ch != '\r') sb.Append(ch);
        }
        if (sb.Length > 0 || cells.Count > 0) EndRow();
        return rows;
    }
}
