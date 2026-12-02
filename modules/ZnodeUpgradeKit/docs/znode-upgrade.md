# ZnodeUpgrade from 9x to 10x

> Kit edition of the VishAi guide. Pages live under `/ZnodeUpgrade/...`, instances come from **Connections** (`/ZnodeUpgrade/Connections`), and code paths are relative to `src/Znode.UpgradeKit/`. See [../README.md](../README.md) and [../INTEGRATION.md](../INTEGRATION.md).

Upgrades **one selected Znode database in place** with the upgrade scripts you supply. No AI is used anywhere in this module.

## Who can do what

| | Administrator | Custom role with **ZnodeUpgrade: run upgrades** (`znode.run`) | Custom role with **ZnodeUpgrade** (`view.znode`) | Built-in Viewer / Operator |
|---|---|---|---|---|
| Upload, edit (new revision), order, enable/disable, remove library scripts; set From/To versions | yes | no | no | no |
| Check a database's version, view scripts and history, download reports | yes | yes | yes | no |
| Choose the scripts and their sequence, exclusions, Start Upgrade, Retry / Ignore / Stop | yes | yes | no | no |

Give the permission in **Users & roles**: create a custom role (for example "Upgrade operator") with *ZnodeUpgrade: run upgrades* and assign it to the people who run upgrades. Every API request checks the right permission on the server (`ZupRights`); the page only hides what the person may not use.

Menu: **ZnodeUpgrade from 9x to 10x** (tabs *Upgrade* and *Upgrade history*).

## Using it

One page, three areas:

1. **Database.** Pick an instance (the connections on the Connections page, or the ones the host application provides), then a database, then **Check Version**. The page shows the **last record inserted** into ZnodeMultifront:

   ```sql
   SELECT TOP (1) VersionName, Descriptions
   FROM ZnodeMultifront
   ORDER BY [ZnodeMultifrontId] DESC;   -- the table's identity column; CreatedDate when there is none
   ```

   It shows only that one record and names the column it ordered by. (Ordering by VersionName as text, `ORDER BY 1 DESC`, returned an older record: as text "Znode_9_9" sorts after "Znode_9_10".) If the table or a column is missing, or the table is empty, you get a clear error and nothing can be started.

2. **Upgrade.** The scripts that apply to that version are listed as **Order | Select | Script Name | Status**, already ticked:
   - **Choosing the scripts.** You can untick scripts at the end of the list to stop at an intermediate version. A script in the middle can only be left out with **Skip with reason**, which is recorded as *Skipped by User*. Gaps are refused.
   - **Excluding parts of a script.** **View** shows the SQL. **Exclude changes…** leaves single batches out *for this run only*, for example an `OmsSavedCart` change that this 10x project does not need. A reason is required. The search box finds the batches that mention an object.
   - **Before you start.** Instance, database, original version and the execution order are shown above **Start Upgrade**. Starting authorizes the whole reviewed sequence.
   - **Where you are.** A step tracker at the top shows Choose database → Review & start → Running (or *Waiting for you*) → Result. Client project, Backup & restore and Azure SQL readiness are folded sections you open only when you need them.
   - **How long it took.** The run card and the Result show the **execution time**: how long the scripts actually ran, every attempt included (a retried script counts both runs). When the upgrade paused, they also show the **total elapsed** time from the first start to the end, and how much of it was spent waiting for a decision. Each script shows its own time (and attempts), the History list has an Execution time column, and the HTML report and the e-mail include it. Runs from before this change show the last attempt of each script only.
   - **Notifications.** One per upgrade. On the ZnodeUpgrade pages the page itself shows the progress, so no floating card repeats it. On any other page one VishAI card shows the running upgrade (or *decide* when it waits for you) with a link back.
   - **Leaving the page.** The upgrade runs on the server. Going to another menu, refreshing or closing the browser does not stop it. When you come back, the page reopens the same instance, database, project and run. An **Upgrades in progress** panel at the top lists every open run, and the VishAI progress card on any page shows the running upgrade with an **open** link.
   - **Progress.** The run shows *Running Step 3 of 8 — ScriptName.sql*, and each step shows Pending, Running, Completed, Failed or Skipped by User. A browser refresh does not stop it.
   - **Each script is all-or-nothing.** A script runs inside one transaction, and the version it should record is checked before the commit. If any batch fails, the version is wrong, the connection drops or the app stops, the whole script is rolled back. The database is then exactly as it was before that script, with every earlier script still applied. Fix the cause and use **Retry After Fix**, which runs the script again from its first batch. You do not need to restore the database.
     - SQL Server refuses a few statements inside a transaction: ALTER DATABASE (not ALTER DATABASE SCOPED CONFIGURATION), CREATE/DROP DATABASE, full-text catalogs and indexes, BACKUP/RESTORE, RECONFIGURE, DBCC SHRINK*, memory-optimized tables and RESUMABLE index operations. A script that contains one runs batch by batch as before, and the log says so.
     - If SQL Server still refuses a statement (error 226, 574, 3021 or 15002), the retry dialog pre-ticks **Run without the protecting transaction** for that step.
     - If a script runs its own ROLLBACK, or a COMMIT without its own BEGIN, it ends the protecting transaction. The run stops there instead of continuing unprotected.
     - The protecting transaction holds its locks and grows the log until the script ends. That is fine on a copy that nobody else is using.
   - **When an error happens.** The run stops immediately. The other steps stay pending, and the page shows the failed script, the SQL error, the batch and line, and the SQL around the failing line. You then choose one of these:
     - **View/Edit Script.** Edit the file and save a new revision. The run still uses its original revision until you attach the new one with a retry.
     - **Retry After Fix.** The dialog proposes where to continue, based on what already committed:
       - After a script that ran as one transaction (the normal case), it runs the script again from its first batch, because nothing of it was kept.
       - Without the protecting transaction, it continues at the failed batch.
       - If a transaction that began in an earlier batch was rolled back, it continues at the batch where that transaction began.
       - Committed batches are not run again unless you tick "run them again".
       - It refuses a start that would leave a batch out, or that would need a temporary table made by a batch that will not run.
       - You can attach the latest revision.
     - **Ignore This Change & Continue.** Shows exactly which batch, or rest of the script, will be skipped. It needs a reason and a confirmation.
       - After a script that ran as one transaction, skipping one batch runs the script again from its first batch, without that batch.
       - Without the protecting transaction, it is refused when a transaction that spanned earlier batches was rolled back, or when later batches use objects or temporary tables made by the failed batch.
       - It is also refused when a later selected script starts from the version this script records.
     - **Stop Upgrade.** The remaining steps stay pending and the database is released. Nothing is rolled back automatically.
     - **Resume.** A stopped run is not lost: **▶ Resume from Step N** (on the run, in the review of that database, and in the "Upgrades in progress or stopped" panel) continues the *same* run from the step where it stopped. Completed steps are not run again; the step numbers, attempts, execution time and history carry on (before, starting again made a new run numbered from Step 1). A script cancelled inside its protecting transaction runs again from its start; one without it continues at the cancelled batch. A run stopped while it waited for a decision on a failed script goes back to that decision (Retry After Fix / Ignore). Resume is refused, with the reason, when a newer run was started on the database, another run holds it, the connection reaches a different database, or the database version is no longer the one the run stopped at. **Start Upgrade** on a database with a resumable run asks first, because the new run is chosen again from the current version and the old run can then no longer be resumed.
     - **Queued.** A queued run says how long it has waited for a background worker. If its background job can never run (deleted on the Hangfire dashboard, failed before it claimed the run, or lost with the job storage), the run is handed to a new job automatically and the log says so; a job only ever claims a run that is still Queued, so this cannot run anything twice.

3. **Result.** After the run finishes or stops, the version query runs again. The result shows:
   - Instance and database.
   - Previous and current VersionName and Descriptions. If the final read fails, the current version is shown as *unavailable* with the reason.
   - Completed scripts, failed changes, changes skipped by the user, and pending scripts.
   - The **Changes Not Applied** table: script and revision, the statement or batch, error, reason, status, and **View/Edit File**.
   - Downloads: CSV, HTML, or a zip with the report plus the exact SQL files involved.

   The message depends on how the run ended:
   - *Database X upgraded from A to B.* (every step verified)
   - *Database X reached B from A with exclusions. Review the skipped changes below.*
   - For a stopped run: the stopping point and the observed version, never "upgraded".

**Manage Upgrade Scripts** (collapsed at the bottom) is a one-time setup shared by every project:
- **Upload.** Select any number of `.sql` files at once (each up to 50 MB, `ZnodeUpgrade:MaxFileBytes`); the browser uploads them one by one with progress. They are saved in the application database and reused by every later upgrade, so upload them only once. If a selected file has the same name as a saved one, the page asks once: **Replace** (the saved file is overwritten and keeps its place in the order; no second copy is stored, and the old text survives only in the history of runs that already used it), **Keep existing, upload only new**, or **Cancel**. The same content is always skipped. Behind IIS, raise `maxAllowedContentLength` in `web.config` for files over about 20 MB.
- **Order.** New files are placed by the version they record (numbers compared as numbers, so 9.6.10 comes after 9.6.2); the order you set is stored in the database and never reset by uploads, replacements or page loads. **Arrange by version** sorts the whole library that way in one click. Drag a row with the mouse (here or directly in the Upgrade list) (the pointer turns into a grab hand over a row; a blue line shows where it will land), or use ▲ ▼ from the keyboard. The new order is saved at once. The file name is never used to decide the order.
- **Enable or disable** a file.
- **View/Edit.** Every save is a new revision with a SHA-256 checksum, and older revisions stay viewable and downloadable.
- **Versions.** Set the starting and target version when they cannot be detected.

## How it decides

- **Which scripts apply.**
  - **Reading the file's checks.** Each revision is scanned (comments and strings are not code) for the file's own checks: `VersionName = '9.6'` comparisons (directly or through a variable read from `VersionName`), and the version it writes (`INSERT INTO ZnodeMultifront (…VersionName…) VALUES ('9.7', …)` or `UPDATE ZnodeMultifront SET VersionName = '…'`).
  - **From and To.** The value it writes is *To*. A single other compared value is *From*. More than one candidate means no guess is made.
  - **Where the run starts.** The first enabled file whose From equals the current version. Otherwise, the file after the last one whose To equals it. Otherwise (the real Znode files only state the version they record) the first file that records a newer version than the database, comparing the numbers in the names (9.6.10 after 9.6.2, 9.0.5.1 after 9.0.5, 10 after 9); files without a version right before it come along.
  - **When neither exists.** Nothing is ticked and you choose. The files' own guards are never bypassed.
- **Version checkpoints.**
  - Before a step with a known From, the version query must return that From.
  - After a step with a known To, it must return that To.
  - Otherwise the run stops as a *version checkpoint* failure. The version is also read after every script, for information.
- **Execution.**
  - **One run per database.** A Hangfire job (no automatic retry) runs the run. A filtered unique index on the run table plus a session application lock `VishAi_ZnodeUpgrade` in the target allow only one run per database.
  - **Batches.** Each script runs on its own session. GO splits batches (SQL-aware, `GO n` repeats). `:setvar` / `$(var)` are substituted, and every other SQLCMD command blocks the file with its line.
  - **Staying in the database.** A `USE` of another database stops the step. After every batch the tool checks `DB_NAME()` and `@@TRANCOUNT`.
  - **Transactions.** A transaction still open at the end of a script is rolled back and reported.
  - **What is captured.** Messages, errors (number, line inside the file), batch position and durations go to the log.
- **History.** Runs, steps, revisions, log and changes not applied live in the application database (`rpt.ZupLibScripts`, `ZupLibRevisions`, `ZupUpgradeRuns`, `ZupUpgradeSteps`, `ZupUpgradeLogs`, `ZupUpgradeIssues`; migration `zup-002-script-library-revisions`). Nothing is written to the upgraded database except by the supplied scripts. Revisions are never changed or deleted. Removing a library file only hides it.

## Upgrade history and cleanup

The **Upgrade history** tab lists every run. Filter by text (database, instance, user), by age (more than 7, 30 or 90 days ago) and by status (completed, stopped, open). Administrators can delete one run (🗑️) or press **Clear history** to delete every finished run in the filtered list, with its steps, logs and failure records. Open runs (running or waiting for a decision) are never deleted. The upgraded databases are not touched, and each cleanup is written to the audit log.

## After-upgrade scripts and Save project

Under the scripts list, **After-upgrade scripts** takes the files to run on the same database after the upgrade scripts (for example the files that follow the 10x upgrade): upload any number, drag a row or use ▲ ▼ to set the order (saved at once), untick one to leave it out of this run. Without a project they are kept in a draft project.

**💾 Save project** (next to Start Upgrade, and in the Result after a run): enter the client name and the stage of this database (Dev, UAT, Production...). It names the project (a draft is renamed), records the database as that stage and saves the plan: chosen upgrade scripts, skips with reasons, excluded batches and the after-upgrade files in their order. On UAT and Production choose the project, add or Use the stage, check the version, and the same steps are ready.

## Client projects (Dev → Stage → Production)

The **Project** section at the top keeps the migration of one client (UNEC, TCG, HYG...) for every cycle:

1. **Create project**: type the client name and press Create project.
2. **Stages**: choose the instance and database in section 1, type the stage (Dev, QA, Stage, UAT, Production or your own) and press *Save the selected instance and database as this stage*. **Use** on a stage fills in the instance and database and checks the version.
3. **Plan**: review the scripts once (selection, skips with reasons, excluded batches, post-migration scripts) and press **Save as project plan**. Every later check of that project starts from this plan; the page lists what changed in the library since (removed or disabled scripts, and excluded batches of a script that has a new revision, which are not carried over).
4. **Post-migration scripts**: .sql files of this client only (upload any number; same-name files ask before replacing; order with the arrows; enable, view/edit as revisions). They run after the upgrade scripts with the same safety rules, and can also be run on their own.
5. **Migration cycle**: the stage table shows the last upgrade of each stage (status, version before and after) and the last Azure SQL check.

Who: anyone with *ZnodeUpgrade: run upgrades* (and administrators) manages projects and their scripts; the shared library stays administrators only.

## Azure SQL readiness

**Check Azure SQL compatibility** (read-only) lists what Azure SQL Database does not support, as Blocker or Warning, with the object, the line and the fix: xp_cmdshell and other xp_ procedures, OLE Automation (sp_OA*), linked servers and OPENQUERY/OPENROWSET/OPENDATASOURCE, file access (BULK INSERT, OPENROWSET BULK), Database Mail, SQL Agent calls, server configuration and trace flags, Service Broker (code and objects), EXECUTE AS LOGIN, server-level statements and legacy login/server procedures, linked-server setup, custom messages (sp_addmessage, RAISERROR with a number above 50000), SQL Trace, BACKUP/RESTORE, FROM/TO FILE, sp_execute_external_script, sp_MSforeachtable/sp_MSforeachdb, the error log, event notifications, server-wide cache clearing, cross-database references and synonyms (from the dependency catalog), CLR objects, types and assemblies, FILESTREAM/FileTables, filegroups other than PRIMARY, memory-optimized tables (Premium / Business Critical only), database audit specifications, compatibility level below 100, TRUSTWORTHY and cross-database ownership chaining, SQL users that belong to a server login, Windows users and encrypted modules. Comments and string literals are not counted, and line numbers count comment lines.

What is **not** reported, because Azure SQL Database supports it: XML (`Tbl.Col.value('key[1]', 'varchar(max)')`, `@x.nodes('//filter') Tbl(Col)`, `.query`, `.exist`, `.modify`, `FOR XML`, `OPENXML` with `sp_xml_preparedocument`), JSON (`OPENJSON`, `JSON_VALUE`, `JSON_QUERY`, `ISJSON`), hierarchyid and geography/geometry methods, `THROW`, and RAISERROR with a message text. SQL Server records a method call such as `Tbl.Col.value(...)` in `sys.sql_expression_dependencies` as an ambiguous three-part name (database `Tbl`), which older versions of this check reported as a cross-database reference; ambiguous names ending in a type method are now left out. An ambiguous name whose first part is not a database on the server is a Warning ("may call ..."), never a blocker, and gets no DROP. Scans made before this change still show the old rows: run the check again.

Tick the rows to remove and either **Download cleanup script** or **Add cleanup script to <client>**: it becomes a post-migration script with one guarded DROP per batch in a safe order (modules and synonyms, CLR objects, types, assemblies, Service Broker services, queues, contracts, message types, users); rows that need a manual change (tables with data, FILESTREAM, filegroups) are listed as comments. Nothing is dropped until you run it like any other script. Each scan is kept with the project and stage.

## Backup & restore (optional)

Under the version, **Backup & restore (optional)** (opens by itself when the advice says a backup is missing):

- **Back up now** (anyone who may run upgrades): a copy-only backup (it does not disturb the regular backup chain), compressed where the edition allows, with checksums, to the server's default backup folder or to an Azure Blob container URL with a SAS token (write). Before starting it shows the database size and the estimated time (measured on earlier backups of this server, including its msdb history); while running, a progress bar, elapsed time and time left.
- **Restore from a backup** (administrators): 1. paste the backup file, an Azure Blob URL with a SAS token (read) or a path the SQL Server can read; 2. **Read backup** shows the database it holds, when it was taken, its size, its files and the estimated restore time (measured on earlier restores, otherwise from how long the backup took); 3. choose **Replace** the selected database (other connections are closed, it is set back to multi-user afterwards) or **Restore as a new database**, type the name and start. Files go next to the replaced database's files, or to the server's default data and log folders.
- The SAS token is used to create (or update) the server credential for that container; a credential the tool created is dropped again. The token is kept encrypted only while the job runs and is never logged or shown.
- One backup or restore per database at a time (unique filtered index); jobs are never retried automatically. Managed Instance: URL only, restore under a new name. Azure SQL Database: not available (use point-in-time restore in the portal). A backup made on a newer SQL Server version is refused before anything runs.

## Time estimate and advice

- **Estimated time** (above Start Upgrade, and per script in the list): a script that ran before takes the median of its last ten runs; a script that never ran is estimated from its file size and the speed measured on earlier scripts ("est."). With no history at all the page says so instead of guessing; the first run is timed and later runs get an estimate. A larger database takes longer than the measured runs.
- **During a run**: elapsed time and time left (the estimates of the remaining scripts plus what is left of the running one).
- **Database details and advice**: size, last full backup (from msdb; Azure SQL Database: automatic backups) and other connections. Warnings when there is no full backup in the last 24 hours, when other connections use the database, a planning note when the upgrade is expected to take more than 30 minutes, and a hint when the library is not in version order.

## Real Znode scripts

The Znode upgrade scripts guard themselves with `SET NOEXEC ON` when their version is already recorded ("Script is already executed...."). The tool recognises this: the rest of such a file is only compiled, the step is reported as completed with a log line saying so, and the session checks resume after the file. These scripts do not say which version they start from, so the starting point comes from the version each file records and the library order.

## Not verified

Tested on disposable LocalDB databases only: unit tests plus `ZnodeUpgradeLocalDbTests`. It has not been tested against real Znode databases or the real 9x→10x scripts. Check the detected From/To versions and the order of the real scripts once, after uploading them.
