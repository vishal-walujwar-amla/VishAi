"""Browser QA for DB Migration "retry from the failed point": a run that stops on invalid data shows where it paused and what to fix,
View Error and Check again work, Retry Failed Step finishes the same run after the fix without duplicates, and the attempt history lists
every attempt.

Needs: the app running against an application database on LocalDB ((localdb)\\MSSQLLocalDB), so the built-in instance "m:0" lists the
LocalDB databases, and the QA administrator (QA_USER / QA_PASSWORD). Creates RecQaSrc and RecQaDst and drops them at the end.
"""
import subprocess, time, uuid
from qa_common import Qa

SRC, DST = "RecQaSrc", "RecQaDst"
LOCALDB = r"(localdb)\MSSQLLocalDB"


def sqlcmd(q, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-E", "-d", db, "-b", "-W", "-h", "-1", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError(r.stdout + r.stderr)
    return r.stdout.strip()


def fresh(db):
    sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END; CREATE DATABASE [{db}];")
    sqlcmd("CREATE TABLE dbo.Parent (ParentId int NOT NULL PRIMARY KEY, Name nvarchar(50) NOT NULL); CREATE TABLE dbo.Child (ChildId int NOT NULL PRIMARY KEY, ParentId int NOT NULL REFERENCES dbo.Parent (ParentId), Qty int NOT NULL);", db)


def drop(db):
    sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END;")


fresh(SRC); fresh(DST)
sqlcmd(";WITH n AS (SELECT TOP (600) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b) "
       "INSERT dbo.Parent SELECT i, CONCAT(N'P', i) FROM n WHERE i <= 30; "
       ";WITH n AS (SELECT TOP (600) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b) "
       "INSERT dbo.Child SELECT i, (i % 30) + 1, i FROM n;", SRC)
sqlcmd("ALTER TABLE dbo.Child ADD CONSTRAINT CK_Child_Qty CHECK (Qty < 550);", DST)   # rows 550-600 are rejected: batch 6 fails

q = Qa("qa_migration_recovery", bypass_csp=True)
p = q.page
p.on("dialog", lambda d: d.accept())


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch('/api/migration' + u, {method: m, credentials: 'same-origin', headers: {'X-VishAi-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined}).then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])


def wait_text(sel, text, seconds=90):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if text.lower() in p.inner_text(sel).lower(): return True
        except Exception: pass
        p.wait_for_timeout(700)
    return False


try:
    q.check(q.login(), "signed in")
    q.visit("/Migration/Runs")
    name = "QA recovery " + uuid.uuid4().hex[:4]
    plan = {"name": name, "mode": "direct", "source": {"ref": "m:0", "database": SRC}, "destination": {"ref": "m:0", "database": DST},
            "options": {"batchSize": 100, "minBatchSize": 100, "maxBatchSize": 100, "adaptive": False, "maxRetries": 0, "maxParallelTables": 1, "watchDestinationResources": False, "commandTimeoutSeconds": 30},
            "tables": [{"table": "dbo.Parent", "strategy": "insert", "identity": "preserve", "mode": "full"}, {"table": "dbo.Child", "strategy": "insert", "identity": "preserve", "mode": "full"}]}
    r = api("POST", "/runs", {"plan": plan, "dryRun": False})
    q.check(r["status"] == 200, f"run created ({r['status']} {r['json']})")
    rid = r["json"]["id"]
    q.check(api("POST", f"/runs/{rid}/preflight")["status"] == 200, "preflight ran")
    a = api("POST", f"/runs/{rid}/approve", {"typedDatabase": DST, "allowDeletes": False})
    q.check(a["status"] == 200, f"approved ({a['json']})")
    q.check(api("POST", f"/runs/{rid}/start")["status"] == 200, "started")

    q.visit("/Migration/Runs", 2000)
    p.locator(f"#mgr-list tr[data-run='{rid}']").click()
    p.wait_for_selector("#mgr-view .mg-run", timeout=20000)
    q.check(wait_text("#mgr-view .mg-run-recover", "Migration paused at dbo.Child, batch 6", 120), "the run pauses with the table and batch named")
    rec = p.inner_text("#mg-recover")
    q.check("Completed data is saved" in rec and "Retry Failed Step" in rec, "the message says completed data is saved and what to press")
    q.check("1 of 2 table(s) completed" in rec and "dbo.Child: 5 batch(es) committed" in rec, "the last checkpoint is shown")
    q.check("constraint" in rec.lower(), "it says what to fix (a constraint rejected a row)")
    q.check(sqlcmd("SELECT COUNT(*) FROM dbo.Child", DST) == "500", "the five committed batches stay on the destination")

    p.click("#mg-view-error")
    q.check(p.locator("#mg-recover-error").is_visible() and "CHECK" in p.inner_text("#mg-recover-error"), "View Error shows the SQL error of the failed batch")
    p.click("#mg-revalidate")
    q.check(wait_text("#mg-recover-out", "every table still matches", 30), "Check again: both servers answer and the plan still matches")

    # the fix, then Retry Failed Step
    sqlcmd("ALTER TABLE dbo.Child DROP CONSTRAINT CK_Child_Qty;", DST)
    p.click("#mg-retry-failed")
    q.check(wait_text("#mgr-view .mg-run-head", "completed", 120), "Retry Failed Step finishes the same run")
    q.check(p.locator("#mg-recover").count() == 0, "the recovery panel is gone once the run completed")
    q.check(sqlcmd("SELECT COUNT(*) FROM dbo.Child", DST) == "600" and sqlcmd("SELECT COUNT(*) FROM (SELECT ChildId FROM dbo.Child GROUP BY ChildId HAVING COUNT(*) > 1) d", DST) == "0", "600 rows, none duplicated")

    p.locator("#mgr-view [data-tab='attempts']").click(); p.wait_for_timeout(800)
    hist = p.inner_text("#mgr-view .mg-run-body")
    q.check("First start" in hist and "Retry Failed Step" in hist and "failed" in hist and "completed" in hist, "the attempt history lists the failed start and the retry that completed")
    q.check("dbo.Child, batch 6" in hist, "the failed attempt names its table and batch")
    p.locator("#mgr-view [data-tab='log']").click(); p.wait_for_timeout(800)
    q.check("reconciled after the interruption" in p.inner_text("#mgr-view .mg-run-body"), "the log shows batch 6 was reconciled before it was written")
    errs = [e for e in q.take_errors() if "favicon" not in e and "http 400" not in e]
    q.check(not errs, "no page errors " + str(errs[:3]))

    p.set_viewport_size({"width": 390, "height": 840}); p.wait_for_timeout(600)
    q.check(p.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth") <= 1, "no sideways scrolling at 390 px")
except Exception as ex:
    import traceback; traceback.print_exc()
    q.check(False, "script error: " + str(ex)[:300])
finally:
    for db in (SRC, DST):
        try: drop(db)
        except Exception as e: print("cleanup:", e)
    q.finish()
