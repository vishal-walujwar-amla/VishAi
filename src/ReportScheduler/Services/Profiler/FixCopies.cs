using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Profiler;

/// <summary>The live original and the live copy of a fix, side by side.</summary>
public sealed record CopyComparison(string Original, string? OriginalDefinition, string? OriginalHash, string Copy, string? CopyDefinition, bool CopyExists, string? CandidateDefinition, List<(char Op, string Line)> Diff, string Unified);

/// <summary>
/// Copy procedures: the candidate created next to the original as <c>name__fix_vN</c> in the same database, so both can be run and compared without
/// touching the original. Plus the shareable files: an HTML report of the differences and a SQL file with the copy, forward and rollback scripts.
/// </summary>
public sealed partial class FixService
{
    [GeneratedRegex(@"__fix_v\d+$")] private static partial Regex CopySuffix();

    public static string CopyName(string name, int version)
    {
        var suffix = "__fix_v" + version;
        return (name.Length + suffix.Length > 128 ? name[..(128 - suffix.Length)] : name) + suffix;
    }

    private async Task<(ProfilerFix? F, ProfilerCandidate? C, ProfilerTarget? T, string? Error)> CopyContextAsync(long fixId, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return (null, null, null, "Fix not found.");
        var c = f.CandidateId is long cid ? await _db.ProfilerCandidates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == cid, ct) : null;
        if (c is null) return (f, null, null, "There is no candidate yet: generate or write one first.");
        var t = await _db.ProfilerTargets.AsNoTracking().FirstAsync(x => x.Id == f.TargetId, ct);
        return (f, c, t, null);
    }

    /// <summary>Creates the current candidate as a separate procedure next to the original. The original is not changed.</summary>
    public async Task<(bool Ok, string Message, string? CopyName)> CreateCopyAsync(long fixId, string? user, CancellationToken ct)
    {
        var (f, c, t, err) = await CopyContextAsync(fixId, ct);
        if (err is not null) return (false, err, null);
        var name = CopyName(f!.ProcName, c!.Version);
        var full = ProfilerText.Quote(f.SchemaName, name);
        var def = SpModule.RenamedCopy(c.ProposedDefinition, f.SchemaName, name) ?? throw new InvalidOperationException("Could not prepare the copy.");
        if (await GuardAsync(t!, "copy", def, user, f.Id, ct) is { } refused) return (false, refused, null);
        await using var conn = await _conns.OpenAsync(t!, ct, ProfilerText.AppName + " Deploy");
        await using (var chk = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@n))", conn)) { chk.Parameters.AddWithValue("@n", full); if (await chk.ExecuteScalarAsync(ct) is string existing)
            return SpModule.Hash(existing) == SpModule.Hash(def) ? (true, $"{f.SchemaName}.{name} already exists with this candidate.", name) : (false, $"{f.SchemaName}.{name} exists with different text; drop it first.", name); }
        var dep = new ProfilerDeployment { FixId = f.Id, CandidateId = c.Id, Kind = "copy", TargetId = t!.Id, DatabaseName = t.DatabaseName, Environment = t.Environment, Utc = DateTime.UtcNow, By = user, BackupName = f.SchemaName + "." + name, HashAfter = SpModule.Hash(def) };
        try
        {
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            await using (var set = new SqlCommand($"SET ANSI_NULLS {(c.AnsiNulls ? "ON" : "OFF")}; SET QUOTED_IDENTIFIER {(c.QuotedIdentifier ? "ON" : "OFF")};", conn, tx)) await set.ExecuteNonQueryAsync(ct);
            await using (var cmd = new SqlCommand(def, conn, tx) { CommandTimeout = 120 }) await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            dep.Outcome = "Copy created";
        }
        catch (SqlException ex) { dep.Outcome = "Copy failed"; dep.Error = ProfilerText.Clip(ex.Message, 2000); }
        _db.ProfilerDeployments.Add(dep);
        Note(f, dep.Outcome == "Copy created" ? "copy-created" : "copy-failed", user, $"{f.SchemaName}.{name} in {t.DatabaseName} ({t.Environment})" + (dep.Error is null ? "" : ": " + dep.Error));
        await _db.SaveChangesAsync(ct);
        return dep.Error is null ? (true, $"Created {f.SchemaName}.{name} in {t.DatabaseName}. The original {f.SchemaName}.{f.ProcName} is unchanged; run both and compare.", name) : (false, "The copy could not be created: " + dep.Error, null);
    }

    /// <summary>Drops a copy this fix created (only names ending in __fix_vN that were recorded as a copy of this fix).</summary>
    public async Task<(bool Ok, string Message)> DropCopyAsync(long fixId, string? user, CancellationToken ct)
    {
        var (f, c, t, err) = await CopyContextAsync(fixId, ct);
        if (err is not null) return (false, err);
        var copies = await _db.ProfilerDeployments.AsNoTracking().Where(d => d.FixId == f!.Id && d.Kind == "copy" && d.Outcome == "Copy created").Select(d => d.BackupName!).Distinct().ToListAsync(ct);
        if (copies.Count == 0) return (false, "This fix has not created a copy.");
        if (await GuardAsync(t!, "drop-copy", null, user, f!.Id, ct) is { } refused) return (false, refused);
        await using var conn = await _conns.OpenAsync(t!, ct, ProfilerText.AppName + " Deploy");
        var dropped = new List<string>();
        foreach (var full in copies)
        {
            var split = ProfilerText.SplitName(full);
            if (split is null || !CopySuffix().IsMatch(split.Value.Name)) continue;
            await using var cmd = new SqlCommand($"IF OBJECT_ID(@n, 'P') IS NOT NULL DROP PROCEDURE {ProfilerText.Quote(split.Value.Schema, split.Value.Name)};", conn);
            cmd.Parameters.AddWithValue("@n", ProfilerText.Quote(split.Value.Schema, split.Value.Name));
            await cmd.ExecuteNonQueryAsync(ct); dropped.Add(full);
        }
        _db.ProfilerDeployments.Add(new ProfilerDeployment { FixId = f!.Id, CandidateId = c!.Id, Kind = "copy-dropped", TargetId = t!.Id, DatabaseName = t.DatabaseName, Environment = t.Environment, Utc = DateTime.UtcNow, By = user, BackupName = string.Join(", ", dropped), Outcome = "Copy dropped" });
        Note(f, "copy-dropped", user, string.Join(", ", dropped));
        await _db.SaveChangesAsync(ct);
        return (true, "Dropped " + string.Join(", ", dropped) + ".");
    }

    /// <summary>Reads the live original and the live copy (if created) and compares them; without a copy the candidate text is compared.</summary>
    public async Task<CopyComparison> CompareAsync(long fixId, CancellationToken ct)
    {
        var (f, c, t, err) = await CopyContextAsync(fixId, ct);
        if (err is not null) throw new InvalidOperationException(err);
        var name = CopyName(f!.ProcName, c!.Version);
        string? orig = null, copy = null;
        try
        {
            await using var conn = await _conns.OpenAsync(t!, ct);
            await using (var a = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@n))", conn)) { a.Parameters.AddWithValue("@n", ProfilerText.Quote(f.SchemaName, f.ProcName)); orig = await a.ExecuteScalarAsync(ct) as string; }
            await using (var b = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@n))", conn)) { b.Parameters.AddWithValue("@n", ProfilerText.Quote(f.SchemaName, name)); copy = await b.ExecuteScalarAsync(ct) as string; }
        }
        catch (SqlException) { /* compare the stored texts below */ }
        var left = orig ?? c.OriginalDefinition;
        var right = copy ?? c.ProposedDefinition;
        var diff = SpModule.Diff(left.TrimEnd(), right.TrimEnd());
        return new CopyComparison(f.SchemaName + "." + f.ProcName, orig, orig is null ? null : SpModule.Hash(orig), f.SchemaName + "." + name, copy, copy is not null, c.ProposedDefinition, diff, Unified(f.SchemaName + "." + f.ProcName, f.SchemaName + "." + name, diff));
    }

    /// <summary>Unified diff text (like "diff -u"), with three lines of context.</summary>
    public static string Unified(string a, string b, List<(char Op, string Line)> diff, int context = 3)
    {
        var sb = new StringBuilder($"--- {a}\n+++ {b}\n");
        int la = 0, lb = 0; var i = 0;
        while (i < diff.Count)
        {
            if (diff[i].Op == ' ') { la++; lb++; i++; continue; }
            var start = Math.Max(0, i - context);
            int sa = la - (i - start), sbl = lb - (i - start);
            var end = i;
            while (end < diff.Count)
            {
                if (diff[end].Op != ' ') { end++; continue; }
                var run = 0; while (end + run < diff.Count && diff[end + run].Op == ' ') run++;
                if (run > context * 2 || end + run >= diff.Count) { end = Math.Min(diff.Count, end + Math.Min(run, context)); break; }
                end += run;
            }
            var hunk = diff.GetRange(start, end - start);
            sb.Append($"@@ -{sa + 1},{hunk.Count(h => h.Op != '+')} +{sbl + 1},{hunk.Count(h => h.Op != '-')} @@\n");
            foreach (var h in hunk) sb.Append(h.Op).Append(h.Line).Append('\n');
            for (var k = i; k < end; k++) { if (diff[k].Op != '+') la++; if (diff[k].Op != '-') lb++; }
            i = end;
        }
        return sb.ToString();
    }

    /// <summary>A self-contained HTML page with the side-by-side differences, for sending to someone.</summary>
    public static string CompareHtml(ProfilerFix f, ProfilerCandidate c, ProfilerTarget t, CopyComparison cmp, IEnumerable<ProfilerFinding> findings)
    {
        string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var rows = new StringBuilder(); int ln = 0, rn = 0;
        var pendingL = new List<string>(); var pendingR = new List<string>();
        void Flush()
        {
            for (var k = 0; k < Math.Max(pendingL.Count, pendingR.Count); k++)
                rows.Append("<tr>").Append(k < pendingL.Count ? $"<td class=n>{++ln}</td><td class=del>{E(pendingL[k])}</td>" : "<td class=n></td><td class=e></td>")
                    .Append(k < pendingR.Count ? $"<td class=n>{++rn}</td><td class=add>{E(pendingR[k])}</td>" : "<td class=n></td><td class=e></td>").Append("</tr>");
            pendingL.Clear(); pendingR.Clear();
        }
        foreach (var (op, line) in cmp.Diff)
        {
            if (op == ' ') { Flush(); rows.Append($"<tr><td class=n>{++ln}</td><td>{E(line)}</td><td class=n>{++rn}</td><td>{E(line)}</td></tr>"); }
            else if (op == '-') pendingL.Add(line); else pendingR.Add(line);
        }
        Flush();
        var changed = cmp.Diff.Count(d => d.Op != ' ');
        return $$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Fix #{{f.Id}} · {{E(cmp.Original)}} vs {{E(cmp.Copy)}}</title>
            <style>body{font-family:Segoe UI,Arial,sans-serif;margin:16px;color:#222}h1{font-size:20px}table.d{border-collapse:collapse;width:100%;font:12px Consolas,monospace}
            table.d td{vertical-align:top;padding:0 6px;white-space:pre-wrap;word-break:break-word;border-bottom:1px solid #f1f1f1}td.n{color:#999;text-align:right;width:1%;user-select:none}
            td.del{background:#fde2e4}td.add{background:#dcf5e3}td.e{background:#f6f6f6}th{background:#f0f0f0;text-align:left;padding:4px 6px}.meta td{padding:2px 8px 2px 0}ul{margin-top:4px}</style></head><body>
            <h1>Fix #{{f.Id}}: {{E(cmp.Original)}} → {{E(cmp.Copy)}}</h1>
            <table class="meta"><tr><td>Database</td><td><b>{{E(t.DatabaseName)}}</b> ({{E(t.Environment)}})</td></tr><tr><td>State</td><td>{{E(f.State)}}</td></tr>
            <tr><td>Candidate</td><td>v{{c.Version}} · {{E(c.Kind == "auto" ? "generated by the rules" : "written by a developer")}} · {{E(c.Author)}} · {{c.CreatedUtc:yyyy-MM-dd HH:mm}} UTC</td></tr>
            <tr><td>Compared</td><td>{{E(cmp.OriginalDefinition is null ? "stored original text" : "live " + cmp.Original)}} vs {{E(cmp.CopyExists ? "live " + cmp.Copy : "candidate text (copy not created)")}} · {{changed}} changed line(s)</td></tr></table>
            <h2 style="font-size:16px">Why</h2><ul>{{string.Join("", findings.Select(x => $"<li><b>{E(x.RuleId)}</b> {E(x.Title)}: {E(x.Evidence)}</li>"))}}</ul><pre style="white-space:pre-wrap;background:#f7f7f7;padding:8px">{{E(c.Explanation)}}</pre>
            <h2 style="font-size:16px">Differences</h2><table class="d"><tr><th colspan=2>{{E(cmp.Original)}} (original)</th><th colspan=2>{{E(cmp.Copy)}} (fixed copy)</th></tr>{{rows}}</table>
            <h2 style="font-size:16px">Unified diff</h2><pre style="background:#f7f7f7;padding:8px;font:12px Consolas,monospace;white-space:pre-wrap">{{E(cmp.Unified)}}</pre>
            <p style="color:#777;font-size:12px">Generated by VishAi SQL Profiler {{DateTime.UtcNow:yyyy-MM-dd HH:mm}} UTC. No data, only procedure text.</p></body></html>
            """;
    }

    /// <summary>One SQL file to hand over: create the copy, apply the fix, roll it back.</summary>
    public static string ScriptsSql(ProfilerFix f, ProfilerCandidate c, ProfilerTarget t)
    {
        var copyName = CopyName(f.ProcName, c.Version);
        var copy = SpModule.RenamedCopy(c.ProposedDefinition, f.SchemaName, copyName) ?? c.ProposedDefinition;
        var sb = new StringBuilder();
        sb.AppendLine($"/* VishAi fix #{f.Id} · {f.SchemaName}.{f.ProcName} · candidate v{c.Version} · database {t.DatabaseName} ({t.Environment})");
        sb.AppendLine($"   Original hash {c.OriginalHash} · candidate hash {c.ProposedHash}");
        sb.AppendLine("   1) side-by-side copy (does not change the original)  2) apply the fix  3) roll back to the original */");
        sb.AppendLine();
        sb.AppendLine("-- 1) COPY: the fixed version as a separate procedure");
        sb.AppendLine($"SET ANSI_NULLS {(c.AnsiNulls ? "ON" : "OFF")};");
        sb.AppendLine($"SET QUOTED_IDENTIFIER {(c.QuotedIdentifier ? "ON" : "OFF")};");
        sb.AppendLine("GO");
        sb.AppendLine(copy.TrimEnd());
        sb.AppendLine("GO");
        sb.AppendLine();
        sb.AppendLine("-- 2) FORWARD: apply the fix to the original procedure");
        sb.AppendLine(c.ForwardScript.TrimEnd());
        sb.AppendLine();
        sb.AppendLine("-- 3) ROLLBACK: restore the original definition");
        sb.AppendLine(c.RollbackScript.TrimEnd());
        return sb.ToString();
    }
}
