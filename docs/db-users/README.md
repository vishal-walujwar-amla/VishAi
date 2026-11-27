# Database users & roles (Monitoring › Database users & roles, `/Monitor/Users`)

Manage the logins, database users, roles and permissions of any registered instance from one page.

## Who can use it

| Permission | What it allows |
|---|---|
| Administrator | Everything. |
| `dba.security` "Database users and roles" (custom role) | Open the page, read logins, users, roles and explicit permissions, and run every Users & roles action, plus enabling or disabling a login and fixing an orphaned user. It does not open the other DBA actions (backups, shrink and so on): those need `monitor.actions`. |
| Built-in Viewer / Operator | No access. |

Every change also needs the instance's **Allow changes** switch (Databases page). Without it, every action can still be previewed and its T-SQL copied.

## The page

1. Choose the **instance** and the **database** at the top. The choice is kept in the address and in this browser.
2. **Logins**: every server login with kind, status (enabled, disabled, locked), default database, server roles and dates.
   - **New login**: SQL (password), Windows (`DOMAIN\name`, SQL Server only) or Microsoft Entra (Managed Instance, Azure SQL).
   - **Login with access to databases**: one login plus the same user and access in up to 30 databases, in one transaction. SQL Server and Managed Instance only.
   - Per row: **Password** (reset and unlock), **Enable/Disable**, **Server role**, **Database access** and **Drop**.
3. **Database users**: every user of the chosen database with kind, login, roles, default schema, and an "orphaned" badge when no login has its SID.
   - **New user**: for a login, without a login, contained (with its own password) or Microsoft Entra, and placed in a role at once.
   - Per row: add or remove a role, grant a permission, **Fix orphan**, **Drop**.
4. **Roles & permissions**: the fixed and custom roles with their members, and every explicitly granted or denied permission (database, schema, object, column).
   - **New role** and **Grant a permission** (GRANT, DENY or REVOKE on the database, a schema or an object).
   - Per row: add a member, grant, drop a custom role, **Revoke** a listed permission.

Lists sort by any column header and can be filtered in the page.

## Safety

- **Every action uses the DBA action dialog.** You see the exact T-SQL and tick "I reviewed". Disruptive ones need the server name typed: dropping a login, a user or a role, and changing a server role. Each action runs in the background and is written to the audit log.
- **Passwords are never in the T-SQL.**
  - The statement is built on the server with `QUOTENAME(@password)` and runs with `@password` as a parameter. The preview, the stored run, the audit log and the Hangfire job never contain it.
  - Between "Run" and the job starting, the password is kept encrypted (Data Protection) with the run, and erased when the job takes it. One left by a job that never started is erased within an hour.
  - 🎲 generates a 20-character password in the browser.
- **Refused before anything runs:** dropping `sa`, `NT SERVICE\…` and `NT AUTHORITY\…` logins, `##…##` internal principals, built-in users (`dbo`, `guest`, `sys`, `INFORMATION_SCHEMA`), fixed roles, and membership of `public`. Also unknown permissions (only a fixed list is offered), database-wide permissions on a schema or object, more than 30 databases, and system databases in onboarding.
- **Checked on the server when it runs:**
  - the login or user VishAi itself uses is never dropped;
  - a login with open sessions is not dropped;
  - a user that owns a schema is not dropped;
  - a role with members is not dropped;
  - VishAi never removes its own login from a server role.
- New users and their roles are created in one transaction (`SET XACT_ABORT ON`), so a failed role leaves no half-made user.

## Platforms

| | SQL Server | Managed Instance | Azure SQL Database |
|---|---|---|---|
| SQL logins | yes (policy, expiry, must change) | yes | yes, in master (password only) |
| Windows logins | yes | no | no |
| Microsoft Entra logins / users | no | yes | yes |
| Server roles | yes | yes | no |
| Login + several databases at once | yes | yes | no (create a user per database) |

On Azure SQL Database the logins are read from master; a login that cannot open master sees an explanation instead of the list.

## Testing

- `DbUsersTests.cs`:
  - pure plan tests (exact T-SQL, quoting, refusals, rights);
  - `DbUsersLocalDbTests`: a real login with a password containing a quote, a user, a role, a grant and the guards, on LocalDB. It also checks that the password is not in the run, the job arguments or the audit.
- Browser: `tests/qa/qa_db_users.py`. Run it only on a scratch application database. It registers "QA LocalDB users" and creates and drops `DuQa`.
