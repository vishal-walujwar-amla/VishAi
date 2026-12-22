using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace ReportScheduler.Services.Monitoring.Audit;

/// <summary>How a flagged statement ran, as far as Query Store or the plan cache recorded it.</summary>
public sealed class SqliExecution
{
    public DateTime? First { get; set; }
    public DateTime? Last { get; set; }
    public long Runs { get; set; }
    /// <summary>Runs that ended in an error (Query Store execution type "Exception"). Null when the source does not say.</summary>
    public long? Failed { get; set; }
    /// <summary>Runs the client cancelled (Query Store "Aborted", e.g. a timeout of a WAITFOR probe).</summary>
    public long? Aborted { get; set; }
    public double? AvgRows { get; set; }
    public long? MaxRows { get; set; }
    public double? AvgMs { get; set; }
    public double? AvgCpuMs { get; set; }
    public double? AvgReads { get; set; }
}

/// <summary>A table the statement touches, with what makes it worth protecting.</summary>
public sealed class SqliTable
{
    public string Name { get; set; } = "";
    public bool Written { get; set; }
    public bool System { get; set; }
    public long? Rows { get; set; }
    public List<string> Sensitive { get; set; } = new();
}

/// <summary>A client that sent the statement (exact) or was talking to the database when it ran (time match).</summary>
public sealed class SqliSource
{
    /// <summary>"exact": the session's last batch is this statement. "time": connected to the database in that 5-minute window (Database traffic).</summary>
    public string Match { get; set; } = "time";
    public string? Session { get; set; }
    public string Login { get; set; } = "";
    public string Host { get; set; } = "";
    public string Address { get; set; } = "";
    public string Program { get; set; } = "";
    public string? Place { get; set; }
    public long Requests { get; set; }
    public int Sessions { get; set; }
    public DateTime? Seen { get; set; }
}

/// <summary>
/// Everything a DBA needs to hand a SQL-injection finding to the application team: where in the statement the injection starts, where the
/// statement came from (a procedure or a client's ad hoc SQL), how it ran, which tables it reached, which clients sent it, and a report to paste.
/// </summary>
public sealed class SqliIncident
{
    public string Id { get; set; } = "";
    public string Severity { get; set; } = "High";
    public string Classification { get; set; } = "CWE-89 SQL injection · OWASP A03:2021 Injection · MITRE ATT&CK T1190 Exploit public-facing application";
    public List<string> Techniques { get; set; } = new();
    public int StartsAt { get; set; } = -1;
    public string? AppPart { get; set; }
    public string? Payload { get; set; }
    public string? SearchHint { get; set; }
    /// <summary>"procedure", "prepared" (sp_executesql / prepared by the driver), "adhoc" or "unknown".</summary>
    public string Kind { get; set; } = "unknown";
    public string Origin { get; set; } = "";
    public string? Procedure { get; set; }
    public string? Database { get; set; }
    public string? Evidence { get; set; }
    public SqliExecution? Execution { get; set; }
    /// <summary>How it ran, in words (runs, failures, rows returned, time).</summary>
    public string Result { get; set; } = "";
    public List<SqliTable> Tables { get; set; } = new();
    public List<SqliSource> Sources { get; set; } = new();
    public string? SourceNote { get; set; }
    public List<string> Steps { get; set; } = new();
    public string ReportText { get; set; } = "";
}

public static class InjectionForensics
{
    /// <summary>Rules that mark the injected part of a statement; the injection starts at the first of them.</summary>
    private static readonly HashSet<string> StartRules = new(StringComparer.Ordinal)
        { "sqli-tautology", "sqli-stacked", "sqli-comment", "sqli-union", "sqli-error", "waitfor", "cmdshell", "ole", "obfuscate" };

    private static readonly Dictionary<string, string> TechniqueOf = new(StringComparer.Ordinal)
    {
        ["sqli-tautology"] = "Boolean-based (always-true condition)",
        ["sqli-stacked"] = "Stacked queries (second statement after the quote)",
        ["sqli-comment"] = "Comment truncation (rest of the query cut off)",
        ["sqli-union"] = "UNION-based extraction",
        ["sqli-error"] = "Error-based extraction",
        ["waitfor"] = "Time-based blind (WAITFOR DELAY)",
        ["sqli-banner"] = "Fingerprinting (version / identity)",
        ["sqli-enum"] = "Schema enumeration",
        ["cmdshell"] = "OS command execution (xp_cmdshell) · ATT&CK T1059",
        ["ole"] = "OLE automation (code execution) · ATT&CK T1059",
        ["exfil"] = "File / network / shell access · ATT&CK T1105",
        ["openrowset"] = "Out-of-band access (OPENROWSET / OPENDATASOURCE)",
        ["priv"] = "Privilege escalation (accounts, roles) · ATT&CK T1136 / T1098",
        ["hashes"] = "Credential access (login hashes) · ATT&CK T1003",
        ["configure"] = "Server reconfiguration (sp_configure)",
        ["obfuscate"] = "Obfuscation (CHAR() / hex)",
    };

    public static List<string> Techniques(IEnumerable<RuleHit> hits) =>
        hits.Select(h => TechniqueOf.TryGetValue(h.Rule, out var t) ? t : null).Where(t => t is not null).Select(t => t!).Distinct().ToList();

    /// <summary>
    /// Where the injected text begins: the first injection-shaped match, moved back to the quote that closed the application's string when there is
    /// one just before it (in <c>WHERE Email = 'x' OR '1'='1'</c> the attack starts at <c>' OR</c>, not at <c>OR</c>). -1 when no hit says.
    /// </summary>
    public static int StartOf(string text, IEnumerable<RuleHit> hits)
    {
        var starts = hits.Where(h => StartRules.Contains(h.Rule) && h.Index >= 0 && h.Index < text.Length).Select(h => h.Index).ToList();
        if (starts.Count == 0) return -1;
        var at = starts.Min();
        if (text[at] is '\'' or '"') return at;
        for (var i = at - 1; i >= 0 && i >= at - 40; i--)
        {
            if (text[i] is '\'' or '"') return i;
            if (text[i] is ';' or '\n') break;
        }
        return at;
    }

    /// <summary>The application's own part (the end of it) and the injected part of a statement.</summary>
    public static (string? App, string? Payload) Split(string text, int start, int appChars = 400, int payloadChars = 1200)
    {
        if (start < 0) return (null, null);
        var app = text[..start].TrimEnd();
        if (app.Length > appChars) app = "…" + app[^appChars..];
        var pay = text[start..].TrimEnd();
        if (pay.Length > payloadChars) pay = pay[..payloadChars] + " …";
        return (app, pay);
    }

    /// <summary>
    /// Text to search the application's source code for: the last words of the application's own query before the injection, literals removed
    /// (code builds the query around a variable, so the literal is never in the code).
    /// </summary>
    public static string? SearchHint(string? appPart)
    {
        if (string.IsNullOrWhiteSpace(appPart)) return null;
        var s = Regex.Replace(appPart.TrimStart('…'), @"N?'(?:[^']|'')*'?\s*$", "");      // the open string the attacker closed
        s = Regex.Replace(s, @"N?'(?:[^']|'')*'", "'…'");
        s = Regex.Replace(s, @"\s+", " ").Trim().TrimEnd('=', ' ').Trim();
        if (s.Length == 0) return null;
        // keep the last clause: from the last FROM / WHERE / AND / SET / VALUES, at most 80 characters
        var m = Regex.Matches(s, @"\b(FROM|WHERE|AND|OR|SET|VALUES|JOIN|ORDER BY|EXEC(UTE)?)\b", RegexOptions.IgnoreCase);
        var from = m.Count > 0 ? m[Math.Max(0, m.Count - 2)].Index : 0;
        var hint = s[from..];
        if (hint.Length > 80) hint = hint[^80..];
        return hint.Trim();
    }

    /// <summary>How the statement reached the server.</summary>
    public static (string Kind, string Origin) OriginOf(string text, string? procedure, string? database)
    {
        var db = string.IsNullOrEmpty(database) ? "" : $" in database {database}";
        if (!string.IsNullOrEmpty(procedure))
            return ("procedure", $"Runs inside {procedure}{db}: the routine builds this SQL itself, so the injected value came in through one of its parameters. Fix the routine (see \"Injection entry points\") and find which application call passes the value.");
        if (text.TrimStart().StartsWith("(@", StringComparison.Ordinal))
            return ("prepared", $"Sent by a client as a prepared / sp_executesql statement{db}. It has a parameter list, but the attack text is part of the SQL itself: the application concatenated input into the statement before preparing it.");
        return ("adhoc", $"Ad hoc SQL sent by a client application{db} (not from a stored procedure). The application built this text by concatenating input: search its code for the query shown below.");
    }

    private static readonly Regex SensitiveName = new(@"pass(word)?|pwd|hash|salt|secret|token|api_?key|email|e_?mail|phone|mobile|ssn|social|tax_?id|card|cc_?num|cvv|iban|account_?n|routing|birth|dob|address|zip|postal|salary",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    public static bool IsSensitive(string column) { try { return SensitiveName.IsMatch(column); } catch (RegexMatchTimeoutException) { return false; } }

    /// <summary>Tables a statement reads or writes, from the T-SQL parse tree (CTE names and temp tables left out); a regex when it does not parse.</summary>
    public static List<SqliTable> Tables(string text)
    {
        var found = new Dictionary<string, SqliTable>(StringComparer.OrdinalIgnoreCase);
        void Add(SchemaObjectName? o, bool written, ISet<string> ctes)
        {
            if (o?.BaseIdentifier?.Value is not { Length: > 0 } b || b.StartsWith('#') || ctes.Contains(b)) return;
            var schema = o.SchemaIdentifier?.Value ?? "dbo";
            var name = (o.DatabaseIdentifier?.Value is { Length: > 0 } d ? d + "." : "") + schema + "." + b;
            if (!found.TryGetValue(name, out var t)) found[name] = t = new SqliTable { Name = name, System = schema.Equals("sys", StringComparison.OrdinalIgnoreCase) || schema.Equals("INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase) };
            t.Written |= written;
        }
        try
        {
            var parser = new TSql160Parser(true);
            using var reader = new StringReader(text.Length > 60_000 ? text[..60_000] : text);
            var tree = parser.Parse(reader, out var errors);
            if (errors.Count == 0 && tree is not null)
            {
                var v = new TableVisitor();
                tree.Accept(v);
                foreach (var (o, w) in v.Found) Add(o, w, v.Ctes);
                return found.Values.ToList();
            }
        }
        catch (Exception) { /* fall back to the regex */ }
        // A timeout keeps the tables found so far instead of failing the whole check.
        try
        {
        foreach (Match m in Regex.Matches(text, @"\b(FROM|JOIN|INTO|UPDATE|DELETE\s+FROM|TRUNCATE\s+TABLE|DROP\s+TABLE)\s+((?:\[[^\]]+\]|\w+)(?:\.(?:\[[^\]]+\]|\w+)){0,2})", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(300)))
        {
            var parts = m.Groups[2].Value.Split('.').Select(p => p.Trim('[', ']')).ToArray();
            var id = new SchemaObjectName();
            if (parts.Length == 3) id.Identifiers.Add(new Identifier { Value = parts[0] });
            if (parts.Length >= 2) id.Identifiers.Add(new Identifier { Value = parts[^2] });
            id.Identifiers.Add(new Identifier { Value = parts[^1] });
            var kw = m.Groups[1].Value.ToUpperInvariant();
            Add(id, !kw.StartsWith("FROM") && !kw.StartsWith("JOIN"), new HashSet<string>());
        }
        }
        catch (RegexMatchTimeoutException) { }
        return found.Values.ToList();
    }

    private sealed class TableVisitor : TSqlFragmentVisitor
    {
        public readonly List<(SchemaObjectName, bool)> Found = new();
        public readonly HashSet<string> Ctes = new(StringComparer.OrdinalIgnoreCase);
        public override void ExplicitVisit(CommonTableExpression node) { if (node.ExpressionName?.Value is { } n) Ctes.Add(n); base.ExplicitVisit(node); }
        public override void ExplicitVisit(NamedTableReference node) { Found.Add((node.SchemaObject, false)); base.ExplicitVisit(node); }
        public override void ExplicitVisit(InsertSpecification node) { if (node.Target is NamedTableReference n) Found.Add((n.SchemaObject, true)); base.ExplicitVisit(node); }
        public override void ExplicitVisit(UpdateSpecification node) { if (node.Target is NamedTableReference n) Found.Add((n.SchemaObject, true)); base.ExplicitVisit(node); }
        public override void ExplicitVisit(DeleteSpecification node) { if (node.Target is NamedTableReference n) Found.Add((n.SchemaObject, true)); base.ExplicitVisit(node); }
        public override void ExplicitVisit(TruncateTableStatement node) { Found.Add((node.TableName, true)); base.ExplicitVisit(node); }
        public override void ExplicitVisit(DropTableStatement node) { foreach (var o in node.Objects) Found.Add((o, true)); base.ExplicitVisit(node); }
    }

    /// <summary>A stable id for the same statement text, so two reports (or two DBAs) talk about the same incident.</summary>
    public static string IdOf(string text)
    {
        var norm = Regex.Replace(text, @"\s+", " ").Trim();
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
        return "SQLI-" + Convert.ToHexString(h, 0, 4);
    }

    private static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
    private static string T(DateTime? d) => d is { } x ? x.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "not recorded";

    /// <summary>What happened when it ran, in words.</summary>
    public static string ResultOf(SqliExecution? e)
    {
        if (e is null) return "not recorded";
        var parts = new List<string>();
        if (e.Failed is not null || e.Aborted is not null)
        {
            var ok = Math.Max(0, e.Runs - (e.Failed ?? 0) - (e.Aborted ?? 0));
            parts.Add($"{N(ok)} succeeded");
            if (e.Failed > 0) parts.Add($"{N(e.Failed.Value)} failed with an error");
            if (e.Aborted > 0) parts.Add($"{N(e.Aborted.Value)} cancelled by the client");
        }
        else parts.Add($"{N(e.Runs)} run(s)");
        if (e.MaxRows is not null) parts.Add($"returned up to {N(e.MaxRows.Value)} row(s)" + (e.AvgRows is { } a ? $" (average {a:N0})" : ""));
        if (e.AvgMs is { } ms) parts.Add($"{ms:N0} ms on average");
        return string.Join(", ", parts);
    }

    /// <summary>The next steps, in the order a DBA works through them.</summary>
    public static List<string> Steps(SqliIncident i)
    {
        var s = new List<string>();
        s.Add(i.Kind == "procedure"
            ? $"Hand {i.Procedure} to the developers: its dynamic SQL must use sp_executesql parameters (QUOTENAME for object names). Then find which application call passes the attacker's value to it."
            : "Hand the statement to the application team" + (i.SearchHint is null ? "" : $": search the code for \"{i.SearchHint}\"") + ". That code concatenates user input into SQL; it must use parameters (SqlParameter / sp_executesql) instead, and the input must be validated.");
        var exact = i.Sources.FirstOrDefault(x => x.Match == "exact");
        if (exact is not null)
            s.Add($"The statement was sent by session {exact.Session} from {Dash(exact.Host)} ({Dash(exact.Address)}), login {Dash(exact.Login)}, program {Dash(exact.Program)}. Kill the session if it is still hostile and block that address.");
        else if (i.Sources.Count > 0)
        {
            var top = i.Sources[0];
            s.Add($"The database cannot record which client sent an ad hoc statement. At that time the busiest client of this database was {Dash(top.Host)} ({Dash(top.Address)}{(top.Place is null ? "" : ", " + top.Place)}) running {Dash(top.Program)} as {Dash(top.Login)}: check that server's web / API logs around {T(i.Execution?.Last ?? i.Execution?.First)} for the request carrying the injected text, which gives the attacker's real address.");
        }
        else s.Add("No client was recorded for that time. Turn on Monitoring › Database traffic (or SQL Server / Azure SQL Auditing) so the next occurrence names the sending server; meanwhile, check the application servers' web logs at that time.");
        if (i.Execution is { MaxRows: > 100 } e && i.Tables.Any(t => !t.System))
            s.Add($"It returned up to {N(e.MaxRows!.Value)} rows: treat what those tables hold as exposed" + (i.Tables.Any(t => t.Sensitive.Count > 0) ? " (they include sensitive columns: consider breach notification and rotating credentials)." : "."));
        else if (i.Tables.Any(t => t.Sensitive.Count > 0))
            s.Add("The statement reaches tables with sensitive columns (" + string.Join(", ", i.Tables.Where(t => t.Sensitive.Count > 0).Select(t => t.Name)) + "): check what was returned to the caller.");
        if (i.Tables.Any(t => t.Written) || i.Techniques.Any(t => t.StartsWith("Stacked")))
            s.Add("Data may have been changed or dropped" + (i.Tables.Any(t => t.Written) ? " (" + string.Join(", ", i.Tables.Where(t => t.Written).Select(t => t.Name)) + ")" : "") + ": compare with a point-in-time restore into a copy, and run the Change & delete audit for that time.");
        if (i.Execution is { Failed: > 0 } f && f.Failed == f.Runs)
            s.Add("Every run failed with an error: the attacker was probing. The input is still injectable until the code is fixed.");
        s.Add($"Keep the evidence: download this report and quote incident {i.Id} in the ticket.");
        return s;
    }

    private static string Dash(string? v) => string.IsNullOrWhiteSpace(v) ? "unknown" : v;

    /// <summary>Plain text for a ticket or an e-mail to the application and security teams.</summary>
    public static string Report(SqliIncident i, string server, string database, DateTime generatedUtc)
    {
        var b = new StringBuilder();
        b.AppendLine($"SECURITY INCIDENT {i.Id} [{i.Severity}]: SQL injection");
        b.AppendLine($"Server / database : {server} / {i.Database ?? database}");
        b.AppendLine($"Classification    : {i.Classification}");
        if (i.Techniques.Count > 0) b.AppendLine($"Techniques        : {string.Join("; ", i.Techniques)}");
        b.AppendLine($"First / last seen : {T(i.Execution?.First)} / {T(i.Execution?.Last)} (server time)");
        b.AppendLine($"Result            : {ResultOf(i.Execution)}");
        b.AppendLine($"Evidence          : {i.Evidence}");
        b.AppendLine();
        b.AppendLine("WHERE IT COMES FROM");
        b.AppendLine(i.Origin);
        if (i.Sources.Count == 0) b.AppendLine(i.SourceNote ?? "No client recorded for that time.");
        foreach (var x in i.Sources.Take(5))
            b.AppendLine($"- {(x.Match == "exact" ? "SENT BY" : "connected then")}: host {Dash(x.Host)}, address {Dash(x.Address)}{(x.Place is null ? "" : " (" + x.Place + ")")}, login {Dash(x.Login)}, program {Dash(x.Program)}" + (x.Match == "exact" ? $", session {x.Session}" : $", {N(x.Requests)} requests"));
        if (i.Sources.Count > 0 && i.SourceNote is not null) b.AppendLine(i.SourceNote);
        b.AppendLine();
        b.AppendLine($"WHERE THE INJECTION STARTS{(i.StartsAt >= 0 ? $" (character {i.StartsAt + 1})" : "")}");
        if (i.AppPart is not null) b.AppendLine("Application query : " + Regex.Replace(i.AppPart, @"\s+", " "));
        if (i.Payload is not null) b.AppendLine("Injected text     : " + Regex.Replace(i.Payload, @"\s+", " "));
        if (i.SearchHint is not null) b.AppendLine("Search the code for: " + i.SearchHint);
        if (i.Tables.Count > 0)
        {
            b.AppendLine();
            b.AppendLine("DATA AT RISK");
            foreach (var t in i.Tables)
                b.AppendLine($"- {t.Name}{(t.System ? " (system catalog: the attacker is mapping the database)" : "")}{(t.Rows is { } r ? $", {N(r)} rows" : "")}{(t.Written ? ", WRITTEN / DROPPED" : "")}{(t.Sensitive.Count > 0 ? ", sensitive columns: " + string.Join(", ", t.Sensitive) : "")}");
        }
        b.AppendLine();
        b.AppendLine("ACTIONS");
        for (var k = 0; k < i.Steps.Count; k++) b.AppendLine($"{k + 1}. {i.Steps[k]}");
        b.AppendLine();
        b.AppendLine($"Reported by the VishAi security investigation, {generatedUtc:yyyy-MM-dd HH:mm} UTC.");
        return b.ToString();
    }
}
