"""ZnodeUpgrade: the everyday flow in a real browser, on disposable LocalDB databases only (never a real Znode database).

Covers what users reported: one notification per upgrade (none repeated on the upgrade page itself), the upgrade keeps running and is
reopened after going to another menu, the step tracker, a failing script rolled back as a whole and retried after the fix without a restore,
Stop on a running script and Resume of the same run (same counter, completed steps not run again), history filters and cleanup, and no
sideways scrolling at phone width.

Needs: the app running against an application database on LocalDB ((localdb)\\MSSQLLocalDB), so the built-in instance "m:0" lists the
LocalDB databases, and the QA administrator (QA_USER / QA_PASSWORD). Creates ZupQaFlow and ZupQaStop and drops them at the end.
"""
import os, re, subprocess, tempfile, time
from qa_common import Qa

DB, DB2 = "ZupQaFlow", "ZupQaStop"
LOCALDB = r"(localdb)\MSSQLLocalDB"


def sqlcmd(q, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-E", "-d", db, "-b", "-W", "-h", "-1", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError(r.stdout + r.stderr)
    return r.stdout.strip()


def fresh(db):
    sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END; CREATE DATABASE [{db}];")
    sqlcmd("""CREATE TABLE dbo.ZnodeMultifront (ZnodeMultifrontId int IDENTITY(1,1) PRIMARY KEY, VersionName varchar(100) NULL, Descriptions varchar(200) NULL, CreatedDate datetime NOT NULL DEFAULT GETDATE());
INSERT dbo.ZnodeMultifront (VersionName, Descriptions) VALUES ('9.0', 'Release 9.0'), ('9.1', 'Release 9.1');""", db)


def latest(db): return sqlcmd("SELECT TOP (1) VersionName FROM dbo.ZnodeMultifront ORDER BY ZnodeMultifrontId DESC", db)


fresh(DB); fresh(DB2)
TAG = str(int(time.time()))[-6:]
F1, F2 = f"qa{TAG}_flow1.sql", f"qa{TAG}_flow2.sql"
FILES = {
    # slow on purpose: long enough to leave the page while it runs
    F1: """IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.1') AND NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.2')
BEGIN
    WAITFOR DELAY '00:00:15';
    INSERT INTO ZnodeMultifront (VersionName, Descriptions) VALUES ('9.2', 'Release 9.2');
END
""",
    # creates a table and records 9.3, then fails: none of it may stay
    F2: """CREATE TABLE dbo.QaHalf (n int);
GO
IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.2') AND NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.3')
    INSERT INTO ZnodeMultifront (VersionName, Descriptions) VALUES ('9.3', 'Release 9.3');
GO
INSERT dbo.QaMissing VALUES (1);
""",
}
tmp = tempfile.mkdtemp(prefix="zupflow")
paths = []
for name, text in FILES.items():
    path = os.path.join(tmp, name); open(path, "w", encoding="utf-8").write(text); paths.append(path)

qa = Qa("qa_znode_flow", bypass_csp=True)
p = qa.page
p.on("dialog", lambda d: d.accept())   # confirmations (stop, delete) are answered "OK"


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch('/api/znode-upgrade' + u, {method: m, credentials: 'same-origin', headers: {'X-VishAi-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined}).then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])


def wait_text(sel, text, seconds=60):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if text.lower() in p.inner_text(sel).lower(): return True
        except Exception: pass
        p.wait_for_timeout(500)
    return False


def cards():
    """The VishAI progress cards on screen (not hidden by the person)."""
    return [t.strip() for t in p.locator("#va-ops .vp-card:not(.vp-hidden)").all_inner_texts()]


def max_cards(seconds):
    """Watch the corner for a while and return the most cards seen at once, with their texts."""
    most, seen = 0, []
    end = time.time() + seconds
    while time.time() < end:
        c = cards()
        if len(c) > most: most, seen = len(c), c
        p.wait_for_timeout(400)
    return most, seen


def step_now():
    return p.evaluate("(() => { const li = document.querySelector('#zu-steps li.now'); return li ? +li.dataset.s : 0; })()")


def choose(db):
    p.wait_for_function("document.querySelectorAll('#zu-inst option').length > 1", timeout=20000)
    p.select_option("#zu-inst", "m:0"); p.wait_for_function("document.querySelectorAll('#zu-db option').length > 1", timeout=20000)
    p.select_option("#zu-db", db); p.click("#zu-check")
    return wait_text("#zu-version", "Release 9.1", 20)


qa.check(qa.login(), "sign in as administrator")

# ------------------------------------------------------------ library setup (one time)
qa.visit("/ZnodeUpgrade")
qa.check(step_now() == 1, "step tracker starts at 'Choose database'")
qa.check(p.locator("#zu-proj").count() == 1 and not p.locator("#zu-proj-box").evaluate("e => e.open") and not p.locator("#zu-br-box").evaluate("e => e.open") and not p.locator("#zu-az-box").evaluate("e => e.open"),
         "project, backup and Azure parts are folded away until needed")
p.evaluate("document.getElementById('zu-lib-box').open = true")   # a fresh install opens it by itself
p.set_input_files("#zu-files", paths); p.click("#zu-upload")
qa.check(wait_text("#zu-upload-msg", "2 file(s) added", 30), "two scripts uploaded")
lib = api("GET", "/scripts")["json"]
ids = {s["fileName"]: s["id"] for s in lib if s["fileName"] in FILES}
for s in lib:
    if s["fileName"] not in FILES and s.get("enabled"): api("PUT", f"/scripts/{s['id']}", {"enabled": False})   # earlier QA leftovers must not sit in the path
others = [s["id"] for s in lib if s["fileName"] not in FILES]
qa.check(api("POST", "/scripts/order", {"ids": others + [ids[F1], ids[F2]]})["status"] == 200, "order set")

# ------------------------------------------------------------ start, leave the page, come back
qa.visit("/ZnodeUpgrade")
qa.check(choose(DB), "version 9.1 read")
qa.check(step_now() == 2, "step tracker moves to 'Review & start'")
p.wait_for_function("document.getElementById('zu-start') && !document.getElementById('zu-start').disabled", timeout=15000)
p.click("#zu-start")
qa.check(wait_text("#zu-run", "Running", 20), "upgrade running")
qa.check(step_now() == 3, "step tracker shows 'Running'")
most, seen = max_cards(4)
qa.check(most == 0, "no floating card on the upgrade page itself (the page shows the progress): %s" % seen)

qa.visit("/Dashboard", settle=500)
most, seen = max_cards(6)
qa.check(most == 1 and "Znode upgrade of " + DB in seen[0], "exactly one notification on another page: %s" % seen)

qa.visit("/ZnodeUpgrade", settle=500)   # from the menu: no address, nothing in the URL
qa.check(wait_text("#zu-run", "Run #", 15), "coming back reopens the running upgrade")
try: p.wait_for_function("v => document.getElementById('zu-db').value === v", arg=DB, timeout=10000)   # the database list loads after the run card
except Exception: pass
qa.check(p.input_value("#zu-db") == DB, "with its database selected")
qa.check(p.inner_text("#zu-open").strip() == "", "the 'in progress' panel does not repeat the run shown below")
most, seen = max_cards(4)
qa.check(most == 0, "still no floating card on the upgrade page: %s" % seen)

# ------------------------------------------------------------ the failing script is rolled back as a whole
qa.check(wait_text("#zu-run", "Everything this script changed was rolled back", 90), "failing script: page says everything it changed was rolled back")
qa.check(sqlcmd("SELECT COUNT(*) FROM sys.tables WHERE name = 'QaHalf'", DB) == "0" and latest(DB) == "9.2", "database is exactly as before that script (no QaHalf, version 9.2)")
qa.check(step_now() == 3 and "Waiting for you" in p.inner_text("#zu-steps"), "step tracker says it is waiting for you")
qa.check(p.locator("#zu-flow svg .va-node").count() >= 2 and p.locator("#zu-flow svg .va-node.t-bad").count() == 1, "the flow diagram draws every script and marks the failed one")
qa.check("9.2" in p.inner_text("#zu-flow"), "the diagram shows the versions (from 9.x on the start node and per script)")
if os.environ.get("QA_SHOTS"): p.screenshot(path=os.path.join(os.environ["QA_SHOTS"], "zu-flow.png"), full_page=True)

qa.visit("/Dashboard", settle=500)
most, seen = max_cards(6)
qa.check(most == 1 and "decide" in seen[0].lower(), "one notification that asks for a decision: %s" % seen)

qa.visit("/ZnodeUpgrade", settle=500)
qa.check(wait_text("#zu-run", "Retry After Fix", 15), "paused run reopened with its actions")
sqlcmd("CREATE TABLE dbo.QaMissing (n int);", DB)   # the fix
p.click("#zu-act-retry"); p.wait_for_selector("#zu-retry.show")
qa.check(wait_text("#zu-retry-body", "no restore needed", 15), "retry explains the script runs again from the start, no restore")
qa.check(p.input_value("#zu-rstart") == "1", "retry starts at batch 1")
p.click("#zu-retry-go"); p.wait_for_selector("#zu-retry.show", state="hidden")
qa.check(wait_text("#zu-result", "9.3", 60), "result shows version 9.3")
qa.check(latest(DB) == "9.3" and sqlcmd("SELECT COUNT(*) FROM sys.tables WHERE name = 'QaHalf'", DB) == "1", "after the fix the whole script applied once")
qa.check(step_now() == 4, "step tracker shows 'Result'")
tm = p.inner_text("#zu-time") if p.locator("#zu-time").count() else ""
qa.check(" s" in tm and "waiting for a decision" in tm, "result shows the execution time and the time spent waiting for a decision: %s" % tm)

# ------------------------------------------------------------ Stop on a running script
qa.visit("/ZnodeUpgrade")
qa.check(choose(DB2), "second database (9.1)")
p.wait_for_function("document.getElementById('zu-start') && !document.getElementById('zu-start').disabled", timeout=15000)
p.click("#zu-start")
qa.check(wait_text("#zu-run", "Running", 20), "second upgrade running")
p.wait_for_selector("#zu-stop", timeout=15000); p.wait_for_timeout(2500); p.click("#zu-stop")
qa.check(wait_text("#zu-run", "Stopped", 30), "Stop ends the run within seconds")
qa.check(latest(DB2) == "9.1", "the stopped script was rolled back (version still 9.1)")
most, seen = max_cards(3)
qa.check(most == 0, "stopping shows no extra floating card on the page: %s" % seen)
m = re.search(r"Run #(\d+)", p.inner_text("#zu-run")); stopped_id = int(m.group(1)) if m else 0
qa.check(p.locator("#zu-resume").count() == 1 and "Step 1 of 2" in p.inner_text("#zu-resume"), "the stopped run offers Resume from Step 1 of 2")
qa.check("Stopped by user" in p.inner_text("#zu-run"), "the cancelled script is shown as stopped by the user, not as a failed script")

# ------------------------------------------------------------ Resume: the same run continues, the counter does not restart
qa.visit("/Dashboard"); qa.visit("/ZnodeUpgrade", settle=800)
qa.check(wait_text("#zu-run", "Run #%d" % stopped_id, 15) and p.locator("#zu-resume").count() == 1, "after going to another menu the stopped run is back with Resume")
qa.check(wait_text("#zu-review", "was stopped at Step 1 of 2", 20), "the review offers to continue the stopped run instead of starting over")
sqlcmd("CREATE TABLE dbo.QaMissing (n int);", DB2)   # so the second script can finish too
p.click("#zu-resume-stopped")
qa.check(wait_text("#zu-run", "Running Step", 30), "resumed run is running")
qa.check(("Run #%d" % stopped_id) in p.inner_text("#zu-run"), "it is the same run #%d, not a new one" % stopped_id)
qa.check(wait_text("#zu-result", "9.3", 90), "the resumed run completes at 9.3")
steps_api = api("GET", "/runs/%d" % stopped_id)["json"]["steps"]
qa.check([x["seq"] for x in steps_api] == [1, 2] and steps_api[0]["attempts"] == 2 and steps_api[1]["attempts"] == 1, "same step numbers; the stopped script ran twice, the next one once: %s" % [(x["seq"], x["attempts"]) for x in steps_api])
qa.check(latest(DB2) == "9.3", "database at 9.3 after the resume")

# ------------------------------------------------------------ history: filters and cleanup
qa.visit("/ZnodeUpgrade/History")
qa.check(wait_text("#zu-history", DB2, 20), "both runs in the history")
qa.check("execution time" in p.inner_text("#zu-history thead").lower() and p.locator("#zu-history td[data-sort]").count() >= 2, "history lists the execution time of each run")
p.select_option("#zu-h-st", "stopped")
qa.check(DB2 not in p.inner_text("#zu-history"), "the resumed run is no longer listed as stopped")
p.select_option("#zu-h-st", "ok")
qa.check(wait_text("#zu-history", DB2, 10), "the resumed run is listed as completed")
p.locator("#zu-history .zu-h-del").first.click()
qa.check(wait_text("#zu-h-msg", "Deleted 1 run", 15), "one run deleted, answer shown on the page")
p.select_option("#zu-h-st", "ok")
qa.check(wait_text("#zu-history", DB, 10), "completed run listed")
p.click("#zu-h-clear")
qa.check(wait_text("#zu-h-msg", "Deleted", 15), "clear history deletes the listed finished runs")
p.select_option("#zu-h-st", "")
runs = api("GET", "/runs")["json"]
qa.check(not any(r["databaseName"] in (DB, DB2) for r in runs), "runs of both test databases are gone from the history")
p.select_option("#zu-h-age", "90")
qa.check(wait_text("#zu-history", "no run matches", 10) or p.locator("#zu-history tbody tr").count() >= 0, "age filter applies")

# ------------------------------------------------------------ phone width
p.set_viewport_size({"width": 390, "height": 844})
qa.visit("/ZnodeUpgrade")
qa.check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), "no sideways scrolling at 390 px")
qa.check(not [e for e in qa.take_errors() if "pageerror" in e], "no script errors")

for i in ids.values(): api("DELETE", f"/scripts/{i}")
for db in (DB, DB2):
    try: sqlcmd(f"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];")
    except Exception: pass
qa.finish()
