namespace ReportScheduler.Services.Monitoring.Actions;

/// <summary>
/// Read side of the "Users &amp; roles" page: logins, database users, roles and explicit permissions of one instance. Fixed read-only catalog queries
/// (the only user input is which database to connect to). Changes go through the DBA action path (<see cref="DbaActions.UsersCategory"/>).
/// Access: administrators and custom roles with <c>dba.security</c> (built-in Viewers and Operators are refused by the middleware).
/// </summary>
public static class SecurityApi
{
    // Server logins. LOGINPROPERTY gives lock state and the date the password was set; server roles are listed per login.
    internal const string LoginsSql = """
        SELECT sp.name, sp.type_desc AS kind, sp.is_disabled AS disabled, sp.default_database_name AS default_database,
               CAST(LOGINPROPERTY(sp.name, 'IsLocked') AS int) AS locked, CAST(LOGINPROPERTY(sp.name, 'PasswordLastSetTime') AS datetime2) AS password_set,
               sl.is_policy_checked AS policy, sl.is_expiration_checked AS expiration, sp.create_date AS created, sp.modify_date AS modified,
               STUFF((SELECT N', ' + r.name FROM sys.server_role_members m JOIN sys.server_principals r ON r.principal_id = m.role_principal_id
                      WHERE m.member_principal_id = sp.principal_id ORDER BY r.name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS server_roles,
               CAST(CASE WHEN sp.name = SUSER_SNAME() THEN 1 ELSE 0 END AS bit) AS is_me
        FROM sys.server_principals sp LEFT JOIN sys.sql_logins sl ON sl.principal_id = sp.principal_id
        WHERE sp.type IN ('S', 'U', 'G', 'E', 'X') AND sp.name NOT LIKE N'##%'
        ORDER BY sp.name;
        """;

    // Azure SQL Database (in master): SQL logins only, no server roles of the box kind.
    internal const string LoginsAzureSql = """
        SELECT sl.name, sl.type_desc AS kind, sl.is_disabled AS disabled, sl.default_database_name AS default_database,
               CAST(NULL AS int) AS locked, CAST(NULL AS datetime2) AS password_set, sl.is_policy_checked AS policy, sl.is_expiration_checked AS expiration,
               sl.create_date AS created, sl.modify_date AS modified, CAST(NULL AS nvarchar(max)) AS server_roles,
               CAST(CASE WHEN sl.name = SUSER_SNAME() THEN 1 ELSE 0 END AS bit) AS is_me
        FROM sys.sql_logins sl WHERE sl.name NOT LIKE N'##%' ORDER BY sl.name;
        """;

    internal static string UsersSql(bool azure) => $"""
        SELECT dp.name, dp.type_desc AS kind, dp.authentication_type_desc AS authentication, dp.default_schema_name AS default_schema,
               {(azure ? "CAST(NULL AS sysname)" : "sp.name")} AS login_name,
               CAST(CASE WHEN dp.authentication_type = 1 AND dp.type IN ('S', 'U', 'G') {(azure ? "AND 1 = 0" : "AND sp.sid IS NULL")} THEN 1 ELSE 0 END AS bit) AS orphaned,
               STUFF((SELECT N', ' + r.name FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
                      WHERE m.member_principal_id = dp.principal_id ORDER BY r.name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS roles,
               (SELECT COUNT(*) FROM sys.schemas s WHERE s.principal_id = dp.principal_id) AS owned_schemas,
               dp.create_date AS created, dp.modify_date AS modified,
               CAST(CASE WHEN dp.name = USER_NAME() THEN 1 ELSE 0 END AS bit) AS is_me
        FROM sys.database_principals dp {(azure ? "" : "LEFT JOIN sys.server_principals sp ON sp.sid = dp.sid")}
        WHERE dp.type IN ('S', 'U', 'G', 'E', 'X', 'C', 'K') AND dp.name NOT IN (N'guest', N'INFORMATION_SCHEMA', N'sys') AND dp.name NOT LIKE N'##%'
        ORDER BY dp.name;
        """;

    internal const string RolesSql = """
        SELECT r.name, r.is_fixed_role AS fixed, r.create_date AS created, USER_NAME(r.owning_principal_id) AS owner,
               (SELECT COUNT(*) FROM sys.database_role_members m WHERE m.role_principal_id = r.principal_id) AS member_count,
               STUFF((SELECT N', ' + u.name FROM sys.database_role_members m JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
                      WHERE m.role_principal_id = r.principal_id ORDER BY u.name FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS members,
               (SELECT COUNT(*) FROM sys.database_permissions p WHERE p.grantee_principal_id = r.principal_id) AS permission_count
        FROM sys.database_principals r WHERE r.type = 'R' AND r.name <> N'public'
        ORDER BY r.is_fixed_role, r.name;
        """;

    internal const string PermissionsSql = """
        SELECT TOP (3000) pr.name AS principal, pr.type_desc AS principal_kind, pe.state_desc AS state, pe.permission_name AS permission,
               pe.class_desc AS scope,
               CASE pe.class WHEN 0 THEN N'(database)'
                             WHEN 1 THEN OBJECT_SCHEMA_NAME(pe.major_id) + N'.' + OBJECT_NAME(pe.major_id) + ISNULL(N' (' + c.name + N')', N'')
                             WHEN 3 THEN SCHEMA_NAME(pe.major_id)
                             ELSE CAST(pe.major_id AS nvarchar(20)) END AS target,
               USER_NAME(pe.grantor_principal_id) AS grantor
        FROM sys.database_permissions pe
        JOIN sys.database_principals pr ON pr.principal_id = pe.grantee_principal_id
        LEFT JOIN sys.columns c ON pe.class = 1 AND c.object_id = pe.major_id AND c.column_id = pe.minor_id
        WHERE pr.name NOT IN (N'public', N'guest', N'dbo', N'sys', N'INFORMATION_SCHEMA') AND pr.name NOT LIKE N'##%'
          AND NOT (pe.class = 0 AND pe.permission_name = N'CONNECT')
        ORDER BY pr.name, target, pe.permission_name;
        """;

    public static void MapSecurityApi(this RouteGroupBuilder api)
    {
        api.MapGet("/security/logins", (int targetId, MonitorTargets targets, MonitorService monitor, CancellationToken ct) =>
            Read(targetId, null, true, targets, monitor, ct));
        api.MapGet("/security/users", (int targetId, string? database, MonitorTargets targets, MonitorService monitor, CancellationToken ct) =>
            Read(targetId, database, false, targets, monitor, ct, azure => UsersSql(azure)));
        api.MapGet("/security/roles", (int targetId, string? database, MonitorTargets targets, MonitorService monitor, CancellationToken ct) =>
            Read(targetId, database, false, targets, monitor, ct, _ => RolesSql));
        api.MapGet("/security/permissions", (int targetId, string? database, MonitorTargets targets, MonitorService monitor, CancellationToken ct) =>
            Read(targetId, database, false, targets, monitor, ct, _ => PermissionsSql));
    }

    private static async Task<IResult> Read(int targetId, string? database, bool logins, MonitorTargets targets, MonitorService monitor, CancellationToken ct, Func<bool, string>? sql = null)
    {
        var t = await targets.GetAsync(targetId, ct);
        if (t is null) return Results.NotFound(new { error = "Server not found." });
        if (!logins && (string.IsNullOrWhiteSpace(database) || database.Length > 128 || database.Any(char.IsControl))) return Results.BadRequest(new { error = "Choose a database." });
        try
        {
            var platform = await monitor.DetectPlatformAsync(t, ct);
            var azure = platform == SqlPlatform.AzureDb;
            // Logins live in master on every platform (on Azure SQL Database the login needs access to master to list them).
            await using var conn = await targets.OpenAsync(t, logins ? "master" : database, ct);
            var text = logins ? (azure ? LoginsAzureSql : LoginsSql) : sql!(azure);
            var sets = await SqlRunner.RunAsync(conn, text, null, 60, 3000, ct);
            var set = sets.FirstOrDefault() ?? new ResultSetDto();
            return Results.Ok(new { platform = platform.Label(), allowChanges = t.AllowChanges, serverName = t.Name, database = logins ? null : database, columns = set.Columns, rows = set.Rows, truncated = set.Truncated });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Results.Ok(new { error = logins && ex is Microsoft.Data.SqlClient.SqlException
                ? "Could not read the logins (they live in master). " + MonitorService.FriendlyError(ex)
                : MonitorService.FriendlyError(ex) });
        }
    }
}
