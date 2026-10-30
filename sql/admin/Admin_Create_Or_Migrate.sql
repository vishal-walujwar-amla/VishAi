/* =====================================================================================================================
   Admin_Create_Or_Migrate.sql  -  VishAi Console
   Creates the administrator account in rpt.AppUsers, the same table every other console account lives in.

   WHEN TO USE
   * Normally you do NOT need this script: on startup the application moves a legacy Admin:Username / Admin:Password
     setting into rpt.AppUsers by itself, and `dotnet ReportScheduler.dll admin provision` creates the account through
     the application's own rules. Use this script when an administrator must be created with SQL only.

   SAFE TO RE-RUN
   * One transaction, with a locked duplicate check (user names are compared case-insensitively, like the application).
   * If the account already exists as an administrator: nothing is changed, the password is NOT overwritten.
   * If the account exists with any other role: nothing is changed and the script stops with an error. It never
     silently promotes an unrelated account (promote it on Administration > Users & roles if that is intended).

   PASSWORD
   * SQL cannot produce the application's password hash (ASP.NET Core Identity PBKDF2, format v3). Generate the hash
     with the application, which reads the password without echo and never stores or logs it:
         dotnet ReportScheduler.dll admin hash-password
     and pass ONLY the printed hash to this script. Never put a plain-text password in this file.

   RUN (PowerShell). The hash goes in an environment variable because sqlcmd -v cuts values at "=" (a Base64 hash ends in "=="):
       $env:AdminPasswordHash = (dotnet ReportScheduler.dll admin hash-password)     # prompts twice, prints only the hash
       sqlcmd -S <server> -d <scheduler database> -E -b -i Admin_Create_Or_Migrate.sql -v AdminUserName="admin" AdminDisplayName="Administrator" AdminEmail="-"
       $env:AdminPasswordHash = $null
   (AdminEmail="-" means no e-mail address; AdminDisplayName="-" means "Administrator". Use -U/-P or -G instead of -E as your server needs.)
   In SSMS: Query > SQLCMD Mode, then uncomment and fill the four :setvar lines below.

   Requires the schema the application creates on its first start (rpt.AppUsers with the SecurityStamp column).
   ===================================================================================================================== */
-- :setvar AdminUserName "admin"
-- :setvar AdminDisplayName "Administrator"
-- :setvar AdminEmail "-"
-- :setvar AdminPasswordHash "<paste the output of: dotnet ReportScheduler.dll admin hash-password>"

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @UserName     NVARCHAR(100) = LTRIM(RTRIM(N'$(AdminUserName)'));
DECLARE @DisplayName  NVARCHAR(150) = NULLIF(NULLIF(LTRIM(RTRIM(N'$(AdminDisplayName)')), N''), N'-');   -- "-" = use the default "Administrator"
DECLARE @Email        NVARCHAR(200) = NULLIF(NULLIF(LTRIM(RTRIM(N'$(AdminEmail)')), N''), N'-');         -- "-" = no e-mail address
DECLARE @PasswordHash NVARCHAR(500) = LTRIM(RTRIM(N'$(AdminPasswordHash)'));
DECLARE @AdminRole    NVARCHAR(60)  = N'Admin';          -- the built-in administrator role (Roles.Admin in the application)

---------------------------------------------------------------------------------------------------- checks before any change
IF OBJECT_ID(N'rpt.AppUsers') IS NULL OR COL_LENGTH(N'rpt.AppUsers', N'SecurityStamp') IS NULL
BEGIN RAISERROR(N'rpt.AppUsers (with SecurityStamp) does not exist yet. Start the application once against this database so it creates its schema, then run this script again.', 16, 1); RETURN; END;

IF LEN(@UserName) NOT BETWEEN 3 AND 50 OR @UserName LIKE N'%[^A-Za-z0-9._@-]%' COLLATE Latin1_General_BIN OR LEFT(@UserName, 1) LIKE N'[._@-]'
BEGIN RAISERROR(N'The user name must be 3-50 characters: letters, digits and . _ @ - (starting with a letter or digit).', 16, 1); RETURN; END;

-- A v3 hash is Base64 starting with AQAAAA. Anything else (a plain password, a HASHBYTES value, an unreplaced placeholder) is refused.
IF @PasswordHash NOT LIKE N'AQAAAA%' COLLATE Latin1_General_BIN OR LEN(@PasswordHash) < 60 OR @PasswordHash LIKE N'%[^A-Za-z0-9+/=]%' COLLATE Latin1_General_BIN
BEGIN RAISERROR(N'AdminPasswordHash is not an application password hash. Generate it with: dotnet ReportScheduler.dll admin hash-password', 16, 1); RETURN; END;

IF @Email IS NOT NULL AND (@Email NOT LIKE N'%_@_%._%' OR @Email LIKE N'% %')
BEGIN RAISERROR(N'AdminEmail does not look like an e-mail address. Leave it empty or correct it.', 16, 1); RETURN; END;

---------------------------------------------------------------------------------------------------- create or report
DECLARE @ExistingId INT, @ExistingRole NVARCHAR(60), @ExistingActive BIT, @Outcome NVARCHAR(200);

BEGIN TRANSACTION;

    SELECT @ExistingId = Id, @ExistingRole = Role, @ExistingActive = IsActive
    FROM rpt.AppUsers WITH (UPDLOCK, HOLDLOCK)
    WHERE LOWER(UserName) = LOWER(@UserName);

    IF @ExistingId IS NOT NULL AND @ExistingRole <> @AdminRole
    BEGIN
        ROLLBACK TRANSACTION;
        RAISERROR(N'An account with this user name already exists with the role "%s". It was NOT changed or promoted. Promote it on Administration > Users & roles if that is intended, or choose another user name.', 16, 1, @ExistingRole);
        RETURN;
    END;

    IF @ExistingId IS NOT NULL
        SET @Outcome = N'Unchanged: the administrator already exists' + CASE WHEN @ExistingActive = 0 THEN N' but is DISABLED (enable it on the Users page)' ELSE N'' END + N'. Its password was not changed.';
    ELSE
    BEGIN
        INSERT INTO rpt.AppUsers (UserName, DisplayName, Email, PasswordHash, Role, IsActive, CreatedUtc, CreatedBy, LastLoginUtc, FailedLogins, LockedUntilUtc, SecurityStamp)
        VALUES (@UserName, COALESCE(@DisplayName, N'Administrator'), @Email, @PasswordHash, @AdminRole, 1, SYSUTCDATETIME(), N'sql: Admin_Create_Or_Migrate.sql', NULL, 0, NULL,
                REPLACE(CONVERT(NVARCHAR(36), NEWID()), N'-', N''));
        SET @ExistingId = SCOPE_IDENTITY();
        SET @Outcome = N'Created: administrator account added.';
    END;

COMMIT TRANSACTION;

---------------------------------------------------------------------------------------------------- result (never the hash)
SELECT @Outcome AS Outcome, u.Id, u.UserName, u.DisplayName, u.Email, u.Role, u.IsActive, u.CreatedUtc, u.CreatedBy,
       (SELECT COUNT(*) FROM rpt.AppUsers WHERE IsActive = 1 AND Role = @AdminRole) AS ActiveAdministrators
FROM rpt.AppUsers u WHERE u.Id = @ExistingId;
