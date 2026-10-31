# ZnodeUpgrade from 9x to 10x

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

1. **Database.** Pick an instance (servers already registered in the app, Server Vault entries you were granted, or saved DB Migration connections), then a database, then **Check Version**. The page runs exactly:

   ```sql
   SELECT TOP 1 VersionName, Descriptions
   FROM ZnodeMultifront
   ORDER BY 1 DESC;
   ```

   It shows only that one record. If the table or a column is missing, or the table is empty, you get a clear error and nothing can be started.

2. **Upgrade.** The scripts that apply to that version are listed as **Order | Select | Script Name | Status**, already ticked:
   - **Choosing the scripts.** You can untick scripts at the end of the list to stop at an intermediate version. A script in the middle can only be left out with **Skip with reason**, which is recorded as *Skipped by User*. Gaps are refused.
   - **Excluding parts of a script.** **View** shows the SQL. **Exclude changes…** leaves single batches out *for this run only*, for example an `OmsSavedCart` change that this 10x project does not need. A reason is required. The search box finds the batches that mention an object.
   - **Before you start.** Instance, database, original version and the execution order are shown above **Start Upgrade**. Starting authorizes the whole reviewed sequence.
   - **Progress.** The run shows *Running Step 3 of 8 — ScriptName.sql*, and each step shows Pending, Running, Completed, Failed or Skipped by User. A browser refresh does not stop it.
   - **When an error happens.** The run stops immediately. The other steps stay pending, and the page shows the failed script, the SQL error, the batch and line, and the SQL around the failing line. You then choose one of these:
     - **View/Edit Script.** Edit the file and save a new revision. The run still uses its original revision until you attach the new one with a retry.
     - **Retry After Fix.** The dialog proposes where to continue, based on what already committed:
       - It continues at the failed batch.
       - If a transaction that began in an earlier batch was rolled back, it continues at the batch where that transaction began.
       - Committed batches are not run again unless you tick "run them again".
       - It refuses a start that would leave a batch out, or that would need a temporary table made by a batch that will not run.
       - You can attach the latest revision.
     - **Ignore This Change & Continue.** Shows exactly which batch, or rest of the script, will be skipped. It needs a reason and a confirmation.
       - It is refused when a transaction that spanned earlier batches was rolled back, or when later batches use objects or temporary tables made by the failed batch.
       - It is also refused when a later selected script starts from the version this script records.
     - **Stop Upgrade.** The remaining steps stay pending and the database is released. Nothing is rolled back automatically.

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
  - **Where the run starts.** The first enabled file whose From equals the current version. Otherwise, the file after the last one whose To equals it.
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
