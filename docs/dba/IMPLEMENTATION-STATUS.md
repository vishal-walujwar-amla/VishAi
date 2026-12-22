# VishAI DBA Intelligence & Performance: implementation status

Last updated: 2026-10-22 (end of Phase 3, all phases complete). Update this file at the end of every work session.

## How to resume

```powershell
cd E:\poc\VishAi
# stop the running app first, it locks the build output
Stop-Process -Name ReportScheduler -Force -ErrorAction SilentlyContinue
dotnet build src/ReportScheduler
dotnet test tests/ReportScheduler.Tests          # full suite (LocalDB tests run serially, about 5 minutes)
dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~Dba|FullyQualifiedName~BackupCompliance|FullyQualifiedName~DiskEvaluator"
```

The app database (`SchedulerDb` secret, SQL Server `ACL-417`, database `VishAiDB`, schema `rpt`) is migrated at start-up by `Data/DbaMigrations.cs`
(`rpt.SchemaMigrations`: `dba-001-core` through `dba-005-phase3`). Credentials are in user-secrets only.
Browser QA scripts (not part of the repo): scratchpad `qa_dba.py` (Phase 1, 75 checks) `qa_dba2.py` (Phase 2, 43 checks) against the app on https://localhost:7180, and `qa_dba3.py` (Phase 3, 64 checks) against a scratch instance: `scratch_app.ps1` (start/stop; creates database VishAiP3Scratch on LocalDB, seeds `seed_p3.sql`, app on https://localhost:7181 with `Dba__Enabled=false`). Stop it with `scratch_app.ps1 -Do stop`.

State of the live app database: monitoring is switched on for connection 1 (the local ACL-417 server, environment Development) only; every other registered connection is off.

## Phase 1: inventory, availability, backup compliance, disk, email, dashboard: COMPLETE

| Item | State | Where |
|---|---|---|
| Data model + versioned migrations (22 tables) | Done, applied | `Data/DbaEntities.cs`, `Data/DbaMigrations.cs`, `AppDbContext.cs` |
| Status / severity / platform / capability vocabulary | Done | `Services/Dba/DbaModel.cs` |
| Policies: inheritance (Global, Environment, Instance, Database), validation, audited save | Done | `DbaPolicies.cs` |
| Time zones (server zone, schedule zone, UTC, DST) | Done | `DbaTime.cs` |
| Capability discovery + platform class + permission probes | Done, tested on a real server | `DbaCollection.cs` (`DiscoverAsync`) |
| Collectors: availability, inventory, backup history (+ running backups, job outcomes), disk (+ role breakdown) | Done, tested on a real server | `DbaCollection.cs` |
| Backup compliance engine | Done | `BackupComplianceEngine.cs` |
| Disk evaluator (70/85/95, absolute free, hysteresis, forecast) | Done | `DiskEvaluator.cs` |
| Finding engine + recommendation contract + rule catalog (18 rules) | Done | `DbaEvaluator.cs`, `DbaRules.cs`, `docs/dba/RULE-CATALOG.md` (generated, test keeps it in sync) |
| Incident manager (dedupe, hysteresis, cooldown, reminders, escalation, maintenance, exceptions) | Done | `DbaIncidents.cs` |
| Outbox + dispatcher (retry/backoff, dead letter, digest, manual retry, test send) + Email provider | Done | `DbaNotifications.cs` |
| Lease-based scheduler + dispatcher background services | Done | `DbaScheduler.cs` |
| Status roll-up (Healthy is earned) | Done | `DbaStatusService.cs` |
| JSON API `/api/dba/*` (paging, filters, validation, roles, CSV/Excel export) | Done | `DbaIntelApi.cs` |
| Pages: dashboard, instance (overview, backups, disk, findings, capabilities, settings), incidents, incident, policies, notifications, maintenance, rules, audit | Done, browser-tested | `Pages/Dba/*`, `wwwroot/js/dba-intel*.js`, `wwwroot/css/dba-intel.css` |
| Operator role, tiles, access rules | Done | `UserService.cs` (`Roles`, `ViewerAccess`), `NavCatalog.cs` |
| Least-privilege scripts (SQL Server, Managed Instance, Azure SQL Database, rollback) | Done, SQL Server script executed in a test | `sql/dba/` |
| Docs: architecture, runbook, rule catalog, notification guide, limitations | Done | `docs/dba/` |

### Acceptance tests (spec section 21) and where they are verified

| # | Requirement | Test(s) |
|---|---|---|
| 1 | Missed Sunday full raises the right alert | `Missed_sunday_full_raises_critical_after_deadline`, `Missed_sunday_full_opens_one_critical_incident_and_queues_one_email` |
| 2 | Missing differential occurrence | `Missing_differential_occurrence_is_a_warning` |
| 3 | Log freshness vs grace | `Log_freshness_breach_is_visible_before_the_alert_grace_expires`, `Log_backup_missing_after_grace_alerts_critical` |
| 4 | SIMPLE: no log alert; expected-FULL-now-SIMPLE separate | `Simple_database_gets_no_log_backup_alert`, `Expected_full_but_simple_is_its_own_violation_without_a_log_alert`, `Inferred_model_flags_...` |
| 5 | Copy-only does not satisfy / not a differential base | `Copy_only_full_does_not_satisfy_the_full_requirement`, `Differential_without_a_valid_non_copy_only_base_is_flagged` |
| 6 | Historical gaps persist | `Gap_stays_visible_after_a_later_backup_succeeds`, `Backup_gaps_are_persisted_and_survive_later_evaluations` |
| 7 | One disk incident per volume | `One_disk_incident_per_volume_even_with_several_findings` |
| 8 | No duplicate alerts | `Repeated_evaluations_do_not_duplicate_incidents_or_messages`, `The_database_itself_refuses_a_duplicate_active_incident` |
| 9 | Escalation and resolution | `Unacknowledged_incident_escalates_then_resolves_with_a_recovery_message`, reminders, acknowledge |
| 10 | Collector failure -> Unknown/Stale | `Stale_backup_data_holds_findings_and_reports_a_stale_collector`, `Repeated_collector_failures_report_unknown_with_the_error`, `Unreachable_server_is_critical_...` |
| 11 | Deadlock dedupe | Phase 2 |
| 12 | Azure never runs on-prem collectors | `Azure_targets_never_run_backup_or_disk_collectors_and_produce_no_backup_findings` (4 platforms), `Capability_matrix_applies_instance_collectors_only_to_hosted_sql_server` |
| 13 | Hyperscale: no differential findings | same test, `Hyperscale` case |
| 14 | Missing permissions actionable | `Missing_permission_is_reported_with_a_reviewable_grant_script`, `The_least_privilege_script_is_enough_and_without_it_permissions_are_reported_with_the_fix` (real login) |
| 15 | DMV reset handling | Phase 2 |
| 16 | Notification retry visibility | `Failed_notification_stays_visible_retries_with_backoff_then_dead_letters_and_can_be_retried_by_hand` |
| 17 | Maintenance suppression audited and expiring | `Maintenance_window_suppresses_audits_and_expires`, `Agreed_exception_requires_a_reason_expires_and_is_audited` |
| 18 | Default monitoring is read-only | `The_least_privilege_script_is_enough_...` (the login cannot create, delete or back up) |
| 19 | Several workers do not duplicate | `Several_workers_claiming_at_once_never_get_the_same_collector_run`, `An_expired_lease_is_taken_over_...`, `Concurrent_outbox_dispatchers_send_each_message_once` |
| 20 | No secrets leaked | `Notifications_audit_and_findings_never_contain_secrets_or_connection_strings`, `Scrub_removes_secrets_...`, browser QA (channel secret masked, absent from audit) |

Test results at the end of Phase 1: full suite 746+ tests; see the end of this file for the latest run.

## Phase 2: performance, blocking, deadlocks, query analysis, index/statistics recommendations: COMPLETE

| Item | State | Where |
|---|---|---|
| Migrations `dba-003-performance` (blocking snapshots, deadlock events, query samples, recommendations, config snapshots, `ConnectedDatabase`) and `dba-004-counter-state` | Done, applied to VishAiDB | `Data/DbaMigrations.cs` |
| Counter math with restart/reset handling | Done | `DbaPerfEngines.cs` (`CounterMath`) |
| SQL sanitizer (literals and comments masked) | Done | `SqlSanitizer` |
| Blocking chain analyzer, deadlock XML parser (stable dedupe key), performance rules | Done | `DbaPerfEngines.cs` |
| Query analyzer (deltas, reset handling), index advisor (missing, unused, duplicate, fragmentation, statistics), configuration advisor | Done | `DbaAdvisors.cs` |
| Six collectors: perf, blocking, deadlocks, queries, indexes, config | Done, tested on LocalDB and on the live local ACL-417 | `DbaPerfCollection.cs` |
| Performance policy (global/environment/server/database), validation, help text | Done | `DbaPolicies.cs`, `DbaIntelApi.cs` (`DbaPolicyDocs`) |
| Alert families `perf`, `blocking`, `deadlock`, `query` (findings, incidents, notifications) | Done | `DbaPerfEvaluation.cs`, `DbaIncidents.cs` |
| Recommendations (advice, dismiss with reason and expiry, reopen, auto-resolve) | Done | `DbaRecommendations.cs` |
| 15 more rules in the catalog (generated doc kept in sync by a test) | Done | `DbaRules.cs`, `RULE-CATALOG.md` |
| API: performance, blocking, deadlocks, queries, recommendations, configuration history, exports | Done | `DbaPerfApi.cs` |
| UI: Performance, Blocking & deadlocks, Queries, Recommendations, Configuration tabs; global recommendations page | Done, browser-tested | `dba-intel-perf.js`, `Pages/Dba/Recommendations.cshtml` |
| Manual "Run now" takes the scheduler's lease | Done | `DbaScheduler.TryClaimAsync` |

Acceptance tests that belong to Phase 2:

| # | Requirement | Test(s) |
|---|---|---|
| 11 | Deadlock dedupe | `Reading_the_same_event_again_gives_the_same_key_...`, `A_real_deadlock_is_read_stored_once_and_alerted` (a real deadlock between two connections, read back from system_health, stored once after three reads, one incident) |
| 15 | DMV reset handling | `CounterMathTests` (restart, reset, clock skew), `A_reset_counter_is_skipped_not_turned_into_a_rate` (real collector, forced reset), `A_restart_skips_the_interval_unless_the_plan_is_new...`, `A_cleared_plan_cache_without_restart_is_a_reset_not_a_negative` |

Also verified on a real server: real blocking is captured with the head blocker, open-transaction age and masked statements, alerted after two snapshots and resolved after it clears (`Real_blocking_is_captured_alerted_and_resolved`); index advice finds duplicate and missing indexes with reviewable scripts and never alerts; configuration changes are recorded once; dismissal needs a reason, honours its date and is audited.

Live check on the local ACL-417 server (read-only collectors, browser QA `qa_dba2.py`): real counters, 320 index and statistics advisories, 11 configuration advisories, all tabs render, no JavaScript errors.

Full suite at the end of Phase 2: **821 passed, 0 failed**.

## Phase 3: Azure monitoring, WhatsApp/SMS, baselines, digests, distributed collectors: COMPLETE

| Item | State | Where |
|---|---|---|
| Migration `dba-005-phase3` (workers, baselines, digests, collector pool, phone outbox text) | Done, applied to VishAiDB | `Data/DbaMigrations.cs` |
| Azure resource collector + evaluator (SQL Database, elastic pool, Hyperscale, Managed Instance), change history | Done; queries syntax-checked, not run against a real Azure server | `DbaAzure.cs` |
| Baselines (hour of day / hour of week percentiles + MAD), rule `BASE-001`, Performance tab band | Done | `DbaBaseline.cs` |
| WhatsApp (Business Platform) and SMS (Twilio, webhook) providers, one message per number, permanent vs retryable errors | Done; verified with a fake HTTP handler, not a live account | `DbaMessaging.cs` |
| Digests (daily/weekly, time zone, preview, send now, skip when stale) | Done | `DbaDigest.cs` |
| Collector pools, worker heartbeats, `COLL-002`, `Dba:Pools/RunCollectors/RunDispatcher`, single-process housekeeping | Done | `DbaScheduler.cs`, `DbaOptions.cs` |
| Stand-alone worker | Done, tested as a real child process | `src/VishAi.Collector` |
| UI: Azure tab, channels (WhatsApp/SMS), digests, collectors page, baseline band | Done, browser-tested (64/64) | `dba-intel-p3.js`, `Pages/Dba/Collectors.cshtml` |
| Docs: architecture, runbook (channels, pools, Azure, baselines), rule catalog regenerated | Done | `docs/dba/` |

Tests: `DbaPhase3Tests`, `DbaMessagingTests`, `DbaCollectorProcessTests`, plus extended `DbaAccessTests`/`DbaActionTests`.

Full suite at the end of Phase 3: **917 passed, 0 failed**.

### Known limitations
- WhatsApp and SMS not exercised against a live account (no credentials); send a test after configuring a channel.
- Azure automated backup status (PITR/LTR) needs the Azure management API (not configured); Azure SQL performance is resource-stats based, Query Store is not read.
- Azure queries were not run against a real Azure server in this work.
- Baselines need days of history and flag the unusual, not the wrong.
- A remote collector needs a route to the application database.

## Azure SQL Database compatibility (2026-12-22): DONE, not verified on a live Azure server

The instance page showed "Unsupported" for backups, disk, performance, blocking, deadlocks, queries, indexes and configuration on Azure SQL Database. Every collector now applies there (Managed Instance: all but Disk, whose storage is the Azure resources collector's).

| Collector | Azure SQL Database source | Judged by |
|---|---|---|
| Backups | `sys.dm_database_backups` (last 9 days) | `AzureBackupEngine`: recency of log (warn 60 min, critical 6 h) and full (warn 8 days); Azure schedules them, so no occurrence table; Hyperscale = snapshots |
| Disk | `sys.database_files` + `DATABASEPROPERTYEX(MaxSizeInBytes)` | percent of the maximum size only (`AzureSpacePolicy`); the "Azure storage" rule is skipped for databases to avoid a duplicate |
| Performance | `dm_db_resource_stats`, `dm_db_wait_stats` (+ log rate governor waits), `dm_io_virtual_file_stats`, `dm_db_log_space_usage`, counters when readable | same engines as SQL Server |
| Blocking, queries, indexes, configuration | the same DMVs, per database; database scoped configuration; newest compatibility level 160 | same engines; query deltas are kept per database |
| Deadlocks | master telemetry `fn_xe_telemetry_blob_target_read_file('dl')` and database XE ring buffers | same parser (`database_xml_deadlock_report`); without either source: Permission with `AzureSqlAdvice.DeadlockSetup` |

Connected to master = the logical server: each included online database is read on its own connection (`ForEachAzureDbAsync`); some failing = Partial. Tests: `DbaAzureDbTests` (pure), Azure LocalDB scenarios in `DbaPipelineScenarios`, `AzureSqlSyntaxTests` (every `AzureSql` statement is a SELECT and parses).

## Decisions to remember
- Monitoring is **off per connection** until an administrator enables it (`DbaTargetProfile.MonitoringEnabled`). Never enable it on the user's production servers without their say-so.
- The Sunday full-backup time (02:00) is an **unconfirmed default**; `BackupPolicy.FullTimeConfirmed` stays false until the user confirms it.
- Backup occurrences that completed on time are not stored; problems, late and unknown ones go to `DbaBackupGap` so gaps stay visible after a later success.
- Existing alerting (`AlertEngine`, `/Monitor/Alerts`) is untouched; this module is a separate policy-driven layer.
- Stale or missing evidence holds findings and never clears them or reports Healthy.
