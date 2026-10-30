# SQL Profiler, SP Diagnostics and reviewed fixes

One module, one menu entry (**SQL Profiler**, directly under Dashboard, with the count of fixes awaiting review). Inside it, four tabs:

| Menu | Route | What it does |
|---|---|---|
| SQL Profiler | `/Profiler` | Capture only the stored procedures and entity calls you select, in one database, with Extended Events |
| SP Diagnostics | `/Profiler/Diagnostics` | Deterministic analysis of one procedure; findings with evidence; prepare, test and submit a fix |
| Fix Review | `/Profiler/Review` | Queue of fixes awaiting a decision, approval, deployment or verification (badge = awaiting review) |
| Fix History | `/Profiler/History` | Everything that happened to every fix, read-only |

Flow: **SQL Profiler → select a call → Analyze this call → SP Diagnostics → prepare fix (tested automatically) → Fix Review → Approve and apply (backup procedure first) → verify → Done.**

## Quick start

1. On **Monitoring → Database health** (or a server's Databases tab) click **🔬 Profiler** on any database. SQL Profiler opens on that database and
   **starts tracing at once**: every stored procedure call of that database, with its execution path (`dbo.A → dbo.B → (dbo.C, dbo.D)`).
   Or open SQL Profiler, pick the database and press **Start tracing**. No procedure name or scope is needed; **Options (optional)** narrows it
   (only some procedures, ad-hoc SQL, entity calls, application/login/session filters, statement detail, limits).
2. Click a call: its path as a tree, duration, CPU, reads, parameters, errors. **Analyze this call** opens SP Diagnostics on that procedure with
   the call as context and runs the analysis.
3. Select findings → **Prepare fix**. The call's parameter values become the first test case (for people with the capture permission), and the
   test starts automatically when a non-production database is known (the database itself if it is not Production, or a database with the same
   name labelled Development/Test/Staging).
4. On **Fix Review**, **Approve and apply** does everything in one step: approval, a backup copy of the current procedure in the same database
   (`<name>__bak_yyyyMMdd_HHmmss`), the change in one transaction, and the post-deployment checks. Production asks for the database name only.

No AI is involved anywhere in this module: no model, no API key, no network call, no embeddings. Analysis is rules over the parsed
definition (Microsoft ScriptDom), database metadata and captured evidence; fixes are AST transformations with strict preconditions or code a
developer writes; people review and decide.

## Engines

| | SQL Server 2016 SP1+ | Azure SQL Managed Instance | Azure SQL Database (incl. Hyperscale, elastic pool) |
|---|---|---|---|
| Session scope | server, filtered to the database | server, filtered to the database | database (`ON DATABASE`) |
| Connection | the selected database | the selected database | the selected database directly (never `USE`) |
| Target | `ring_buffer` | `ring_buffer` | `ring_buffer` (no storage account needed) |
| Setup script | `sql/profiler/sqlserver-setup.sql` | same | `sql/profiler/azure-sql-database-setup.sql` |
| Deadlock evidence | `system_health` (read only) | `system_health` (read only) | not evaluated |

Before every capture the application discovers what the engine offers (`sys.dm_xe_objects`, customizable fields, permissions) and builds the
session from that; missing events or permissions are reported with the script that fixes them (**Test connection and permissions**).

## Setup

1. Permissions (two logins/users on purpose: monitoring access never implies deployment rights):
   * SQL Server / MI: create the logins, then `sqlcmd -S <server> -E -b -i sql/profiler/sqlserver-setup.sql -v ProfilerLogin="VishAiProfiler" DeployLogin="VishAiProfDeploy" TargetDatabase="Shop" FixSchema="dbo"`.
     The profiler login gets `ALTER ANY EVENT SESSION`, `VIEW SERVER STATE`, and in the database `VIEW DEFINITION` and `VIEW DATABASE STATE`; no data access.
     The deploy login gets `ALTER ON SCHEMA::dbo` and view rights; no data access.
   * Azure SQL Database: in the user database, create contained/Entra users, then run `azure-sql-database-setup.sql` with `-v ProfilerUser=... DeployUser=... FixSchema=dbo`.
2. Register the connection once (Databases page, or a saved migration connection).
3. On **SQL Profiler**, add the database from that connection and **label its environment** (Development, Test, Staging, Production). The label decides
   where tests may run (never Production) and what applying needs (typed database name and environment). Only someone with the deploy permission can
   change a label afterwards.
4. For testing fixes, register a non-production copy of the database (a restored copy) with the label Test/Staging/Development.

Application permissions (Administration → Roles & permissions): `view.profiler` (read; parameter values redacted), `profiler.capture` (captures, mappings,
raw parameter values), `profiler.analyze`, `profiler.edit` (candidates, test cases, test runs), `profiler.review` (approve/reject/request changes,
accept or reject a verification), `profiler.deploy` (apply), `profiler.rollback`. Administrators have all of them. The built-in Viewer and Operator
roles have no access. Every API action checks its own permission.

## Capture

* **Scope is optional.** One database is always required (never the whole server). Without a selection every stored procedure of that database is
  traced (module events filtered on `object_type` 'P '/'PC', so functions and triggers are not; RPCs without the driver's system calls such as
  `sp_reset_connection`, `sp_executesql`, cursor and prepare calls). Procedures seen for the first time are named from `sys.objects` of the
  database. **Also trace ad-hoc and parameterised SQL** adds `sp_executesql` and SQL batches of that database (shown as kind "Ad-hoc SQL").
  Optional filters: application name (LIKE), login (LIKE), session id. Correlation is a view filter. Statement detail needs selected procedures.
* **Engines without `module_start`** (seen on Azure SQL Database): only `rpc_completed` and `module_end` are required. A call's start is derived from `module_end` minus its duration, so nesting and paths still come out right; calls still running appear when they finish. `error_reported` and `attention` are used when offered (otherwise failures and cancellations come from the RPC result).
* **Execution path**: every procedure call carries its path, e.g. `dbo.usp_CustomerSummary → dbo.usp_OrdersForCustomer`, shown in the list and as a
  tree in the call detail. Call ids stay stable while a trace is read, so links to a call keep working.
* **Engine-side filters on every event**: the database id, the selected object ids (module events) or names (RPC completion), and
  `NOT client_app_name LIKE 'VishAi%'` (this application's own monitoring, profiler, migration and toolkit connections), plus `is_system = 0` where offered.
* **Events**
  * Standard: `rpc_completed` (duration, CPU, reads, writes, rows, result, parameter values as sent), `module_start` / `module_end`
    (calls through `EXEC` in batches and nested calls; duration and rows), `error_reported` (severity ≥ 11), `attention` (client cancel/timeout).
  * Focused (explicit, at most `Profiler:FocusedMaxMinutes`): adds `sp_statement_completed` for the chosen procedures only. "Record plan handles"
    adds `query_hash` and `plan_handle`; a cached (estimated) plan can then be opened. No showplan event is ever used.
  * Entity SQL: `rpc_completed` of `sp_executesql` and `sql_batch_completed` only when the text contains a configured anchor or the
    instrumentation tag (`LIKE` predicate on the server). `sql_statement_completed` and broad batch capture are never used.
* **Grouping**: events of one request share an activity id (`TRACK_CAUSALITY`). Inside it `module_start`/`module_end` form a call stack, so a
  selected procedure running inside another selected procedure is a *nested call* of its parent, never a second invocation. The RPC completion
  adds CPU, reads, writes and the result. Separate executions stay separate even with identical text.
* **Status**: Completed · Failed (RPC result Error, or an error that reached the client: `error_reported.is_intercepted = false`; when the engine does
  not say whether TRY/CATCH intercepted it, the error is not assumed to be handled) · Cancelled (attention / RPC result Abort) · Timed out (only when a
  correlated client reports it through `POST /api/profiler/sessions/{id}/client-events`) · Running · Incomplete (no completion event: outcome
  unknown, never assumed successful). An error intercepted by TRY/CATCH leaves a Completed call with the error listed.
* **Metric labels**: every call says how its numbers were measured (`rpc_completed: duration, CPU, reads, writes measured`, `module_end: duration
  measured; CPU/reads not reported by this event`, `... sum of captured statements`). Missing values show as "–", never as 0.
* **Limits**: duration (`Profiler:MaxCaptureMinutes`), stored events per capture (`MaxEventsPerSession`), ring buffer size/events, retention of
  unsaved captures (`RetentionDays`). The capture shows events read, stored, excluded, **dropped by the engine**, **lost between reads** (gaps in
  `package0.event_sequence`) and whether the output was **truncated**.
* **Reading**: a background collector reads every 5 s while events arrive and backs off to 30 s when idle. A lease on the capture row keeps two
  application instances from reading the same capture. After a restart, running captures are resumed; a session that disappeared from the server
  (restart, failover, removed by someone) is marked with the reason and its events are kept.
* **Cleanup**: the application only ever stops/drops sessions named `VishAi_Prof_*`. **Clean up** removes leftovers the application is not running;
  `sql/profiler/cleanup.sql` does the same from SSMS. `system_health` and any DBA session are never altered.
* **Privacy**: statement text is stored with literals replaced by `?`; the raw text (parameter values) is stored encrypted (Data Protection) and only
  shown to people with `profiler.capture`, on request. Exports (CSV/JSON) are redacted and guarded against spreadsheet formula injection.
* **Pause Display / Resume Display** only stop refreshing the page; the capture keeps running on the server until **Stop Capture** or its end time.

## Entity calls

Entity operations are application concepts; the database cannot know them. The profiler accepts only explicit evidence:

1. **Procedure mapping** (`Order.Load` = `dbo.usp_LoadOrder`): calls of that procedure carry the entity operation.
2. **Text mapping** (a distinctive piece of parameterised SQL, 6–200 characters): labelled *inferred from configured text*; used as a narrow
   server-side `LIKE` filter for `sp_executesql`.
3. **Fingerprint mapping** (the 16-character fingerprint shown on a captured call): labels calls captured through 2 or 4; it never widens a capture.
4. **Instrumentation** (most precise): copy `src/ReportScheduler/Services/Profiler/EntityTagging.cs` into the application and add
   `options.AddInterceptors(new EntityTagCommandInterceptor())` to its EF Core context; wrap work in `using (EntityTag.Begin("Order", "Load", requestId))`.
   Text commands get `/*vishai:entity=Order;op=Load;corr=<id>*/`; stored-procedure commands get the same text in CONTEXT_INFO (one extra round trip).
   Procedures called in the same request inherit the entity and correlation. With a correlation id, N+1 patterns (the same call many times in one
   request) are a confirmed finding; without it they are reported as *not evaluated*.

A table name in SQL text never classifies a call. SQL that no mapping or tag claims is not stored and does not appear in the default view.

## SP Diagnostics

Rule catalog (ids, versions, what each detects, evidence type, whether a fix is automated): [`RULE-CATALOG.md`](RULE-CATALOG.md), generated from
`Services/Profiler/SpRules.cs`. Each finding has rule id and version, severity, **Confirmed** or **Hypothesis**, the exact evidence, the line,
recommendation, trade-offs, validation, and fix support. Evidence types are labelled: *definition (parsed)*, *metadata*, *captured*, *aggregated:
plan cache*, *aggregated: Query Store history* (never presented as one execution), *system_health*. Query Store is used only when it is already
on; the application never switches it on. A scan, cursor, `SELECT *` or missing-index hint is never reported as a confirmed defect. Encrypted,
CLR and natively compiled procedures are analysed as far as possible and marked unsupported for rewrites.

## Fixes

* **Automated candidates** (AST span replacement, re-parsed, contract checked): `SPD001` adds `SET NOCOUNT ON` (only when NOCOUNT is never set);
  `SPD002` rewrites `YEAR(col) = x` as a range when `col` is date/datetime/datetime2/smalldatetime (from metadata) and `x` is an integer literal or
  int/smallint/tinyint parameter/variable. Anything else is **Manual Fix Required**: a developer writes the candidate, and it goes through the same
  tests and review. NOLOCK, RECOMPILE, OPTIMIZE FOR UNKNOWN, FORCESEEK, MAXDOP, indexes and plan forcing are never proposed as automatic fixes.
* **Every candidate** has the original definition and hash, the proposed definition, a side-by-side diff, the explanation linked to findings,
  forward and rollback scripts (`ALTER PROCEDURE` with the original `ANSI_NULLS`/`QUOTED_IDENTIFIER`, so permissions are kept), the rollback
  limitation, required permissions, dependency/compatibility/signature checks and expectations. A candidate must keep the procedure name, every
  parameter (name, type, OUTPUT, READONLY, default) and the procedure options (EXECUTE AS, RECOMPILE...), and contain exactly one statement.
  Signed procedures are blocked (ALTER removes the signature).
* **Hashes** are SHA-256 of the definition with its header normalised to `CREATE PROCEDURE`, so CREATE / ALTER / CREATE OR ALTER text compares equal.

## Copy procedure, comparison and sharing

Every candidate can be created **next to the original** as `<name>__fix_v<version>` in the same database (**Create copy**): the original is
not changed, so both can be run side by side with the same parameters. **Compare both** reads the live original and the live copy and shows every
difference side by side plus a unified diff. **Differences (HTML)** downloads a self-contained report (both versions, the findings, the explanation,
the diff) to send to someone; **Scripts (.sql)** downloads one file with the copy, forward and rollback scripts. **Drop copy** removes only the
copies this fix created (`__fix_vN`). In Production creating a copy needs the deploy permission. Separately, **apply** always creates a backup
procedure `<name>__bak_<time>` of the previous version.

When a database is chosen, the page checks it at once: platform (SQL Server, Managed Instance, Azure SQL Database / Hyperscale), session scope,
permissions, and, when something is missing, the exact GRANT script for that engine and that login. Above the calls a summary shows the calls,
failures, cancellations, the slowest procedures (median and single call), the most CPU and the most called; each call shows its wait time
(duration minus CPU).

## Testing

* Runs on an explicitly selected database labelled Development, Test or Staging (never Production), whose procedure must be exactly the version the
  candidate was made from (hash check). Captured production calls are never replayed.
* Test cases are reviewed inputs: parameters as JSON, an optional read-only check query (data changes), "row order is part of the contract", and
  "roll back after each run". Rolling back limits changes to the test database; it does **not** undo external side effects (e-mail, linked servers,
  sequences, identity values, files).
* For each version: one warm-up run (discarded) and `Profiler:TestRuns` measured runs per case; original first, then the candidate on the same
  connection. Elapsed time is client-measured; CPU, reads and writes come from the session's own `sys.dm_exec_sessions` counters. Caches and server
  settings are never changed. One extra run per version with `SET STATISTICS XML` compares plan operators and warnings.
* Correctness: result sets (columns, types, rows), return code, output parameters, error number and check-query results must be identical; a case
  whose original is not deterministic fails as unprovable. Performance: not worse than `MaxDurationRegressionPct` / `MaxCpuRegressionPct` /
  `MaxReadsRegressionPct`. **A faster candidate with different results fails.**
* The original is restored afterwards and its hash verified (this exercises the rollback path); a failed restore fails the run.

## Review, apply, verify, rollback

States: Detected → Investigating → Candidate Ready → Testing → Awaiting Review → Approved → Applied → Verifying → Done, plus Manual Fix Required,
Test Failed, Rejected, Deployment Failed, Verification Failed, Rolled Back. Only `FixWorkflow` changes a state (unit-tested).

* **Approve** needs a passed test of the current candidate; in Production the reviewer must not be the candidate's author
  (`Profiler:RequireDifferentReviewerInProduction`). Approval never touches a database. Saving a new candidate version drops the approval.
* **Apply** (`profiler.deploy`; **Approve and apply** needs review and deploy): Production asks for the database name, other environments only
  for the click. The live definition hash must equal the candidate's original hash (otherwise the candidate is **stale**: blocked, back to
  Investigating); dependency and signature checks must pass. In one transaction the application creates a **backup procedure**
  `<name>__bak_yyyyMMdd_HHmmss` with the current definition, ALTERs the procedure, and checks that the stored definition hashes to the approved
  proposal (otherwise everything is rolled back). The previous definition is also stored with the deployment. The deploy login needs
  `CREATE PROCEDURE` for the backup (setup scripts grant it).
* **Verify** (automatic after apply, can be re-run): live definition = approved candidate; parameters, first result-set shape, object permissions,
  unresolved references and module settings unchanged. Failure → Verification Failed (never Done).
* **Done** only after a reviewer accepts a deployment whose checks passed, for the stated environment. A passed test alone never marks anything Done.
* **Rollback** (`profiler.rollback`): type the database name; restores the stored original, only if the live procedure is still the applied
  candidate (it refuses to overwrite someone else's later change).

Fix History keeps findings and evidence, every candidate version, test results, review decisions with notes, deployments and rollbacks with
hashes, user names, times and environment. The application offers no way to delete it.

## Configuration (`Profiler` section)

| Setting | Default | Meaning |
|---|---|---|
| `DefaultCaptureMinutes` / `MaxCaptureMinutes` | 15 / 120 | capture length |
| `FocusedMaxMinutes` | 10 | focused (statement) capture length |
| `MaxEventsPerSession` | 50000 | stored events per capture |
| `RingBufferKb` / `RingBufferEvents` | 4096 / 5000 | server-side buffer |
| `MaxSelectedProcedures` | 50 | per capture |
| `RetentionDays` | 14 | events of unsaved captures |
| `PollMinSeconds` / `PollMaxSeconds` | 5 / 30 | adaptive reading |
| `TestRuns` / `TestTimeoutSeconds` | 5 / 120 | comparison runs |
| `MaxDurationRegressionPct` / `MaxCpuRegressionPct` / `MaxReadsRegressionPct` | 10 / 20 / 10 | test acceptance |
| `RequireDifferentReviewerInProduction` | true | four-eyes rule |
| `NPlusOneThreshold` | 5 | same call per correlated request |

## Try it

`sql/profiler/samples/sample-database.sql` creates tables and procedures with catalogued problems (run it in two databases: one labelled
Production/Staging, one labelled Test). `sql/profiler/samples/sample-workload.ps1 -ConnectionString "..."` generates calls: RPC and EXEC, a nested call,
a failure, a client timeout, mapped and instrumented entity SQL (with an N+1 pattern) and unrelated SQL that must not appear.

## What was verified, and what was not

Verified on SQL Server LocalDB (`ProfilerLocalDbTests`, real Extended Events): without a scope every procedure of the database is traced with
its path and functions are not; ad-hoc SQL on request; a captured call becomes a fix with its parameters as a test case and an automatic test;
apply creates the backup procedure; call ids stay stable; only the selected workload is captured when narrowed; this application's own calls,
unselected procedures and unmapped SQL are excluded; nested calls count once; repeated identical calls stay separate; failures (RAISERROR) and
client timeouts are visible; mapped and instrumented (comment and CONTEXT_INFO) entity calls are identified; a vanished session is recovered with
its reason; cleanup removes only `VishAi_Prof_*`; the full fix path (generate → test on a copy → review with four eyes → typed apply → verify →
Done → rollback); a stale candidate is blocked; failed verification cannot become Done; rollback refuses to overwrite a later change; a manual
candidate that changes the contract is refused, and one that is "faster" but returns different rows fails its test. Browser QA
(`tests/qa/qa_profiler.py`, 81 checks): Profiler link on the database tab starts tracing at once, path in list and tree, Analyze this call runs by
itself, the fix records its call and gets its test case, Approve and apply with backup procedure, rollback. The setup script was run on
LocalDB and its logins checked (capture works; ALTER and data access refused for the profiler login). Unit tests cover the DDL builder, parser,
grouping, rules, transformations, workflow and access rules.

Not verified here: Azure SQL Database (including Hyperscale) and Managed Instance were not available. The database-scoped DDL, the
`dm_xe_database_*` reader and the Azure setup script follow the documented engine surface and are covered by unit tests of the generated text only.
