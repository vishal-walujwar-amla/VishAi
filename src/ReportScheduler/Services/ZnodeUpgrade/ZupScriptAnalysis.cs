using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.ZnodeUpgrade;

public sealed record ZupBatch(int Index, string Text, int StartLine, int Repeat, bool Empty);
public sealed record ZupProblem(int Line, string Text, bool Blocking);

/// <summary>What a supplied file contains, as found by <see cref="BatchSplitter"/>: its batches and every construct that needs a decision.</summary>
public sealed class ScriptAnalysis
{
    public List<ZupBatch> Batches { get; set; } = new();
    public List<ZupProblem> Problems { get; set; } = new();
    public Dictionary<string, string> Variables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Databases named by USE statements in the file: only the selected database is allowed at run time.</summary>
    public List<string> UseTargets { get; set; } = new();
    public bool Blocked => Problems.Any(p => p.Blocking);
    public int ExecutableBatches => Batches.Count(b => !b.Empty);
    public string Validation => Blocked ? "Blocked" : Problems.Count > 0 ? "Warning" : "Ok";
    public string ToJson() => JsonSerializer.Serialize(this, ZupText.Json);
    public static ScriptAnalysis FromJson(string? json) { try { return JsonSerializer.Deserialize<ScriptAnalysis>(json ?? "{}", ZupText.Json) ?? new(); } catch (JsonException) { return new(); } }
}

/// <summary>
/// Splits a script into batches the way SQL Server tools do, but SQL-aware: a GO inside a string, a bracketed name or a (nested) block comment
/// is text, not a separator. Supported: "GO" and "GO n" (the batch runs n times, 1 to 1000), ":setvar NAME value" with $(NAME), and
/// ":on error exit" (the same as this tool's stop-on-first-error). Every other SQLCMD directive (:r, :connect, :out, :on error ignore, !!, ...)
/// and every undefined $(variable) in code blocks the file with the line number. Nothing is silently ignored.
/// </summary>
public static class BatchSplitter
{
    private static readonly Regex Go = new(@"^\s*GO(?:\s+(\d+))?\s*(?:--.*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Directive = new(@"^\s*(?::([A-Za-z]+)|(!!))(.*)$", RegexOptions.Compiled);
    private static readonly Regex SetVar = new(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*(?:""((?:[^""]|"""")*)""|(\S*))\s*$", RegexOptions.Compiled);
    private static readonly Regex VarRef = new(@"\$\(([A-Za-z_][A-Za-z0-9_]*)\)", RegexOptions.Compiled);
    public const int MaxRepeat = 1000;

    private enum St { Code, Block, Str, Bracket, Quoted }

    public static ScriptAnalysis Split(string text)
    {
        var a = new ScriptAnalysis();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var st = St.Code; var depth = 0;
        var cur = new StringBuilder(); var curStart = 1; var hasCode = false;
        var codeRefs = new List<(string Name, int Line)>(); var textRefs = new List<(string Name, int Line)>();

        void Flush(int repeat)
        {
            var t = cur.ToString().TrimEnd('\n');
            a.Batches.Add(new ZupBatch(a.Batches.Count + 1, t, curStart, repeat, !hasCode));
            cur.Clear(); hasCode = false;
        }

        for (var ln = 0; ln < lines.Length; ln++)
        {
            var line = lines[ln]; var lineNo = ln + 1;
            if (st == St.Code)
            {
                var g = Go.Match(line);
                if (g.Success)
                {
                    var n = 1;
                    if (g.Groups[1].Success && (!int.TryParse(g.Groups[1].Value, out n) || n < 1 || n > MaxRepeat))
                    {
                        a.Problems.Add(new(lineNo, $"\"{line.Trim()}\": a GO count must be between 1 and {MaxRepeat}.", true)); n = 1;
                    }
                    Flush(n); curStart = lineNo + 1; continue;
                }
                var d = Directive.Match(line);
                if (d.Success)
                {
                    var name = d.Groups[2].Success ? "!!" : d.Groups[1].Value.ToLowerInvariant(); var rest = d.Groups[3].Value.Trim();
                    if (name == "setvar")
                    {
                        var m = SetVar.Match(rest);
                        if (!m.Success) a.Problems.Add(new(lineNo, $":setvar on line {lineNo} could not be read.", true));
                        else a.Variables[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value.Replace("\"\"", "\"") : m.Groups[3].Value;
                    }
                    else if (name == "on" && Regex.IsMatch(rest, @"^error\s+exit$", RegexOptions.IgnoreCase)) { /* same as the tool: stop at the first error */ }
                    else if (name == "on") a.Problems.Add(new(lineNo, $":on {rest} is not supported: this tool always stops at the first error.", true));
                    else
                    {
                        var what = name switch
                        {
                            "r" => "includes another file", "connect" => "switches the connection", "out" or "error" or "perftrace" => "redirects output",
                            "!!" => "runs an operating-system command", "exit" or "quit" => "ends the script early", _ => "is a SQLCMD command"
                        };
                        a.Problems.Add(new(lineNo, $"Line {lineNo}: \"{line.Trim()}\" {what}, which this tool does not run.", true));
                    }
                    cur.Append('\n'); continue;          // keep line numbers aligned with the original file
                }
            }

            // lexical scan of the line, carrying the state across lines
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i]; var next = i + 1 < line.Length ? line[i + 1] : '\0';
                switch (st)
                {
                    case St.Code:
                        if (ch == '-' && next == '-') { RecordRefs(line[i..], lineNo, textRefs); i = line.Length; break; }
                        if (ch == '/' && next == '*') { st = St.Block; depth = 1; i++; break; }
                        if (ch == '\'') { st = St.Str; hasCode = true; break; }
                        if (ch == '[') { st = St.Bracket; hasCode = true; break; }
                        if (ch == '"') { st = St.Quoted; hasCode = true; break; }
                        if (ch == '$' && next == '(') { var m = VarRef.Match(line, i); if (m.Success && m.Index == i) codeRefs.Add((m.Groups[1].Value, lineNo)); }
                        if (!char.IsWhiteSpace(ch) && ch != ';') hasCode = true;
                        break;
                    case St.Block:
                        if (ch == '/' && next == '*') { depth++; i++; }
                        else if (ch == '*' && next == '/') { depth--; i++; if (depth == 0) st = St.Code; }
                        else if (ch == '$' && next == '(') RecordRefs(line[i..], lineNo, textRefs, single: true);
                        break;
                    case St.Str:
                        if (ch == '\'' && next == '\'') i++;
                        else if (ch == '\'') st = St.Code;
                        else if (ch == '$' && next == '(') RecordRefs(line[i..], lineNo, textRefs, single: true);
                        break;
                    case St.Bracket:
                        if (ch == ']' && next == ']') i++; else if (ch == ']') st = St.Code;
                        break;
                    case St.Quoted:
                        if (ch == '"' && next == '"') i++; else if (ch == '"') st = St.Code;
                        break;
                }
            }
            cur.Append(line).Append('\n');
        }
        if (cur.Length > 0 && cur.ToString().Trim().Length > 0) Flush(1);
        if (st is St.Block) a.Problems.Add(new(lines.Length, "A /* comment is never closed.", true));
        if (st is St.Str) a.Problems.Add(new(lines.Length, "A string literal is never closed.", true));

        // $(variables): substituted from :setvar like SQLCMD does; undefined ones in code block the file
        foreach (var (name, line) in codeRefs.Where(r => !a.Variables.ContainsKey(r.Name)).DistinctBy(r => r.Name))
            a.Problems.Add(new(line, $"Line {line}: SQLCMD variable $({name}) is not defined in this file (no :setvar).", true));
        foreach (var (name, line) in textRefs.Where(r => !a.Variables.ContainsKey(r.Name)).DistinctBy(r => r.Name))
            a.Problems.Add(new(line, $"Line {line}: \"$({name})\" inside a string or comment is kept as plain text (it is not defined with :setvar).", false));
        if (a.Variables.Count > 0)
            a.Batches = a.Batches.Select(b => b with { Text = VarRef.Replace(b.Text, m => a.Variables.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value) }).ToList();

        if (a.Batches.All(b => b.Empty)) a.Problems.Add(new(1, "The file contains no SQL statements.", true));
        return a;
    }

    private static void RecordRefs(string text, int line, List<(string, int)> into, bool single = false)
    {
        foreach (Match m in VarRef.Matches(text)) { into.Add((m.Groups[1].Value, line)); if (single) break; }
    }
}

public static class ScriptInspector
{
    /// <summary>Decodes an uploaded file: UTF-8 (with or without BOM), UTF-16 LE/BE with BOM (SSMS "Unicode"), else Windows-1252.</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }
}
