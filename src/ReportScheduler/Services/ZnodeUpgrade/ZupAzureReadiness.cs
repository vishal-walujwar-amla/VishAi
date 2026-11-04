using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.ZnodeUpgrade;

/// <summary>
/// One thing in a database that Azure SQL Database does not support. <see cref="Severity"/>: Blocker (fails there or breaks a migration) or Warning
/// (needs a change). <see cref="DropSql"/> removes the object when that is the fix; null when it needs a manual change (data, rewrites).
/// </summary>
public sealed record AzureFinding(string Severity, string Category, string Object, string ObjectType, string Issue, string Fix, string? DropSql, int Order);

/// <summary>Pure rules: what in a module definition or catalog row is not supported in Azure SQL Database. Unit-tested.</summary>
public static class AzureRules
{
    private sealed record Rule(Regex Pattern, string Severity, string Category, string Issue, string Fix, Func<Match, bool>? When = null);

    private static Rule R(string pattern, string sev, string cat, string issue, string fix, Func<Match, bool>? when = null) => new(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled), sev, cat, issue, fix, when);

    // checked on the code only (comments removed, string literals emptied), so a name inside a comment or message is not a finding
    private static readonly Rule[] ModuleRules =
    {
        R(@"\bxp_cmdshell\b", "Blocker", "Operating system", "Uses xp_cmdshell (operating-system commands).", "Remove the call or move the work to an Azure Function / Automation runbook."),
        R(@"\bsp_OA(Create|Method|GetProperty|SetProperty|Destroy|GetErrorInfo|Stop)\b", "Blocker", "OLE Automation", "Uses OLE Automation procedures (sp_OA*).", "Remove the call; do the work in the application or an Azure Function."),
        R(@"(?<![\w@#$])xp_(?!cmdshell\b)\w+", "Blocker", "Extended procedure", "Calls an extended stored procedure (xp_...).", "Remove the call; extended procedures do not exist in Azure SQL Database."),
        R(@"\b(OPENQUERY|OPENDATASOURCE)\s*\(", "Blocker", "Linked server", "Queries a linked server or remote data source.", "Remove it or use elastic query / external tables."),
        R(@"\bOPENROWSET\s*\(\s*BULK\b", "Warning", "File access", "Reads a file with OPENROWSET(BULK ...).", "Only Azure Blob Storage through an external data source is supported."),
        R(@"\bOPENROWSET\s*\((?!\s*BULK\b)", "Blocker", "Linked server", "Queries a remote server with OPENROWSET.", "Remove it or use elastic query / external tables."),
        R(@"\bBULK\s+INSERT\b", "Warning", "File access", "Uses BULK INSERT from a file.", "Only files in Azure Blob Storage (DATA_SOURCE) can be loaded."),
        R(@"\bsp_send_dbmail\b", "Blocker", "Database Mail", "Sends e-mail with Database Mail (sp_send_dbmail).", "Database Mail is not available; send mail from the application or Logic Apps."),
        R(@"\bsp_(start|stop|add|update|delete)_job(step|schedule|server)?\b|\bsp_add_jobstep\b", "Blocker", "SQL Agent", "Uses SQL Server Agent jobs.", "SQL Agent is not available; use Elastic Jobs or Azure Automation."),
        R(@"\bDBCC\s+TRACE(ON|OFF)\b|\bsp_configure\b|\bRECONFIGURE\b", "Blocker", "Server configuration", "Changes server configuration or trace flags.", "Server settings cannot be changed in Azure SQL Database; remove the statement."),
        R(@"\bBEGIN\s+DIALOG\b|\bSEND\s+ON\s+CONVERSATION\b|\bRECEIVE\s+(TOP\s*\(|\*)|\bEND\s+CONVERSATION\b", "Blocker", "Service Broker", "Uses Service Broker messaging.", "Service Broker is not available; use Azure Service Bus or a queue table."),
        R(@"\bEXECUTE\s+AS\s+LOGIN\b|\bEXEC\s+AS\s+LOGIN\b", "Warning", "Security", "Uses EXECUTE AS LOGIN.", "Use EXECUTE AS USER instead."),
        R(@"\b(CREATE|ALTER|DROP)\s+(LOGIN|ENDPOINT|SERVER\s+ROLE|SERVER\s+AUDIT|CREDENTIAL)\b|\bALTER\s+SERVER\s+CONFIGURATION\b|\bON\s+ALL\s+SERVER\b|\bsp_(addlogin|droplogin|grantlogin|revokelogin|denylogin|password|defaultdb|defaultlanguage|addsrvrolemember|dropsrvrolemember|attach_db|attach_single_file_db|detach_db|addumpdevice|dropdevice|addextendedproc|dropextendedproc)\b", "Blocker", "Server level", "Creates or changes server-level objects.", "Server-level objects are managed outside the database in Azure SQL Database."),
        R(@"\bsp_(addlinkedserver|addlinkedsrvlogin|droplinkedsrvlogin|serveroption|addserver|dropserver)\b", "Blocker", "Linked server", "Creates or changes a linked server.", "Linked servers are not available; use elastic query / external tables."),
        R(@"\bsp_(add|drop|alter)message\b", "Blocker", "Custom error messages", "Adds or changes messages in sys.messages.", "Custom messages are not supported; use THROW or RAISERROR with the message text."),
        R(@"\bRAISERROR\s*\(\s*(\d+)", "Warning", "Custom error messages", "Raises a numbered message from sys.messages.", "Custom messages cannot be added in Azure SQL Database; use THROW or RAISERROR with the message text.",
            m => long.TryParse(m.Groups[1].Value, out var id) && id > 50000),
        R(@"\bsp_trace_(create|setevent|setfilter|setstatus|generateevent)\b|\bfn_trace_(gettable|getinfo|geteventinfo|getfilterinfo)\b", "Blocker", "SQL Trace", "Uses SQL Trace (sp_trace_* / fn_trace_*).", "SQL Trace is not available; use a database-scoped Extended Events session."),
        R(@"\b(BACKUP|RESTORE)\s+(DATABASE|LOG|HEADERONLY|FILELISTONLY|VERIFYONLY|LABELONLY)\b", "Blocker", "Backup and restore", "Runs BACKUP or RESTORE.", "Azure SQL Database takes backups itself; use point-in-time restore, a database copy or a BACPAC export."),
        R(@"\b(FROM|TO)\s+FILE\s*=", "Blocker", "File access", "Reads or writes a file on the server (FROM/TO FILE = ...).", "The server's file system is not available; use Azure Blob Storage or Azure Key Vault."),
        R(@"\bsp_execute_external_script\b", "Blocker", "Machine Learning Services", "Runs R or Python inside the database (sp_execute_external_script).", "Not available in Azure SQL Database; run the script in the application or Azure Machine Learning."),
        R(@"\bsp_MSforeach(table|db)\b", "Blocker", "Undocumented procedure", "Uses sp_MSforeachtable / sp_MSforeachdb, which do not exist in Azure SQL Database.", "Loop over sys.tables with a cursor instead."),
        R(@"\bsp_(readerrorlog|cycle_errorlog)\b", "Blocker", "Error log", "Reads or cycles the SQL Server error log.", "There is no error log to read; use Azure diagnostic settings or sys.event_log in master."),
        R(@"\bCREATE\s+EVENT\s+NOTIFICATION\b", "Blocker", "Event notifications", "Creates an event notification (Service Broker based).", "Use a DDL trigger that writes to a table, or Azure Event Grid."),
        R(@"\bDBCC\s+(DROPCLEANBUFFERS|FREESYSTEMCACHE|FREESESSIONCACHE)\b", "Warning", "Server configuration", "Clears server-wide caches.", "Not permitted in Azure SQL Database; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE clears this database's plans."),
    };

    // methods of the built-in xml, hierarchyid, geography and geometry types: "alias.column.value(...)" looks like a three-part name
    // (database.schema.function), so SQL Server records it in sys.sql_expression_dependencies as an ambiguous reference to a "database" named
    // after the alias. These are supported in Azure SQL Database and are never cross-database calls.
    private static readonly HashSet<string> TypeMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "value", "query", "exist", "nodes", "modify",
        "GetAncestor", "GetDescendant", "GetLevel", "GetReparentedValue", "IsDescendantOf", "ToString", "Read", "Write",
        "AsGml", "AsTextZM", "BufferWithCurves", "BufferWithTolerance", "CurveToLineWithTolerance", "EnvelopeAngle", "EnvelopeCenter", "Filter",
        "HasM", "HasZ", "InstanceOf", "IsNull", "IsValidDetailed", "Lat", "Long", "M", "Z", "MakeValid", "MinDbCompatibilityLevel", "NumRings",
        "Reduce", "ReorientObject", "RingN", "ShortestLineTo",
    };

    public static bool IsTypeMethod(string entity) => TypeMethods.Contains(entity) || Regex.IsMatch(entity, "^ST[A-Z]");

    /// <summary>
    /// What a row of sys.sql_expression_dependencies with a server or database part really is: "linked" (a linked server), "cross" (another
    /// database on this server), "unresolved" (an ambiguous name whose first part is not a database here: possibly a call into a database that
    /// lives elsewhere) or null (not a reference outside this database: the current database, tempdb, or a method call on an xml / hierarchyid /
    /// spatial column such as <c>Tbl.Col.value('key[1]', 'varchar(max)')</c> or <c>x.nodes('//filter')</c>).
    /// </summary>
    public static string? ReferenceKind(string? server, string? database, string entity, bool ambiguous, bool databaseExists, string currentDatabase)
    {
        if (ambiguous && IsTypeMethod(entity)) return null;
        if (!string.IsNullOrEmpty(server)) return "linked";
        if (string.IsNullOrEmpty(database) || database.Equals(currentDatabase, StringComparison.OrdinalIgnoreCase) || database.Equals("tempdb", StringComparison.OrdinalIgnoreCase)) return null;
        if (ambiguous && !databaseExists) return "unresolved";
        return "cross";
    }

    /// <summary>Findings for one module (procedure, view, function, trigger).</summary>
    public static List<AzureFinding> ScanModule(string schema, string name, string typeCode, string typeDesc, string? definition)
    {
        var obj = $"{schema}.{name}";
        if (definition is null)
            return new() { new("Warning", "Encrypted", obj, Pretty(typeDesc), "The definition is encrypted, so it could not be checked and cannot be exported to Azure SQL.", "Recreate it without WITH ENCRYPTION, or drop it.", DropFor(schema, name, typeCode), 10) };
        var code = ZupFacts.Code(definition, keepStrings: false);
        var list = new List<AzureFinding>();
        foreach (var r in ModuleRules)
        {
            var m = r.Pattern.Match(code);
            while (m.Success && r.When is not null && !r.When(m)) m = m.NextMatch();
            if (!m.Success) continue;
            var line = code[..m.Index].Count(ch => ch == '\n') + 1;
            list.Add(new(r.Severity, r.Category, obj, Pretty(typeDesc), $"{r.Issue} (line {line}: {m.Value.Trim()})", r.Fix, DropFor(schema, name, typeCode), 10));
        }
        return list;
    }

    /// <summary>A guarded DROP for objects that can simply be removed; null for anything else.</summary>
    public static string? DropFor(string schema, string name, string typeCode)
    {
        var verb = typeCode.Trim() switch
        {
            "P" or "PC" => "PROCEDURE", "V" => "VIEW", "FN" or "IF" or "TF" or "FS" or "FT" => "FUNCTION", "TR" or "TA" => "TRIGGER", "AF" => "AGGREGATE", "SN" => "SYNONYM", _ => null
        };
        if (verb is null) return null;
        var q = $"{ZupText.Quote(schema)}.{ZupText.Quote(name)}";
        return $"IF OBJECT_ID({ZupSql.Lit(q)}) IS NOT NULL DROP {verb} {q};";
    }

    private static string Pretty(string typeDesc) => string.Join(" ", typeDesc.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries)).Replace("sql ", "");

    /// <summary>
    /// The cleanup script for the chosen findings: removable objects in a safe order (modules and synonyms, CLR objects, assemblies, Service Broker,
    /// users), each guarded and in its own batch; findings that need a manual change are listed as comments. Never run by this code itself.
    /// </summary>
    public static string CleanupScript(IEnumerable<AzureFinding> chosen, string database, string user, DateTime utc)
    {
        var all = chosen.ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"-- Azure SQL Database cleanup for {database}");
        sb.AppendLine($"-- Generated by VishAi ZnodeUpgrade on {utc:yyyy-MM-dd HH:mm} UTC for {user}. Review every statement before running it.");
        sb.AppendLine("-- Each object is dropped only if it still exists. Objects that need a manual change are listed at the end.");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.AppendLine("GO");
        foreach (var f in all.Where(f => f.DropSql is not null).GroupBy(f => f.DropSql).Select(g => g.First()).OrderBy(f => f.Order).ThenBy(f => f.Object, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"-- {f.Object} ({f.ObjectType}): {Oneline(f.Issue)}");
            sb.AppendLine(f.DropSql);
            sb.AppendLine("GO");
        }
        var manual = all.Where(f => f.DropSql is null).ToList();
        if (manual.Count > 0)
        {
            sb.AppendLine("-- Needs a manual change (not dropped by this script):");
            foreach (var f in manual) sb.AppendLine($"--   {f.Object} ({f.ObjectType}): {Oneline(f.Issue)} Fix: {Oneline(f.Fix)}");
        }
        return sb.ToString();
    }

    private static string Oneline(string s) => Regex.Replace(s, @"\s+", " ").Replace("*/", "* /");
}

/// <summary>Reads the catalog of one database and applies <see cref="AzureRules"/>. Read-only.</summary>
public static class ZupAzureReadiness
{
    public static async Task<List<AzureFinding>> ScanAsync(SqlConnection c, CancellationToken ct)
    {
        var list = new List<AzureFinding>();
        async Task Each(string sql, Action<SqlDataReader> row)
        {
            try
            {
                await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) row(r);
            }
            catch (SqlException ex) { list.Add(new("Warning", "Not checked", "-", "-", "Part of the check could not run: " + ZupText.Sanitize(ex.Message, 300), "Run the check with a login that can read the catalog (VIEW DEFINITION).", null, 99)); }
        }
        string S(SqlDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetValue(i).ToString()!;

        // modules: procedures, views, functions, triggers (CLR ones are reported below)
        await Each("""
            SELECT SCHEMA_NAME(o.schema_id), o.name, o.type, o.type_desc, m.definition
            FROM sys.objects o LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('P','V','FN','IF','TF','TR')
            """, r => list.AddRange(AzureRules.ScanModule(S(r, 0), S(r, 1), S(r, 2), S(r, 3), r.IsDBNull(4) ? null : r.GetString(4))));

        // references to other databases or linked servers (from the dependency catalog, so names in comments do not count). Method calls on xml,
        // hierarchyid and spatial columns (Tbl.Col.value(...), x.nodes(...)) are recorded there as ambiguous three-part names and are left out.
        await Each("""
            SELECT DISTINCT SCHEMA_NAME(o.schema_id), o.name, o.type, o.type_desc, d.referenced_server_name, d.referenced_database_name,
                   d.referenced_schema_name, d.referenced_entity_name, d.is_ambiguous, CASE WHEN DB_ID(d.referenced_database_name) IS NULL THEN 0 ELSE 1 END, DB_NAME()
            FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id = d.referencing_id
            WHERE o.is_ms_shipped = 0 AND (d.referenced_server_name IS NOT NULL OR (d.referenced_database_name IS NOT NULL AND d.referenced_database_name NOT IN (DB_NAME(), N'tempdb')))
            """, r =>
        {
            var server = S(r, 4); var db = S(r, 5); var entity = S(r, 7);
            var kind = AzureRules.ReferenceKind(server, db, entity, r.GetBoolean(8), S(r, 9) == "1", S(r, 10));
            if (kind is null) return;
            var target = string.Join(".", new[] { server, db, S(r, 6), entity }.SkipWhile(x => x.Length == 0));
            var obj = $"{S(r, 0)}.{S(r, 1)}"; var type = Pretty(S(r, 3)); var drop = AzureRules.DropFor(S(r, 0), S(r, 1), S(r, 2));
            list.Add(kind switch
            {
                "linked" => new("Blocker", "Linked server", obj, type, $"References linked server {server}: {target}.", "Remove the reference or use elastic query / external tables.", drop, 10),
                "unresolved" => new("Warning", "Cross-database", obj, type, $"May call {target} in a database named {db}, which is not on this server.", $"If {db} is a database, move the object into this database or use elastic query; if it is a table alias, nothing to do.", null, 10),
                _ => new("Blocker", "Cross-database", obj, type, $"References another database: {target}.", db.Equals("msdb", StringComparison.OrdinalIgnoreCase) ? "msdb is not available to user code; use Elastic Jobs / Azure Automation." : db.Equals("master", StringComparison.OrdinalIgnoreCase) ? "User code cannot reach master in Azure SQL Database; use the objects of this database." : "Cross-database queries are not supported; move the objects into this database or use elastic query.", drop, 10),
            });
        });

        await Each("""
            SELECT SCHEMA_NAME(schema_id), name, base_object_name FROM sys.synonyms
            WHERE PARSENAME(base_object_name, 4) IS NOT NULL OR (PARSENAME(base_object_name, 3) IS NOT NULL AND PARSENAME(base_object_name, 3) NOT IN (DB_NAME(), N'tempdb'))
            """, r => list.Add(new("Blocker", "Cross-database", $"{S(r, 0)}.{S(r, 1)}", "synonym", $"Points to {S(r, 2)} outside this database.", "Drop it or point it at an object in this database.", AzureRules.DropFor(S(r, 0), S(r, 1), "SN"), 5)));

        // CLR: objects first, then types and assemblies (an assembly cannot be dropped while objects use it)
        await Each("SELECT SCHEMA_NAME(schema_id), name, type, type_desc FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('PC','FS','FT','TA','AF')",
            r => list.Add(new("Blocker", "CLR", $"{S(r, 0)}.{S(r, 1)}", Pretty(S(r, 3)), "CLR code is not supported in Azure SQL Database.", "Rewrite it in T-SQL or move the logic to the application.", AzureRules.DropFor(S(r, 0), S(r, 1), S(r, 2)), 20)));
        await Each("SELECT SCHEMA_NAME(t.schema_id), t.name FROM sys.assembly_types t WHERE t.is_user_defined = 1",
            r => list.Add(new("Blocker", "CLR", $"{S(r, 0)}.{S(r, 1)}", "CLR type", "CLR user-defined types are not supported.", "Replace the type with a built-in data type (columns using it must change first).", $"IF TYPE_ID({ZupSql.Lit(ZupText.Quote(S(r, 0)) + "." + ZupText.Quote(S(r, 1)))}) IS NOT NULL DROP TYPE {ZupText.Quote(S(r, 0))}.{ZupText.Quote(S(r, 1))};", 30)));
        await Each("SELECT name FROM sys.assemblies WHERE is_user_defined = 1",
            r => list.Add(new("Blocker", "CLR", S(r, 0), "assembly", "User CLR assemblies cannot be loaded in Azure SQL Database.", "Drop it after the CLR objects that use it.", $"IF EXISTS (SELECT 1 FROM sys.assemblies WHERE name = {ZupSql.Lit(S(r, 0))}) DROP ASSEMBLY {ZupText.Quote(S(r, 0))};", 40)));

        // Service Broker: services, then queues, contracts and message types
        await Each("SELECT name FROM sys.services WHERE name NOT LIKE N'http://schemas.microsoft.com/SQL/%'",
            r => list.Add(new("Blocker", "Service Broker", S(r, 0), "broker service", "Service Broker is not available.", "Use Azure Service Bus or a queue table.", $"IF EXISTS (SELECT 1 FROM sys.services WHERE name = {ZupSql.Lit(S(r, 0))}) DROP SERVICE {ZupText.Quote(S(r, 0))};", 50)));
        await Each("SELECT SCHEMA_NAME(schema_id), name FROM sys.service_queues WHERE is_ms_shipped = 0",
            r => list.Add(new("Blocker", "Service Broker", $"{S(r, 0)}.{S(r, 1)}", "broker queue", "Service Broker queues are not available.", "Use Azure Service Bus or a queue table.", $"IF OBJECT_ID({ZupSql.Lit(ZupText.Quote(S(r, 0)) + "." + ZupText.Quote(S(r, 1)))}) IS NOT NULL DROP QUEUE {ZupText.Quote(S(r, 0))}.{ZupText.Quote(S(r, 1))};", 55)));
        await Each("SELECT name FROM sys.service_contracts WHERE name NOT LIKE N'http://schemas.microsoft.com/SQL/%' AND name <> N'DEFAULT'",
            r => list.Add(new("Blocker", "Service Broker", S(r, 0), "broker contract", "Service Broker contracts are not available.", "Drop it after the services that use it.", $"IF EXISTS (SELECT 1 FROM sys.service_contracts WHERE name = {ZupSql.Lit(S(r, 0))}) DROP CONTRACT {ZupText.Quote(S(r, 0))};", 60)));
        await Each("SELECT name FROM sys.service_message_types WHERE name NOT LIKE N'http://schemas.microsoft.com/SQL/%' AND name <> N'DEFAULT'",
            r => list.Add(new("Blocker", "Service Broker", S(r, 0), "broker message type", "Service Broker message types are not available.", "Drop it after the contracts that use it.", $"IF EXISTS (SELECT 1 FROM sys.service_message_types WHERE name = {ZupSql.Lit(S(r, 0))}) DROP MESSAGE TYPE {ZupText.Quote(S(r, 0))};", 65)));

        // storage features: data is involved, so never dropped by a script
        await Each("SELECT DISTINCT SCHEMA_NAME(t.schema_id), t.name, CASE WHEN t.is_filetable = 1 THEN 1 ELSE 0 END FROM sys.tables t LEFT JOIN sys.columns c ON c.object_id = t.object_id AND c.is_filestream = 1 WHERE t.is_filetable = 1 OR c.column_id IS NOT NULL",
            r => list.Add(new("Blocker", "FILESTREAM", $"{S(r, 0)}.{S(r, 1)}", S(r, 2) == "1" ? "FileTable" : "table", "FILESTREAM / FileTable data is not supported.", "Move the files to Azure Blob Storage and keep a link column.", null, 70)));
        await Each("SELECT DISTINCT fg.name FROM sys.filegroups fg JOIN sys.indexes i ON i.data_space_id = fg.data_space_id WHERE fg.name <> N'PRIMARY' AND fg.type = 'FG'",
            r => list.Add(new("Warning", "Filegroups", S(r, 0), "filegroup", "Azure SQL Database has only the PRIMARY filegroup; tables and indexes on this one move to PRIMARY.", "Nothing to drop: check partition schemes and ON clauses in your scripts.", null, 75)));

        // database settings that do not exist in Azure SQL Database
        await Each("SELECT compatibility_level, CAST(is_trustworthy_on AS int), CAST(is_db_chaining_on AS int), DB_NAME() FROM sys.databases WHERE database_id = DB_ID()", r =>
        {
            var db = S(r, 3);
            if (int.TryParse(S(r, 0), out var level) && level < 100)
                list.Add(new("Blocker", "Database settings", db, "database", $"Compatibility level {level}; Azure SQL Database supports 100 and above.", "Raise the compatibility level (ALTER DATABASE ... SET COMPATIBILITY_LEVEL) and test before migrating.", null, 95));
            if (S(r, 1) == "1")
                list.Add(new("Warning", "Database settings", db, "database", "TRUSTWORTHY is ON; Azure SQL Database always runs with it OFF.", "Make sure nothing depends on it (EXTERNAL_ACCESS / UNSAFE assemblies, EXECUTE AS reaching other databases).", null, 95));
            if (S(r, 2) == "1")
                list.Add(new("Warning", "Database settings", db, "database", "Cross-database ownership chaining is ON; it is not available in Azure SQL Database.", "Nothing to change in this database; code that relied on it to reach other databases must move here.", null, 95));
        });

        // In-Memory OLTP exists only in the Premium and Business Critical tiers
        await Each("SELECT SCHEMA_NAME(schema_id), name FROM sys.tables WHERE is_memory_optimized = 1",
            r => list.Add(new("Warning", "In-Memory OLTP", $"{S(r, 0)}.{S(r, 1)}", "memory-optimized table", "Memory-optimized tables need the Premium or Business Critical tier.", "Choose one of those tiers, or convert the table to a disk-based table before migrating.", null, 80)));

        // auditing is configured on the Azure server, not with audit specifications
        await Each("SELECT name FROM sys.database_audit_specifications",
            r => list.Add(new("Warning", "Auditing", S(r, 0), "database audit specification", "Database audit specifications are not supported.", "Turn on Azure SQL auditing for the server or database instead.", null, 85)));

        // SQL users that belong to a server login: the login must exist in master of the Azure server (same SID), or the user becomes contained
        await Each("SELECT name FROM sys.database_principals WHERE type = 'S' AND principal_id > 4 AND authentication_type = 1 AND name NOT LIKE N'##%'",
            r => list.Add(new("Warning", "Security", S(r, 0), "SQL user with login", "Belongs to a server login, which does not move with the database.", "Create the login in master of the Azure server with the same SID, or turn the user into a contained user (CREATE USER ... WITH PASSWORD).", null, 90)));

        // Windows logins cannot exist there
        await Each("SELECT name FROM sys.database_principals WHERE type IN ('U','G') AND principal_id > 4 AND name NOT LIKE N'NT %' AND name NOT LIKE N'##%'",
            r => list.Add(new("Warning", "Security", S(r, 0), "Windows user", "Windows users cannot exist in Azure SQL Database.", "Recreate it as a Microsoft Entra user (CREATE USER ... FROM EXTERNAL PROVIDER). Dropping fails if it owns a schema.", $"IF DATABASE_PRINCIPAL_ID({ZupSql.Lit(S(r, 0))}) IS NOT NULL DROP USER {ZupText.Quote(S(r, 0))};", 90)));

        // one finding per object and problem; blockers first
        return list.GroupBy(f => (f.Object, f.Category, f.Issue)).Select(g => g.First())
            .OrderBy(f => f.Severity == "Blocker" ? 0 : 1).ThenBy(f => f.Category).ThenBy(f => f.Object, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Pretty(string typeDesc) => string.Join(" ", typeDesc.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries)).Replace("sql ", "");

    public static string Json(List<AzureFinding> f) => JsonSerializer.Serialize(f, ZupText.Json);
    public static List<AzureFinding> Parse(string json) { try { return JsonSerializer.Deserialize<List<AzureFinding>>(json, ZupText.Json) ?? new(); } catch (JsonException) { return new(); } }
}
