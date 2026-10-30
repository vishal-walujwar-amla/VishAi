/* =====================================================================================================================
   Admin_Verify.sql  -  VishAi Console
   Read-only. Shows whether the administrator account exists, is active, holds the administrator role and can sign in.
   Never returns the password hash, the security stamp or any reset/invitation token.

   RUN
       sqlcmd -S <server> -d <scheduler database> -E -i Admin_Verify.sql -v AdminUserName="admin"
   In SSMS: Query > SQLCMD Mode and uncomment the :setvar line, or replace $(AdminUserName) by the user name.
   ===================================================================================================================== */
-- :setvar AdminUserName "admin"

SET NOCOUNT ON;
DECLARE @UserName NVARCHAR(100) = LTRIM(RTRIM(N'$(AdminUserName)'));
DECLARE @AdminRole NVARCHAR(60) = N'Admin';

IF OBJECT_ID(N'rpt.AppUsers') IS NULL
BEGIN RAISERROR(N'rpt.AppUsers does not exist: this is not a VishAi scheduler database, or the application has never started against it.', 16, 1); RETURN; END;

-- 1. The account (no secrets)
SELECT u.Id, u.UserName, u.DisplayName, u.Email, u.Role, u.IsActive,
       CASE WHEN u.LockedUntilUtc > SYSUTCDATETIME() THEN 1 ELSE 0 END AS IsLockedOut, u.LockedUntilUtc, u.FailedLogins,
       u.LastLoginUtc, u.CreatedUtc, u.CreatedBy,
       CASE WHEN u.PasswordHash LIKE N'AQAAAA%' COLLATE Latin1_General_BIN THEN N'ASP.NET Core Identity v3 (PBKDF2)' WHEN LEN(u.PasswordHash) > 0 THEN N'UNKNOWN FORMAT' ELSE N'MISSING' END AS PasswordHashFormat,
       CASE WHEN LEN(ISNULL(u.SecurityStamp, N'')) > 0 THEN 1 ELSE 0 END AS HasSecurityStamp,
       (SELECT COUNT(*) FROM rpt.AppUserTokens t WHERE t.UserId = u.Id AND t.UsedUtc IS NULL AND t.ExpiresUtc > SYSUTCDATETIME()) AS PendingLinks
FROM rpt.AppUsers u
WHERE LOWER(u.UserName) = LOWER(@UserName);

-- 2. Pass / fail checklist
DECLARE @Id INT, @Role NVARCHAR(60), @Active BIT, @Locked BIT, @HashOk BIT;
SELECT @Id = Id, @Role = Role, @Active = IsActive,
       @Locked = CASE WHEN LockedUntilUtc > SYSUTCDATETIME() THEN 1 ELSE 0 END,
       @HashOk = CASE WHEN PasswordHash LIKE N'AQAAAA%' COLLATE Latin1_General_BIN THEN 1 ELSE 0 END
FROM rpt.AppUsers WHERE LOWER(UserName) = LOWER(@UserName);

SELECT Check_, Result, Detail FROM (VALUES
    (1, N'Account exists',              CASE WHEN @Id IS NOT NULL THEN N'PASS' ELSE N'FAIL' END, CASE WHEN @Id IS NULL THEN N'Run Admin_Create_Or_Migrate.sql or: dotnet ReportScheduler.dll admin provision' ELSE N'' END),
    (2, N'Role is Admin',               CASE WHEN @Role = @AdminRole THEN N'PASS' ELSE N'FAIL' END, ISNULL(N'Current role: ' + @Role, N'')),
    (3, N'Account is active',           CASE WHEN @Active = 1 THEN N'PASS' ELSE N'FAIL' END, CASE WHEN @Active = 0 THEN N'Enable it on Administration > Users & roles (another administrator), or with an UPDATE' ELSE N'' END),
    (4, N'Not locked out',              CASE WHEN ISNULL(@Locked, 0) = 0 THEN N'PASS' ELSE N'WAIT' END, CASE WHEN @Locked = 1 THEN N'Locked after wrong passwords; it unlocks by itself, or reset the password' ELSE N'' END),
    (5, N'Password hash is v3 PBKDF2',  CASE WHEN @HashOk = 1 THEN N'PASS' ELSE N'FAIL' END, CASE WHEN @HashOk = 0 THEN N'Reset the password (Admin_Password_Reset.sql or admin reset-password)' ELSE N'' END),
    (6, N'At least one active administrator', CASE WHEN (SELECT COUNT(*) FROM rpt.AppUsers WHERE IsActive = 1 AND Role = @AdminRole) > 0 THEN N'PASS' ELSE N'FAIL' END,
        N'Active administrators: ' + CONVERT(NVARCHAR(10), (SELECT COUNT(*) FROM rpt.AppUsers WHERE IsActive = 1 AND Role = @AdminRole)))
) AS c(Ordinal, Check_, Result, Detail)
ORDER BY Ordinal;

-- 3. All administrators (names only)
SELECT UserName, DisplayName, IsActive, LastLoginUtc FROM rpt.AppUsers WHERE Role = @AdminRole ORDER BY UserName;
