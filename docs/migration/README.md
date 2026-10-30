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

## Reconciliation
After the data is written the tool reads both sides in key order and compares them row by row, using a hash of every migrated column converted to the same text on both sides:
scoped row counts (source rows in scope versus matches), primary-key (or natural-key) matches, column-level differences with the columns named, and duplicates on the destination.
Columns that legitimately differ (remapped identity, re-pointed parent ids, computed, rowversion) are left out and listed.

## What was verified, and what was not
* Verified automatically (see `tests/ReportScheduler.Tests/MigrationAcceptanceTests.cs`): SQL Server (LocalDB) to SQL Server and onward to a third database, with 10 related tables, identity columns, foreign keys, reference tables, remapped ids, a ModifiedDate, a rowversion, Change Tracking (with deletes), large JSON and binary values; script generation with a manifest and checksums, running the package twice, a transient failure, a crash right after a commit and resume, dry run, hybrid. At full size (`VISHAI_ACCEPTANCE=full`) the source holds more than one million rows.
* **Not verified against a live Azure SQL Database, Managed Instance, Elastic Pool or Hyperscale**, and not with Microsoft Entra sign-in or a private endpoint: none was available. The Azure-specific parts (throttling error numbers, `sys.dm_db_resource_stats`, TLS, firewall advice) are unit-tested or syntax-checked only. Run the wizard against a non-production Azure SQL database first.
* Change Data Capture is detected and recommended but cannot be executed by this build.
