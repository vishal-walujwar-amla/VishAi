using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Etl;

/// <summary>A streaming RFC 4180 reader: quoted fields, doubled quotes, delimiters and line breaks inside quotes. It never loads the file whole.</summary>
public sealed class CsvRecordReader
{
    private readonly TextReader _r; private readonly char _d; private readonly int _maxField;
    public long Line { get; private set; } = 1;
    public long RecordStartLine { get; private set; } = 1;
    public CsvRecordReader(TextReader r, char delimiter, int maxFieldChars = 1_000_000) { _r = r; _d = delimiter; _maxField = maxFieldChars; }

    /// <summary>The next record, or null at the end. <paramref name="error"/> is set when the record is malformed (an unclosed quote, text after a closing quote, an oversized field).</summary>
    public List<string>? Next(out string? error)
    {
        error = null; RecordStartLine = Line;
        if (_r.Peek() < 0) return null;
        var fields = new List<string>(); var sb = new StringBuilder(); var quoted = false; var wasQuoted = false;
        while (true)
        {
            var ch = _r.Read();
            if (ch < 0)
            {
                if (quoted) error = "a quoted field is never closed";
                fields.Add(sb.ToString()); return fields;
            }
            var c = (char)ch;
            if (quoted)
            {
                if (c == '"') { if (_r.Peek() == '"') { _r.Read(); sb.Append('"'); } else { quoted = false; } }
                else { if (c == '\n') Line++; sb.Append(c); }
            }
            else if (c == '"' && sb.Length == 0 && !wasQuoted) { quoted = true; wasQuoted = true; }
            else if (c == _d) { fields.Add(sb.ToString()); sb.Clear(); wasQuoted = false; }
            else if (c == '\r') { if (_r.Peek() == '\n') _r.Read(); Line++; fields.Add(sb.ToString()); return fields; }
            else if (c == '\n') { Line++; fields.Add(sb.ToString()); return fields; }
            else
            {
                if (wasQuoted && error is null) error = "text after a closing quote";
                sb.Append(c);
            }
            if (sb.Length > _maxField) { error = $"a field longer than {_maxField:N0} characters"; while ((ch = _r.Read()) >= 0 && ch != '\n') { } Line++; fields.Add(""); return fields; }
        }
    }
}

public sealed class CsvPolicy
{
    public long MaxBytes { get; set; } = 500L * 1024 * 1024;
    public long MaxRows { get; set; } = 10_000_000;
    public int MaxColumns { get; set; } = 1000;
    public int MaxFieldChars { get; set; } = 1_000_000;
    public int MaxHeaderChars { get; set; } = 128;
    /// <summary>Above this share of malformed records the whole file is blocked (a wrong delimiter or a broken export).</summary>
    public double MaxMalformedShare { get; set; } = 0.10;
    /// <summary>What to do with a row: flag (import it, list it for review) or reject (leave it out). Malformed rows and control characters are always rejected.</summary>
    public string SqlLike { get; set; } = "flag";
    public string Html { get; set; } = "flag";
    public string Formula { get; set; } = "flag";
}

public sealed record CsvFinding(string Category, long Line, string Column, string Detail);

public sealed class CsvColumn
{
    public string Header { get; set; } = "";
    public string Name { get; set; } = "";
    public string SqlType { get; set; } = "nvarchar(255)";
    public bool Nullable { get; set; }
    public int MaxLength { get; set; }
    public long Empty { get; set; }
    public string? Sample { get; set; }
}

public sealed class CsvAnalysis
{
    public string FileName { get; set; } = "";
    public long Bytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string Encoding { get; set; } = "utf-8";
    public string Delimiter { get; set; } = ",";
    public bool HasHeader { get; set; } = true;
    public long Records { get; set; }
    public long ValidRows { get; set; }
    public long RejectedRows { get; set; }
    public long MalformedRows { get; set; }
    public List<CsvColumn> Columns { get; set; } = new();
    public List<string> Blocked { get; set; } = new();
    public Dictionary<string, long> FindingCounts { get; set; } = new();
    public List<CsvFinding> Findings { get; set; } = new();
    public List<string[]> Preview { get; set; } = new();
    public string SuggestedTable { get; set; } = "";
    public string Ddl { get; set; } = "";
    public bool Ok => Blocked.Count == 0;
    public string Summary => Blocked.Count > 0 ? "Blocked: " + string.Join("; ", Blocked) : FindingCounts.Count == 0 ? "Passed: no findings." : "Passed with findings: " + string.Join(", ", FindingCounts.Select(k => $"{k.Value:N0} {k.Key}"));
}

/// <summary>
/// The mandatory checks every CSV goes through before anything touches a database: real format, encoding, structure, header, limits, control characters,
/// and content that deserves a second look (SQL-injection-like text, HTML or script, spreadsheet formulas, oversized values). Text that looks like SQL is flagged, never executed:
/// values reach the database only as parameters / bulk-copy data, never as SQL.
/// </summary>
public static class CsvAnalyzer
{
    private static readonly (string Name, Regex Rx)[] SqlLike =
    {
        ("sql-injection-like", new Regex(@"('\s*(or|and)\s*'?\d+'?\s*=\s*'?\d+)|(\b(union)\s+(all\s+)?select\b)|(;\s*(drop|delete|truncate|alter|create|exec|execute|insert|update|shutdown)\b)|(\bxp_cmdshell\b)|(\bwaitfor\s+delay\b)|('\s*;\s*--)|(--\s*$)|(/\*.*\*/)|(\bexec(ute)?\s*\()|(\bchar\s*\(\s*\d+\s*\)\s*\+)", RegexOptions.IgnoreCase | RegexOptions.Compiled))
    };
    private static readonly Regex Html = new(@"<\s*(script|iframe|object|embed|svg|img|link|style|meta)\b|javascript\s*:|vbscript\s*:|\bon(error|load|click|mouseover|focus)\s*=|data\s*:\s*text/html", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SafeName = new(@"[^A-Za-z0-9_]", RegexOptions.Compiled);

    public static string Sanitize(string raw, string fallback)
    {
        var s = SafeName.Replace(raw.Trim().Replace(' ', '_').Replace('-', '_').Replace('.', '_'), "");
        if (s.Length == 0) s = fallback;
        if (!char.IsLetter(s[0]) && s[0] != '_') s = "C_" + s;
        return s.Length > 120 ? s[..120] : s;
    }

    public static string TableNameFrom(string fileName) => Sanitize(Path.GetFileNameWithoutExtension(fileName), "Imported");

    /// <summary>Formats a real CSV must not be: archives, documents, executables, images. Checked from the first bytes, whatever the file is called.</summary>
    public static string? BinarySignature(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] is 3 or 5 or 7) return "a ZIP archive (an .xlsx workbook is one: save it as CSV first)";
        if (head.Length >= 4 && head[0] == 0x25 && head[1] == 0x50 && head[2] == 0x44 && head[3] == 0x46) return "a PDF document";
        if (head.Length >= 2 && head[0] == 0x4D && head[1] == 0x5A) return "a Windows executable";
        if (head.Length >= 8 && head[0] == 0xD0 && head[1] == 0xCF && head[2] == 0x11 && head[3] == 0xE0) return "an old Office document (.xls/.doc)";
        if (head.Length >= 4 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47) return "a PNG image";
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return "a JPEG image";
        if (head.Length >= 3 && head[0] == 0x1F && head[1] == 0x8B) return "a GZIP archive";
        if (head.Length >= 4 && head[0] == 0x7F && head[1] == 0x45 && head[2] == 0x4C && head[3] == 0x46) return "an ELF executable";
        var limit = Math.Min(head.Length, 65536); var utf16 = head.Length >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF));
        if (!utf16) for (var i = 0; i < limit; i++) if (head[i] == 0) return "binary data (it contains NUL bytes)";
        return null;
    }

    /// <summary>The text encoding: a byte-order mark if there is one, else strict UTF-8 if every byte sequence is valid, else Latin-1 (said in the analysis).</summary>
    public static Encoding DetectEncoding(string path, out string name)
    {
        using var fs = File.OpenRead(path); var bom = new byte[4]; var n = fs.Read(bom, 0, 4);
        if (n >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF) { name = "utf-8 (BOM)"; return new UTF8Encoding(false); }
        if (n >= 2 && bom[0] == 0xFF && bom[1] == 0xFE) { name = "utf-16 LE"; return Encoding.Unicode; }
        if (n >= 2 && bom[0] == 0xFE && bom[1] == 0xFF) { name = "utf-16 BE"; return Encoding.BigEndianUnicode; }
        fs.Position = 0;
        try { using var sr = new StreamReader(fs, new UTF8Encoding(false, throwOnInvalidBytes: true), false, 1 << 16); var buf = new char[1 << 16]; while (sr.Read(buf, 0, buf.Length) > 0) { } name = "utf-8"; return new UTF8Encoding(false); }
        catch (DecoderFallbackException) { name = "latin-1 (not valid UTF-8)"; return Encoding.Latin1; }
    }

    public static char DetectDelimiter(IEnumerable<string> lines)
    {
        var cands = new[] { ',', ';', '\t', '|' }; var sample = lines.Take(20).Where(l => l.Length > 0).ToList(); if (sample.Count == 0) return ',';
        int Count(string l, char d) { var q = false; var n = 0; foreach (var c in l) { if (c == '"') q = !q; else if (c == d && !q) n++; } return n; }
        return cands.Select(d => (D: d, Counts: sample.Select(l => Count(l, d)).ToList())).Where(x => x.Counts[0] > 0)
            .OrderByDescending(x => x.Counts.Count(c => c == x.Counts[0])).ThenByDescending(x => x.Counts[0]).Select(x => x.D).DefaultIfEmpty(',').First();
    }

    /// <summary>A first row of names (no numbers or dates) is a header. A blank cell does not turn it into data when the other cells are all
    /// name-like, so a header with a missing name is reported instead of silently importing the header as a row.</summary>
    private static bool LooksLikeHeader(List<string> first)
    {
        var filled = first.Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
        if (filled.Count == 0 || filled.Any(f => double.TryParse(f, NumberStyles.Any, CultureInfo.InvariantCulture, out _) || DateTime.TryParse(f, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))) return false;
        return filled.Count == first.Count || filled.All(f => Regex.IsMatch(f, @"^[A-Za-z_][A-Za-z0-9_ \-]{0,127}$"));
    }

    private sealed class TypeTrack
    {
        public bool SawWord; public bool Bit = true, Int = true, BigInt = true, Dec = true, Date = true, DateTime = true, Guid = true; public int MaxLen; public int Precision, Scale; public long Empty, Values;
        private static readonly string[] DateFormats = { "yyyy-MM-dd", "yyyy/MM/dd", "dd-MM-yyyy", "MM/dd/yyyy" };
        private static readonly string[] DateTimeFormats = { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-ddTHH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK" };
        public void See(string v)
        {
            if (v.Length == 0) { Empty++; return; }
            Values++; MaxLen = Math.Max(MaxLen, v.Length);
            if (Bit && v is not ("0" or "1" or "true" or "false" or "True" or "False" or "TRUE" or "FALSE")) Bit = false;
            if (v.Length > 1 && char.IsLetter(v[0])) SawWord = true;
            if (Int && !int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) Int = false;
            if (BigInt && !long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) BigInt = false;
            if (Dec)
            {
                if (decimal.TryParse(v, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d))
                { var s = v.TrimStart('-', '+'); var dot = s.IndexOf('.'); var scale = dot < 0 ? 0 : s.Length - dot - 1; var whole = (dot < 0 ? s.Length : dot); Scale = Math.Max(Scale, scale); Precision = Math.Max(Precision, whole); }
                else Dec = false;
            }
            if (Date && !System.DateTime.TryParseExact(v, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) Date = false;
            if (DateTime && !System.DateTime.TryParseExact(v, DateTimeFormats.Concat(DateFormats).ToArray(), CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) DateTime = false;
            if (Guid && !System.Guid.TryParse(v, out _)) Guid = false;
        }
        /// <summary>0/1 columns become bit only when they say true/false or are named like a flag (IsActive, Enabled…); otherwise a 0/1 column is a number.</summary>
        public string Type(string name)
        {
            if (Values == 0) return "nvarchar(255)";
            if (Bit && (SawWord || Regex.IsMatch(name, @"^(is|has|can|allow)[A-Z_]|^(active|enabled|disabled|deleted|flag|visible|approved|locked)$|(flag|active|enabled)$", RegexOptions.IgnoreCase))) return "bit";
            if (Int) return "int";
            if (BigInt) return "bigint";
            if (Dec && Precision + Scale <= 38) { var p = Math.Min(38, Math.Max(Precision + Scale, 1) + 2); var s = Math.Min(Scale, p - 1); return $"decimal({p},{s})"; }
            if (Date) return "date";
            if (DateTime) return "datetime2(7)";
            if (Guid) return "uniqueidentifier";
            var len = MaxLen <= 50 ? 50 : MaxLen <= 255 ? 255 : MaxLen <= 1000 ? 1000 : MaxLen <= 4000 ? 4000 : -1;
            return len < 0 ? "nvarchar(max)" : $"nvarchar({len})";
        }
    }

    /// <summary>The same rule the analysis uses to leave a row out because of its content (only categories whose policy is "reject").</summary>
    public static bool RejectedByPolicy(IReadOnlyList<string> rec, CsvPolicy pol)
    {
        foreach (var v in rec)
        {
            if (pol.Formula == "reject" && v.Length > 0 && v[0] is '=' or '+' or '-' or '@' && !(v.Length > 1 && v[0] is '-' or '+' && (char.IsDigit(v[1]) || v[1] == '.'))) return true;
            if (pol.SqlLike == "reject" && v.Length >= 4 && SqlLike.Any(x => x.Rx.IsMatch(v))) return true;
            if (pol.Html == "reject" && Html.IsMatch(v)) return true;
        }
        return false;
    }

    public static CsvAnalysis Analyze(string path, string fileName, CsvPolicy pol, char? delimiter = null, bool? hasHeader = null, string? encodingOverride = null)
    {
        var a = new CsvAnalysis { FileName = fileName, Bytes = new FileInfo(path).Length };
        using (var fs = File.OpenRead(path)) a.Sha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        if (a.Bytes == 0) { a.Blocked.Add("the file is empty"); return a; }
        if (a.Bytes > pol.MaxBytes) { a.Blocked.Add($"the file is larger than {pol.MaxBytes / 1048576:N0} MB"); return a; }
        var head = new byte[65536]; int hn; using (var fs = File.OpenRead(path)) hn = fs.Read(head, 0, head.Length);
        var sig = BinarySignature(head.AsSpan(0, hn)); if (sig is not null) { a.Blocked.Add($"this is not a CSV text file: it is {sig}"); return a; }
        Encoding enc; if (encodingOverride == "latin-1") { enc = Encoding.Latin1; a.Encoding = "latin-1 (chosen)"; } else { enc = DetectEncoding(path, out var en); a.Encoding = en; }

        using (var sr = new StreamReader(path, enc, true)) { var lines = new List<string>(); for (var i = 0; i < 20 && sr.ReadLine() is { } l; i++) lines.Add(l); a.Delimiter = (delimiter ?? DetectDelimiter(lines)).ToString(); }
        var d = a.Delimiter[0];
        using var reader = new StreamReader(path, enc, true, 1 << 16);
        var csv = new CsvRecordReader(reader, d, pol.MaxFieldChars);
        var first = csv.Next(out var ferr);
        if (first is null) { a.Blocked.Add("the file has no records"); return a; }
        if (ferr is not null) { a.Blocked.Add($"the first record is malformed ({ferr})"); return a; }
        a.HasHeader = hasHeader ?? LooksLikeHeader(first);
        if (first.Count > pol.MaxColumns) { a.Blocked.Add($"{first.Count} columns; the limit is {pol.MaxColumns}"); return a; }
        var names = new List<string>();
        for (var i = 0; i < first.Count; i++)
        {
            var h = a.HasHeader ? first[i].Trim() : $"Column{i + 1}";
            if (a.HasHeader && h.Length == 0) a.Blocked.Add($"column {i + 1} has no header name");
            if (h.Length > pol.MaxHeaderChars) a.Blocked.Add($"the header of column {i + 1} is longer than {pol.MaxHeaderChars} characters");
            if (h.Any(c => c < ' ')) a.Blocked.Add($"the header of column {i + 1} contains a control character");
            var n = Sanitize(h, $"Column{i + 1}"); names.Add(n);
            a.Columns.Add(new CsvColumn { Header = h, Name = n });
        }
        foreach (var g in names.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)) a.Blocked.Add($"duplicate column name '{g.Key}' ({g.Count()} times)");
        if (a.Blocked.Count > 0) return a;

        var tracks = a.Columns.Select(_ => new TypeTrack()).ToList();
        void Find(string cat, long line, int col, string detail) { a.FindingCounts[cat] = a.FindingCounts.GetValueOrDefault(cat) + 1; if (a.Findings.Count < 500) a.Findings.Add(new CsvFinding(cat, line, col < a.Columns.Count ? a.Columns[col].Name : "", detail)); }
        void Row(List<string> rec, long line)
        {
            a.Records++;
            if (rec.Count != a.Columns.Count) { a.MalformedRows++; a.RejectedRows++; Find("malformed", line, 0, $"{rec.Count} field(s), expected {a.Columns.Count}"); return; }
            var reject = false;
            for (var i = 0; i < rec.Count; i++)
            {
                var v = rec[i];
                if (v.Any(c => c < ' ' && c is not '\t' and not '\r' and not '\n')) { Find("control-character", line, i, "invalid control character"); reject = true; }
                if (v.Length > 4000 && i < a.Columns.Count) Find("oversized", line, i, $"{v.Length:N0} characters");
                if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' && !(v.Length > 1 && v[0] is '-' or '+' && (char.IsDigit(v[1]) || v[1] == '.'))) { Find("formula", line, i, "starts with " + v[0] + " (a spreadsheet would run it as a formula)"); if (pol.Formula == "reject") reject = true; }
                foreach (var (name, rx) in SqlLike) if (v.Length >= 4 && rx.IsMatch(v)) { Find(name, line, i, "text that resembles SQL injection (stored as plain text, never executed)"); if (pol.SqlLike == "reject") reject = true; }
                if (Html.IsMatch(v)) { Find("html-script", line, i, "HTML or script markup"); if (pol.Html == "reject") reject = true; }
            }
            if (reject) { a.RejectedRows++; return; }
            for (var i = 0; i < rec.Count; i++) tracks[i].See(rec[i]);
            a.ValidRows++;
            if (a.Preview.Count < 20) a.Preview.Add(rec.Select(v => v.Length > 80 ? v[..80] + "…" : v).ToArray());
        }
        if (!a.HasHeader) Row(first, 1);
        while (csv.Next(out var err) is { } rec)
        {
            if (rec.Count == 1 && rec[0].Length == 0 && err is null) continue;     // blank line
            if (err is not null) { a.Records++; a.MalformedRows++; a.RejectedRows++; Find("malformed", csv.RecordStartLine, 0, err); continue; }
            Row(rec, csv.RecordStartLine);
            if (a.Records > pol.MaxRows) { a.Blocked.Add($"more than {pol.MaxRows:N0} rows"); return a; }
        }
        if (a.Records > 0 && (double)a.MalformedRows / a.Records > pol.MaxMalformedShare) a.Blocked.Add($"{a.MalformedRows:N0} of {a.Records:N0} records are malformed: check the delimiter ({(d == '\t' ? "tab" : d.ToString())}) and the quoting");
        if (a.ValidRows == 0 && a.Blocked.Count == 0) a.Blocked.Add("no valid rows");
        for (var i = 0; i < a.Columns.Count; i++) { a.Columns[i].SqlType = tracks[i].Type(a.Columns[i].Name); a.Columns[i].Nullable = tracks[i].Empty > 0 || tracks[i].Values == 0; a.Columns[i].MaxLength = tracks[i].MaxLen; a.Columns[i].Empty = tracks[i].Empty; a.Columns[i].Sample = a.Preview.FirstOrDefault(p => p[i].Length > 0)?[i]; }
        a.SuggestedTable = TableNameFrom(fileName);
        a.Ddl = CsvDdl.Create("dbo", a.SuggestedTable, a.Columns);
        return a;
    }
}

public static class CsvDdl
{
    private static readonly Regex TypeRule = new(@"^(bit|int|bigint|smallint|tinyint|date|datetime2\(\d\)|datetime|uniqueidentifier|nvarchar\((\d{1,4}|max)\)|varchar\((\d{1,4}|max)\)|decimal\(\d{1,2},\d{1,2}\)|float)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NameRule = new(@"^[A-Za-z_][A-Za-z0-9_]{0,119}$", RegexOptions.Compiled);
    public const string RowColumn = "_ImportRowNumber";

    public static string? ValidateName(string? n) => n is not null && NameRule.IsMatch(n) ? null : "Use letters, digits and underscores only, starting with a letter (120 characters at most).";
    public static string? ValidateType(string? t) => t is not null && TypeRule.IsMatch(t.Trim()) ? null : $"'{t}' is not an allowed column type.";

    /// <summary>CREATE TABLE text. Names and types are validated against closed rules before they are put into SQL; values never are (they travel as bulk-copy data).</summary>
    public static string Create(string schema, string table, IEnumerable<CsvColumn> cols)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CREATE TABLE {SchemaSnapshot.Q(schema, table)} (");
        sb.AppendLine($"    {SchemaSnapshot.Q(RowColumn)} bigint NOT NULL,");
        foreach (var c in cols) sb.AppendLine($"    {SchemaSnapshot.Q(c.Name)} {c.SqlType} {(c.Nullable ? "NULL" : "NOT NULL")},");
        sb.AppendLine($"    CONSTRAINT {SchemaSnapshot.Q("UX_" + table + "_ImportRow")} UNIQUE ({SchemaSnapshot.Q(RowColumn)})");
        sb.Append(");");
        return sb.ToString();
    }
}

public sealed class CsvImportRequest
{
    public PlanEndpoint? Destination { get; set; }
    public string Schema { get; set; } = "dbo";
    public string Table { get; set; } = "";
    /// <summary>create, append, versioned, upsert, replace</summary>
    public string Mode { get; set; } = "create";
    public List<CsvColumn>? Columns { get; set; }
    public string[] KeyColumns { get; set; } = Array.Empty<string>();
    /// <summary>For replace: the table name typed again.</summary>
    public string? ConfirmReplace { get; set; }
    public bool Approved { get; set; }
    public int BatchSize { get; set; } = 5000;
}

/// <summary>Writes a validated CSV into a table: a typed DataTable per batch, bulk-copied into a staging table and applied in one transaction. Values are data, never SQL.</summary>
public sealed class CsvImporter
{
    public sealed record Result(long Inserted, long Updated, long Failed, long DestinationCount, List<string> Errors, string Table);

    private static object Convert2(string v, string type)
    {
        var t = type.ToLowerInvariant();
        if (v.Length == 0) return DBNull.Value;
        if (t == "bit") return v is "1" or "true" or "True" or "TRUE";
        if (t is "int") return int.Parse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (t is "smallint") return short.Parse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (t is "tinyint") return byte.Parse(v, CultureInfo.InvariantCulture);
        if (t is "bigint") return long.Parse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (t.StartsWith("decimal")) return decimal.Parse(v, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        if (t == "float") return double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (t is "date" || t.StartsWith("datetime")) return DateTime.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.None);
        if (t == "uniqueidentifier") return Guid.Parse(v);
        var m = Regex.Match(t, @"\((\d+)\)"); if (m.Success && v.Length > int.Parse(m.Groups[1].Value)) throw new FormatException($"longer than {m.Groups[1].Value} characters");
        return v;
    }

    private static Type ClrOf(string type)
    {
        var t = type.ToLowerInvariant();
        return t switch { "bit" => typeof(bool), "int" => typeof(int), "smallint" => typeof(short), "tinyint" => typeof(byte), "bigint" => typeof(long), "float" => typeof(double), "uniqueidentifier" => typeof(Guid), _ when t.StartsWith("decimal") => typeof(decimal), _ when t is "date" || t.StartsWith("datetime") => typeof(DateTime), _ => typeof(string) };
    }

    public static async Task<Result> ImportAsync(string path, CsvAnalysis a, CsvImportRequest req, ResolvedEndpoint dest, CsvPolicy pol, Action<long, long>? progress, CancellationToken ct)
    {
        var cols = req.Columns ?? a.Columns; var errors = new List<string>(); long inserted = 0, updated = 0, failed = 0;
        var target = SchemaSnapshot.Q(req.Schema, req.Table);
        await using var c = await EndpointResolver.OpenAsync(dest, ct);
        bool exists; await using (var e = new SqlCommand("SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL THEN 0 ELSE 1 END", c)) { e.Parameters.AddWithValue("@t", target); exists = (int)(await e.ExecuteScalarAsync(ct))! == 1; }
        var hasRowCol = false;
        if (req.Mode is "create" or "versioned")
        {
            if (exists) throw new InvalidOperationException($"{req.Schema}.{req.Table} already exists. Choose append, upsert, a versioned table or replace.");
            await using var cr = new SqlCommand(CsvDdl.Create(req.Schema, req.Table, cols), c); await cr.ExecuteNonQueryAsync(ct); hasRowCol = true;
        }
        else if (req.Mode == "replace")
        {
            if (!exists) throw new InvalidOperationException("The table does not exist: use create.");
            if (!string.Equals(req.ConfirmReplace?.Trim(), req.Table, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"Replacing deletes every row of {req.Table}. Type the table name to confirm.");
            await using var tx0 = (SqlTransaction)await c.BeginTransactionAsync(ct);
            await using (var dr = new SqlCommand($"DROP TABLE {target};", c, tx0)) await dr.ExecuteNonQueryAsync(ct);
            await using (var cr = new SqlCommand(CsvDdl.Create(req.Schema, req.Table, cols), c, tx0)) await cr.ExecuteNonQueryAsync(ct);
            await tx0.CommitAsync(ct); hasRowCol = true;
        }
        else
        {
            if (!exists) throw new InvalidOperationException("The table does not exist: use create.");
            await using var hc = new SqlCommand("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(@t) AND name = @n", c); hc.Parameters.AddWithValue("@t", target); hc.Parameters.AddWithValue("@n", CsvDdl.RowColumn);
            hasRowCol = (int)(await hc.ExecuteScalarAsync(ct))! == 1;
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var lc = new SqlCommand("SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@t)", c)) { lc.Parameters.AddWithValue("@t", target); await using var r = await lc.ExecuteReaderAsync(ct); while (await r.ReadAsync(ct)) existing.Add(r.GetString(0)); }
            var unknown = cols.Where(x => !existing.Contains(x.Name)).Select(x => x.Name).ToList();
            if (unknown.Count > 0) throw new InvalidOperationException($"The table has no column {string.Join(", ", unknown)}. Rename the CSV columns or create a new table.");
            if (req.Mode == "upsert" && (req.KeyColumns.Length == 0 || req.KeyColumns.Any(k => !cols.Any(x => x.Name.Equals(k, StringComparison.OrdinalIgnoreCase))))) throw new InvalidOperationException("Choose the key column(s) that identify a row for the upsert.");
        }

        var stageCols = (hasRowCol ? new[] { (Name: CsvDdl.RowColumn, Type: "bigint") } : Array.Empty<(string, string)>()).Concat(cols.Select(x => (x.Name, Type: x.SqlType))).ToList();
        var stageDdl = $"CREATE TABLE #csv ({string.Join(", ", stageCols.Select(x => $"{SchemaSnapshot.Q(x.Item1)} {x.Item2}{(x.Item2.StartsWith("nvarchar", StringComparison.OrdinalIgnoreCase) || x.Item2.StartsWith("varchar", StringComparison.OrdinalIgnoreCase) ? " COLLATE DATABASE_DEFAULT" : "")} NULL"))});";
        var list = string.Join(", ", stageCols.Select(x => SchemaSnapshot.Q(x.Item1)));
        string apply = req.Mode switch
        {
            "upsert" => $"UPDATE d SET {string.Join(", ", cols.Where(x => !req.KeyColumns.Contains(x.Name, StringComparer.OrdinalIgnoreCase)).Select(x => $"d.{SchemaSnapshot.Q(x.Name)} = s.{SchemaSnapshot.Q(x.Name)}").DefaultIfEmpty("d." + SchemaSnapshot.Q(cols[0].Name) + " = d." + SchemaSnapshot.Q(cols[0].Name)))} FROM {target} d JOIN #csv s ON {string.Join(" AND ", req.KeyColumns.Select(k => $"d.{SchemaSnapshot.Q(k)} = s.{SchemaSnapshot.Q(k)}"))}; SET @upd = @@ROWCOUNT; " +
                        $"INSERT INTO {target} ({list}) SELECT {list} FROM #csv s WHERE NOT EXISTS (SELECT 1 FROM {target} d WHERE {string.Join(" AND ", req.KeyColumns.Select(k => $"d.{SchemaSnapshot.Q(k)} = s.{SchemaSnapshot.Q(k)}"))}); SET @ins = @@ROWCOUNT;",
            _ when hasRowCol => $"SET @upd = 0; INSERT INTO {target} ({list}) SELECT {list} FROM #csv s WHERE NOT EXISTS (SELECT 1 FROM {target} d WHERE d.{SchemaSnapshot.Q(CsvDdl.RowColumn)} = s.{SchemaSnapshot.Q(CsvDdl.RowColumn)}); SET @ins = @@ROWCOUNT;",
            _ => $"SET @upd = 0; INSERT INTO {target} ({list}) SELECT {list} FROM #csv s; SET @ins = @@ROWCOUNT;"
        };

        var table = new DataTable(); foreach (var (n, t) in stageCols) table.Columns.Add(n, ClrOf(t));
        var retry = new RetryPolicy(5);
        async Task Flush()
        {
            if (table.Rows.Count == 0) return;
            var counts = await retry.RunAsync(async _ =>
            {
                await using var cn = await EndpointResolver.OpenAsync(dest, ct);
                await using (var st = new SqlCommand(stageDdl, cn)) await st.ExecuteNonQueryAsync(ct);
                using (var bulk = new SqlBulkCopy(cn) { DestinationTableName = "#csv", BulkCopyTimeout = 600 }) { foreach (DataColumn dc in table.Columns) bulk.ColumnMappings.Add(dc.ColumnName, dc.ColumnName); await bulk.WriteToServerAsync(table, ct); }
                await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
                await using var ap = new SqlCommand("SET NOCOUNT ON; " + apply, cn, tx) { CommandTimeout = 600 };
                var ins = new SqlParameter("@ins", SqlDbType.BigInt) { Direction = ParameterDirection.Output }; var upd = new SqlParameter("@upd", SqlDbType.BigInt) { Direction = ParameterDirection.Output };
                ap.Parameters.Add(ins); ap.Parameters.Add(upd); await ap.ExecuteNonQueryAsync(ct); await tx.CommitAsync(ct);
                return (Convert.ToInt64(ins.Value), Convert.ToInt64(upd.Value));
            }, null, ct);
            inserted += counts.Item1; updated += counts.Item2; table.Clear(); progress?.Invoke(inserted + updated, failed);
        }

        using var reader = new StreamReader(path, a.Encoding.StartsWith("latin") ? Encoding.Latin1 : a.Encoding.StartsWith("utf-16 LE") ? Encoding.Unicode : a.Encoding.StartsWith("utf-16 BE") ? Encoding.BigEndianUnicode : new UTF8Encoding(false), true, 1 << 16);
        var csv = new CsvRecordReader(reader, a.Delimiter[0], pol.MaxFieldChars);
        if (a.HasHeader) csv.Next(out _);
        var bad = new Regex(@"[\x00-\x08\x0B\x0C\x0E-\x1F]", RegexOptions.Compiled);
        while (csv.Next(out var err) is { } rec)
        {
            ct.ThrowIfCancellationRequested();
            var line = csv.RecordStartLine;
            if (rec.Count == 1 && rec[0].Length == 0 && err is null) continue;
            if (err is not null || rec.Count != a.Columns.Count || rec.Any(v => bad.IsMatch(v))) { failed++; if (errors.Count < 100) errors.Add($"line {line}: {(err ?? (rec.Count != a.Columns.Count ? "wrong number of fields" : "control character"))}"); continue; }
            if (CsvAnalyzer.RejectedByPolicy(rec, pol)) { failed++; if (errors.Count < 100) errors.Add($"line {line}: rejected by the content policy"); continue; }
            var row = table.NewRow(); var ok = true; var ci = 0;
            if (hasRowCol) row[ci++] = line;
            for (var i = 0; i < cols.Count; i++)
            {
                try { row[ci++] = Convert2(rec[i], cols[i].SqlType); }
                catch (Exception ex) when (ex is FormatException or OverflowException) { ok = false; failed++; if (errors.Count < 100) errors.Add($"line {line}, {cols[i].Name}: not a valid {cols[i].SqlType} ({ex.Message})"); break; }
            }
            if (!ok) continue;
            table.Rows.Add(row);
            if (table.Rows.Count >= Math.Clamp(req.BatchSize, 100, 100_000)) await Flush();
        }
        await Flush();
        long count; await using (var cc = new SqlCommand($"SELECT COUNT_BIG(*) FROM {target}", c)) count = Convert.ToInt64(await cc.ExecuteScalarAsync(ct));
        return new Result(inserted, updated, failed, count, errors, $"{req.Schema}.{req.Table}");
    }
}

/// <summary>Uploaded files, analysis and the import job. Files live in a private temp folder and are deleted after the import or after a day.</summary>
public sealed class CsvImportService
{
    private readonly AppDbContext _db; private readonly IBackgroundJobClient _jobs; private readonly MonitorAuditor _audit; private readonly Microsoft.Extensions.Options.IOptions<MigrationOptions> _opt;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static CsvPolicy Policy { get; } = new();
    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public CsvImportService(AppDbContext db, IBackgroundJobClient jobs, MonitorAuditor audit, Microsoft.Extensions.Options.IOptions<MigrationOptions> opt, ReportScheduler.Services.Guardrails.WriteGate? gate = null) { _db = db; _jobs = jobs; _audit = audit; _opt = opt; _gate = gate; }

    public string Folder { get { var root = string.IsNullOrWhiteSpace(_opt.Value.ScriptPath) ? Path.Combine(Path.GetTempPath(), "vishai-migration") : _opt.Value.ScriptPath; var f = Path.Combine(root, "csv-uploads"); Directory.CreateDirectory(f); return f; } }

    public void CleanOld()
    {
        try { foreach (var f in Directory.GetFiles(Folder, "*.csv.upload")) if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)) File.Delete(f); } catch (IOException) { }
    }

    public async Task<(EtlCsvImport Row, CsvAnalysis A)> UploadAsync(Stream body, string fileName, long? declaredLength, string? user, CancellationToken ct)
    {
        CleanOld();
        fileName = Path.GetFileName(fileName ?? "upload.csv"); if (fileName.Length > 200) fileName = fileName[..200];
        if (declaredLength is > 0 && declaredLength > Policy.MaxBytes) throw new InvalidDataException($"The file is larger than {Policy.MaxBytes / 1048576:N0} MB.");
        var path = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".csv.upload");
        await using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, true))
        {
            var buf = new byte[1 << 16]; long total = 0; int n;
            while ((n = await body.ReadAsync(buf, ct)) > 0) { total += n; if (total > Policy.MaxBytes) { fs.Close(); File.Delete(path); throw new InvalidDataException($"The file is larger than {Policy.MaxBytes / 1048576:N0} MB."); } await fs.WriteAsync(buf.AsMemory(0, n), ct); }
        }
        var a = await Task.Run(() => CsvAnalyzer.Analyze(path, fileName, Policy), ct);
        var row = new EtlCsvImport { FileName = fileName, FileBytes = a.Bytes, FileSha256 = a.Sha256, Destination = "", TableName = a.SuggestedTable, State = a.Ok ? "validated" : "blocked", TotalRows = a.Records, ValidRows = a.ValidRows, RejectedRows = a.RejectedRows, SecurityResult = a.Summary.Length > 400 ? a.Summary[..400] : a.Summary, ResultJson = JsonSerializer.Serialize(a, Json), TempPath = a.Ok ? path : null, ImportedBy = user };
        if (!a.Ok) File.Delete(path);
        _db.EtlCsvImports.Add(row); await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "EtlCsvUpload", null, a.Ok, (int)Math.Min(int.MaxValue, a.Records), $"CSV '{fileName}' ({a.Bytes:N0} bytes, sha256 {a.Sha256[..16]}…): {a.Summary}");
        return (row, a);
    }

    public async Task<CsvAnalysis?> ReanalyzeAsync(int id, char? delimiter, bool? header, string? encoding, CancellationToken ct)
    {
        var row = await _db.EtlCsvImports.FirstOrDefaultAsync(r => r.Id == id, ct); if (row?.TempPath is null || !File.Exists(row.TempPath)) return null;
        var a = await Task.Run(() => CsvAnalyzer.Analyze(row.TempPath, row.FileName, Policy, delimiter, header, encoding), ct);
        row.ResultJson = JsonSerializer.Serialize(a, Json); row.TotalRows = a.Records; row.ValidRows = a.ValidRows; row.RejectedRows = a.RejectedRows; row.State = a.Ok ? "validated" : "blocked"; row.SecurityResult = a.Summary.Length > 400 ? a.Summary[..400] : a.Summary;
        await _db.SaveChangesAsync(ct); return a;
    }

    public async Task<string?> StartAsync(int id, CsvImportRequest req, string? user, CancellationToken ct)
    {
        var row = await _db.EtlCsvImports.FirstOrDefaultAsync(r => r.Id == id, ct); if (row is null) return "Not found.";
        if (row.State is not ("validated" or "failed")) return row.State == "blocked" ? "This file did not pass validation." : "This file was already imported.";
        if (row.TempPath is null || !File.Exists(row.TempPath)) return "The uploaded file is no longer available. Upload it again.";
        if (!req.Approved) return "Approve the import first.";
        if (CsvDdl.ValidateName(req.Table) is { } tn) return "Table name: " + tn;
        if (CsvDdl.ValidateName(req.Schema) is { } sn) return "Schema: " + sn;
        if (req.Mode is not ("create" or "append" or "versioned" or "upsert" or "replace")) return "Choose what to do with the table.";
        foreach (var c in req.Columns ?? new()) { if (CsvDdl.ValidateName(c.Name) is { } e) return $"Column {c.Name}: {e}"; if (CsvDdl.ValidateType(c.SqlType) is { } te) return te; }
        if (req.Mode == "replace" && !string.Equals(req.ConfirmReplace?.Trim(), req.Table, StringComparison.OrdinalIgnoreCase)) return $"Replacing deletes every row of {req.Table}. Type the table name to confirm.";
        if (_gate is not null)
        {
            var d = await _gate.CheckAsync(new("CsvImport", req.Destination?.Ref ?? "", req.Destination?.Database, null, null, user, Confirmed: true, Summary: $"#{id} {req.Mode} into {req.Schema}.{req.Table}"), ct);
            if (!d.Allowed) return d.Message;
        }
        row.State = "queued"; row.Destination = $"{req.Destination?.Ref}/{req.Destination?.Database}"; row.TableName = $"{req.Schema}.{req.Table}";
        await _db.SaveChangesAsync(ct);
        _jobs.Enqueue<CsvImportJob>(j => j.RunAsync(id, JsonSerializer.Serialize(req, Json), CancellationToken.None));
        await _audit.WriteAsync(user, null, req.Destination?.Database, "EtlCsvImport", null, true, 0, $"CSV import #{id} '{row.FileName}' into {req.Schema}.{req.Table} ({req.Mode}) approved and queued");
        return null;
    }
}

public sealed class CsvImportJob
{
    private readonly AppDbContext _db; private readonly EndpointResolver _resolver; private readonly MonitorAuditor _audit; private readonly ReportScheduler.Services.Operations.OperationTracker _tracker;
    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public CsvImportJob(AppDbContext db, EndpointResolver resolver, MonitorAuditor audit, ReportScheduler.Services.Operations.OperationTracker tracker, ReportScheduler.Services.Guardrails.WriteGate? gate = null) { _db = db; _resolver = resolver; _audit = audit; _tracker = tracker; _gate = gate; }

    [AutomaticRetry(Attempts = 0)]
    [JobDisplayName("CSV import {0}")]
    public async Task RunAsync(int id, string requestJson, CancellationToken ct)
    {
        var row = await _db.EtlCsvImports.FirstOrDefaultAsync(r => r.Id == id, CancellationToken.None); if (row is null) return;
        var req = JsonSerializer.Deserialize<CsvImportRequest>(requestJson, CsvImportService.Json)!;
        var a = JsonSerializer.Deserialize<CsvAnalysis>(row.ResultJson ?? "{}", CsvImportService.Json)!;
        var sw = Stopwatch.StartNew();
        row.State = "running"; await _db.SaveChangesAsync(CancellationToken.None);
        using var op = _tracker.Begin("csv:" + id, "csv-import", $"CSV import: {row.FileName}", row.ImportedBy, "import");
        try
        {
            var dest = await _resolver.ResolveAsync(req.Destination, ct) ?? throw new InvalidOperationException("The destination is not available.");
            if (_gate is not null) await _gate.EnsureAsync(new("CsvImport", req.Destination?.Ref ?? "", req.Destination?.Database, null, null, row.ImportedBy, Confirmed: true, Summary: $"#{id} {req.Mode}"), CancellationToken.None);
            var r = await CsvImporter.ImportAsync(row.TempPath!, a, req, dest, CsvImportService.Policy, (done, bad) => op.Report(message: $"{done:N0} rows written, {bad:N0} failed"), ct);
            row.InsertedRows = r.Inserted + r.Updated; row.FailedRows = r.Failed; row.DestinationCount = r.DestinationCount; row.State = "imported"; row.TableName = r.Table;
            var result = JsonSerializer.Deserialize<Dictionary<string, object?>>(row.ResultJson ?? "{}", CsvImportService.Json) ?? new();
            result["import"] = new { r.Inserted, r.Updated, r.Failed, r.DestinationCount, errors = r.Errors, mode = req.Mode };
            row.ResultJson = JsonSerializer.Serialize(result, CsvImportService.Json);
            await _audit.WriteAsync(row.ImportedBy, null, req.Destination?.Database, "EtlCsvImport", null, true, (int)Math.Min(int.MaxValue, r.Inserted + r.Updated), $"CSV import #{id} into {r.Table}: {r.Inserted:N0} inserted, {r.Updated:N0} updated, {r.Failed:N0} failed; table now has {r.DestinationCount:N0} rows");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            row.State = "failed"; var result = JsonSerializer.Deserialize<Dictionary<string, object?>>(row.ResultJson ?? "{}", CsvImportService.Json) ?? new(); result["error"] = ex.Message; row.ResultJson = JsonSerializer.Serialize(result, CsvImportService.Json); op.Fail(ex.Message);
            await _audit.WriteAsync(row.ImportedBy, null, req.Destination?.Database, "EtlCsvImport", null, false, 0, $"CSV import #{id} failed: {ex.Message}");
        }
        finally
        {
            row.DurationMs = (int)sw.ElapsedMilliseconds;
            if (row.State == "imported" && row.TempPath is not null) { try { File.Delete(row.TempPath); } catch (IOException) { } row.TempPath = null; }
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }
}
