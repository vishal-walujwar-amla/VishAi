"""Browser QA: Command center › Maintenance (scan, many-database backup), Databases › Run on selected, and background security
investigations of several databases (report kept, e-mail status).

Run the app on a SCRATCH application database and set QA_SQL_SERVER / QA_SQL_DB to it (this script creates and drops scratch
databases on that server, switches monitoring on for its registered server and takes backups into a temporary folder):
    QA_SQL_SERVER="(localdb)\\MSSQLLocalDB" QA_SQL_DB=VishAiTrafficQa QA_PASSWORD=... py tests/qa/qa_bulk_maintenance.py
"""
import os, sys, json, time, tempfile, subprocess, glob
from qa_common import Qa, BASE, sql

if not os.environ.get("QA_SQL_SERVER") or not os.environ.get("QA_SQL_DB"):
    sys.exit("Set QA_SQL_SERVER and QA_SQL_DB to the scratch application database the app runs on.")
SERVER = os.environ["QA_SQL_SERVER"]
DBS = ["VishAiQaBulkA", "VishAiQaBulkB"]
BK = os.path.join(os.environ.get("QA_BACKUP_DIR") or tempfile.gettempdir(), "vishai-qa-bulk")
os.makedirs(BK, exist_ok=True)


def master(q):
    r = subprocess.run(["sqlcmd", "-S", SERVER, "-d", "master", "-C", "-b", "-W", "-Q", q], capture_output=True, text=True)
    if r.returncode != 0:
        raise RuntimeError(r.stdout + r.stderr)
    return r.stdout


for d in DBS:
    master(f"IF DB_ID(N'{d}') IS NOT NULL BEGIN ALTER DATABASE [{d}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{d}]; END; CREATE DATABASE [{d}];")
    master(f"USE [{d}]; CREATE TABLE dbo.T (Id uniqueidentifier NOT NULL PRIMARY KEY DEFAULT NEWID(), Pad char(400) NOT NULL); SET NOCOUNT ON; "
           "DECLARE @i int = 0; WHILE @i < 30000 BEGIN INSERT dbo.T (Pad) VALUES ('x'); SET @i += 1; END;")
for f in glob.glob(os.path.join(BK, "*")):
    os.remove(f)

target_id = int([x for x in sql("SET NOCOUNT ON; SELECT TOP (1) Id FROM rpt.TargetDatabases WHERE IsActive = 1 ORDER BY Id").split() if x.isdigit()][0])
sql(f"UPDATE rpt.TargetDatabases SET MonitorEnabled = 1 WHERE Id = {target_id}")

qa = Qa("Bulk actions, maintenance and investigations")
p = qa.page
H = {"X-VishAi-Request": "1", "Content-Type": "application/json"}


def api(method, path, body=None):
    r = p.request.fetch(BASE + path, method=method, headers=H, data=json.dumps(body) if body is not None else None)
    return r


qa.check(qa.login(), "sign in")

# ---- Command center: maintenance scan
qa.visit("/Monitor", settle=2500)
qa.check(p.is_visible("#cc-maint"), "the Maintenance panel is on the Command center")
r = api("POST", "/api/monitor/actions/maint/scan", {"targetIds": [target_id]})
qa.check(r.ok, f"a scan starts ({r.status})")
for _ in range(300):
    st = api("GET", "/api/monitor/actions/maint/latest").json()
    if st["scan"]["status"] not in ("Queued", "Running"):
        break
    time.sleep(2)
qa.check(st["scan"]["status"] in ("Succeeded", "CompletedWithErrors"), f"the scan finishes ({st['scan']['status']}: {st['scan'].get('error')})")
names = [d["database"] for d in (st.get("result") or {}).get("databases", [])]
qa.check(all(d in names for d in DBS), f"the scan lists the QA databases ({len(names)} databases)")
frag = [d for d in st["result"]["databases"] if d["database"] in DBS and d["fragCount"] > 0]
qa.check(len(frag) == 2, "both QA databases show a fragmented index")

qa.visit("/Monitor", settle=2500)
p.click("#cc-maint [data-mtab='frag']")
qa.check(all(d in p.inner_text("#mt-body") for d in DBS), "the Fragmentation tab lists the QA databases")

# ---- many-database backup from the Backups tab
p.click("#cc-maint [data-mtab='backups']")
if not p.is_checked("#mt-all"):
    p.click("#mt-all")
p.fill("#mt-find", "VishAiQaBulk")
p.wait_for_timeout(300)
p.click("#mt-body [data-mall]")
p.click("[data-mact='backup']")
p.wait_for_selector("#va-bulk.show", timeout=10000)
qa.check("2 database(s)" in p.inner_text("#vb-body"), "the bulk window lists the two ticked databases")
p.fill("#vb-folder", BK)
p.uncheck("#vb-p-copy_only") if p.is_checked("#vb-p-copy_only") else None
p.click("[data-vb='preview']")
p.wait_for_selector("#vb-confirm", timeout=30000)
sqltext = p.inner_text("#vb-body")
qa.check("VishAiQaBulkA" in sqltext and "VishAiQaBulkB" in sqltext, "each database gets its own preview")
p.fill("#vb-confirm", "1")
p.click("[data-vb='run']")
p.wait_for_timeout(1500)
qa.check(p.is_visible("#vb-confirm"), "a wrong count does not run anything")
p.on("dialog", lambda d: d.accept())
p.fill("#vb-confirm", "2")
p.click("[data-vb='run']")
ok = False
for _ in range(60):
    txt = p.inner_text("#vb-body")
    if txt.count("Succeeded") >= 2:
        ok = True
        break
    if "Failed" in txt:
        break
    p.wait_for_timeout(2000)
qa.check(ok, "both backups succeed: " + p.inner_text("#vb-body")[-300:].replace("\n", " "))
files = glob.glob(os.path.join(BK, "*.bak"))
qa.check(len(files) == 2 and all(any(d in f for f in files) for d in DBS), f"one backup file per database ({[os.path.basename(f) for f in files]})")
p.click("#va-bulk .btn-close")
p.wait_for_timeout(600)
audit = sql("SET NOCOUNT ON; SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action = N'DbaAction' AND Success = 1 AND (Detail LIKE N'%backup of VishAiQaBulkA %' OR Detail LIKE N'%backup of VishAiQaBulkB %')")
qa.check(int([x for x in audit.split() if x.isdigit()][0]) >= 2, "every database's backup is audited")

# ---- Databases page: tick boxes and Run on selected
qa.visit(f"/Monitor/Databases?targetId={target_id}", settle=4000)
p.wait_for_selector("[data-dsel]", timeout=30000)
box = p.locator(f"[data-dsel='{target_id}|{DBS[0]}']")
box.first.check()
qa.check("(1)" in p.inner_text("#dbv-bulk"), "the Run on selected button counts the ticked database")
p.click("#dbv-bulk")
p.wait_for_selector("#va-bulk.show #vb-key", timeout=10000)
opts = p.locator("#vb-key option").all_inner_texts()
qa.check(any("Back up" in o for o in opts) and any("CHECKDB" in o or "integrity" in o.lower() for o in opts), "many-database actions include backup and integrity check")
qa.check(not any("Drop" in o or "offline" in o.lower() for o in opts), "no disruptive action is offered for many databases")
p.click("#va-bulk .btn-close")
p.wait_for_timeout(500)

# ---- background investigation of two databases, e-mailed
qa.visit("/Monitor/Investigate", settle=2500)
p.select_option("#iv-target", str(target_id))
p.wait_for_timeout(2500)
for d in DBS:
    p.select_option("#iv-db", d)
    p.click("#iv-add")
qa.check("2 database(s)" in p.inner_text("#iv-list"), "two databases are listed for the investigation")
p.click("[data-iv-range='24']")
p.uncheck("#iv-data")
p.uncheck("#iv-deep")
p.fill("#iv-mail", "qa-dba@example.com")
p.click("#iv-run")
p.wait_for_selector("#iv-msg .text-success", timeout=20000)
qa.check("qa-dba@example.com" in p.inner_text("#iv-msg"), "the page says who gets the report")
run = None
for _ in range(120):
    runs = api("GET", "/api/monitor/changes/investigations?take=1").json()
    run = runs[0] if runs else None
    if run and run["status"] not in ("Queued", "Running"):
        break
    time.sleep(3)
qa.check(run and run["status"] == "Succeeded" and run["done"] == 2, f"the investigation of both databases finishes ({run and run['status']}: {run and run.get('error')})")
qa.check(run and run.get("emailStatus"), f"the e-mail outcome is recorded ({run and run.get('emailStatus')})")
stored = sql(f"SET NOCOUNT ON; SELECT CASE WHEN ReportProtected LIKE N'%{DBS[0]}%' THEN 1 ELSE 0 END FROM rpt.InvestigationRuns WHERE Id = {run['id']}")
qa.check(stored.strip().endswith("0"), "the stored report is encrypted")
qa.visit("/Monitor/Investigate", settle=3000)
p.click(f"[data-iv-open='{run['id']}']")
p.wait_for_selector("[data-iv-part]", timeout=15000)
qa.check(p.locator("[data-iv-part]").count() == 2, "the run opens with one button per database")
p.wait_for_timeout(1500)
qa.check(len(p.inner_text("#iv-out")) > 200, "the report of the first database is drawn")
html = api("GET", f"/api/monitor/changes/investigations/{run['id']}/report.html")
qa.check(html.ok and DBS[0] in html.text() and DBS[1] in html.text(), "the HTML report downloads with both databases")

errs = [e for e in qa.take_errors() if "favicon" not in e]
qa.check(not errs, "no script or server errors: " + "; ".join(errs[:3]))

# ---- clean up
for d in DBS:
    master(f"IF DB_ID(N'{d}') IS NOT NULL BEGIN ALTER DATABASE [{d}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{d}]; END")
for f in glob.glob(os.path.join(BK, "*")):
    os.remove(f)
qa.finish()
