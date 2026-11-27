# DB Migration (cross-environment data migration)

A separate area of the console (top menu **DB Migration**, administrators only) that moves data between SQL Server, Azure SQL Database, Azure SQL Managed Instance and back,
and proves that it arrived. It does **not** use linked servers, OPENROWSET or any direct path between the two servers: the application opens two independent
connections (source and destination) and carries the data itself.

| Page | Address | What it is for |
|---|---|---|
| DB Migration | `/Migration` | The hub |
| Migration wizard | `/Migration/Wizard` | Source, destination, tables, dependencies, mapping, strategy, mode, SQL preview, dry run, execute, reconcile |
| Migration runs | `/Migration/Runs` | Every run: progress, log, report, reconciliation, script package, resume |
| Migration connections | `/Migration/Connections` | Save and test endpoints (SQL login, Windows, Microsoft Entra, managed identity) |
| Compare databases | `/Migration/Compare` | Records matched by business key, structure and procedures, row counts and leftover tables, module diagrams |

## Execution modes

| Mode | What happens | Writes to the destination |
|---|---|---|
| **A. Generate SQL scripts** | Reads the source and writes SQL files to disk (streamed, never assembled in memory): one file per batch, one transaction per file, a `manifest.json` (batch numbers, expected row counts, SHA-256 per file), `run-all.sqlcmd` (SQLCMD package using `:r` and `GO`), `verify.sql` and `README.txt`. You review, download and run them yourself. | No |
| **B. Direct transfer** | The application streams rows from the source (`SqlDataReader`, `SequentialAccess`) into a session temp table on the destination (`SqlBulkCopy`, `EnableStreaming`), then applies the batch in one transaction. Checkpoints are saved after every batch. | Yes, after approval |
| **C. Hybrid** | Generates the scripts as in A, runs the preflight, asks for approval, then executes exactly those files against the destination (each file is checked against its manifest checksum first) and keeps the package for audit and repeatability. | Yes, after approval |

### How a batch is applied (idempotent by design)
1. Read the batch from the source by **key range** (find the last key of the next *n* rows after the checkpoint, then read the rows up to it). Rows added meanwhile cannot shift a batch.
2. Load it into `#stg` on the destination.
3. In one transaction: translate remapped parent ids, `UPDATE` rows that differ (null-safe `EXCEPT` compare), `INSERT` rows that are missing (`WHERE NOT EXISTS` on the key). **No `MERGE`.**
4. Commit, then save the checkpoint.

A batch that is repeated (retry after a transient error, resume after a crash between commit and checkpoint, running a script file twice) finds its rows already there and changes nothing.
Strategies: **insert** (missing rows only), **update** (changed rows only), **upsert** (both).

### Identity values
* **Preserve**: the source ids are kept (`SET IDENTITY_INSERT`, needs `ALTER` on the table).
* **Remap**: the destination generates new ids. Rows are matched by a **natural key** (must be unique on the destination); child tables are re-pointed to the new parent ids through the parent's natural key (no mapping table to lose).

### Selecting only what changed (point-in-time / incremental)
The advisor reads what the source really offers and recommends the safest method, stating what each cannot see:

| Method | Sees | Does not see | Notes |
|---|---|---|---|
| Change Tracking | inserts, updates, deletes (deletes only when the run authorises them) | history between runs | Needs a primary key. Fails clearly if the retention period passed (full load needed). |
| Rowversion | every insert and update, independent of clocks | deletes | Reads below `MIN_ACTIVE_ROWVERSION()` so an open transaction is never skipped. |
| Modified date | rows changed after the saved point | deletes; changes that did not set the date; NULL dates | A few minutes of overlap (idempotent) protect against late commits and clock differences. |
| Key range | new rows with a higher key | updates and deletes of earlier rows | Single numeric key. |
| Custom filter | whatever the condition selects | deletes, history | Read-only predicate: no `;`, comments or write keywords; compiled by the source before use. |
| CDC | detected and recommended | not executable in this build | Use Change Tracking, rowversion or a modified date. |

Watermarks are saved per **pair of databases and table**, after the table finished, so the next run continues from there. The first run is a full load whose upper bound
is fixed at its start. Historical states of a row between two runs cannot be reconstructed from a table that keeps no history; the tool says so.

## Safety model
* The source is only read. Use a read-only login (`db_datareader`); the preflight warns if the source login can write.
* Nothing is written to a destination without an **approval**: you type the destination database name; the approval is tied to the exact plan (changing it invalidates it) and recorded with who and when. Deleting on the destination (Change Tracking deletes) needs its own tick.
* Constraints are never disabled: foreign keys, check constraints and triggers stay on. Tables are loaded parents first; foreign-key cycles are reported, not worked around.
* Tables are never created or altered by the tool. A missing destination table is a preflight error.
* Credentials are stored encrypted (ASP.NET Data Protection) and never returned to the browser, written to logs, scripts or manifests.
* Every action (connection saved, run created, preflight, approval, start, cancel, watermark) is written to the audit log. Run logs contain table names and counts, not data values.
* A **dry run** applies every batch inside one transaction on the destination and rolls it back at the end: it reports exactly what would be inserted, updated or skipped, and keeps nothing.
* Resume: a run that failed, was cancelled or lost its host continues from the last checkpoint. Hangfire re-queues an interrupted job; finished tables are skipped.

## Reliability and Azure SQL
* **Transient errors** (connection drops, deadlocks, failover, Azure throttling 40501 / 10928 / 10929 / 49918-49920, timeouts) are retried with exponential back-off and jitter. Other errors (constraints, wrong columns) are reported at once.
* **Adaptive batch size**: grows while batches are quick, shrinks when slow, throttled or the destination is under pressure.
* **Resource awareness**: for Azure SQL the destination's `sys.dm_db_resource_stats` (CPU, data IO, log write, memory) and for SQL Server the log fullness; the run pauses and shrinks batches when limits are near.
* **Controlled concurrency**: tables of one dependency level run in parallel up to *Tables in parallel* (default 2).
* **Large values**: NVARCHAR(MAX), JSON, XML and VARBINARY(MAX) are streamed (`SequentialAccess` + `EnableStreaming`; scripts copy them in pieces).
* Configurable batch size, command timeout, retries and throttling controls in the wizard.

## Retry from the failed point

When a run fails, gets stuck, times out, loses its connection or the application restarts, it continues from its last safely committed
checkpoint. Nobody edits checkpoint records or re-runs SQL by hand.

**What is saved.** Per table: state, committed batches and the key after the last committed batch, the batch being written (and its key
range) until its checkpoint is saved, the failed batch, the error and its kind, the last progress time and a hash of how the table is
written (columns, keys, mapping, apply statement). Per run: the attempt that owns it (lease), the worker's heartbeat, the last real progress,
and one history row per attempt (first start, Retry Failed Step, Resume Remaining Migration, automatic take-over, force take-over) with
where the work stood when it began and how it ended.

**What you see** on the run (Runs page, wizard step 10): for example *"Migration paused at dbo.OrderLine, batch 4. Completed data is saved.
Resolve the issue and select Retry Failed Step to continue."*, the last checkpoint, the last progress time, when the worker was last seen and
what to fix (timeout, connection, permission, data, schema or plan change). Actions:

- **Retry Failed Step**: after a failure. Completed tables are not run again, committed batches stay, the failed batch is reconciled and
  retried, then the rest follows in dependency order (tables skipped because their parent failed run too).
- **Resume Remaining Migration**: after Stop, or when the worker vanished (crash, killed process, restart).
- **View Error**: the failed table, batch, SQL error and what to fix.
- **Check again**: re-checks both connections, every table against today's structure, and every table with committed batches against the
  way they were written. Retry and Resume run the same check first and refuse with the reason.
- **Restart table**: when a table's structure or mapping changed after rows were copied. It starts that table from its first batch; rows
  already there are matched by key, not duplicated.
- **Stop** and, when a worker does not stop, **Force take-over**.

**No duplicates, correct references.** A batch is one transaction applied idempotently (staging table, update where different, insert where
missing), so a batch can never be half committed. When the outcome of a write is unknown (timeout, lost connection, crash between commit
and checkpoint), the retry re-applies that batch and the destination decides: the log says how many rows were already there and how many
were written now. Remapped ids are never stored in a mapping table: a child row finds its parent's new id on the destination by the parent's
business key, so references stay correct across any number of retries.

**Stuck is not failed.** The heartbeat (worker alive) and progress (a batch committed) are tracked separately. A run with a live worker but no
committed batch for 10 minutes shows *stuck* and offers Stop, never an automatic retry. A run whose worker has not reported for 3 minutes is
*interrupted*; Resume (or Hangfire re-queuing the job) starts a new attempt.

**Never two writers.** Every attempt takes a new lease. Every destination commit first takes the run's exclusive application lock on the
destination (`sp_getapplock`, owned by the batch transaction), then checks the lease, then commits; checkpoints are also written only by the
lease owner. An older worker that wakes up is refused before its commit and rolled back, and the new attempt waits for the lock instead of
writing next to it.

**Changed plans.** A run keeps the plan it was approved with; changing filters, mappings or scope means a new run (and a new approval). A
changed table structure is detected per table (hash) before resuming and needs Restart table.

**Verified** on LocalDB (tests `MigrationRecoveryAcceptanceTests`, `MigrationRecoveryServiceLocalDbTests`, browser `qa_migration_recovery.py`):
database timeout (a real lock held on the destination table), network loss before and after a commit, application crash after a commit and
before the checkpoint, a frozen worker taken over and fenced off, a failed batch with completed parent tables kept and dependent tables
finished, invalid data fixed and retried with the attempt history, a vanished worker taken over automatically, and a structure change caught
and resolved with Restart table. Script and hybrid runs keep their earlier behaviour (re-running the package is idempotent); batch-level
detail and fencing apply to direct runs.

## Reconciliation
After the data is written the tool reads both sides in key order and compares them row by row, using a hash of every migrated column converted to the same text on both sides:
scoped row counts (source rows in scope versus matches), primary-key (or natural-key) matches, column-level differences with the columns named, and duplicates on the destination.
Columns that legitimately differ (remapped identity, re-pointed parent ids, computed, rowversion) are left out and listed.

## What was verified, and what was not
* Verified automatically (see `tests/ReportScheduler.Tests/MigrationAcceptanceTests.cs`): SQL Server (LocalDB) to SQL Server and onward to a third database, with 10 related tables, identity columns, foreign keys, reference tables, remapped ids, a ModifiedDate, a rowversion, Change Tracking (with deletes), large JSON and binary values; script generation with a manifest and checksums, running the package twice, a transient failure, a crash right after a commit and resume, dry run, hybrid. At full size (`VISHAI_ACCEPTANCE=full`) the source holds more than one million rows.
* **Not verified against a live Azure SQL Database, Managed Instance, Elastic Pool or Hyperscale**, and not with Microsoft Entra sign-in or a private endpoint: none was available. The Azure-specific parts (throttling error numbers, `sys.dm_db_resource_stats`, TLS, firewall advice) are unit-tested or syntax-checked only. Run the wizard against a non-production Azure SQL database first.
* Change Data Capture is detected and recommended but cannot be executed by this build.
