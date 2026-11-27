# Browser QA suite

Real-browser (Playwright for Python, Chrome) regression tests against the running console. They sign in with a **test administrator that only exists in the
process environment** (`restart.ps1` sets `Admin__Username=qaadmin`, `Admin__Password=QaAdmin-2026-pw1`; nothing is stored or committed), use the app's own
database, create throwaway data (users, roles, an Agent job) and delete it again.

| Script | Covers |
|---|---|
| `qa_sanity.py` | about a minute: app alive, sign-in, database, key pages and APIs, mobile files. Run after every start or deployment |
| `qa_security.py` | live attack simulation: headers/CSP, cookies, anonymous access, CSRF, XSS (reflected and stored), SQL injection probes, path traversal, open redirect, brute force and the local unlock, oversize input, SSRF through VishAI |
| `qa_smoke.py` | every menu page loads clean; Back / Forward / reload return to the same tab, panel, filter and scroll position; tile and table search |
| `qa_users.py` | create, edit, disable, reset, invitation link, set password, link single-use, forgot password, custom roles and what they may open |
| `qa_agent.py` | SQL Agent page: create a job through the dialog, schedule translation, History (also after refresh), failed refresh keeps the table, delete |
| `qa_connections.py` | Databases list shows a real connection status; the Connection check tab tests every registered connection and the application database at once |
| `qa_alert_drawer.py` | The bell drawer on an Azure Storage page: list, details, Fix dialog and DBA action preview on the same page (nothing run), Clear + Restore (put back), pop-up click, Escape and focus, Ctrl+click, phone width; an ended session returns to the same page after signing in, outside ReturnUrls go to the Dashboard |
| `qa_db_users.py` | Users & roles on a registered LocalDB instance: login with a generated password (never in the T-SQL, audit or run history), user with a role, custom role, grant, member, revoke, server-side guards, drops, sorting, phone width (scratch application database only) |
| `qa_alerts.py` | Active / Acknowledged / Cleared / Resolved lists; Clear and Restore on a real alert (always put back); bell and tile counts |
| `qa_sage.py` | Nexus 100+, the application-guide chatbot: opens by button / Ctrl+K / '/', understands menus, keywords, typos and Hinglish, jumps to the page, offers choices, quick-access and recents, browse index, animations, permissions, phone layout |
| `qa_vishai.py` | VishAI: teach a note and a fact, chat page and floating widget, sources, feedback, settings, refused internal URLs, who may teach, privacy between users (uses `fake_anthropic.py`) |
| `qa_mobile.py` | The installable mobile app on a phone-size browser: install files, service worker, tabs, alerts, servers, jobs preview, Ask, offline page, Downloads page, no sideways scroll on any page, full-screen assistant |
| `qa_profiler.py` | SQL Profiler end to end on LocalDB sample databases: top-level menus and badge, capture scope, only selected calls captured, nested/failed/cancelled/entity calls, sort/filter/group, pause vs stop, redacted and raw parameters, CSV export, diagnostics, generated candidate, test on the copy, four-eyes approval, typed apply, verify, Done, rollback, history, phone width |
| `qa_znode_upgrade.py` | ZnodeUpgrade library upload, version read, gap refusal, stop on first error, ignore with a reason, changes not applied, history (app on a LocalDB application database) |
| `qa_znode_flow.py` | ZnodeUpgrade everyday flow: one notification per upgrade (none on the upgrade page), reopened after another menu, step tracker, failing script rolled back and retried without a restore, Stop and Resume of the same run, history filters and cleanup, phone width (app on a LocalDB application database) |
| `qa_post_migration.py` | Post 10x Migration: add a menu (shown in the left menu), upload and order scripts, Runs on Source, target + source databases, Test connections, Check, typed confirmation, a run reading the source with `$(SourceDb)`, a failing script skipped with a reason, reopen with `?run=`, history, phone width, rename and remove (app on a LocalDB application database) |
| `qa_migration_recovery.py` | DB Migration retry from the failed point: a run stopped by invalid data names its table and batch, View Error, Check again, Retry Failed Step after the fix finishes the same run without duplicates, attempt history and the reconcile log line, phone width (app on a LocalDB application database) |
| `qa_script_jobs.py` | Scheduled script jobs: Migration menu entry, a job of two steps on two LocalDB databases, Test connection with platform, schedule builder preview, DROP DATABASE refused live, approval by typing the name (wrong name refused), Run now, run flow + step timeline + PRINT in the log, a failing step stops the job and Retry from that step, changed script withdraws approval, overview counters/timeline/history, schedule switch, phone width, remove keeps history (app on a LocalDB application database; registers "QA LocalDB jobs" with Allow changes) |
| `qa_modules.py` | all monitoring panels, CPU / memory / RPM / Jobs drill-downs, one-click fix lookup, Site24x7 page, Insights, viewer security (403s) |

```powershell
pip install playwright            # once; uses the installed Chrome
powershell -File tests\qa\run_all.ps1          # unit + LocalDB tests, rebuild, restart, every suite
powershell -File tests\qa\restart.ps1 -NoBuild # just (re)start the app with the QA login
python tests\qa\qa_smoke.py                     # one suite
```

`qa_agent.py` creates and deletes a job on the local server (`ACL-417`); the Agent service there may be stopped, which the suite tolerates. `restart.ps1` sets `VISHAI_SUPPRESS_ALERT_EMAIL=1` (a test run never e-mails the real alert recipients) and points the app at `fake_anthropic.py` with a fake key (a test run never calls the real Anthropic API). `make_icons.py` regenerates the PNG app icons from the logo. Leftover `QA …`
jobs, `qa.*` users and `QA role …` roles from an interrupted run are removed by the next run.

Never start the app for normal use from a shell that ran the QA scripts without `scripts\Start-VishAi.ps1`: it removes leftover `Admin__*` / `Ai__*` variables that would override your saved password.
