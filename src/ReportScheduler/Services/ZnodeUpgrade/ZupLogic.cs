using System.Text;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.ZnodeUpgrade;

// Pure rules of the upgrade flow (no database access): what a file contains, which files apply to a version, whether a selection,
// a retry or an "ignore" is safe, and the wording of the result. All of it is unit-tested.

/// <summary>What one batch does, found from its code (comments and string literals are not code).</summary>
public sealed record BatchFacts(int Index, int StartLine, bool Empty, int Repeat, List<string> Creates, List<string> TempCreated, List<string> TempUsed, bool WritesVersion, List<string> UseTargets, string Preview);

/// <summary>What a file contains: the version it starts from / records (when its own checks say so) and its batches.</summary>
public sealed class ScriptFacts
{
    public string? From { get; set; }
    public string? To { get; set; }
    /// <summary>Every VersionName literal the file compares with (more than one "from" candidate means the path cannot be decided automatically).</summary>
    public List<string> Compared { get; set; } = new();
    public List<BatchFacts> Batches { get; set; } = new();
    public List<string> Objects => Batches.SelectMany(b => b.Creates).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    public BatchFacts? Batch(int index) => Batches.FirstOrDefault(b => b.Index == index);
}

public static class ZupFacts
{
    private const string Name = @"(?:\[[^\]]+\]|""[^""]+""|[A-Za-z_#@][\w@#$]*)";
    private static readonly Regex ObjectDdl = new(@"\b(?:CREATE\s+OR\s+ALTER|CREATE|ALTER|DROP)\s+(?:UNIQUE\s+)?(?:(?:NON)?CLUSTERED\s+)?(?:COLUMNSTORE\s+)?(TABLE|VIEW|PROCEDURE|PROC|FUNCTION|TRIGGER|INDEX|TYPE|SYNONYM|SEQUENCE|SCHEMA)\s+(?:IF\s+EXISTS\s+)?(" + Name + @"(?:\s*\.\s*" + Name + @")*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TempCreate = new(@"\b(?:CREATE\s+TABLE|INTO)\s+(##?[\w@#$]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TempRef = new(@"(?<![\w@#$])(##?[A-Za-z_][\w@#$]*)", RegexOptions.Compiled);
    private static readonly Regex VersionWrite = new(@"\b(?:INSERT\s+(?:INTO\s+)?|UPDATE\s+)(?:\[?\w+\]?\s*\.\s*)?\[?ZnodeMultifront\]?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Use = new(@"(?:^|;|\n)\s*USE\s+(" + Name + ")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex InsertValues = new(@"INSERT\s+(?:INTO\s+)?(?:\[?\w+\]?\s*\.\s*)?\[?ZnodeMultifront\]?\s*\(([^)]*)\)\s*VALUES\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UpdateSet = new(@"UPDATE\s+(?:\[?\w+\]?\s*\.\s*)?\[?ZnodeMultifront\]?\s+SET\s+\[?VersionName\]?\s*=\s*N?'((?:[^']|'')*)'", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CompareCol = new(@"\[?VersionName\]?\s*(?:=|LIKE)\s*N?'((?:[^']|'')*)'|N?'((?:[^']|'')*)'\s*=\s*\[?VersionName\]?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VarFromColumn = new(@"(@[\w@#$]+)\s*=\s*\[?VersionName\]?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ScriptFacts Of(ScriptAnalysis a)
    {
        var f = new ScriptFacts();
        var compared = new List<string>(); var written = new List<string>();
        foreach (var b in a.Batches)
        {
            var code = Code(b.Text, keepStrings: false);
            var withStrings = Code(b.Text, keepStrings: true);
            var creates = ObjectDdl.Matches(code).Select(m => Normal(m.Groups[2].Value)).Where(n => !n.StartsWith('#')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var tempCreated = TempCreate.Matches(code).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().ToList();
            var tempUsed = TempRef.Matches(code).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().ToList();
            var uses = Use.Matches(code).Select(m => Unquote(m.Groups[1].Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            f.Batches.Add(new BatchFacts(b.Index, b.StartLine, b.Empty, b.Repeat, creates, tempCreated, tempUsed, VersionWrite.IsMatch(code), uses, Preview(b.Text)));

            foreach (Match m in CompareCol.Matches(withStrings)) compared.Add(Lit(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
            foreach (var v in VarFromColumn.Matches(withStrings).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase))
                foreach (Match m in new Regex(Regex.Escape(v) + @"\s*(?:=|<>|!=)\s*N?'((?:[^']|'')*)'", RegexOptions.IgnoreCase).Matches(withStrings)) compared.Add(Lit(m.Groups[1].Value));
            foreach (Match m in UpdateSet.Matches(withStrings)) written.Add(Lit(m.Groups[1].Value));
            foreach (Match m in InsertValues.Matches(withStrings))
            {
                var cols = m.Groups[1].Value.Split(',').Select(c => Unquote(c.Trim())).ToList();
                var at = cols.FindIndex(c => c.Equals("VersionName", StringComparison.OrdinalIgnoreCase));
                if (at < 0) continue;
                var values = TopLevelValues(withStrings, m.Index + m.Length);
                if (at < values.Count && Regex.Match(values[at].Trim(), @"^N?'((?:[^']|'')*)'$") is { Success: true } lit) written.Add(Lit(lit.Groups[1].Value));
            }
        }
        // an empty literal (VersionName = '' as a guard for a missing record) is not a version
        compared.RemoveAll(string.IsNullOrWhiteSpace); written.RemoveAll(string.IsNullOrWhiteSpace);
        var to = written.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        f.To = to.Count == 1 ? to[0] : null;
        f.Compared = compared.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // the "not applied yet" guard compares with the version the file records; whatever else it compares with is where it starts
        var from = f.Compared.Where(c => !to.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        f.From = from.Count == 1 ? from[0] : null;
        return f;
    }

    /// <summary>The text with comments removed and, unless <paramref name="keepStrings"/>, string literals emptied. Brackets and quotes stay.</summary>
    public static string Code(string text, bool keepStrings)
    {
        var sb = new StringBuilder(text.Length); var i = 0; var n = text.Length;
        while (i < n)
        {
            var ch = text[i]; var next = i + 1 < n ? text[i + 1] : '\0';
            if (ch == '-' && next == '-') { while (i < n && text[i] != '\n') i++; continue; }
            if (ch == '/' && next == '*')
            {
                var depth = 1; var lines = 0; i += 2;
                while (i < n && depth > 0) { if (text[i] == '/' && i + 1 < n && text[i + 1] == '*') { depth++; i += 2; } else if (text[i] == '*' && i + 1 < n && text[i + 1] == '/') { depth--; i += 2; } else { if (text[i] == '\n') lines++; i++; } }
                sb.Append(' ').Append('\n', lines); continue;   // keep the line count, so a finding names the right line
            }
            if (ch == '\'')
            {
                var start = i; i++;
                while (i < n) { if (text[i] == '\'' && i + 1 < n && text[i + 1] == '\'') i += 2; else if (text[i] == '\'') { i++; break; } else i++; }
                sb.Append(keepStrings ? text[start..i] : "''"); continue;
            }
            if (ch == '[') { var start = i; while (i < n && !(text[i] == ']' && (i + 1 >= n || text[i + 1] != ']'))) i += text[i] == ']' ? 2 : 1; i = Math.Min(n, i + 1); sb.Append(text[start..i]); continue; }
            sb.Append(ch); i++;
        }
        return sb.ToString();
    }

    private static List<string> TopLevelValues(string s, int start)
    {
        var list = new List<string>(); var cur = new StringBuilder(); var depth = 0; var inStr = false;
        for (var i = start; i < s.Length; i++)
        {
            var c = s[i];
            if (inStr) { cur.Append(c); if (c == '\'') { if (i + 1 < s.Length && s[i + 1] == '\'') { cur.Append('\''); i++; } else inStr = false; } continue; }
            if (c == '\'') { inStr = true; cur.Append(c); continue; }
            if (c == '(') depth++;
            if (c == ')') { if (depth == 0) { list.Add(cur.ToString()); return list; } depth--; }
            if (c == ',' && depth == 0) { list.Add(cur.ToString()); cur.Clear(); continue; }
            cur.Append(c);
        }
        return list;
    }

    private static string Lit(string s) => s.Replace("''", "'").Trim();
    private static string Unquote(string s) => s.Trim().TrimStart('[', '"').TrimEnd(']', '"').Replace("]]", "]");
    /// <summary>schema.object without brackets; a name without a schema is shown as it is written.</summary>
    public static string Normal(string name) => string.Join(".", Regex.Split(name, @"\s*\.\s*").Select(Unquote));
    private static string ShortName(string name) => name.Split('.').Last();
    private static string Preview(string text) { var t = Regex.Replace(Code(text, true), @"\s+", " ").Trim(); return t.Length > 160 ? t[..160] + "…" : t; }

    /// <summary>Later batches (not excluded) whose code names an object this batch creates/alters/drops.</summary>
    public static List<(int Batch, string Object)> Dependents(ScriptFacts f, ScriptAnalysis a, int batch, ISet<int> excluded)
    {
        var src = f.Batch(batch); var list = new List<(int, string)>();
        if (src is null) return list;
        foreach (var b in a.Batches.Where(x => x.Index > batch && !x.Empty && !excluded.Contains(x.Index)))
        {
            var code = Code(b.Text, false);
            foreach (var o in src.Creates)
                if (Regex.IsMatch(code, @"(?<![\w@#$])\[?" + Regex.Escape(ShortName(o)) + @"\]?(?![\w@#$])", RegexOptions.IgnoreCase)) list.Add((b.Index, o));
            foreach (var t in src.TempCreated)
                if (f.Batch(b.Index)?.TempUsed.Contains(t) == true) list.Add((b.Index, t));
        }
        return list.Distinct().ToList();
    }
}

// ------------------------------------------------------------------ which files apply

public sealed record LibItem(int Id, string FileName, int Seq, bool Enabled, string? From, string? To, string Validation);
public sealed record ProposalRow(int Id, int Order, bool Selectable, bool Checked, string Status);
public sealed record Proposal(bool Determined, string Message, int? StartId, List<ProposalRow> Rows);

public static class ZupApplicability
{
    /// <summary>
    /// Proposes the files for the current version, in library order. The start is the first enabled file whose own check starts from the current
    /// VersionName, else the file after the last one that records it. When neither exists the path is not decided: nothing is ticked and the user chooses.
    /// </summary>
    public static Proposal Propose(string? current, IReadOnlyList<LibItem> library)
    {
        var lib = library.OrderBy(l => l.Seq).ThenBy(l => l.Id).ToList();
        var en = lib.Where(l => l.Enabled).ToList();
        var start = en.FindIndex(l => ZupVersion.Same(l.From, current));
        string msg; var byNumbers = false;
        if (start < 0)
        {
            var last = en.FindLastIndex(l => ZupVersion.Same(l.To, current));
            if (last >= 0) start = last + 1;
        }
        // no exact match: the first file that records a newer version than the database (by version numbers) is where the upgrade starts
        if (start < 0 && ZupVersion.Numbers(current).Length > 0 && en.Any(l => l.To is not null))
        {
            var newer = en.FindIndex(l => ZupVersion.CompareNumbers(l.To, current) > 0);
            start = newer >= 0 ? newer : en.Count;
            // files without a recorded version that come right before it belong to the same step
            while (start > 0 && start < en.Count && en[start - 1].To is null) start--;
            byNumbers = true;
        }
        var rows = new List<ProposalRow>();
        if (start < 0)
        {
            msg = en.Count == 0 ? "The script library has no enabled files yet. Upload them under Manage upgrade scripts."
                : $"No library file says it starts from version {ZupVersion.Show(current)}. Tick the files to run, in order, after checking their version checks.";
            for (var i = 0; i < lib.Count; i++)
            {
                var l = lib[i];
                rows.Add(!l.Enabled ? new(l.Id, i + 1, false, false, "Disabled")
                    : l.Validation == "Blocked" ? new(l.Id, i + 1, false, false, "Blocked: open the file to see why")
                    : new(l.Id, i + 1, true, false, "Choose"));
            }
            return new Proposal(false, msg, null, rows);
        }
        var startId = start < en.Count ? en[start].Id : (int?)null;
        var startAt = startId is null ? lib.Count : lib.FindIndex(l => l.Id == startId);
        msg = startId is null ? $"The database is already at {ZupVersion.Show(current)}, the last version recorded by the library. Nothing to run."
            : $"Version {ZupVersion.Show(current)}: the upgrade starts at {en[start].FileName}{(byNumbers ? " (the first script that records a newer version)" : "")}.";
        for (var i = 0; i < lib.Count; i++)
        {
            var l = lib[i];
            if (!l.Enabled) rows.Add(new(l.Id, i + 1, false, false, "Disabled"));
            else if (i < startAt) rows.Add(new(l.Id, i + 1, false, false, $"Not needed: before version {ZupVersion.Show(current)}"));
            else if (l.Validation == "Blocked") rows.Add(new(l.Id, i + 1, false, false, "Blocked: open the file to see why"));
            else rows.Add(new(l.Id, i + 1, true, true, "Pending"));
        }
        return new Proposal(true, msg, startId, rows);
    }

    public sealed record Selection(IReadOnlyList<int> Selected, IReadOnlyDictionary<int, string> Skipped, IReadOnlyDictionary<int, Exclusion> Exclusions);
    public sealed record Exclusion(int[] Batches, string? Reason);

    /// <summary>Checks a reviewed selection: no gaps, no file before the current version, skipped files do not produce a version a later file needs.</summary>
    public static (List<string> Errors, List<string> Warnings) Validate(Proposal p, IReadOnlyList<LibItem> library, string? current, Selection s,
        Func<int, (ScriptFacts Facts, ScriptAnalysis Analysis)?> facts)
    {
        var errors = new List<string>(); var warnings = new List<string>();
        var lib = library.OrderBy(l => l.Seq).ThenBy(l => l.Id).ToList();
        var byId = lib.ToDictionary(l => l.Id);
        var rows = p.Rows.ToDictionary(r => r.Id);
        string Label(LibItem l) => $"Step {rows[l.Id].Order} ({l.FileName})";
        var selected = s.Selected.Distinct().ToHashSet();
        if (selected.Count == 0) { errors.Add("Select at least one script."); return (errors, warnings); }

        foreach (var id in selected.Concat(s.Skipped.Keys))
        {
            if (!byId.TryGetValue(id, out var l)) { errors.Add($"Script #{id} is not in the library any more. Check the version again."); continue; }
            if (!rows[id].Selectable) errors.Add($"{Label(l)} cannot be run here: {rows[id].Status}.");
        }
        foreach (var (id, reason) in s.Skipped)
        {
            if (selected.Contains(id)) errors.Add($"Script #{id} is both selected and skipped.");
            if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) errors.Add($"Give a short reason for skipping {(byId.TryGetValue(id, out var l) ? Label(l) : "#" + id)}.");
        }
        if (errors.Count > 0) return (errors, warnings);

        // no gaps: every selectable file between the start (or the first chosen file) and the last chosen file is selected or deliberately skipped
        var chosen = lib.Where(l => selected.Contains(l.Id) || s.Skipped.ContainsKey(l.Id)).ToList();
        var from = p.Determined && p.StartId is int sid ? lib.FindIndex(l => l.Id == sid) : lib.IndexOf(chosen[0]);
        var to = lib.IndexOf(chosen[^1]);
        for (var i = Math.Max(0, from); i <= to; i++)
        {
            var l = lib[i];
            if (!rows[l.Id].Selectable || selected.Contains(l.Id) || s.Skipped.ContainsKey(l.Id)) continue;
            errors.Add(i < lib.IndexOf(chosen[0])
                ? $"{Label(l)} comes first for version {ZupVersion.Show(current)}. Select it, or skip it with a reason."
                : $"{Label(l)} sits between selected scripts. Select it, or skip it with a reason.");
        }

        var firstRun = lib.FirstOrDefault(l => selected.Contains(l.Id));
        if (!p.Determined && firstRun?.From is { } need && !ZupVersion.Same(need, current))
            errors.Add($"{Label(firstRun)} starts from version {need}, but the database is at {ZupVersion.Show(current)}.");

        // a skipped file that records version T must not be followed by a selected file that starts from T (its own guard would not run it)
        foreach (var sk in lib.Where(l => s.Skipped.ContainsKey(l.Id) && l.To is not null))
            foreach (var later in lib.Where(l => selected.Contains(l.Id) && lib.IndexOf(l) > lib.IndexOf(sk) && ZupVersion.Same(l.From, sk.To)))
                errors.Add($"{Label(later)} starts from version {later.From}, which {Label(sk)} records. Do not skip {sk.FileName}, or skip both.");

        foreach (var (id, ex) in s.Exclusions)
        {
            if (!selected.Contains(id) || !byId.TryGetValue(id, out var l)) { errors.Add($"Exclusions were given for script #{id}, which is not selected."); continue; }
            if (ex.Batches.Length == 0) continue;
            if (string.IsNullOrWhiteSpace(ex.Reason) || ex.Reason.Trim().Length < 3) { errors.Add($"Give a short reason for the batches excluded from {Label(l)}."); continue; }
            if (facts(id) is not { } fa) continue;
            var exec = fa.Analysis.Batches.Where(b => !b.Empty).Select(b => b.Index).ToHashSet();
            var bad = ex.Batches.Where(b => !exec.Contains(b)).ToList();
            if (bad.Count > 0) { errors.Add($"{Label(l)} has no batch {string.Join(", ", bad)}."); continue; }
            var set = ex.Batches.ToHashSet();
            if (exec.All(set.Contains)) { errors.Add($"Every batch of {Label(l)} is excluded: skip the script instead (untick it and give a reason)."); continue; }
            foreach (var b in ex.Batches.OrderBy(x => x))
            {
                foreach (var (dep, obj) in ZupFacts.Dependents(fa.Facts, fa.Analysis, b, set))
                {
                    if (obj.StartsWith('#')) errors.Add($"{Label(l)}: batch {dep} uses {obj}, created by excluded batch {b}. Exclude batch {dep} as well, or edit the script.");
                    else warnings.Add($"{Label(l)}: batch {dep} mentions {obj}, which excluded batch {b} creates or changes. Check that it still works.");
                }
                if (fa.Facts.Batch(b)?.WritesVersion == true) warnings.Add($"{Label(l)}: excluded batch {b} writes ZnodeMultifront (the version record).");
            }
        }
        return (errors, warnings.Distinct().ToList());
    }
}

// ------------------------------------------------------------------ after a failure: retry and ignore

/// <summary>
/// Whether a script can run as one transaction: all of it or nothing, so a failure leaves the database exactly as it was before the script and a
/// retry needs no restore. SQL Server refuses a few statements inside a user transaction; a script containing one runs batch by batch as before.
/// </summary>
public static class ZupAtomic
{
    private static readonly (Regex Re, string What)[] NotInTransaction =
    {
        (new(@"\bALTER\s+DATABASE\b(?!\s+SCOPED\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ALTER DATABASE"),
        (new(@"\b(?:CREATE|DROP)\s+DATABASE\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "CREATE/DROP DATABASE"),
        (new(@"\b(?:CREATE|ALTER|DROP)\s+FULLTEXT\s+(?:CATALOG|INDEX|STOPLIST)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "full-text catalog or index"),
        (new(@"\bsp_fulltext_\w+", RegexOptions.IgnoreCase | RegexOptions.Compiled), "full-text procedure"),
        (new(@"\b(?:BACKUP|RESTORE)\s+(?:DATABASE|LOG)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "BACKUP/RESTORE"),
        (new(@"\bRECONFIGURE\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "RECONFIGURE"),
        (new(@"\bDBCC\s+SHRINK(?:FILE|DATABASE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "DBCC SHRINK"),
        (new(@"\bMEMORY_OPTIMIZED\s*=\s*ON\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "memory-optimized table"),
        (new(@"\bRESUMABLE\s*=\s*ON\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "resumable index operation"),
    };

    /// <summary>SQL Server errors meaning "this statement cannot run inside a transaction".</summary>
    public static readonly ISet<int> NotInTransactionErrors = new HashSet<int> { 226, 574, 3021, 15002 };

    /// <summary>"batch 3 (line 41): ALTER DATABASE" for every statement (comments and strings ignored) that cannot run in a transaction.</summary>
    public static List<string> Blockers(ScriptAnalysis a, ISet<int>? excluded = null) =>
        a.Batches.Where(b => !b.Empty && excluded?.Contains(b.Index) != true)
            .SelectMany(b => { var code = ZupFacts.Code(b.Text, keepStrings: false); return NotInTransaction.Where(x => x.Re.IsMatch(code)).Select(x => $"batch {b.Index} (line {b.StartLine}): {x.What}"); })
            .ToList();
}

/// <summary>The failed attempt of a step, as the executor recorded it. <c>Atomic</c>: the attempt ran as one transaction, so a failure undid all of it.</summary>
public sealed record StepState(string? FailureKind, int StartBatch, int? FailedBatch, int BatchesDone, bool TranOpenAtFailure, int? TranStartBatch, ISet<int> Excluded, bool Atomic = false);

public sealed record RetryPlan(int? DefaultStart, int MaxStart, int CommittedThrough, bool PrefixChanged, List<string> Notes);

public static class ZupRecovery
{
    /// <summary>
    /// Where a retry should continue. Batches before the failure committed, except those inside a transaction that was open when it failed
    /// (SQL Server rolled it back). A batch whose outcome is unknown, or an edited revision that changed batches that already ran, has no default:
    /// the user chooses.
    /// </summary>
    public static RetryPlan Propose(StepState st, ScriptAnalysis oldA, ScriptAnalysis newA, bool revisionChanged)
    {
        var notes = new List<string>();
        var last = newA.Batches.Count == 0 ? 0 : newA.Batches.Max(b => b.Index);
        int committed; int? def;
        switch (st.FailureKind)
        {
            case "check" when st.Atomic && st.TranOpenAtFailure:
                committed = (st.TranStartBatch ?? st.StartBatch) - 1; def = committed + 1;
                notes.Add($"Every batch ran, but the version recorded afterwards was not the expected one, so the whole script was rolled back. The database is as it was before this script; the default runs it again from batch {def}.");
                break;
            case "check" when st.FailedBatch is null && st.BatchesDone == 0:
                committed = st.StartBatch - 1; def = st.StartBatch;
                notes.Add("The version check before the script failed; none of its batches ran in that attempt.");
                break;
            case "check":
                committed = oldA.Batches.Count == 0 ? 0 : oldA.Batches.Max(b => b.Index); def = committed + 1;
                notes.Add("Every batch ran; only the version check after the script failed. The default re-checks the version without running batches again.");
                break;
            default:
                var failed = st.FailedBatch ?? st.StartBatch;
                committed = (st.TranOpenAtFailure ? st.TranStartBatch ?? failed : failed) - 1;
                def = committed + 1;
                if (st.Atomic && st.TranOpenAtFailure)
                    notes.Add($"This script ran as one transaction, so everything it changed in that attempt (batches {st.TranStartBatch ?? st.StartBatch}–{failed}) was rolled back. " +
                              "Fix the cause and retry: the script runs again from the start, no restore needed.");
                else if (st.TranOpenAtFailure && (st.TranStartBatch ?? failed) < failed)
                    notes.Add($"Batch {failed} failed inside a transaction that began in batch {st.TranStartBatch}; that transaction was rolled back, so batches {st.TranStartBatch}–{failed - 1} are undone and run again.");
                if (committed >= st.StartBatch) notes.Add($"Batches {st.StartBatch}–{committed} completed and committed; they are not run again.");
                if (st.FailureKind == "interrupted" && !(st.Atomic && st.TranOpenAtFailure)) { def = null; notes.Add($"The run was interrupted during batch {failed}: its outcome is unknown. Check the database, then choose where to continue."); }
                else if (st.FailureKind == "interrupted") notes.Add($"The run was interrupted during batch {failed}. The script's transaction was never committed, so SQL Server rolled it back when the session ended.");
                break;
        }
        var prefixChanged = false;
        if (revisionChanged)
        {
            string Norm(string t) => Regex.Replace(t, @"\s+", " ").Trim();
            var oldPrefix = oldA.Batches.Where(b => b.Index <= committed).Select(b => Norm(b.Text)).ToList();
            var newPrefix = newA.Batches.Where(b => b.Index <= committed).Select(b => Norm(b.Text)).ToList();
            prefixChanged = !oldPrefix.SequenceEqual(newPrefix);
            if (prefixChanged) { def = null; notes.Add($"The new revision changed batches 1–{committed}, which already ran. Choose where to continue in the new revision."); }
            else notes.Add("The new revision keeps the batches that already ran unchanged.");
        }
        if (def is int d && d > last + 1) def = last + 1;
        return new RetryPlan(def, last + 1, committed, prefixChanged, notes);
    }

    /// <summary>Validates the chosen first batch of a retry (<c>MaxStart</c> = re-check the version only).</summary>
    public static (List<string> Errors, List<string> Warnings) Validate(RetryPlan plan, ScriptFacts newF, ScriptAnalysis newA, int start, bool rerunAcknowledged, ISet<int> excluded)
    {
        var errors = new List<string>(); var warnings = new List<string>();
        if (start < 1 || start > plan.MaxStart) { errors.Add($"Choose a batch between 1 and {plan.MaxStart - 1} (or {plan.MaxStart} to re-check the version only)."); return (errors, warnings); }
        if (start <= plan.CommittedThrough)
        {
            var msg = $"Batches {start}–{plan.CommittedThrough} already ran and were committed. Running them again may fail or change data twice.";
            if (rerunAcknowledged) warnings.Add(msg); else errors.Add(msg + " Tick \"run them again\" to confirm.");
        }
        if (start > plan.CommittedThrough + 1)
        {
            var missing = newA.Batches.Where(b => !b.Empty && b.Index > plan.CommittedThrough && b.Index < start && !excluded.Contains(b.Index)).Select(b => b.Index).ToList();
            if (missing.Count > 0)
            {
                var msg = $"Batch {string.Join(", ", missing)} did not complete; starting at batch {start} would leave {(missing.Count == 1 ? "it" : "them")} out.";
                if (plan.PrefixChanged) warnings.Add(msg + " Make sure the edited revision really does not need them.");
                else errors.Add(msg + " Start earlier, or use \"Ignore this change & continue\" to skip a batch deliberately.");
            }
        }
        // a retry runs on a new session: temporary tables made by batches before the start do not exist
        var created = new HashSet<string>();
        foreach (var b in newF.Batches.Where(b => b.Index >= start && !b.Empty && !excluded.Contains(b.Index)).OrderBy(b => b.Index))
        {
            foreach (var t in b.TempUsed.Where(t => !created.Contains(t) && !b.TempCreated.Contains(t)))
                if (newF.Batches.FirstOrDefault(x => x.Index < start && x.TempCreated.Contains(t)) is { } maker)
                    errors.Add($"Batch {b.Index} uses {t}, created by batch {maker.Index}, which will not run in this retry (a new session starts). Start at batch {maker.Index} or edit the script.");
            foreach (var t in b.TempCreated) created.Add(t);
        }
        if (start == plan.MaxStart) warnings.Add("No batch will run: only the version check of this step is repeated.");
        return (errors.Distinct().ToList(), warnings);
    }

    public sealed record IgnoreCheck(bool BatchAllowed, bool ScriptAllowed, List<string> BatchBlockers, List<string> ScriptBlockers, List<string> Notes);

    /// <summary>
    /// Whether the failed change may be skipped. A single batch only when no transaction spanning earlier batches was rolled back and no later
    /// batch depends on what it creates; a whole script only when no later selected script starts from the version it records.
    /// </summary>
    public static IgnoreCheck CheckIgnore(StepState st, ScriptFacts f, ScriptAnalysis a, string? toVersion, IEnumerable<(int Seq, string File, string? From)> laterPending)
    {
        var bb = new List<string>(); var sb = new List<string>(); var notes = new List<string>();
        var later = laterPending.ToList();
        foreach (var l in later.Where(l => toVersion is not null && ZupVersion.Same(l.From, toVersion)))
            sb.Add($"Step {l.Seq} ({l.File}) starts from version {toVersion}, which this script records. Skipping it would leave that step's own version check unmet: fix this script and retry, or stop.");

        if (st.FailureKind != "sql" || st.FailedBatch is not int failed) bb.Add("There is no single failed batch to skip (the failure was a version check or an interruption).");
        else
        {
            // a script that ran as one transaction was undone entirely: skipping the batch means running the script again without it
            if (st.Atomic && st.TranOpenAtFailure && st.TranStartBatch is int ats && ats < failed)
                notes.Add($"The whole script was rolled back, so skipping batch {failed} runs the script again from batch {ats} without batch {failed}.");
            else if (st.TranOpenAtFailure && st.TranStartBatch is int ts && ts < failed)
                bb.Add($"Batch {failed} failed inside a transaction that began in batch {ts}. SQL Server rolled it back, so batches {ts}–{failed - 1} are undone too; skipping batch {failed} alone would leave them out. Retry from batch {ts} after a fix, or skip the whole script.");
            foreach (var (dep, obj) in ZupFacts.Dependents(f, a, failed, st.Excluded))
                bb.Add($"Batch {dep} uses {obj}, which the failed batch {failed} creates or changes. Fix the script, or skip the whole script.");
            if (f.Batch(failed)?.WritesVersion == true && later.Any(l => toVersion is not null && ZupVersion.Same(l.From, toVersion)))
                bb.Add($"Batch {failed} writes the version record that later steps need.");
        }
        var committedThrough = (st.TranOpenAtFailure ? st.TranStartBatch ?? st.FailedBatch ?? st.StartBatch : st.FailedBatch ?? st.StartBatch) - 1;
        if (committedThrough >= st.StartBatch) notes.Add($"Batches {st.StartBatch}–{committedThrough} of this script already ran and stay applied.");
        return new IgnoreCheck(bb.Count == 0, sb.Count == 0, bb.Distinct().ToList(), sb, notes);
    }
}

// ------------------------------------------------------------------ wording

/// <summary>How long a run took. Execution = time the worker actually ran it (every attempt). Elapsed = first start to finish (or now). Waiting = the rest (paused for a decision, queued).</summary>
public sealed record ZupTimes(long ExecMs, long? ElapsedMs, long WaitingMs);

public static class ZupTiming
{
    public static ZupTimes Of(long execMs, bool running, DateTime? startedUtc, DateTime? firstStartedUtc, DateTime? finishedUtc, DateTime nowUtc)
    {
        // a running attempt is not in ExecMs yet (it is added when the attempt ends)
        var exec = execMs + (running && startedUtc is DateTime s ? Math.Max(0, (long)(nowUtc - s).TotalMilliseconds) : 0);
        var first = firstStartedUtc ?? startedUtc;
        long? elapsed = first is DateTime f ? Math.Max(exec, (long)((finishedUtc ?? nowUtc) - f).TotalMilliseconds) : exec > 0 ? exec : null;
        return new(exec, elapsed, elapsed is long e ? Math.Max(0, e - exec) : 0);
    }
}

/// <summary>One step of a stopped run, as far as resuming it is concerned.</summary>
public sealed record ResumeStep(int Seq, string Status, string? FailureKind);

/// <summary>
/// Whether a stopped run can continue as the SAME run (its counter, attempts, execution time and history carry on) instead of a new run that
/// numbers its steps from 1 again. <see cref="NeedsDecision"/>: the run was stopped while it waited for a decision on a real failure, so resuming
/// reopens that decision (Retry After Fix / Ignore) instead of running anything.
/// </summary>
public sealed record ResumeCheck(bool Can, string? Why, int? NextSeq, int Left, bool NeedsDecision);

/// <summary>Pure rules for resuming a stopped run. Unit-tested.</summary>
public static class ZupResume
{
    public static ResumeCheck Check(string status, IReadOnlyList<ResumeStep> steps, bool newerRunOnTarget, bool otherRunOpen)
    {
        var failed = steps.Where(s => s.Status == "Failed").OrderBy(s => s.Seq).FirstOrDefault();
        var left = steps.Count(s => s.Status is "Pending" or "Failed");
        var next = failed ?? steps.Where(s => s.Status == "Pending").OrderBy(s => s.Seq).FirstOrDefault();
        if (status != "Stopped") return new(false, $"Only a stopped run can be resumed; this one is {status}.", next?.Seq, left, false);
        if (next is null) return new(false, "Nothing is left to run: every step of this run finished or was skipped.", null, 0, false);
        // a later run decided again from the version it found; continuing this one would run its old plan over that run's work
        if (newerRunOnTarget) return new(false, "A newer run was started on this database after this one stopped. Start a new run, so the scripts are chosen again from the current version.", next.Seq, left, false);
        if (otherRunOpen) return new(false, "Another run is open on this database (queued, running or waiting for a decision). Finish or stop it first.", next.Seq, left, false);
        return new(true, null, next.Seq, left, failed is not null && failed.FailureKind != "stopped");
    }

    /// <summary>
    /// The database must still be where the run left it: a known version that differs means someone changed the database since the stop (another
    /// tool, a manual script, a restore), and the run's remaining plan no longer fits. Null = may resume.
    /// </summary>
    public static string? VersionGuard(string? leftAt, string? leftAtError, string? now)
    {
        if (leftAtError is not null || leftAt is null) return null;   // not read at the stop: each step's own version check still guards it
        return string.Equals(leftAt.Trim(), now?.Trim(), StringComparison.OrdinalIgnoreCase) ? null
            : $"The database now reports version {ZupVersion.Show(now)}, but this run stopped at {ZupVersion.Show(leftAt)}: it was changed since. Check Version and start a new run.";
    }
}

public static class ZupNotify
{
    /// <summary>A measured time, exact: "under a second", "42 s", "7 min 05 s", "1 h 12 min".</summary>
    public static string Exact(long ms)
    {
        if (ms < 1000) return "under a second";
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes:00} min" : t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds:00} s" : $"{t.Seconds} s";
    }

    public static string Progress(int step, int total, string file) => $"Running Step {step} of {total} — {file}";

    /// <summary>Whole-run percentage: steps before this one, plus the share of this script's batches already done. Never 100 while a step is running.</summary>
    public static int Percent(int step, int total, int batchesDone, int batchesTotal)
    {
        if (total <= 0) return 0;
        var inStep = batchesTotal > 0 ? Math.Clamp((double)batchesDone / batchesTotal, 0, 1) : 0;
        return (int)Math.Clamp(Math.Floor(((Math.Max(1, step) - 1) + inStep) * 100.0 / total), 0, 99);
    }

    /// <summary>"under a minute", "about 7 min", "about 1 h 20 min".</summary>
    public static string Duration(long ms)
    {
        var min = (long)Math.Round(ms / 60000.0);
        if (ms < 60000) return "under a minute";
        return min < 60 ? $"about {min} min" : $"about {min / 60} h{(min % 60 == 0 ? "" : $" {min % 60} min")}";
    }

    public static string Version(string? name, string? error) => name is not null ? ZupVersion.Show(name) : $"unavailable ({(string.IsNullOrWhiteSpace(error) ? "not read" : error)})";

    public static string Completed(string db, string? prev, string? cur, string? curError, bool exclusions)
    {
        if (cur is null) return $"All selected steps ran on database {db}, but the final version is unavailable ({curError ?? "not read"}). It started at {ZupVersion.Show(prev)}.";
        return exclusions
            ? $"Database {db} reached {ZupVersion.Show(cur)} from {ZupVersion.Show(prev)} with exclusions. Review the skipped changes below."
            : $"Database {db} upgraded from {ZupVersion.Show(prev)} to {ZupVersion.Show(cur)}.";
    }

    public static string Paused(string db, int step, int total, string file, int? batch, string? error, string? cur, string? curError) =>
        $"Upgrade of database {db} paused at Step {step} of {total} — {file}{(batch is null ? "" : $", batch {batch}")}: {ZupText.Clip(error, 300)} Current version: {Version(cur, curError)}. Choose Retry after fix, Ignore this change & continue, or Stop upgrade.";

    public static string Stopped(string db, string? prev, int? step, int total, string? file, string? cur, string? curError) =>
        $"Upgrade of database {db} was stopped{(step is null ? " before the first step" : $" at Step {step} of {total} — {file}")}. It started at {ZupVersion.Show(prev)}; the database now reports {Version(cur, curError)}. This is not a completed upgrade.{(step is null ? "" : $" Resume continues this run from Step {step}.")}";
}

// ------------------------------------------------------------------ how long, and what to check before starting

/// <summary>One finished step of an earlier run: how long the script took and how large it was.</summary>
public sealed record StepSample(int ScriptId, long DurationMs, int SizeBytes);

/// <summary><c>Source</c>: measured (this script ran before), size (estimated from the speed of earlier scripts), none (nothing has run yet).</summary>
public sealed record ScriptEstimate(long? Ms, string Source, int Samples);

public static class ZupEstimate
{
    /// <summary>
    /// A script that ran before takes the median of its last ten runs. Otherwise its size is divided by the speed measured on earlier scripts
    /// (bytes per millisecond). With no history at all there is no estimate: a number is never invented.
    /// </summary>
    public static Dictionary<int, ScriptEstimate> For(IEnumerable<(int ScriptId, int SizeBytes)> scripts, IReadOnlyList<StepSample> newestFirst)
    {
        var timed = newestFirst.Where(h => h.DurationMs >= 1000 && h.SizeBytes > 0).ToList();
        double? rate = timed.Count == 0 ? null : timed.Sum(h => (double)h.SizeBytes) / timed.Sum(h => (double)h.DurationMs);
        var result = new Dictionary<int, ScriptEstimate>();
        foreach (var (id, size) in scripts)
        {
            var own = newestFirst.Where(h => h.ScriptId == id).Take(10).Select(h => h.DurationMs).OrderBy(x => x).ToList();
            result[id] = own.Count > 0 ? new ScriptEstimate(own[own.Count / 2], "measured", own.Count)
                : rate is double r && r > 0 ? new ScriptEstimate((long)(size / r), "size", timed.Count)
                : new ScriptEstimate(null, "none", 0);
        }
        return result;
    }

    /// <summary>Time left of a run: the estimates of the steps still to run, plus what is left of the running one (never below zero).</summary>
    public static (long? Ms, bool Complete) Remaining(IEnumerable<(string Status, long? EstimateMs, long ElapsedMs)> steps)
    {
        long total = 0; var complete = true;
        foreach (var (status, est, elapsed) in steps)
        {
            if (status is not ("Pending" or "Running")) continue;
            if (est is null) { complete = false; continue; }
            total += status == "Running" ? Math.Max(0, est.Value - elapsed) : est.Value;
        }
        return (total, complete);
    }
}

/// <summary>Facts about the target database read just before an upgrade; a null value means it could not be read.</summary>
public sealed record DbFacts(long? SizeMb, bool Azure, int? LastFullBackupMinutesAgo, bool BackupHistoryReadable, int? OtherSessions,
    int? LastDiffBackupMinutesAgo = null, int? LastLogBackupMinutesAgo = null);

public static class ZupAdvice
{
    /// <summary>Plain advice shown above Start Upgrade: what could go wrong and what to do first. Level: warning | info.</summary>
    public static List<(string Level, string Text)> For(DbFacts f, long? estimateMs, bool libraryOutOfOrder, bool canManage)
    {
        var list = new List<(string, string)>();
        if (f.Azure) list.Add(("info", "Azure SQL Database keeps automatic backups: note the start time so you can restore to the moment before the upgrade if needed."));
        else if (!f.BackupHistoryReadable) list.Add(("info", "The backup history could not be read with this login. Make sure a recent full backup exists: a failed script is not rolled back automatically."));
        else if (f.LastFullBackupMinutesAgo is null) list.Add(("warning", "This database has no full backup on record. Take one before upgrading: a failed script is not rolled back automatically."));
        else
        {
            // The newest backup of any kind is the restore point: a weekly full with differentials and frequent log backups restores to the minute before the upgrade.
            var newest = new[] { f.LastFullBackupMinutesAgo, f.LastDiffBackupMinutesAgo, f.LastLogBackupMinutesAgo }.Where(x => x.HasValue).Min()!.Value;
            var chain = $"last full {Ago(f.LastFullBackupMinutesAgo.Value)}" + (f.LastDiffBackupMinutesAgo is { } d ? $", differential {Ago(d)}" : "") + (f.LastLogBackupMinutesAgo is { } l ? $", log {Ago(l)}" : "") + " ago";
            if (f.LastLogBackupMinutesAgo is <= 60)
                list.Add(("info", $"Point-in-time restore is possible ({chain}). Note the start time: the database can be restored to the moment before the upgrade."));
            else if (newest <= 60) { }   // a backup was just taken
            else if (newest <= 24 * 60)
                list.Add(("info", $"The newest backup is {Ago(newest)} old ({chain}). Take a differential or log backup just before upgrading so recent changes are kept if you need to restore."));
            else
                list.Add(("warning", $"The newest backup is {Ago(newest)} old ({chain}). Take one before upgrading: a failed script is not rolled back automatically."));
        }
        if (f.OtherSessions is > 0) list.Add(("warning", $"{f.OtherSessions} other connection(s) are using this database. Scripts may block them or be blocked: upgrade in a maintenance window."));
        if (estimateMs is > 30 * 60 * 1000) list.Add(("info", $"Plan a window of about {ZupNotify.Duration(estimateMs.Value)} for this upgrade."));
        if (libraryOutOfOrder) list.Add(("info", canManage ? "The script library is not in version order. Check the order, or use Arrange by version under Manage Upgrade Scripts." : "The script library is not in version order. Ask an administrator to check it."));
        return list;
    }

    private static string Ago(int minutes) => minutes >= 2 * 24 * 60 ? $"{minutes / (24 * 60)} days" : minutes >= 120 ? $"{minutes / 60} hours" : $"{minutes} min";
}
