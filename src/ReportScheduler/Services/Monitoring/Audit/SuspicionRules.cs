using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Monitoring.Audit;

public enum Sev { Info = 0, Low = 1, Medium = 2, High = 3, Critical = 4 }

/// <summary>One thing a piece of SQL text matched, with the exact words that matched so the DBA can see why it was flagged.</summary>
/// <remarks><see cref="Index"/> is where the match starts in the scanned text (-1 when not from a text scan); the forensics use it to find where an injection begins.</remarks>
public sealed record RuleHit(string Rule, string Label, [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<Sev>))] Sev Severity, string Why, string Snippet, int Index = -1);

/// <summary>
/// Pure, unit-tested rules that recognise attacker behaviour in SQL text: dangerous code left in stored procedures and jobs, and the shapes
/// SQL injection leaves in the statements a server has run. They are signatures, not proof: every hit says why it was flagged.
/// </summary>
public static class SuspicionRules
{
    private sealed record Rule(string Id, string Label, Sev Severity, Regex Pattern, string Why);

    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(300);   // a hostile text can not make a rule run away
    private static Regex R(string p) => new(p, O, Limit);

    /// <summary>Dangerous capabilities in code (stored procedures, functions, views, triggers, job steps).</summary>
    private static readonly Rule[] Code =
    {
        new("cmdshell", "xp_cmdshell", Sev.Critical, R(@"\bxp_cmdshell\b"), "Runs operating system commands from SQL Server. Attackers use it to take over the host."),
        new("ole", "OLE automation (sp_OACreate)", Sev.High, R(@"\bsp_OA(Create|Method|GetProperty|SetProperty|Destroy|GetErrorInfo)\b"), "Creates COM objects (files, scripts, web requests) from SQL. A classic way to run code or download tools."),
        new("openrowset", "OPENROWSET / OPENDATASOURCE", Sev.High, R(@"\b(OPENROWSET|OPENDATASOURCE)\b"), "Ad hoc connections to other servers or files: used to read local files or send data out."),
        new("configure", "sp_configure / RECONFIGURE", Sev.High, R(@"\b(sp_configure|RECONFIGURE)\b"), "Changes server settings, for example to switch on xp_cmdshell."),
        new("priv", "privilege change", Sev.High, R(@"\b(sp_addsrvrolemember|sp_addrolemember|sp_addlogin|sp_adduser|sp_grantdbaccess|sp_password)\b|ALTER\s+SERVER\s+ROLE|ADD\s+MEMBER|CREATE\s+(LOGIN|USER)\b|GRANT\s+CONTROL|ALTER\s+LOGIN[^;]{0,80}PASSWORD"), "Creates accounts or raises permissions: how an attacker keeps access."),
        new("hashes", "reads logins / password hashes", Sev.High, R(@"\b(sys\.sql_logins|syslogins|sysxlogins|password_hash|sys\.credentials)\b"), "Reads login or credential data."),
        new("exfil", "file / network / shell access", Sev.High, R(@"\bBULK\s+INSERT\b|\bbcp\b|\bcertutil\b|\bpowershell\b|\bcmd(\.exe)?\s*/c\b|\bwget\b|\bcurl\b|\bbitsadmin\b|\\\\[\w.$-]+\\[\w$]|\bftp://"), "Moves files or data, or starts a shell, outside the database."),
        new("url", "web address in code", Sev.Medium, R(@"https?://[^\s'""]+"), "A web address inside SQL code: check it is expected (data can be sent out this way)."),
        new("persist", "persistence (trigger / startup / job)", Sev.High, R(@"CREATE\s+TRIGGER[^;]{0,200}ON\s+(ALL\s+SERVER|DATABASE)|\bLOGON\b[^;]{0,40}\bTRIGGER|\bsp_procoption\b|\bsp_add_job(step|server)?\b"), "Code that runs again later by itself, so the attacker keeps coming back."),
        new("trust", "trust escalation", Sev.Medium, R(@"TRUSTWORTHY\s+ON|EXECUTE\s+AS\s+(OWNER|LOGIN\s*=\s*N?'sa')|WITH\s+EXECUTE\s+AS\s+OWNER"), "Lets code run with more rights than the caller has."),
        new("encrypted", "WITH ENCRYPTION", Sev.Medium, R(@"\bWITH\s+(\w+\s*,\s*)*ENCRYPTION\b"), "Hides the code from DBAs. Rare in genuine application code."),
        new("waitfor", "WAITFOR DELAY", Sev.Medium, R(@"\bWAITFOR\s+(DELAY|TIME)\b"), "Used to test for injection by timing the answer."),
        new("obfuscate", "obfuscated text (CHAR() / hex)", Sev.Medium, R(@"(\bCHAR\s*\(\s*\d+\s*\)\s*\+\s*){3,}|\b0x[0-9A-F]{60,}|\bCAST\s*\(\s*0x[0-9A-F]{20,}"), "Long CHAR() chains or hex blobs hide what the code really does."),
        new("dynamic", "dynamic SQL from text", Sev.Medium, R(@"\bEXEC(UTE)?\s*\(\s*(@\w+|N?'[^']*'\s*\+)|\bsp_executesql\b[^;]{0,300}\+\s*@"), "Builds SQL by gluing text together: the pattern SQL injection depends on."),
        new("destructive", "destructive statement", Sev.Medium, R(@"\bDROP\s+(TABLE|DATABASE|PROCEDURE|VIEW|LOGIN|USER|TRIGGER)\b|\bTRUNCATE\s+TABLE\b|\bDELETE\s+FROM\s+[\w.\[\]]+\s*(;|$)"), "Removes objects or data (a DELETE with no WHERE removes everything)."),
    };

    /// <summary>The shapes SQL injection leaves in statements the server has already run.</summary>
    private static readonly Rule[] Injection =
    {
        new("sqli-tautology", "always-true condition (OR 1=1)", Sev.High, R(@"\b(OR|AND)\s+(['""]?)(\w+)\2\s*=\s*(['""]?)\3\4(?![\w.(])"), "A condition that is always true is the textbook injection that returns every row or bypasses a login."),
        new("sqli-stacked", "stacked statement after a quote", Sev.Critical, R(@"['""][ \t]*;[ \t]*(DROP|EXEC(UTE)?|INSERT|UPDATE|DELETE|SHUTDOWN|TRUNCATE|ALTER|CREATE|DECLARE|WAITFOR)\b"), "A quote followed by a second statement: someone closed the application's string and added their own command."),
        new("sqli-comment", "quote then comment", Sev.Medium, R(@"['""][ \t]*;?[ \t]*(--|#|/\*)"), "A quote followed by a comment cuts off the rest of the application's query."),
        new("sqli-union", "UNION SELECT probe", Sev.High, R(@"\bUNION\s+(ALL\s+)?SELECT\s+(NULL|\d+|@@\w+|'[^']*')\s*(,|--|;)|\bUNION\s+(ALL\s+)?SELECT\b[^;]{0,200}\b(INFORMATION_SCHEMA|sys\.(tables|columns|databases|objects|sql_logins))\b"), "Appends a second query to read other tables: used to count columns and steal data."),
        new("sqli-enum", "schema enumeration", Sev.Medium, R(@"\bINFORMATION_SCHEMA\.(TABLES|COLUMNS)\b|\bFROM\s+(sys\.|master\.\.)?(sysobjects|syscolumns|sysdatabases)\b|\bsys\.(tables|columns|databases|sql_logins)\b[^;]{0,60}\bWHERE\b"), "Lists every table, column or database: what an attacker does first to map the data."),
        new("sqli-banner", "version / identity probe", Sev.Medium, R(@"@@(version|servername|servicename)\b|\b(SYSTEM_USER|IS_SRVROLEMEMBER|IS_MEMBER|HAS_DBACCESS)\s*\(|\bDB_NAME\s*\(\s*\d+\s*\)"), "Asks the server who it is and what version it runs: used to choose the next attack."),
        new("sqli-error", "error-based extraction", Sev.High, R(@"\b(CONVERT|CAST)\s*\(\s*(INT|NUMERIC)\b[^;]{0,60}\(\s*SELECT\b|\bSELECT\b[^;]{0,200}\bAS\s+INT\s*\)\s*--"), "Forces a conversion error that prints data in the error message."),
    };

    private static IEnumerable<RuleHit> Run(Rule[] rules, string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        var t = text.Length > 100_000 ? text[..100_000] : text;
        foreach (var r in rules)
        {
            Match m;
            try { m = r.Pattern.Match(t); }
            catch (RegexMatchTimeoutException) { continue; }
            if (!m.Success) continue;
            var snip = m.Value.Length > 90 ? m.Value[..90] + "…" : m.Value;
            yield return new RuleHit(r.Id, r.Label, r.Severity, r.Why, snip, m.Index);
        }
    }

    /// <summary>Dangerous capabilities in code. Strings and comments are NOT stripped: attackers hide in both.</summary>
    public static List<RuleHit> ScanCode(string? sql) => Run(Code, sql).ToList();

    /// <summary>Injection shapes in an executed statement. Code rules are included, because injected statements often call them.</summary>
    public static List<RuleHit> ScanStatement(string? sql) => Run(Injection, sql).Concat(Run(Code.Where(c => c.Id is "cmdshell" or "ole" or "openrowset" or "configure" or "priv" or "hashes" or "waitfor" or "obfuscate" or "exfil").ToArray(), sql)).ToList();

    public static Sev Max(IEnumerable<RuleHit> hits) => hits.Select(h => h.Severity).DefaultIfEmpty(Sev.Info).Max();

    /// <summary>Terms the investigator typed in (an attacker's IP, a login, a table name, a string from the incident): hits are case-insensitive substring matches.</summary>
    public static List<RuleHit> ScanKeywords(string? text, IReadOnlyList<string> keywords)
    {
        var hits = new List<RuleHit>();
        if (string.IsNullOrEmpty(text)) return hits;
        foreach (var k in keywords)
        {
            var i = text.IndexOf(k, StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;
            var from = Math.Max(0, i - 25); var len = Math.Min(text.Length - from, k.Length + 50);
            hits.Add(new RuleHit("keyword", "your search term: " + k, Sev.High, "Contains a term you asked to look for.", text.Substring(from, len)));
        }
        return hits;
    }

    private static readonly Regex Ransom = R(@"readme|ransom|decrypt|bitcoin|\bbtc\b|wallet|recover_?your|restore_?your|locked|encrypted_?files|pay_to_|how_?to_?(get|recover)");
    private static readonly Regex Attack = R(@"hack|backdoor|exploit|payload|webshell|\bshell\b|pwn|dump(ed)?|leak|stole|steal|exfil|keylog|trojan|rootkit|malware|inject|sqlmap");
    private static readonly Regex Throwaway = R(@"^(tmp|temp|test|new_?table|table|backup|bak|old|copy|x|xx|zzz|foo|bar)[_\d]*$|_(bak|old|copy|tmp|temp|test)\d*$");

    /// <summary>Names an attacker leaves behind. Ransom and attack words are strong signs; throwaway names are weak ones.</summary>
    public static RuleHit? ScanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (Ransom.IsMatch(name)) return new RuleHit("name-ransom", "ransom-style name", Sev.Critical, "Names like README, DECRYPT or RANSOM are what ransomware leaves behind.", name);
        if (Attack.IsMatch(name)) return new RuleHit("name-attack", "attack-style name", Sev.High, "The name contains a word attackers use for their tools and stolen data.", name);
        if (Throwaway.IsMatch(name)) return new RuleHit("name-throwaway", "throwaway name", Sev.Low, "A temp/test/backup style name on an object created in this window: often a staging table.", name);
        return null;
    }

    /// <summary>Programs that are normally a person at a keyboard, not an application. A web or service login using one is worth a look.</summary>
    public static bool IsInteractiveTool(string? program) =>
        !string.IsNullOrWhiteSpace(program) && Regex.IsMatch(program, @"Management Studio|Azure Data Studio|sqlcmd|osql|DBeaver|Navicat|HeidiSQL|TablePlus|DataGrip|LINQPad|Toad|python|node-mssql|sqlmap|nmap|metasploit|hydra|ncrack|SQLRecon|PowerUpSQL|impacket|Invoke-Sqlcmd|Microsoft Office|Excel|Access", RegexOptions.IgnoreCase, Limit);

    // ------------------------------------------------------------------ injection-prone procedures
    private static readonly Regex DynamicExec = R(@"\bEXEC(UTE)?\s*\(|\bsp_executesql\b|\bEXEC(UTE)?\s+@\w+");
    private static readonly Regex Comments = new(@"--[^\r\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled | RegexOptions.CultureInvariant, Limit);

    /// <summary>
    /// String parameters a routine glues into dynamic SQL without QUOTENAME or sp_executesql parameters: the routine an injected value gets in through.
    /// A heuristic (the value may be checked elsewhere), so the finding asks for a review; <c>QUOTENAME(@p)</c> and <c>REPLACE(@p, ...)</c> are not flagged.
    /// </summary>
    public static List<(string Param, string Snippet)> InjectableParameters(string? definition, IEnumerable<string> stringParams)
    {
        var found = new List<(string, string)>();
        if (string.IsNullOrEmpty(definition)) return found;
        var body = definition.Length > 200_000 ? definition[..200_000] : definition;
        try { body = Comments.Replace(body, " "); } catch (RegexMatchTimeoutException) { /* keep the comments: worst case a false flag */ }
        try { if (!DynamicExec.IsMatch(body)) return found; } catch (RegexMatchTimeoutException) { return found; }
        foreach (var p in stringParams.Where(p => p.StartsWith('@')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var e = Regex.Escape(p);
            var rx = new Regex($@"\+\s*(?:(?:CAST|LTRIM|RTRIM|TRIM|UPPER|LOWER|ISNULL|COALESCE)\s*\(\s*)?{e}(?![\w@#$])|(?<![\w@#$]){e}\s*\+|\bCONCAT\s*\([^;]{{0,400}}?(?<![\w@#$]){e}(?![\w@#$])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
            Match m;
            try { m = rx.Match(body); } catch (RegexMatchTimeoutException) { continue; }
            if (!m.Success) continue;
            // the matched text itself, as written, so the page can highlight it in the routine
            found.Add((p, m.Value.Length > 120 ? m.Value[..120] : m.Value));
        }
        return found;
    }

    // ------------------------------------------------------------------ attack text stored in table data
    /// <summary>Kinds of attack text people paste into input fields. The deep scan counts rows holding them per column and never shows the values.</summary>
    public static readonly (string Kind, string Label, Sev Severity, string[] Likes)[] DataPayloads =
    {
        ("sqli", "SQL injection probes", Sev.High, new[] { "%' or '1'='1%", "%' or 1=1%", "% or 1=1--%", "%' or 'a'='a%", "%';drop %", "%'; drop %", "%union select%", "%union all select%", "%waitfor delay%", "%@@version%", "%information_schema.%", "%xp_cmdshell%", "%convert(int,(select%", "%pg_sleep(%", "%benchmark(%" }),
        ("script", "script / HTML injection", Sev.Medium, new[] { "%<script%", "%javascript:%", "%onerror=%", "%<iframe%", "%document.cookie%" }),
        ("command", "command / path injection", Sev.High, new[] { "%${jndi:%", "%../../../%", "%/etc/passwd%", "%cmd.exe%", "%powershell%" }),
    };

    /// <summary>A LIKE pattern as an N'' literal: quotes doubled, [ and _ made literal; % stays a wildcard.</summary>
    public static string LikeLiteral(string pattern) => "N'" + pattern.Replace("'", "''").Replace("[", "[[]").Replace("_", "[_]") + "'";

    public static string PayloadCondition(string expr, IEnumerable<string> likes) => "(" + string.Join(" OR ", likes.Select(l => expr + " LIKE " + LikeLiteral(l))) + ")";

    private static string Br(string name) => "[" + name.Replace("]", "]]") + "]";

    public const string PayloadMarker = "/* VishAi payload scan */";

    // The exact grammar PayloadScanSql produces. Its LIKE patterns contain xp_cmdshell, UNION SELECT and the like, so a later investigation would find
    // these queries in the plan cache and report them as injection. A text is only recognised as ours when it fits this grammar completely: a
    // SELECT of counts with nothing else in it, so an attacker gains nothing by imitating it. NonBacktracking keeps it linear on any input.
    private static readonly Regex PayloadGrammar = new(
        @"^/\* VishAi payload scan \*/ SELECT COUNT_BIG\(\*\)(, SUM\(CASE WHEN \(x\.c[0-9]+ LIKE N'([^']|'')*'( OR x\.c[0-9]+ LIKE N'([^']|'')*')*\) THEN 1 ELSE 0 END\))+ FROM \(SELECT TOP \([0-9]+\) LOWER\(CAST\(\[([^\]]|\]\])+\] AS nvarchar\(4000\)\)\) AS c[0-9]+(, LOWER\(CAST\(\[([^\]]|\]\])+\] AS nvarchar\(4000\)\)\) AS c[0-9]+)* FROM \[([^\]]|\]\])+\]\.\[([^\]]|\]\])+\]\) x$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // A scan text that a statement source cut short (plan cache and session text are read as LEFT(text, 8000); scans from before the chunking below could
    // be longer). It is ours when everything that is visible fits the grammar: the header, at least one complete SUM item, then the beginning of one more
    // item that stops part-way through a fixed token or inside a LIKE literal. Nothing outside a LIKE literal can be anything but our own fixed text. What
    // lies past the cut was never visible to the statement rules anyway, so recognising the prefix hides nothing they could have seen.
    private static string Prefixes(string fixedText) => "(?:" + string.Join("|", Enumerable.Range(0, fixedText.Length + 1).Select(i => Regex.Escape(fixedText[..i]))) + ")";
    private static readonly Regex TruncatedPayloadGrammar = BuildTruncatedGrammar();
    private static Regex BuildTruncatedGrammar()
    {
        const string Lit = @"N'(?:[^']|'')*'", Like = @"x\.c[0-9]+ LIKE " + Lit;
        const string Item = @", SUM\(CASE WHEN \(" + Like + "(?: OR " + Like + @")*\) THEN 1 ELSE 0 END\)";
        const string Br = @"\[(?:[^\]]|\]\])+\]", BrPart = @"\[(?:[^\]]|\]\])*\]?";
        const string Col = @"LOWER\(CAST\(" + Br + @" AS nvarchar\(4000\)\)\) AS c[0-9]+";
        // the beginning of one more SUM item
        var itemPart = Prefixes(", SUM(CASE WHEN (") + "|" + @", SUM\(CASE WHEN \((?:" + Like + " OR )*(?:" + Prefixes("x.c") + @"|x\.c[0-9]+" + Prefixes(" LIKE N'")
            + @"|x\.c[0-9]+ LIKE N'(?:[^']|'')*'?|" + Like + Prefixes(" OR ") + "|" + Like + Prefixes(") THEN 1 ELSE 0 END") + ")";
        // or the beginning of the FROM part: the column list, then the table
        var colPart = Prefixes("LOWER(CAST(") + @"|LOWER\(CAST\(" + BrPart + @"|LOWER\(CAST\(" + Br + Prefixes(" AS nvarchar(4000))) AS c") + "|" + Col + Prefixes(", ");
        var head = @" FROM \(SELECT TOP \([0-9]+\) ";
        var fromPart = Prefixes(" FROM (SELECT TOP (") + @"| FROM \(SELECT TOP \([0-9]+" + Prefixes(") ")
            + "|" + head + "(?:" + Col + ", )*(?:" + colPart + ")"
            + "|" + head + Col + "(?:, " + Col + ")*(?:" + Prefixes(" FROM ") + "| FROM " + BrPart + "| FROM " + Br + Prefixes(".") + "| FROM " + Br + @"\." + BrPart + "| FROM " + Br + @"\." + Br + Prefixes(") x") + ")";
        return new Regex(@"^/\* VishAi payload scan \*/ SELECT COUNT_BIG\(\*\)(?:" + Item + ")+(?:" + itemPart + "|" + fromPart + ")$",
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>Shortest text a statement source may have cut: shorter texts are complete and must match the full grammar.</summary>
    public const int TruncatedTextMin = 4000;

    /// <summary>How a scan statement starts once the comment in front of it is gone.</summary>
    public const string PayloadBodyStart = "SELECT COUNT_BIG(*), SUM(CASE WHEN (x.c";

    /// <summary>
    /// True when the text is one of this app's deep data scans. Query Store keeps a statement without the comment in front of it, so a scan read from
    /// Query Store has lost the marker (2026-12-30: a scan on wbst_klrt_pr was reported as a critical SQL injection incident). The grammar alone is the
    /// proof: a text that fits it completely only counts rows, whoever sent it, so recognising the marker-less form hides nothing harmful.
    /// </summary>
    public static bool IsPayloadScan(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        text = text.TrimStart();
        if (!text.StartsWith(PayloadMarker, StringComparison.Ordinal))
        {
            if (!text.StartsWith(PayloadBodyStart, StringComparison.Ordinal)) return false;
            text = PayloadMarker + " " + text;
        }
        try { return PayloadGrammar.IsMatch(text) || (text.Length >= TruncatedTextMin && TruncatedPayloadGrammar.IsMatch(text)); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>Longest scan statement: below what every statement source keeps (LEFT(text, 8000)), so the whole text stays recognisable as ours.</summary>
    public const int MaxPayloadScanChars = 7000;

    /// <summary>The columns of one table split into groups whose scan statement stays within <see cref="MaxPayloadScanChars"/> (always at least one column).</summary>
    public static List<List<string>> PayloadScanChunks(string schema, string table, IReadOnlyList<string> columns, int top)
    {
        var chunks = new List<List<string>>(); var cur = new List<string>();
        foreach (var c in columns)
        {
            cur.Add(c);
            if (cur.Count > 1 && PayloadScanSql(schema, table, cur, top).Length > MaxPayloadScanChars) { cur.RemoveAt(cur.Count - 1); chunks.Add(cur); cur = new List<string> { c }; }
        }
        if (cur.Count > 0) chunks.Add(cur);
        return chunks;
    }

    /// <summary>One read-only query per table: how many of the first <paramref name="top"/> rows hold each payload kind, per column.</summary>
    public static string PayloadScanSql(string schema, string table, IReadOnlyList<string> columns, int top)
    {
        var sb = new System.Text.StringBuilder(PayloadMarker + " SELECT COUNT_BIG(*)");
        for (var i = 0; i < columns.Count; i++)
            foreach (var p in DataPayloads) sb.Append(", SUM(CASE WHEN ").Append(PayloadCondition("x.c" + i, p.Likes)).Append(" THEN 1 ELSE 0 END)");
        sb.Append(" FROM (SELECT TOP (").Append(top).Append(") ")
          .Append(string.Join(", ", columns.Select((c, i) => $"LOWER(CAST({Br(c)} AS nvarchar(4000))) AS c{i}")))
          .Append(" FROM ").Append(Br(schema)).Append('.').Append(Br(table)).Append(") x");
        return sb.ToString();
    }

    /// <summary>The query a DBA runs to read the flagged rows themselves (the app never shows them).</summary>
    public static string PayloadReviewSql(string schema, string table, string column, IEnumerable<string> kinds)
    {
        var likes = DataPayloads.Where(p => kinds.Contains(p.Kind)).SelectMany(p => p.Likes);
        return $"SELECT TOP (100) * FROM {Br(schema)}.{Br(table)}\nWHERE {PayloadCondition($"LOWER(CAST({Br(column)} AS nvarchar(4000)))", likes)};";
    }

    // ------------------------------------------------------------------ errors an injection attempt leaves (RING_BUFFER_EXCEPTION)
    /// <summary>Error numbers a probing attacker causes, what each means, and how strongly it points at injection.</summary>
    public static readonly IReadOnlyDictionary<int, (string Meaning, Sev Severity)> ProbeErrors = new Dictionary<int, (string, Sev)>
    {
        [105] = ("unclosed quotation mark: a quote broke out of the application's string", Sev.High),
        [108] = ("ORDER BY position out of range: the classic way to count a query's columns", Sev.High),
        [205] = ("UNION with a different number of columns: UNION SELECT probing", Sev.High),
        [15281] = ("blocked call to xp_cmdshell / OLE automation / ad hoc queries: someone tried to use a disabled feature", Sev.High),
        [245] = ("conversion failed: error-based extraction prints data in this error", Sev.Medium),
        [8114] = ("conversion of a parameter failed", Sev.Low),
        [102] = ("incorrect syntax", Sev.Low),
        [156] = ("incorrect syntax near a keyword", Sev.Low),
        [4145] = ("non-boolean expression where a condition was expected", Sev.Low),
        [207] = ("invalid column name: guessing column names", Sev.Low),
        [229] = ("permission denied on an object", Sev.Medium),
        [230] = ("permission denied on a column", Sev.Medium),
        [262] = ("permission denied in the database (CREATE / ALTER)", Sev.Medium),
        [2812] = ("procedure not found: guessing procedure names", Sev.Low),
    };

    /// <summary>How serious N occurrences of a probe error are: a single syntax error is a typo; dozens are a scanner.</summary>
    public static Sev ProbeSeverity(int error, int count)
    {
        if (!ProbeErrors.TryGetValue(error, out var e)) return Sev.Info;
        if (e.Severity >= Sev.High) return count >= 20 ? Sev.Critical : Sev.High;
        if (e.Severity == Sev.Medium) return count >= 10 ? Sev.High : Sev.Medium;
        return count >= 25 ? Sev.Medium : Sev.Low;
    }

    /// <summary>Parses SQL Server's "Login failed for user 'x'. Reason: ... [CLIENT: 1.2.3.4]" error-log line.</summary>
    public static (string? User, string? Reason, string? Client) ParseLoginFailure(string? line)
    {
        if (string.IsNullOrEmpty(line)) return (null, null, null);
        var m = Regex.Match(line, @"Login failed for user '(?<u>[^']*)'\.?\s*(Reason:\s*(?<r>[^\[]*?))?\s*(\[CLIENT:\s*(?<c>[^\]]*)\])?\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline, Limit);
        return m.Success ? (m.Groups["u"].Value, m.Groups["r"].Success ? m.Groups["r"].Value.Trim().TrimEnd('.') : null, m.Groups["c"].Success ? m.Groups["c"].Value.Trim() : null) : (null, null, null);
    }
}
