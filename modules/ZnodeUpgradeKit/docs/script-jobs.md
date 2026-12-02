# Scheduled script jobs

> Kit edition of the VishAi guide. Pages live under `/ZnodeUpgrade/...`, instances come from **Connections** (`/ZnodeUpgrade/Connections`), and code paths are relative to `src/Znode.UpgradeKit/`. See [../README.md](../README.md) and [../INTEGRATION.md](../INTEGRATION.md).

Menu: **ZnodeUpgrade › Scheduled script jobs** (`/ZnodeUpgrade/ScriptJobs`).

**Who may do what.** Administrators may do everything. An administrator can give a custom role (Administration › Roles & permissions):
- **Scheduled script jobs** (`view.scriptjobs`): see jobs, steps, scripts, runs, diagrams and logs.
- **Scheduled script jobs: create and edit** (`scriptjobs.edit`): developers can build and change jobs, switch schedules on or off and remove jobs. A changed job waits for a new approval.
- **Scheduled script jobs: run** (`scriptjobs.run`): run an approved job now, stop a run, retry from the failed step.

**Approval stays with administrators** and cannot be granted. People see only the instances on their own instance list (from the connection source), and a step can only be pointed at one of those.

A job is an ordered list of T-SQL steps. Each step runs a stored procedure or script in one database of any instance on the Connections page: a saved or configured connection, or one the host application provides. The platform can be on-premises SQL Server, Managed Instance or Azure SQL Database. One job can mix them, for example step 1 on an on-premises server and step 2 on Azure SQL Database. The steps run one after another, on a schedule or when you press **Run now**. This covers the "no SQL Agent on Azure SQL Database" gap and puts jobs for every server in one place.

## Creating a job

1. **➕ New job**. Give it a name.
2. **Schedule**: on demand only, every N minutes, every hour, every N hours, daily, weekdays, weekly (pick days), monthly (day 1 to 28) or a custom five-field cron. The time zone defaults to your browser's. The preview shows the next fire times.
3. **Steps**: for each step choose the instance, type or pick the database, and write the T-SQL. `GO` separates batches. **Load .sql** reads a file. **Test** connects and shows the platform, the server name and whether changes are allowed. **⧉** copies a step, for example to run the same script on another instance.
4. Per step:
   - **If it fails**: stop the job (default), or continue with the next step.
   - **Retries** and **Wait (s)**: SQL errors and lost connections are retried. Refused checks are not.
   - **Timeout (s)**: applies to each batch.
   - **Enabled**: a disabled step is skipped.
5. **E-mail**: never, when a run fails, or after every run. It uses the SMTP settings on the Configure page.
6. **Save**. The **Flow** diagram on the right shows the chain as you edit.

## Approval

Nothing runs, on the schedule or on demand, until an administrator **approves** the job by typing its name. The approval covers exactly what the administrator had on screen: the steps, targets, scripts, failure handling, **the schedule and the e-mail recipients**. If someone saved a change while the page was open, the approval is refused ("the job changed after you opened it"). Changing any of these withdraws the approval and pauses the schedule until the job is approved again. Changing the name or description, or switching the schedule on or off, does not need a new approval.

Approval is refused while a problem blocks the job:
- `SHUTDOWN`, `xp_cmdshell` or `DROP DATABASE` appear anywhere in a script.
- A script uses `USE` to switch to another database. Make a separate step for that database instead.
- A script has an SQLCMD block that the batch splitter cannot run.
- A step targets a connection that does not have **Allow changes** on (Connections page, or `AllowChanges` in configuration).

## How a run executes

- Each step opens its own connection, with application name `ZnodeUpgradeKit ScriptJobs`, to its instance and database.
- A step runs as **one transaction**: a failure or a Stop rolls back everything that step changed. A script that contains a statement SQL Server refuses inside a transaction runs batch by batch instead, and the log says why. Examples of such statements are `ALTER DATABASE`, full-text statements and `BACKUP`.
- **Linked servers** (for example a sync to Azure SQL Database through `EXEC ('...') AT [AzureLink]` or `INSERT AzureLink.Db.dbo.Table ...`): inside a transaction a remote write becomes a distributed transaction (MSDTC), and Azure SQL Database cannot join one (Msg 7391 "unable to begin a distributed transaction"). Such a step therefore runs **batch by batch without a wrapping transaction, exactly as in SSMS**. This applies when:
  - the script names the linked server (four-part name, `EXEC ... AT`, `OPENQUERY`, `OPENROWSET`/`OPENDATASOURCE`, or any name in the server's `sys.servers` list), or
  - you untick **One transaction** on the step (needed when a procedure it calls uses the linked server inside).

  If a wrapped step still hits a distributed-transaction error, the attempt has been rolled back completely, so it runs once more without the wrapper and the log says so. The linked server must have **RPC Out** on for `EXEC ... AT`, and a login mapping for the login the kit connects with (often a SQL login, not your Windows login).
- A step that ends in another database, or commits or rolls back the step's own transaction, is stopped.
- `PRINT` output and messages go to the run log.
- At most one run per job is queued or running at a time. If the schedule fires while the previous run is still going, the firing is recorded as a **Skipped** run with the reason. The same happens if it fires while the job waits for approval.
- If the application stops during a run, the run is marked Failed (interrupted) and is never restarted on a guess. The running step's transaction is rolled back by SQL Server.

Run results:

| Status | Meaning |
|---|---|
| Succeeded | Every step succeeded (or was skipped). |
| Failed | A step set to "stop the job" failed. The steps after it are Cancelled. |
| Completed with errors | Only steps set to "continue" failed. |
| Stopped | Somebody pressed Stop. |
| Skipped | The schedule fired but nothing ran (reason shown). |

**↻ Retry from step N**, on a failed or stopped run, starts a new run at the failed step. The earlier steps are recorded as Skipped. It is offered only while the job is still approved in the same form.

## Pages

- **Overview**:
  - Counters: jobs, on a schedule, running now, waiting for approval, failed and succeeded in 24 h, next run.
  - **Running now**, with the current step and a Stop button.
  - **Schedule timeline**: one lane per job. The last 24 hours of runs are bars coloured by result; the next 24 hours of fire times are diamonds.
  - The job list with each job's chain of steps, approval state, schedule switch and Run now.
  - Run history, filtered by job.
- **Job** (`/ZnodeUpgrade/ScriptJobs/Edit/{id}`): editor, live flow diagram, problems, approval and Run now, and recent runs.
- **Run** (`/ZnodeUpgrade/ScriptJobs/Run/{id}`):
  - A flow diagram coloured by each step's status.
  - A step timeline (Gantt).
  - The steps table: platform, server, attempts, batches, rows, time and the error.
  - The exact script each step ran (download).
  - A live log.

Every save, approval, run, stop and retry is written to the audit log (`MonitorAudit`).

## Implementation

| Piece | Where |
|---|---|
| Entities and tables `rpt.SjJobs/SjSteps/SjRuns/SjRunSteps/SjRunLogs` | `Data/SjEntities.cs`, migration `sj-001-script-jobs` in `Data/DbaMigrations.cs` |
| Pure rules (validation, approval hash, schedule wording, outcome, retry point) | `ScriptJobs/SjLogic.cs` |
| Jobs, approval, runs, overview, Hangfire recurring sync | `ScriptJobs/SjService.cs` |
| Hangfire jobs: `FireAsync` (recurring `script-job-{id}`) and `RunAsync` (one run) | `ScriptJobs/SjRunner.cs` |
| API `/api/script-jobs` (rights: `SjRights`) | `ScriptJobs/SjApi.cs` |
| Pages and diagrams | `Areas/ZnodeUpgrade/Pages/ScriptJobs/*.cshtml`, `wwwroot/js/script-jobs.js`, shared diagrams `wwwroot/js/va-flow.js`, `wwwroot/css/script-jobs.css` |
| Tests | `tests/Znode.UpgradeKit.Tests/ScriptJobsTests.cs` (unit + LocalDB), `tests/qa/qa_script_jobs.py` (browser) |

## Not verified

- No live Azure SQL Database or Managed Instance was available. The platform detection (`SERVERPROPERTY('EngineEdition')` 5 and 8) and the per-database connection are the same as in Post 10x Migration and ZnodeUpgrade.
- The failure e-mail was not sent in testing; the QA runs use "never".
