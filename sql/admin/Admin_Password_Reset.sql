/* =====================================================================================================================
   Admin_Password_Reset.sql  -  VishAi Console
   Sets a new password for an existing account using a hash produced by the application.

   A stored password hash cannot be turned back into the password: nobody (not the application, not a DBA) can read
   the current password. When a password is lost, the supported operation is to SET A NEW ONE.

   PREFERRED (no SQL needed, the application applies every rule itself):
       dotnet ReportScheduler.dll admin reset-password --user admin
   Use this script only when the application cannot be run where the database is reachable.

   STEPS
     1. Generate the hash (the password is read without echo; it is never printed, stored or logged):
            dotnet ReportScheduler.dll admin hash-password
        It must satisfy the policy: at least 10 characters, a letter and a digit, not containing the user name
        (the hash-password command cannot check the user name: do not include it).
     2. Run this script with that hash, passed as an environment variable (sqlcmd -v cuts values at "=", and the hash ends in "=="):
            $env:AdminPasswordHash = (dotnet ReportScheduler.dll admin hash-password)
            sqlcmd -S <server> -d <scheduler database> -E -b -i Admin_Password_Reset.sql -v AdminUserName="admin"
            $env:AdminPasswordHash = $null
        In SSMS: Query > SQLCMD Mode and uncomment the two :setvar lines.

   WHAT IT DOES (one transaction)
     * replaces PasswordHash, clears the failed-attempt counter and any lockout;
     * writes a new SecurityStamp: every existing sign-in of the account ends within about 30 seconds;
     * marks pending invitation / reset links of the account as used.
   It does not enable a disabled account and does not change the role.
   Never use plain text, reversible encryption or HASHBYTES here: the application only accepts its own PBKDF2 hashes.
   ===================================================================================================================== */
-- :setvar AdminUserName "admin"
-- :setvar AdminPasswordHash "<paste the output of: dotnet ReportScheduler.dll admin hash-password>"

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @UserName     NVARCHAR(100) = LTRIM(RTRIM(N'$(AdminUserName)'));
DECLARE @PasswordHash NVARCHAR(500) = LTRIM(RTRIM(N'$(AdminPasswordHash)'));

IF OBJECT_ID(N'rpt.AppUsers') IS NULL OR COL_LENGTH(N'rpt.AppUsers', N'SecurityStamp') IS NULL
BEGIN RAISERROR(N'rpt.AppUsers (with SecurityStamp) does not exist yet. Start the current application version once, then run this script again.', 16, 1); RETURN; END;

IF @PasswordHash NOT LIKE N'AQAAAA%' COLLATE Latin1_General_BIN OR LEN(@PasswordHash) < 60 OR @PasswordHash LIKE N'%[^A-Za-z0-9+/=]%' COLLATE Latin1_General_BIN
BEGIN RAISERROR(N'AdminPasswordHash is not an application password hash. Generate it with: dotnet ReportScheduler.dll admin hash-password', 16, 1); RETURN; END;

DECLARE @Id INT, @Active BIT;

BEGIN TRANSACTION;

    SELECT @Id = Id, @Active = IsActive FROM rpt.AppUsers WITH (UPDLOCK, HOLDLOCK) WHERE LOWER(UserName) = LOWER(@UserName);

    IF @Id IS NULL
    BEGIN
        ROLLBACK TRANSACTION;
        RAISERROR(N'There is no account with this user name. Create it with Admin_Create_Or_Migrate.sql or: dotnet ReportScheduler.dll admin provision', 16, 1);
        RETURN;
    END;

    UPDATE rpt.AppUsers
       SET PasswordHash   = @PasswordHash,
           FailedLogins   = 0,
           LockedUntilUtc = NULL,
           SecurityStamp  = REPLACE(CONVERT(NVARCHAR(36), NEWID()), N'-', N'')
     WHERE Id = @Id;

    IF @@ROWCOUNT <> 1 BEGIN ROLLBACK TRANSACTION; RAISERROR(N'The account could not be updated. Nothing was changed.', 16, 1); RETURN; END;

    IF OBJECT_ID(N'rpt.AppUserTokens') IS NOT NULL
        UPDATE rpt.AppUserTokens SET UsedUtc = SYSUTCDATETIME() WHERE UserId = @Id AND UsedUtc IS NULL;

COMMIT TRANSACTION;

SELECT N'Password replaced; lockout cleared; existing sessions end within about 30 seconds.' AS Outcome,
       UserName, Role, IsActive,
       CASE WHEN IsActive = 0 THEN N'The account is DISABLED: it still cannot sign in until an administrator enables it.' ELSE N'' END AS Note
FROM rpt.AppUsers WHERE Id = @Id;
