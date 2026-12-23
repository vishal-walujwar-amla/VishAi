# Guardrails

VishAi changes other people's databases: it runs upgrade scripts, migrations, script jobs, DBA actions, fixes and console statements. Guardrails make sure that none of this can happen by accident, from the wrong place, or without a record. They sit on top of the database logins' own permissions. **A least-privilege login (see `sql/`) is still the real boundary**: a login that cannot drop a database cannot be made to drop one.

Settings and the live picture are on **Admin › Guardrails** (`/Admin/Guardrails`, administrators only).

## 1. One write gate for every module

Every module that changes a database calls `WriteGate` (`Services/Guardrails/WriteGate.cs`) before it opens the connection. The modules are:

- query console and Query Toolkit
- kill session
- DBA actions
- AI tuning apply
- ZnodeUpgrade (start, and every start of its background job) and Znode restore
- Post Migration Scripts (start, and every script)
- Scheduled script jobs (approval check and every step)
- DB Migration (approval, and every attempt of the job)
- CSV import
- SQL Profiler (apply, rollback, create copy, drop copy)

The gate answers in this order; the first refusal wins:

| Code | Refused when |
|---|---|
| `locked` | An administrator switched on **Lock all changes**. Nothing is written anywhere until it is unlocked. |
| `unknown_target` | The server no longer exists, or the person may not use it. |
| `app_db` | The target is VishAi's own application database. That covers `m:0`, the same server and database as `ConnectionStrings:SchedulerDb` (host aliases such as `tcp:`, `,1433`, `.` and `localhost` included), and any database that holds VishAi's own tables. Its audit trail and settings live there. |
| `not_granted` | A Server Vault entry the person has no run grant for. |
| `not_allowed` | The server's **Allow changes** is off. This now exists for registered servers, Server Vault entries **and** saved connections. |
| `forbidden` | The statement contains something never allowed from this tool, with any confirmation (see below). |
| `confirm` | The server is **production**, or the statement is **destructive**, and the person has not typed the database name (or the server name when no database is chosen). |

- **Typed confirmations.** The console, the Toolkit and the ZnodeUpgrade start ask for the name in the browser and send it as `confirmText`. Modules that already make the person type the target pass `Confirmed`: Post Migration (target database), migration approval (destination database), Znode restore, Profiler apply in Production, script-job approval (job name over hashed steps) and DBA actions (reviewed SQL, server name for disruptive actions).
- **Background jobs** pass the gate again when they run. The lock switch, Allow changes and the application-database rule may have changed while they waited. A refused ZnodeUpgrade run stops and can be resumed once the reason is fixed.
- **Production** is the default for every registered server and saved connection. A Server Vault entry is production unless its Environment clearly says otherwise (dev, test, QA, UAT, staging, sandbox, local, non-production). Admin › Guardrails can label any target either way. Marking a server as not production needs its name typed.

### Forbidden and destructive statements (`SqlRisk`)

`SqlRisk.Assess` reads the statement with the SQL Server parser (ScriptDom, `TSql160Parser`).

**Forbidden (never run):**
- `SHUTDOWN` and `DROP DATABASE`
- `xp_cmdshell`
- OLE automation (`sp_OACreate`, `sp_OAMethod`, turning on "Ole Automation Procedures")
- registry writes (`xp_regwrite`, `xp_regdeletekey`, `xp_regdeletevalue`, `xp_instance_regwrite`)

**Destructive (needs the name typed):**
- `DROP TABLE`, `DROP SCHEMA`, dropping a column
- `TRUNCATE TABLE`
- `DELETE` / `UPDATE` without `WHERE`
- `MERGE ... WHEN NOT MATCHED BY SOURCE THEN DELETE`
- `RESTORE`
- `ALTER DATABASE ... SET OFFLINE | EMERGENCY | SINGLE_USER`
- `DBCC ... REPAIR_ALLOW_DATA_LOSS`

**Hidden commands are found too.** Names in `[brackets]` and `"quotes"` are unwrapped. String literals that look like T-SQL are parsed on their own, which covers `EXEC('...')`, `sp_executesql N'...'` and variables. Joined literals (`'xp_cmd' + 'shell'`, `EXEC('TRUNC' + 'ATE TABLE x')`) are put back together.

**Scripts the parser cannot read** (SQLCMD lines, more than 2,000,000 characters) fall back to patterns. Any `DELETE`/`UPDATE`/`MERGE` in such a script counts as destructive.

## 2. Tamper-evident audit

Audit rows of `rpt.MonitorAudit` (every module and the gate), `rpt.AzsAudit` (Azure Storage) and `rpt.ProfilerFixEvents` (Profiler fix history) are protected two ways.

**The database refuses changes.**
- A trigger refuses `UPDATE` and `DELETE`. The only exception is sealing an unsealed row.
- A foreign key from `rpt.GuardAuditPins` makes `TRUNCATE` fail.
- The app never offers a way to delete audit rows.

**Rows are sealed** (`AuditSealer`, every 15 s, under the applock `vishai-audit-chain`).
- Each row gets `RowHash = HMAC-SHA256(key, previous RowHash || canonical row)`, in id order.
- A row is sealed only once it is 5 seconds old, and sealing stops at the first younger row, so the chain never jumps over a row still being committed.
- The newest sealed row of each table is kept in `rpt.GuardAuditHeads`.

**Check the audit trail** (Admin › Guardrails) recomputes every chain and reports one of:
- the first row where the chain breaks (a row edited, deleted or inserted after sealing)
- rows missing at the end
- rows inside the sealed range that were never sealed

**The key.**
- Set `Guard:AuditKey` to at least 32 random bytes in base64, kept **outside** the database (Key Vault, environment variable, user-secrets). Generate one with `[Convert]::ToBase64String((1..32 | % { Get-Random -Max 256 }) -as [byte[]])`.
- Without it, the app creates a random key and stores it in `rpt.GuardSettings`, protected with Data Protection. Someone who holds both the database and the Data Protection keys could then rebuild the chain. The page says which key is in use.
- Changing the key later makes earlier rows fail verification. Keep it.

**Limits.** A person who owns the SQL Server (sysadmin, `ALTER` on the tables) can switch the trigger off. The chain is what shows they did.

## 3. Abuse limits

**Rate limits** (`AbuseLimits.RuleFor`, ASP.NET Core rate limiter). Each limit is a fixed one-minute window, counted per person when signed in and per address when not. Over the limit, an API call gets `429` with a JSON message and `Retry-After`.

| Limit | Applies to | Requests per minute |
|---|---|---|
| sign-in | POST `/Login`, `/Account/Forgot`, `/Account/SetPassword` (per address) | 10 |
| AI | VishAI chat and learning from a URL, AI Query Assistant, AI tuning analysis, AI test | 20 |
| console | query console, Toolkit run and run-many | 30 |
| heavy | Database traffic report and its CSVs, security investigation | 30 |
| mail | test e-mails | 5 |
| any other API call | everything else under `/api` | 600 |

**Request header.** Every changing API call (anything but GET, HEAD and OPTIONS under `/api/`) must carry `X-VishAi-Request`. One middleware checks it for every API, so a new API cannot forget it. `site.js` adds the header to every same-origin `fetch`; the per-API filters stay as a second line.

**Job monitor.** `/hangfire` is read-only: jobs cannot be deleted, re-queued or triggered there, because that would skip approvals and the audit trail. Use Admin › Background jobs, which is audited.

## 4. AI guardrails

- **Always redacted.** Literal values are always removed before query text goes to the AI service; the old "redact literals" setting can no longer turn this off. `AiScrub` also removes secrets: passwords, connection-string passwords, keys, SAS signatures and tokens.
- **What else is scrubbed:**
  - the AI Query Assistant's current SQL and the server's error text (literals and secrets)
  - VishAI chat: the question and the history (secrets), selected page text and server errors (secrets and literals)
- **AI output never runs unchecked.** It runs only after the app's own validators (`TuningScriptValidator` for tuning scripts, `ConsoleGuard` and `sp_describe_first_result_set` for the assistant) and the write gate.
- **Web search** in VishAI can only be switched on by an administrator.

## What changed for existing installations

- **Every server starts locked.** Migration `guard-001-guardrails` turned **Allow changes off** on every registered server and Server Vault entry, and added Allow changes (off) to saved connections. This was the owner's choice on 2026-12-23. Tick Allow changes on Admin › Guardrails for each server that upgrades, migrations, script jobs or the console may change.
- **The application's own connection (`m:0`)** is no longer offered as a target for ZnodeUpgrade, Post Migration or script jobs. Register the server (Databases page) to use its other databases.
- **New typed confirmations.** Production servers ask for the database name in the console, the Toolkit and the ZnodeUpgrade start.
- **The Znode UpgradeKit** (`modules/ZnodeUpgradeKit`) is a separate copy and does not have these guardrails yet.

## Tests

- `GuardrailsTests` (pure): classifier, gate decision order, vault labels, host aliases, rate-limit rules, header rule, AI scrubbing, chain hashing, trigger text.
- `GuardrailsLocalDbTests`: on a scratch database, the migration installs, the triggers refuse changes, deletes and truncation, sealing stops at a new row, and the chain finds an edited row, rows removed at the end and a wrong key.
