# DBA Intelligence: runbook

## Set up (about 10 minutes)

1. **Start the app** as usual. The first start applies the DBA migrations to the application database (`rpt.SchemaMigrations`). Nothing is collected yet.
2. **Create a monitoring login** per server. Review and run the script for the platform from `sql/dba/` (SQL Server, Managed Instance, Azure SQL Database). It is read-only. Use a different login, on a separate connection with *Allow changes* ticked, if you also want the DBA tools to change things.
3. **Register the connection** on the Databases page (as before), using the monitoring login.
4. Open **DBA Intelligence**, click the connection, **Settings**, set the environment, the SQL Server time zone and the backup schedule time zone, tick **Monitor this connection** and save. Within a minute discovery runs. You can also press **Run all checks now**.
5. Open the **Capability matrix** tab. Anything marked *Permission missing* shows the exact grant to review.
6. **Confirm the backup schedule.** Open Policies. The Sunday full-backup time (02:00) is an unconfirmed default. Compare it with the real job, correct it, and tick *Full time confirmed*.
7. **Set up notifications** (below).

## Notifications

1. *Notifications -> Channels -> + Email channel*. Either reuse the report scheduler's email settings (Configure page) or enter an SMTP host, port, security, user, password and sender. The password is stored encrypted and is never shown again.
2. Press **Send test** and read the result. A failed test shows the server's reason (never the password).
3. *Routing rules -> + Routing rule*: minimum severity, optional environment / server / database / rule filters, the channel and the recipients. Optionally an escalation delay and escalation recipients. Lowest priority number is evaluated first; every matching rule sends.
4. An incident that matches no rule is recorded with a *NoRoute* event, so a silent gap is visible.
5. **Delivery queue** shows every message. A failed one is retried automatically after 30 s, 1 min, 2 min, ... (capped at 1 h, six attempts by default), then becomes a *dead letter*. Both stay listed until delivered or retried by hand (**Retry now**).
6. Storm protection: more than 10 messages per channel per minute (policy) are grouped into one digest message.

Incident messages: opened, severity raised, reminder (default every 60 min Critical, 240 min Warning, only while unacknowledged), escalation, recovery. Acknowledging stops reminders and escalation.

## Day to day

| Situation | What to do |
|---|---|
| A new incident arrives | Open it from the email or from *Incidents*. Read "Why and what to do". **Acknowledge** it so reminders stop. |
| Known problem you will not fix now | **Accept for a while...** (needs a reason, ends by itself, audited). |
| Planned work | *Maintenance*: create a one-off or weekly window for a server, database, environment or everything. Incidents that start inside it are Suppressed (no message); if the problem is still there when it ends, it is announced. |
| A server shows *Stale* | A collector stopped producing data. Overview tab shows which one and its error. Fix the cause (permission, network, timeout); the next run clears it. |
| *Permission missing* | Capability matrix tab: copy the grant, review, run it as a sysadmin, then **Run all checks now**. |
| *Unreachable* | The last N availability checks failed. Check the server, network and firewall. Downstream Stale/Failed noise is suppressed while this is open. |
| Backup shows *Unknown* | History does not reach back far enough, history could not be read fully, or the database is in an availability group and this replica is not the preferred backup replica. Monitor the replica that takes the backups. |
| Failed notification | *Notifications -> Delivery queue -> Failed*. Fix the channel, then **Retry now**. |

Tuning: *Policies* changes thresholds, schedule and alert behaviour at global, environment, server or database level. Changing a global default flows to everything that did not override it.

## Performance, blocking, deadlocks, queries and recommendations

Switching on a connection starts all ten collectors. On the connection page:

- **Performance**: CPU, batch requests, page life expectancy, memory grants, connections, disk latency per database, waits and log usage, with the policy thresholds drawn on the charts. If the server exposes no performance counters (LocalDB, for example) the tab says so and the collector is *Partial*, never complete.
- **Blocking & deadlocks**: head blockers with the chain behind them, the head's status and open transaction age, wait types and resources, and a normalized statement. Open transactions are listed separately. Deadlocks are listed with their victim, objects and sessions.
- **Queries**: the heaviest statements of the last 30 min to 24 h by CPU, reads, elapsed time or executions. Statements are normalized: literals are masked.
- **Recommendations** (also under *DBA recommendations* for every server): index, statistics, query and configuration advice. They are advice, not alerts. Open one to see what was measured, what is only inferred, risks, prerequisites, how to confirm and how to undo, and a script to review and copy. *Dismiss* needs a reason and can expire; a dismissed item stays hidden. Advice that stops being true resolves itself.
- **Configuration**: current server settings and database options, and the history of changes.

Alert-grade rules (CPU, memory grants, disk latency, log and tempdb usage, THREADPOOL, blocking, long transactions, deadlocks, one query dominating CPU) open incidents and notify like the backup and disk rules. Thresholds are in *Policies -> Performance* (global, environment, server or database).

Permissions: the monitoring login needs `VIEW SERVER STATE` (already in the script) and, for index/statistics/configuration advice, a user with `VIEW DATABASE STATE` in each user database. The script prints the statements for you to review; it does not run them. Without them the *indexes* collector reports *Permission missing* with the exact grant.

Cost: counters, blocking and deadlock reads are light. The daily index run connects to each user database (at most 30 per run, `Dba:MaxAdvisorDatabases`) and reads index metadata and DMVs; it takes seconds to a minute per server. Index fragmentation reads index pages, so it is **off** by default (*Policies -> Performance -> Fragmentation enabled*).

## Phone channels (WhatsApp and SMS)

**WhatsApp (official Business Platform)**
1. In Meta's WhatsApp Manager create a message template in your language, for example name `dba_alert`, body `VishAI DBA alert: {{1}}. {{2}}`, and wait for approval. A business may only start a conversation with an approved template.
2. Create a permanent access token (a system user with the `whatsapp_business_messaging` permission) and note the **phone number id** (not the phone number).
3. *Notifications -> Channels -> + WhatsApp channel*: phone number id, template name, language, number of body parameters (1 or 2), token. The token is stored encrypted and is only ever sent to `graph.facebook.com`.
4. *Routing rules*: choose the channel and enter numbers in international format (`+14155550123`). Press **Send test** on the channel.

**SMS**
- *Twilio*: account SID, auth token, and either a sending number (or alphanumeric sender id where the country allows it) or a messaging service SID.
- *Webhook*: any other provider. VishAI posts `{"to":"+...","message":"...","kind":"Opened"}` to your https endpoint with the token as a Bearer token; a 2xx answer means sent.

Each number gets its own message. A permanently refused number (not allowed, no such template) goes to the dead-letter state at once and is visible in the delivery queue; temporary problems are retried with backoff. The module itself has no SMS or WhatsApp credentials to test with, so delivery was verified against recorded provider responses, not a live account: do the *Send test* once after setting a channel up.

## Digests

*Notifications -> Digests -> + Digest*: daily or weekly, a time and time zone, a channel, recipients, optionally one environment. **Preview** shows exactly what would be sent; **Send now** queues it. A digest only goes out at its scheduled moment; if the service was down for longer than about half a day (three days for weekly) that digest is skipped.

## Collectors, pools and remote workers

*Collectors* shows every worker (alive or gone), the pools, and how many connections each pool has. By default one pool, `default`, is served by the app itself.

To collect from servers the app cannot reach, run a worker next to them:

```powershell
cd src/VishAi.Collector
$env:ConnectionStrings__SchedulerDb = "<the same application database as the app>"
$env:Dba__Pools = "dc2"          # the pool this worker serves
dotnet run
```

Then set *Collector pool* to `dc2` in *Settings* of those connections. Several workers can serve one pool; claims are leases, so nothing repeats and a dead worker's work is taken over. `GET /healthz` on the worker reports its heartbeat. To make the web app a pure front end, set `Dba__RunCollectors=false` (and `Dba__RunDispatcher=false` if another process sends notifications). If a pool has connections and no live worker, an incident says so.

## Azure SQL

Add the connection as before. A connection to the logical server's **master** lists every database and elastic pool (CPU, data I/O, log write, workers, sessions, storage against the limit, five-minute readings a few minutes behind real time) and keeps a history of scale operations and state changes. A connection to one database shows that database only. Managed Instance shows instance CPU and storage and keeps the SQL Server performance tabs. Thresholds are in *Policies -> Azure resources*. Backup schedule and host-disk checks do not apply to Azure SQL (backups are service-managed); automated-backup status would need the Azure management API, which is not configured.

## Baselines

After three days of history the Performance tab draws the usual range (median to 95th percentile for the same hour) behind CPU and batch requests and says so when the current reading is unusual. By default this is information only. Set *Baseline severity* to Warning in *Policies -> Performance* to make a sustained deviation an incident.

## Configuration (`appsettings.json`, section `Dba`)

```json
"Dba": {
  "Enabled": true,
  "WorkerId": "",
  "AvailabilityIntervalSeconds": 60,
  "InventoryIntervalSeconds": 3600,
  "BackupIntervalSeconds": 180,
  "DiskIntervalSeconds": 600,
  "LeaseSeconds": 300,
  "CollectorTimeoutSeconds": 60,
  "MaxParallelCollectors": 4,
  "PublicBaseUrl": "https://dba.example.com",
  "Pools": "default",
  "RunCollectors": true,
  "RunDispatcher": true,
  "WorkerDeadAfterSeconds": 120,
  "MaxAdvisorDatabases": 30
}
```

`PublicBaseUrl` makes notification links work. Secrets never go in this file: the SMTP password is entered in the UI and stored encrypted; connection strings stay in user-secrets / environment variables as before.

## Several workers

Run more than one instance of the app against the same application database, with the same Data Protection key ring and the same `ConnectionStrings:SchedulerDb`. Claims are atomic leases in `rpt.DbaCollectorSchedule` and `rpt.DbaOutbox`, so work is shared, never repeated. Give each instance a `Dba:WorkerId` (default: machine name and process id). To run a collector-only process, run the same app without exposing it to users.

## Local and Docker

- Local: `dotnet run --project src/ReportScheduler` (see the main README for user-secrets).
- Docker: the existing `Dockerfile` is unchanged. Pass `ConnectionStrings__SchedulerDb`, `Dba__PublicBaseUrl` and the Data Protection key location as environment variables. Mount a persistent volume for the key ring so encrypted channel secrets survive restarts.

## Tests

```powershell
dotnet test tests/ReportScheduler.Tests                         # everything (LocalDB tests need SQL Server LocalDB; they are skipped, never silently passed, without it)
dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~Dba|FullyQualifiedName~BackupCompliance|FullyQualifiedName~DiskEvaluator"
```

Acceptance coverage is listed in `IMPLEMENTATION-STATUS.md`.

## Limitations

- Backup history comes from msdb. Backups made by tools that do not write to msdb (some snapshot or third-party agents) are invisible; the module cannot tell a missing backup from an unrecorded one.
- Media accessibility and restore testing are not measured. `NotChecked` / `NotCollected` are shown as such.
- Disk: only volumes that hold database files are visible to SQL Server. A volume that holds only backups is reported as a coverage gap (DISK-004), not monitored. Forecasts are linear trends, not guarantees.
- The SQL Server's time zone cannot be read reliably from SQL Server. Without it set in Settings, a fixed offset is used and times from the other half of a daylight-saving year can be an hour off.
- SQL Server on an Azure VM cannot be detected automatically; set *Deployment* in Settings.
- Azure SQL Database, elastic pools, Hyperscale and Managed Instance get availability and inventory only. Backup schedule and host disk checks do not apply (backups are service-managed).
- Performance, blocking, deadlock, query and advice checks do not apply to Azure SQL Database yet (database-scoped views, Query Store): they report *Unsupported* with the reason. Managed Instance is covered.
- Page life expectancy is judged against a buffer-pool-size guideline and is reported with low confidence. Missing-index suggestions come from DMVs that are cleared at restart and keep at most 500 groups; unused-index advice only appears after the configured observation time. Query deltas skip intervals after a restart or an evicted plan instead of estimating them.
- Query statistics are grouped by query hash from the plan cache: a statement that never stays cached is invisible. Query Store is not read yet.
- Deadlocks come from the `system_health` ring buffer, which holds recent events only; a deadlock that scrolled out between two reads is missed.
- WhatsApp and SMS delivery could not be tested against a live account here: the adapters are verified against recorded provider responses (request shape, authentication, error handling, no token in errors). Send a test after configuring a channel.
- Baselines need days of history and describe what is usual, not what is right: a planned load looks unusual. Percentiles are per hour of day (or week); a server whose load depends on the date (month-end) will show month-end as unusual until it has weeks of history.
- Azure monitoring reads Azure's own resource statistics (five-minute readings, a few minutes behind). Azure SQL Database performance details (Query Store, waits per database) and automated-backup status are not read yet. Hyperscale is monitored for resource limits only.
- A remote collector worker must reach the application database. Running workers across untrusted networks needs a network design (private link, VPN) of your own: the worker holds a connection string to the application database.
- The recovery model change time is the time it was detected, not the exact time.
