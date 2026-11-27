namespace ReportScheduler.Services.Monitoring.Actions;

/// <summary>
/// Logins, database users, roles and permissions ("Users &amp; roles" page). Every action goes through the same preview, confirm, Allow-changes gate
/// and audit as the other DBA actions, and needs the permission <c>dba.security</c> (checked in <see cref="DbaApi"/>).
/// Passwords are never part of the T-SQL text: the statement is built with QUOTENAME(@password) and run with @password as a parameter, so the
/// preview, the stored run, the audit log and the Hangfire job never contain it.
/// </summary>
public static partial class DbaActions
{
    public const string UsersCategory = "Users & roles";

    // Properties, not fields: the catalog (in the other part of this partial class) is built during type initialisation, and the order of
    // static field initialisers across files is not defined.
    private static string[] ProtectedLogins => new[] { "sa" };
    private static string[] FixedDbRoles => new[] { "db_owner", "db_securityadmin", "db_accessadmin", "db_backupoperator", "db_ddladmin", "db_datawriter", "db_datareader", "db_denydatawriter", "db_denydatareader", "public" };
    private static string[] SystemUsers => new[] { "dbo", "guest", "INFORMATION_SCHEMA", "sys", "public" };
    private static string[] ServerRoles => new[] { "sysadmin", "securityadmin", "serveradmin", "setupadmin", "processadmin", "diskadmin", "dbcreator", "bulkadmin" };
    private static string[] AccessChoices => new[] { "(no role)", "db_datareader", "db_datawriter", "db_datareader + db_datawriter", "db_ddladmin", "db_owner" };
    private static string[] Perms => new[] { "SELECT", "INSERT", "UPDATE", "DELETE", "EXECUTE", "VIEW DEFINITION", "ALTER", "REFERENCES", "CONTROL", "CREATE TABLE", "CREATE VIEW", "CREATE PROCEDURE", "CREATE FUNCTION", "SHOWPLAN", "VIEW DATABASE STATE", "CONNECT" };
    private static string[] DatabaseOnlyPerms => new[] { "CREATE TABLE", "CREATE VIEW", "CREATE PROCEDURE", "CREATE FUNCTION", "SHOWPLAN", "VIEW DATABASE STATE", "CONNECT" };

    private const string PasswordNote = "-- @password is sent as a parameter: it is not part of this text and is never stored. To run this in SSMS, first: DECLARE @password nvarchar(128) = N'...';";

    /// <summary>A principal name (login, user, role): 1-128 characters, no control characters; refuses the ## internal ones.</summary>
    internal static string Principal(ActionInput i, string key, string what)
    {
        var v = i.Text(key, 128);
        if (v.StartsWith("##", StringComparison.Ordinal)) throw new ActionValidationException($"{what} names starting with ## are internal to SQL Server.");
        return v;
    }

    /// <summary>"EXEC sys.sp_executesql" of a statement whose password part is QUOTENAME(@password): the text never contains the password.</summary>
    internal static string WithPassword(string before, string after) =>
        $"DECLARE @stmt nvarchar(max) = {Sql.Lit(before)} + QUOTENAME(@password, N'''') + {Sql.Lit(after)};\nEXEC sys.sp_executesql @stmt;";

    private static string[] AccessRoles(string access) => access == "(no role)" ? Array.Empty<string>() : access.Split(" + ");

    internal static ActionPlan LoginCreate(ActionInput i)
    {
        var name = Principal(i, "login", "Login");
        var kind = i.Choice("kind", "SQL login", "Windows login", "Microsoft Entra");
        var defDb = i.Text("default_database", 128, required: false);
        var azure = i.Platform == SqlPlatform.AzureDb;
        switch (kind)
        {
            case "Windows login":
                if (i.Platform != SqlPlatform.OnPrem) throw new ActionValidationException("Windows logins exist only on SQL Server (not on Managed Instance or Azure SQL). Use Microsoft Entra there.");
                if (!name.Contains('\\')) throw new ActionValidationException("A Windows login looks like DOMAIN\\name.");
                return new ActionPlan($"CREATE LOGIN {Sql.Q(name)} FROM WINDOWS{(defDb.Length > 0 ? " WITH DEFAULT_DATABASE = " + Sql.Q(defDb) : "")};", "master", 60, $"Create Windows login {name}");
            case "Microsoft Entra":
                if (i.Platform == SqlPlatform.OnPrem) throw new ActionValidationException("Microsoft Entra logins need Azure SQL Managed Instance or Azure SQL Database.");
                return new ActionPlan($"CREATE LOGIN {Sql.Q(name)} FROM EXTERNAL PROVIDER;", "master", 60, $"Create Entra login {name}",
                    new[] { "The server needs a Microsoft Entra administrator, and the user or group must exist in the tenant." });
        }
        var pw = i.Secret("password");
        if (azure)   // Azure SQL Database: logins live in master and take a password only
            return new ActionPlan(PasswordNote + "\n" + WithPassword($"CREATE LOGIN {Sql.Q(name)} WITH PASSWORD = ", ";"), "master", 60, $"Create SQL login {name}",
                new[] { "Next, create a user for it in each database that it should open (Database users › New user)." }) { Parameters = new Dictionary<string, string> { ["password"] = pw } };
        var policy = i.Bool("check_policy", true); var expiry = i.Bool("check_expiration", false); var mustChange = i.Bool("must_change", false);
        if (mustChange && (!policy || !expiry)) throw new ActionValidationException("'Must change at first sign-in' needs both the password policy and expiration switched on.");
        var after = (mustChange ? " MUST_CHANGE" : "") + (defDb.Length > 0 ? ", DEFAULT_DATABASE = " + Sql.Q(defDb) : "") + $", CHECK_POLICY = {(policy ? "ON" : "OFF")}, CHECK_EXPIRATION = {(expiry ? "ON" : "OFF")};";
        return new ActionPlan(PasswordNote + "\n" + WithPassword($"CREATE LOGIN {Sql.Q(name)} WITH PASSWORD = ", after), "master", 60, $"Create SQL login {name}",
            policy ? null : new[] { "The Windows password policy is off for this login: weak passwords are accepted and it is never locked out." }) { Parameters = new Dictionary<string, string> { ["password"] = pw } };
    }

    internal static ActionPlan LoginPassword(ActionInput i)
    {
        var name = Principal(i, "login", "Login");
        var pw = i.Secret("password");
        var azure = i.Platform == SqlPlatform.AzureDb;
        var unlock = !azure && i.Bool("unlock", false); var mustChange = !azure && i.Bool("must_change", false);
        var sql = PasswordNote + "\n" + $"IF NOT EXISTS (SELECT 1 FROM sys.sql_logins WHERE name = {Sql.Lit(name)}) THROW 50010, N'There is no SQL login with that name (Windows and Entra logins have no password here).', 1;\n" +
            WithPassword($"ALTER LOGIN {Sql.Q(name)} WITH PASSWORD = ", (mustChange ? " MUST_CHANGE, CHECK_POLICY = ON, CHECK_EXPIRATION = ON" : "") + (unlock ? " UNLOCK" : "") + ";");
        return new ActionPlan(sql, "master", 60, $"Reset the password of {name}{(unlock ? " and unlock it" : "")}") { Parameters = new Dictionary<string, string> { ["password"] = pw } };
    }

    internal static ActionPlan LoginDrop(ActionInput i)
    {
        var name = Principal(i, "login", "Login");
        if (ProtectedLogins.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith(@"NT SERVICE\", StringComparison.OrdinalIgnoreCase) || name.StartsWith(@"NT AUTHORITY\", StringComparison.OrdinalIgnoreCase))
            throw new ActionValidationException($"'{name}' is a built-in login: disable it instead of dropping it.");
        var lit = Sql.Lit(name);
        return new ActionPlan(
            $"IF SUSER_SNAME() = {lit} THROW 50011, N'This is the login VishAi uses on this server: it cannot drop itself.', 1;\n" +
            $"IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE login_name = {lit}) THROW 50012, N'The login has open sessions. Disable it, end the sessions, then drop it.', 1;\n" +
            $"DROP LOGIN {Sql.Q(name)};", "master", 60, $"Drop login {name}",
            new[] { "Database users that belong to this login stay behind as orphaned users: drop them or link them to another login." });
    }

    internal static ActionPlan ServerRole(ActionInput i)
    {
        var name = Principal(i, "login", "Login");
        var role = i.Choice("role", ServerRoles); var op = i.Choice("operation", "ADD", "DROP");
        var guard = op == "DROP" ? $"IF SUSER_SNAME() = {Sql.Lit(name)} THROW 50013, N'VishAi will not remove its own login from a server role.', 1;\n" : "";
        return new ActionPlan(guard + $"ALTER SERVER ROLE {Sql.Q(role)} {op} MEMBER {Sql.Q(name)};", "master", 60, $"{(op == "ADD" ? "Add" : "Remove")} {name} {(op == "ADD" ? "to" : "from")} server role {role}",
            op == "ADD" && role is "sysadmin" or "securityadmin" or "serveradmin" or "setupadmin" ? new[] { $"{role} gives control of the whole server (and of every database). Prefer database roles." } : null);
    }

    internal static ActionPlan UserCreate(ActionInput i)
    {
        var db = i.Database(); var user = Principal(i, "user", "User");
        if (SystemUsers.Contains(user, StringComparer.OrdinalIgnoreCase)) throw new ActionValidationException($"'{user}' is a built-in user.");
        var kind = i.Choice("kind", "For a login", "Without login", "Contained (with password)", "Microsoft Entra");
        var schema = i.Text("default_schema", 128, required: false); if (schema.Length == 0) schema = "dbo";
        var access = i.Choice("access", AccessChoices);
        var extra = i.Text("extra_role", 128, required: false);
        if (extra.Equals("public", StringComparison.OrdinalIgnoreCase)) throw new ActionValidationException("Every user is already in public.");
        Dictionary<string, string>? prm = null;
        string create;
        switch (kind)
        {
            case "For a login":
            {
                var login = i.Text("login", 128, required: false); if (login.Length == 0) login = user;
                create = $"CREATE USER {Sql.Q(user)} FOR LOGIN {Sql.Q(login)} WITH DEFAULT_SCHEMA = {Sql.Q(schema)};";
                break;
            }
            case "Without login": create = $"CREATE USER {Sql.Q(user)} WITHOUT LOGIN WITH DEFAULT_SCHEMA = {Sql.Q(schema)};"; break;
            case "Microsoft Entra":
                if (i.Platform == SqlPlatform.OnPrem) throw new ActionValidationException("Microsoft Entra users need Azure SQL Managed Instance or Azure SQL Database.");
                create = $"CREATE USER {Sql.Q(user)} FROM EXTERNAL PROVIDER WITH DEFAULT_SCHEMA = {Sql.Q(schema)};"; break;
            default:
                prm = new Dictionary<string, string> { ["password"] = i.Secret("password") };
                create = PasswordNote + "\n" + WithPassword($"CREATE USER {Sql.Q(user)} WITH PASSWORD = ", $", DEFAULT_SCHEMA = {Sql.Q(schema)};"); break;
        }
        var roles = AccessRoles(access).Concat(extra.Length > 0 ? new[] { extra } : Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sb = new System.Text.StringBuilder("SET XACT_ABORT ON;\nBEGIN TRANSACTION;\n").Append(create).Append('\n');
        foreach (var r in roles) sb.Append($"ALTER ROLE {Sql.Q(r)} ADD MEMBER {Sql.Q(user)};\n");
        sb.Append("COMMIT;");
        var warn = new List<string>();
        if (roles.Contains("db_owner", StringComparer.OrdinalIgnoreCase)) warn.Add("db_owner can do anything in the database, including dropping it.");
        if (kind == "Contained (with password)" && i.Platform != SqlPlatform.AzureDb) warn.Add("On SQL Server and Managed Instance a user with a password needs a contained database (CONTAINMENT = PARTIAL).");
        return new ActionPlan(sb.ToString(), db, 60, $"{db}: create user {user}{(roles.Count > 0 ? " in " + string.Join(", ", roles) : "")}", warn.Count > 0 ? warn.ToArray() : null) { Parameters = prm };
    }

    internal static ActionPlan UserDrop(ActionInput i)
    {
        var db = i.Database(); var user = Principal(i, "user", "User");
        if (SystemUsers.Contains(user, StringComparer.OrdinalIgnoreCase)) throw new ActionValidationException($"'{user}' is a built-in user and cannot be dropped.");
        var lit = Sql.Lit(user);
        return new ActionPlan(
            $"IF USER_NAME() = {lit} THROW 50014, N'This is the user VishAi works as in this database: it cannot drop itself.', 1;\n" +
            $"IF EXISTS (SELECT 1 FROM sys.schemas WHERE principal_id = DATABASE_PRINCIPAL_ID({lit})) THROW 50015, N'The user owns a schema. Give the schema another owner first (ALTER AUTHORIZATION ON SCHEMA::name TO dbo).', 1;\n" +
            $"DROP USER {Sql.Q(user)};", db, 60, $"{db}: drop user {user}", new[] { "The login (if any) stays; it just cannot open this database any more." });
    }

    internal static ActionPlan RoleMember(ActionInput i)
    {
        var db = i.Database(); var member = Principal(i, "user", "User"); var role = Principal(i, "role", "Role");
        if (role.Equals("public", StringComparison.OrdinalIgnoreCase)) throw new ActionValidationException("Membership of public cannot be changed.");
        var op = i.Choice("operation", "ADD", "DROP");
        return new ActionPlan($"ALTER ROLE {Sql.Q(role)} {op} MEMBER {Sql.Q(member)};", db, 60, $"{db}: {(op == "ADD" ? "add" : "remove")} {member} {(op == "ADD" ? "to" : "from")} {role}",
            op == "ADD" && role is "db_owner" or "db_securityadmin" or "db_accessadmin" ? new[] { $"{role} gives very wide control of the database." } : null);
    }

    internal static ActionPlan RoleCreate(ActionInput i)
    {
        var db = i.Database(); var role = Principal(i, "role", "Role");
        if (FixedDbRoles.Contains(role, StringComparer.OrdinalIgnoreCase) || SystemUsers.Contains(role, StringComparer.OrdinalIgnoreCase)) throw new ActionValidationException($"'{role}' is a built-in name.");
        var owner = i.Text("owner", 128, required: false); if (owner.Length == 0) owner = "dbo";
        return new ActionPlan($"CREATE ROLE {Sql.Q(role)} AUTHORIZATION {Sql.Q(owner)};", db, 60, $"{db}: create role {role}",
            new[] { "A new role has no permissions: grant them next (Roles & permissions › Grant)." });
    }

    internal static ActionPlan RoleDrop(ActionInput i)
    {
        var db = i.Database(); var role = Principal(i, "role", "Role");
        if (FixedDbRoles.Contains(role, StringComparer.OrdinalIgnoreCase)) throw new ActionValidationException($"'{role}' is a fixed database role and cannot be dropped.");
        var lit = Sql.Lit(role);
        return new ActionPlan(
            $"IF DATABASE_PRINCIPAL_ID({lit}) IS NULL THROW 50016, N'There is no role with that name in this database.', 1;\n" +
            $"IF EXISTS (SELECT 1 FROM sys.database_role_members WHERE role_principal_id = DATABASE_PRINCIPAL_ID({lit})) THROW 50017, N'The role still has members. Remove them first.', 1;\n" +
            $"DROP ROLE {Sql.Q(role)};", db, 60, $"{db}: drop role {role}", new[] { "Every permission granted to the role goes with it." });
    }

    internal static ActionPlan Permission(ActionInput i)
    {
        var db = i.Database();
        var op = i.Choice("operation", "GRANT", "DENY", "REVOKE");
        var perm = i.Choice("permission", Perms);
        var scope = i.Choice("scope", "Database", "Schema", "Object");
        var who = Principal(i, "principal", "User or role");
        if (who is "dbo" or "sys" or "INFORMATION_SCHEMA") throw new ActionValidationException($"Permissions of '{who}' cannot be changed.");
        if (scope != "Database" && DatabaseOnlyPerms.Contains(perm)) throw new ActionValidationException($"{perm} is a database-wide permission: choose the scope Database.");
        var on = scope switch
        {
            "Schema" => $" ON SCHEMA::{Sql.Q(SchemaOf(i))}",
            "Object" => $" ON OBJECT::{Sql.Q(SchemaOf(i))}.{Sql.Q(i.Text("object", 128))}",
            _ => ""
        };
        var grantOption = op == "GRANT" && i.Bool("with_grant", false);
        var sql = $"{op} {perm}{on} {(op == "REVOKE" ? "FROM" : "TO")} {Sql.Q(who)}{(grantOption ? " WITH GRANT OPTION" : "")}{(op == "REVOKE" ? " CASCADE" : "")};";
        var target = scope == "Database" ? "the database" : on.Trim();
        var warn = new List<string>();
        if (perm == "CONTROL" && scope == "Database" && op == "GRANT") warn.Add("CONTROL on the database is the same as owning it.");
        if (who.Equals("public", StringComparison.OrdinalIgnoreCase) && op == "GRANT") warn.Add("public is every user of the database.");
        if (op == "DENY") warn.Add("DENY wins over every GRANT, also those given through roles (except for db_owner members).");
        return new ActionPlan(sql, db, 60, $"{db}: {op} {perm} on {target} {(op == "REVOKE" ? "from" : "to")} {who}", warn.Count > 0 ? warn.ToArray() : null);
    }
    private static string SchemaOf(ActionInput i) { var s = i.Text("schema", 128, required: false); return s.Length == 0 ? "dbo" : s; }

    /// <summary>One login and the same user + access in several databases of a SQL Server or Managed Instance, in one transaction.</summary>
    internal static ActionPlan Onboard(ActionInput i)
    {
        var login = Principal(i, "login", "Login");
        var mode = i.Choice("login_kind", "Existing login", "New SQL login", "New Windows login");
        var dbs = i.Text("databases", 4000).Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (dbs.Count == 0) throw new ActionValidationException("Name at least one database.");
        if (dbs.Count > 30) throw new ActionValidationException("At most 30 databases at once.");
        if (dbs.Any(d => d.Length > 128 || d.Any(char.IsControl))) throw new ActionValidationException("A database name is not valid.");
        if (dbs.Any(d => d is "master" or "model" or "msdb" or "tempdb")) throw new ActionValidationException("System databases are not offered here.");
        var access = i.Choice("access", AccessChoices);
        var schema = i.Text("default_schema", 128, required: false); if (schema.Length == 0) schema = "dbo";
        Dictionary<string, string>? prm = null;
        var sb = new System.Text.StringBuilder();
        if (mode == "New SQL login") { prm = new() { ["password"] = i.Secret("password") }; sb.AppendLine(PasswordNote); }
        sb.AppendLine("SET XACT_ABORT ON;");
        foreach (var d in dbs) sb.AppendLine($"IF DB_ID({Sql.Lit(d)}) IS NULL THROW 50018, {Sql.Lit("There is no database " + d + " on this server.")}, 1;");
        sb.AppendLine("BEGIN TRANSACTION;");
        var lit = Sql.Lit(login);
        switch (mode)
        {
            case "Existing login": sb.AppendLine($"IF SUSER_ID({lit}) IS NULL THROW 50019, N'There is no login with that name.', 1;"); break;
            case "New Windows login":
                if (i.Platform != SqlPlatform.OnPrem) throw new ActionValidationException("Windows logins exist only on SQL Server.");
                if (!login.Contains('\\')) throw new ActionValidationException("A Windows login looks like DOMAIN\\name.");
                sb.AppendLine($"IF SUSER_ID({lit}) IS NULL CREATE LOGIN {Sql.Q(login)} FROM WINDOWS;"); break;
            default:
                sb.AppendLine($"IF SUSER_ID({lit}) IS NULL\nBEGIN\n    " + WithPassword($"CREATE LOGIN {Sql.Q(login)} WITH PASSWORD = ", ", CHECK_POLICY = ON;").Replace("\n", "\n    ") + "\nEND;"); break;
        }
        var inner = new System.Text.StringBuilder($"IF DATABASE_PRINCIPAL_ID({lit}) IS NULL CREATE USER {Sql.Q(login)} FOR LOGIN {Sql.Q(login)} WITH DEFAULT_SCHEMA = {Sql.Q(schema)};");
        foreach (var r in AccessRoles(access)) inner.Append($" ALTER ROLE {Sql.Q(r)} ADD MEMBER {Sql.Q(login)};");
        foreach (var d in dbs) sb.AppendLine($"EXEC {Sql.Q(d)}.sys.sp_executesql {Sql.Lit(inner.ToString())};");
        sb.Append("COMMIT;");
        return new ActionPlan(sb.ToString(), "master", 120, $"{login}: access{(access == "(no role)" ? "" : " as " + access)} to {dbs.Count} database(s)",
            access == "db_owner" ? new[] { "db_owner can do anything in those databases, including dropping them." } : null) { Parameters = prm };
    }

    private static IEnumerable<ActionDef> SecurityCatalog()
    {
        var pw = new ActionParam("password", "Password", ParamType.Secret, false, Help: "Sent to the server as a parameter. It is never shown again, stored or written to the audit log.");
        var access = new ActionParam("access", "Access", ParamType.Select, true, "(no role)", AccessChoices);
        ActionParam P(string key, string label, bool req = true, string? def = null, string? help = null) => new(key, label, ParamType.Text, req, def, Help: help);
        ActionParam S(string key, string label, string def, params string[] opts) => new(key, label, ParamType.Select, true, def, opts);
        return new ActionDef[]
        {
            new("sec_login_create", "Create a login", UsersCategory, "A server login: SQL (password), Windows (DOMAIN\\name, SQL Server only) or Microsoft Entra (Managed Instance, Azure SQL).",
                new[] { P("login", "Login name"), S("kind", "Kind", "SQL login", "SQL login", "Windows login", "Microsoft Entra"), pw, P("default_database", "Default database", false),
                    new ActionParam("check_policy", "Enforce the Windows password policy", ParamType.Bool, false, "true"), new ActionParam("check_expiration", "Password expires", ParamType.Bool, false, "false"),
                    new ActionParam("must_change", "Must change the password at first sign-in", ParamType.Bool, false, "false") }, false, false, All, LoginCreate),
            new("sec_login_password", "Reset a login's password", UsersCategory, "Sets a new password for a SQL login and can unlock it.",
                new[] { P("login", "Login name"), pw, new ActionParam("unlock", "Unlock the login", ParamType.Bool, false, "true"), new ActionParam("must_change", "Must change it at next sign-in", ParamType.Bool, false, "false") }, false, false, All, LoginPassword),
            new("sec_login_drop", "Drop a login", UsersCategory, "Removes a server login. Its database users stay behind (orphaned). Refused for sa, built-in logins, logins with open sessions and the login VishAi uses.",
                new[] { P("login", "Login name") }, false, true, All, LoginDrop),
            new("sec_server_role", "Add or remove a server role member", UsersCategory, "Server-wide roles such as sysadmin or dbcreator. Prefer database roles where you can.",
                new[] { P("login", "Login name"), S("role", "Server role", "dbcreator", ServerRoles), S("operation", "Operation", "ADD", "ADD", "DROP") }, false, true, Server, ServerRole),
            new("sec_user_create", "Create a database user", UsersCategory, "A user for a login, without a login, contained with its own password, or for a Microsoft Entra identity; optionally placed in roles at once.",
                new[] { Db(), P("user", "User name"), S("kind", "Kind", "For a login", "For a login", "Without login", "Contained (with password)", "Microsoft Entra"),
                    P("login", "Login (empty = same as the user name)", false), pw, P("default_schema", "Default schema", false, "dbo"), access, P("extra_role", "Also add to role (optional)", false) }, true, false, All, UserCreate),
            new("sec_user_drop", "Drop a database user", UsersCategory, "Removes a user from a database. Refused for built-in users, users that own a schema, and the user VishAi works as.",
                new[] { Db(), P("user", "User name") }, true, true, All, UserDrop),
            new("sec_role_member", "Add or remove a role member", UsersCategory, "Puts a user (or role) into a fixed or custom database role, or takes it out.",
                new[] { Db(), P("user", "User or role"), P("role", "Role", true, "db_datareader"), S("operation", "Operation", "ADD", "ADD", "DROP") }, true, false, All, RoleMember),
            new("sec_role_create", "Create a database role", UsersCategory, "A custom role to collect permissions (for example app_reader). Grant permissions to it, then add users.",
                new[] { Db(), P("role", "Role name"), P("owner", "Owner", false, "dbo") }, true, false, All, RoleCreate),
            new("sec_role_drop", "Drop a database role", UsersCategory, "Removes a custom role and its permissions. Refused for fixed roles and roles that still have members.",
                new[] { Db(), P("role", "Role name") }, true, true, All, RoleDrop),
            new("sec_permission", "Grant, deny or revoke a permission", UsersCategory, "On the whole database, a schema or one object (table, view, procedure, function).",
                new[] { Db(), S("operation", "Operation", "GRANT", "GRANT", "DENY", "REVOKE"), S("permission", "Permission", "SELECT", Perms), S("scope", "On", "Schema", "Database", "Schema", "Object"),
                    P("schema", "Schema", false, "dbo"), P("object", "Object (for On = Object)", false), P("principal", "To user or role"), new ActionParam("with_grant", "With grant option", ParamType.Bool, false, "false") }, true, false, All, Permission),
            new("sec_onboard", "Give a login access to several databases", UsersCategory, "Creates the login if needed, then the same user and access in each database you list, in one transaction (SQL Server and Managed Instance).",
                new[] { P("login", "Login name"), S("login_kind", "Login", "Existing login", "Existing login", "New SQL login", "New Windows login"), pw,
                    P("databases", "Databases (comma separated)", help: "At most 30; system databases are not offered."), access, P("default_schema", "Default schema", false, "dbo") }, false, false, Server, Onboard),
        };
    }
}
