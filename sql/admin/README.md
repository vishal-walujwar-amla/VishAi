# Administrator account: provisioning, verification and password reset

Every console account, `admin` included, is a row in `rpt.AppUsers` (the scheduler database). The account is checked the same way as
every other one: PBKDF2 password hash (ASP.NET Core Identity format v3), active flag, lockout after 5 wrong passwords for 10 minutes,
role, and a security stamp that ends existing sessions when the password, role or status changes.
**There is no hard-coded or configuration sign-in any more.** `Admin:Username` / `Admin:Password` are only read once, at startup, to move
an existing installation's administrator into the table (see "Upgrading").

A stored hash cannot be turned back into the password. Nobody can look a password up; when one is lost, **reset it**.

## Files

| File | What it does | Changes data |
|---|---|---|
| `Admin_Create_Or_Migrate.sql` | Creates the administrator if it does not exist. Re-runnable: never overwrites a password, never promotes an account that has another role. One transaction with a locked duplicate check. | Insert only |
| `Admin_Verify.sql` | Shows the account (no hash, stamp or token), a PASS/FAIL checklist and the list of administrators. | No |
| `Admin_Password_Reset.sql` | Replaces the hash with one made by the application, clears lockout, rotates the security stamp (sessions end within ~30 s), voids pending invitation/reset links. | Update |

The application's own command line does the same with the application's rules and is the **preferred** route:

```powershell
# in the publish folder (or: dotnet run --project src/ReportScheduler -- admin ...)
dotnet ReportScheduler.dll admin provision      --user admin [--display "Administrator"] [--email you@company.com]
dotnet ReportScheduler.dll admin reset-password --user admin
dotnet ReportScheduler.dll admin verify         --user admin
dotnet ReportScheduler.dll admin hash-password                      # prints only a hash, for the SQL scripts
```

Passwords are typed twice without echo (or piped with `--password-stdin` for automation) and are never printed, stored or logged.
Policy: at least 10 characters with a letter and a digit, not containing the user name. The command uses the same connection string as
the application (`ConnectionStrings:SchedulerDb` from user-secrets in Development, or `ConnectionStrings__SchedulerDb`).
In Docker: `docker exec -it vishai dotnet ReportScheduler.dll admin reset-password --user admin`.

## Execution order

### New installation
1. Deploy the application and start it once against the scheduler database (it creates the schema, including `rpt.AppUsers.SecurityStamp`).
   The log says *"There is no active administrator account"* until step 2 is done.
2. Create the administrator, either
   * `dotnet ReportScheduler.dll admin provision --user admin`, or
   * with SQL (PowerShell; the hash goes in an environment variable because `sqlcmd -v` cuts values at `=` and a Base64 hash ends in `==`):
     ```powershell
     $env:AdminPasswordHash = (dotnet ReportScheduler.dll admin hash-password)
     sqlcmd -S <server> -d <scheduler db> -E -b -i Admin_Create_Or_Migrate.sql -v AdminUserName="admin" AdminDisplayName="Administrator" AdminEmail="-"
     $env:AdminPasswordHash = $null
     ```
     (`AdminEmail="-"` = no address. Use `-U`/`-P` or `-G` instead of `-E` as your server requires.)
3. Verify: `sqlcmd -S <server> -d <scheduler db> -E -i Admin_Verify.sql -v AdminUserName="admin"` (every check PASS), or `admin verify`.
4. Sign in at `/` (it opens the sign-in page) and continue on **Administration > Users & roles**.

### Upgrading an installation that used `Admin:Password`
1. Deploy the new version **with the existing `Admin__Username` / `Admin__Password` still set** and start it.
   On startup the account is created in `rpt.AppUsers` with the Admin role and a hash of that password (log: *"moved into the database"*).
   If a row with that user name already exists it is left exactly as it is; an account with another role is **not** promoted (logged).
2. Run `Admin_Verify.sql` (or `admin verify`).
3. **Remove** `Admin__Password` (and `Admin__Username`) from user-secrets, environment variables, App Service settings or IIS. It is no
   longer used for sign-in; while it is set the log reminds you on every start.
4. Old sign-in cookies issued to the configuration account are rejected; that person signs in again once.

### Lost password
`dotnet ReportScheduler.dll admin reset-password --user admin`, or `Admin_Password_Reset.sql` with a hash from `admin hash-password`.
Another administrator can also reset it on **Users & roles**, and anyone with an e-mail address can use **Forgot your password?**.

## Safety rules kept by the application
* The last active administrator cannot be disabled, demoted or deleted (Users page and service layer).
* An administrator is maintained on **Users & roles** like any other account (display name, e-mail, role, active, password reset).
* No script contains a password, a default password or `HASHBYTES`; the scripts refuse anything that is not an application v3 hash.
