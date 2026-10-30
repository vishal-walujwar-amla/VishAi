# DBA Intelligence: architecture

VishAI DBA Intelligence is a module inside the existing VishAi app (ASP.NET Core Razor Pages + EF Core + Hangfire). It reuses the app's connection identities (`rpt.TargetDatabases`), its Data Protection secrets, its users and roles, and its audit conventions. Nothing in the older monitoring/alerting code was changed in behaviour.

## Pipeline

```
collector  ->  normalized telemetry  ->  deterministic rules  ->  findings  ->  incidents  ->  outbox  ->  provider
 (read-only)   (Dba* tables)            (engines + policies)     (dedupe)     (lifecycle)    (durable)   (email)
```

Core monitoring needs no language model and no internet access. Every rule is a plain function of stored evidence and policy.

| Stage | Code | Notes |
|---|---|---|
| Capability discovery | `DbaCollectionService.DiscoverAsync` | Platform class (on-prem, Azure VM, Managed Instance, Azure SQL Database, elastic pool, Hyperscale), version, time offset, permission probes. Written to `DbaTargetInfo` and `DbaCapability`. |
| Capability matrix | `DbaCapabilityMatrix` | Which collector applies to which platform. A collector that does not apply is never run; it records `Unsupported` with the reason. An Azure logical server is never treated as an on-premises instance. |
| Collectors | `DbaCollectionService` | `availability`, `inventory`, `backup_history`, `disk`. Read-only queries (DMVs, msdb history, volume statistics). Typed readers; LSNs are `decimal(25,0)`. |
| Scheduler | `DbaScheduler` | Database leases (`DbaCollectorSchedule`), one atomic `UPDATE ... OUTPUT` claims work, so several workers never repeat a run. An expired lease is taken over (crash recovery). Per-collector timeout, jitter, backoff. |
| Backup engine | `BackupComplianceEngine` | Pure. Builds expected occurrences from the policy and compares them with msdb history. |
| Disk engine | `DiskEvaluator` | Pure. 70/85/95% and absolute-free thresholds, hysteresis, linear forecast. |
| Policies | `DbaPolicyService`, `PolicyResolver` | Global, Environment, Instance, Database overrides, only overrides stored, validated, audited. |
| Findings | `DbaEvaluationService` | Applies engines, builds the recommendation contract (`RecommendationDetail`), upserts findings with hit/clear counters (hysteresis). Stale evidence holds findings; it never clears or invents them. |
| Incidents | `DbaIncidentManager` | One incident per volume, per database and backup type, per collector, per server availability. Dedupe, cooldown, reminders, escalation, maintenance and exception suppression, recovery. |
| Outbox | `DbaOutbox` + `DbaOutboxDispatcher` | Message written with the incident change, sent later under a lease, exponential backoff, dead-letter, manual retry, per-channel rate limit with digest. |
| Providers | `INotificationProvider` | Email (SMTP via the existing `EmailSender`), WhatsApp (Business Platform Cloud API) and SMS (Twilio, generic webhook): see Phase 3 below. |
| Status | `DbaStatusService` | The single place that decides a connection's status. Healthy is earned. |
| API / UI | `DbaIntelApi`, `Pages/Dba/*`, `wwwroot/js/dba-intel*.js` | JSON API with role checks, paging, validation, consistent `{ "error": "..." }`. |

## States

`Healthy, Warning, Critical, Unknown, Unsupported, PermissionMissing, Stale, Unreachable, MaintenanceSuppressed` (and `NotMonitored` for connections where collection is off). A connection is Healthy only when discovery succeeded, every applicable collector has fresh and complete data, and nothing is open. Missing permissions, partial or stale data and collector failures each produce their own state.

## Backup compliance model

Policy defaults match the stated operating model: Full every Sunday, Differential every 3 hours, Log every 5 minutes, with configurable day/time, anchors, maximum duration and grace (suggested Full 60, Diff 15, Log 2 minutes). The Sunday time is an **unconfirmed default** until an administrator ticks `FullTimeConfirmed`; the dashboard shows a banner and every full-backup finding repeats the warning.

Each expected occurrence has `ScheduledUtc`, `ExpectedByUtc` (start + maximum duration), `DeadlineUtc` (expected + grace) and `WindowEndUtc` (the next occurrence; the next week for a full). A qualifying backup finishing inside `[scheduled - early tolerance, window end)` satisfies it. Statuses: Completed, CompletedLate, Pending, Running, Overdue, Missed, Failed, Unknown, NotApplicable.

- Occurrence compliance and freshness are separate. Freshness (age of the latest usable backup against its interval) is visible immediately; grace only delays the alert.
- A running backup is never completed. A backup past its maximum duration raises BKP-RUN.
- Missed occurrences are stored in `DbaBackupGap` and stay visible after a later success. Occurrences that completed on time are not stored.
- Copy-only backups never satisfy the full requirement (policy can allow it) and never become a differential base. A differential must sit on a recorded, non-copy-only full.
- The log chain is checked for LSN gaps and recovery forks. A break is current until a later full or differential reseeds it.
- SIMPLE databases get no log-backup alert. A database expected to be FULL (by policy, or inferred from earlier log backups) that is now SIMPLE is its own violation.
- Not applicable: offline, restoring, standby, read-only (full only), excluded, tempdb, onboarding grace. System databases are checked for full backups only.
- Unknown (not failure, not healthy): msdb history that does not reach back far enough, incomplete history reads, and availability-group databases on a replica that is not the preferred backup replica.
- Separate evidence dimensions per database: schedule compliance, chain evidence, differential base, verification (checksum recorded or not), media accessibility (`NotChecked`) and last restore test (`NotCollected`). `RESTORE VERIFYONLY` is not a restore test and is not presented as one.
- msdb times are server-local. They are converted to UTC with the SQL Server's time zone (DST aware) when it is configured, otherwise with the fixed offset seen at collection (the UI warns). The UI shows SQL Server time, the schedule's zone, UTC, this computer and your browser.

## Data model

`rpt.DbaTargetProfile, DbaTargetInfo, DbaCapability, DbaDatabase, DbaCollectorRun, DbaCollectorSchedule, DbaMetricSample, DbaBackupObservation, DbaRunningBackup, DbaJobOutcome, DbaPolicy, DbaBackupGap, DbaFinding, DbaIncident, DbaIncidentEvent, DbaNotificationChannel, DbaRoutingRule, DbaOutbox, DbaDeliveryAttempt, DbaMaintenanceWindow, DbaSuppression, DbaAuditEvent`. Created by versioned, idempotent migrations (`Data/DbaMigrations.cs`, table `rpt.SchemaMigrations`, an application lock makes concurrent starts take turns). Database-level guards: a filtered unique index allows one active incident per dedupe key, and a unique index allows one outbox message per logical notification, even with several workers.

The spec's table names map as follows: Connections/Targets = `TargetDatabases` + `DbaTargetProfile/Info`; DatabaseInventory = `DbaDatabase`; Capabilities = `DbaCapability`; MetricSamples = `DbaMetricSample`; BackupObservations = `DbaBackupObservation`; BackupPolicies = `DbaPolicy` (key `backup`); BackupGaps = `DbaBackupGap`; Findings, Incidents, IncidentEvents, NotificationChannels, RoutingRules, OutboxMessages (`DbaOutbox`), DeliveryAttempts, MaintenanceWindows, Suppressions, AuditEvents as named. ConfigurationSnapshots, Recommendations, DeadlockEvents and BlockingSnapshots arrive with Phase 2 (recommendations are stored on findings as the contract JSON until then).

## Security

- Monitoring is read-only by default. Collectors run SELECT/DMV statements only; the monitoring login needs no write permission (verified in the test suite: the documented least-privilege login cannot create a table, delete from msdb or run a backup).
- Monitoring is **off per connection** until an administrator enables it.
- Least-privilege scripts per platform: `sql/dba/`. They are for review; the product never runs them. Remediation text is shown as a script for review only.
- Roles: **Admin** (everything), **Operator** (read, plus acknowledge/comment/accept incidents, maintenance windows, retry notifications, run collectors), **Viewer** (read-only dashboards, no delivery details). Enforced in middleware (`ViewerAccess`) and again inside each endpoint.
- Secrets (SMTP password) are encrypted with Data Protection, write-only in the API (masked `••••••••`), scrubbed from error text, never in logs, exports, notifications or the audit log.
- Policy, channel, routing, maintenance, profile, suppression, acknowledgement and retry changes are audited (`DbaAuditEvent`).
- Notifications carry no credentials, connection strings, query text, customer data or file paths, and HTML is encoded.
- The optional AI explanation layer is not part of the DBA pipeline; no model output decides findings, and no AI-generated SQL is executed.

## Phase 2: performance, blocking, deadlocks, queries, recommendations

Six more collectors, applied to SQL Server on-premises, on an Azure VM and Managed Instance (never to Azure SQL Database, which is database-scoped and arrives later): `perf` (every minute), `blocking` (30 s), `deadlocks` (5 min), `queries` (5 min), `indexes` (daily), `config` (6 hours).

| Area | How it works |
|---|---|
| Counters | `perf` reads performance counters (batch requests, page life expectancy, memory grants, log usage), the scheduler-monitor ring buffer (SQL Server CPU), cumulative waits, per-database file I/O and tempdb. Cumulative values go through `CounterMath.Rate` against the previous reading, kept in one row per connection (`DbaCounterState`). A restart or a counter that went down skips that interval (`perf.counter_reset` records it): no negative rates, no giant spikes. |
| Rules | `PerformanceEvaluator`: sustained CPU, memory grants pending, page life expectancy against a buffer-pool-size guideline (low confidence), disk latency (judged only with enough I/O; separate limits for data and log), log and tempdb usage, THREADPOOL waits, blocking (head blocker, wait, chain), long-open transactions, deadlock rate. Alert-grade: they become findings and incidents like the Phase 1 rules. |
| Blocking | Two queries per cycle (blocked requests, then the head blockers' session details), `BlockingAnalyzer` builds chains (cycles and special waits handled). Snapshots store sanitized statement text only. |
| Deadlocks | `system_health` ring buffer read, `DeadlockParser` extracts processes, resources, victim and sanitized statements; a stable key (time + shape) stores each deadlock once however many times the buffer is read. |
| Queries | Top 50 statements by CPU grouped by query hash; `QueryAnalyzer.Deltas` differences between samples with restart/eviction handling; a dominant CPU consumer is an alert, heavy-read and slow queries are advice. Statement text is normalized by `SqlSanitizer` (literals and comments masked) before it is stored. The monitor's own queries are left out. |
| Advice | `IndexAdvisor` (missing, unused, duplicate/covered, fragmentation, statistics) and `ConfigAdvisor` (max memory, MAXDOP, cost threshold, risky database options) produce `Advice`; `DbaRecommendationStore` keeps them as `DbaRecommendation` rows: stable key, Open/Dismissed/Resolved, dismissal needs a reason and may expire. Advice never opens an incident or sends a message. Every item carries the recommendation contract (evidence vs inference, risks, prerequisites, permissions, validation, rollback, Microsoft link) and a script for review only, with quoted identifiers. |
| Configuration | `DbaConfigSnapshot` stores server settings and database options only when they change, so it is a change history with diffs. |
| History | Samples 35 days, query samples 14 days, blocking 30 days, deadlocks 90 days, resolved advice 90 days. |
| Manual runs | "Run now" takes the same lease as the scheduler, so a manual run never overlaps a scheduled run of the same check. |

## Phase 3: Azure, phone channels, baselines, digests, distributed collectors

| Area | How it works |
|---|---|
| Azure resources | Collector `azure_resources` (every 5 min) for Azure SQL Database, elastic pools, Hyperscale and Managed Instance. A connection to the **logical server** (master) reads `sys.resource_stats`, `sys.elastic_pool_resource_stats` and each database's size limit; a connection to **one database** reads its 15-second `sys.dm_db_resource_stats`, rolled into five-minute readings; Managed Instance reads `master.sys.server_resource_stats`. Readings are stored with their own timestamps and de-duplicated, so a re-read never repeats a point. `AzureEvaluator` (pure) raises CPU, data I/O, log write, worker, session and storage findings per database, pool or instance when a limit is held for three readings (policy `azure`). A database that stopped reporting is not judged on old numbers. Scale operations and state changes are kept as a change history (`DbaConfigSnapshot`, kind `AzureDb`). Azure automated-backup status (PITR/LTR) needs the Azure management API: not configured, shown as such on the capability matrix. |
| Baselines | Collector `baseline` (6 hours, reads only the application database) turns the stored history of CPU, batch requests and connections (and Azure CPU) into percentiles per hour of day, or per hour of week once there are two weeks of history (`BaselineEngine`; nothing before three days). `BASE-001` flags a reading that is sustained above both 1.5 times the 95th percentile and the median plus five robust deviations (and above an absolute floor), or a busy server that falls silent. Info by default: it is visible on the Performance tab, with the usual range drawn as a band, but never pages anyone unless the policy raises it. Confidence is Low or Medium. |
| WhatsApp | `WhatsAppNotificationProvider`: the official WhatsApp Business Platform (Cloud API). Business-initiated messages use a template approved by Meta; the provider fills 1 or 2 body parameters (a one-line headline, then detail and link) with newlines and tabs removed. The access token is stored encrypted, sent only as a Bearer header and only to `graph.facebook.com` (the base URL is restricted to that host). |
| SMS | `SmsNotificationProvider` behind one interface: Twilio (REST, basic auth, `From` or a messaging service) and a generic https webhook for any other gateway (JSON, optional bearer token). A webhook must be a public https name. |
| Phone delivery | One outbox message per phone number, so a failure for one number is retried for that number only and never duplicates the others. The text is one plain line (no markup, query text, credentials or paths), at most 320 characters. 4xx answers other than 408/429/401/403 are **permanent**: the message goes straight to the dead-letter state for a person to fix (wrong number, unapproved template); rate limits, server errors, authentication and network problems are retried with backoff. Error text never contains the token. |
| Digests | `DbaDigestService`: a daily or weekly summary (status of every server, open incidents, opened and resolved, missed backups, volumes forecast to fill, failed notifications, open advice) built by the pure `DigestBuilder`, sent through any channel. The due time is computed in the digest's time zone (DST aware); a digest missed for a long time (the service was down) is skipped, not sent late; each moment has a unique outbox key, so several processes queue it once. Preview and send-now are available. |
| Distributed collectors | A connection belongs to a **collector pool** (`DbaTargetProfile.CollectorPool`, default `default`). `DbaScheduler` claims work only for the pools in `Dba:Pools`, with the same atomic lease as before; each worker reports a heartbeat (`DbaWorker`). `Dba:RunCollectors` and `Dba:RunDispatcher` choose what a process does, so the web app can run only the UI. The stand-alone `VishAi.Collector` host runs the collectors for a pool next to servers the app cannot reach: it needs the same application database connection string and a path to its servers, decrypts connection strings with the Data Protection keys stored in that database, and refuses to start against a database this version has not migrated. A pool with connections and no live worker raises `COLL-002` (the other checks of those connections would just go stale). |
| Housekeeping | Reminders, escalation, the "no worker serves this pool" check, due digests and retention run once a minute in **one** process at a time (an application lock), whichever processes are running. |

## Not built

Query Store regression analysis, Azure SQL per-database waits and automated-backup status (Azure management API), Azure resource metrics beyond SQL (VM disks). See the limitations in `RUNBOOK.md` and `IMPLEMENTATION-STATUS.md`.
