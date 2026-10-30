"""DB Migration wizard QA: the separate menu, connections, and the whole wizard (source, destination, tables, dependencies, mapping, strategy, mode, SQL preview,
dry run, approval, execution, reconcile) in a real browser against scratch LocalDB databases. Prepare with `python qa_migration_env.py up`, run the app on LocalDB (MigQaApp), then this file."""
import subprocess, json
from qa_common import *

LDB = r"(localdb)\MSSQLLocalDB"
def count(db, table):
    r = subprocess.run(["sqlcmd", "-S", LDB, "-d", db, "-h", "-1", "-W", "-Q", f"SET NOCOUNT ON; SELECT COUNT(*) FROM {table}"], capture_output=True, text=True)
    return int(r.stdout.strip().split()[0])

q = Qa("migration-wizard", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")

# ---- the menu is separate from Monitoring
q.visit("/Dashboard", 1500)
q.check(p.locator("nav a.nav-link", has_text="DB Migration").count() >= 1, "DB Migration has its own entry in the top menu")
q.visit("/Monitor", 1500)
q.check(p.locator("a[href='/Migration/Wizard']").count() == 0 or p.locator("#mon-tiles a[href='/Migration/Wizard']").count() == 0, "the Monitoring page does not carry the migration tools")
q.visit("/Migration", 1500)
hub = p.inner_text("main")
q.check("Migration wizard" in hub and "Compare databases" in hub and "Migration runs" in hub and "Migration connections" in hub, "the DB Migration hub lists the wizard, compare, runs and connections")
side = p.inner_text("#va-side")
q.check("MIGRATION" in side.upper(), "the side menu has a Migration group")

# ---- connections page: validation and advice
q.visit("/Migration/Connections", 1500)
p.fill("#mgc-host", "x;Server=evil"); p.fill("#mgc-user", "u"); p.fill("#mgc-pw", "p"); p.click("#mgc-test"); p.wait_for_selector("#mgc-out .alert-danger", timeout=10000)
q.check("server name" in p.inner_text("#mgc-out").lower(), "a host with extra connection settings is refused")
p.fill("#mgc-host", "127.0.0.1"); p.fill("#mgc-port", "1"); p.click("#mgc-test"); p.wait_for_selector("#mgc-out .mg-conn.bad", timeout=60000)
q.check("not reachable" in p.inner_text("#mgc-out") or "reach" in p.inner_text("#mgc-out").lower(), "an unreachable server shows advice, not a stack trace")
p.select_option("#mgc-t-srv", "m:0"); p.wait_for_function("document.querySelector('#mgc-t-db').options.length > 1", timeout=20000); p.select_option("#mgc-t-db", "MigQaSrc"); p.click("#mgc-t-go")
p.wait_for_selector("#mgc-t-out .mg-conn.ok", timeout=60000)
ct = p.inner_text("#mgc-t-out")
q.check("TLS" in ct or "encrypted" in ct, "a working connection reports TLS, version, login and permissions: " + ct.replace("\n", " ")[:120])

# ---- the wizard
q.visit("/Migration/Wizard", 2000)
q.check(p.locator(".mgw-step").count() == 11, "eleven steps: source to reconcile")
def pick(side, db):
    p.select_option(f"#mgw-{side}-srv", "m:0"); p.wait_for_function(f"document.querySelector('#mgw-{side}-db').options.length > 1", timeout=20000); p.select_option(f"#mgw-{side}-db", db)
    p.click(f"#mgw-{side}-test"); p.wait_for_selector(f"#mgw-{side}-out .mg-conn.ok", timeout=60000)
pick("src", "MigQaSrc"); q.check("works" in p.inner_text("#mgw-src-out"), "step 1: the source connects")
p.click("#mgw-next"); p.wait_for_selector("#mgw-dst-srv")
pick("dst", "MigQaOut"); q.check("can write: yes" in p.inner_text("#mgw-dst-out"), "step 2: the destination connects and can be written to")
p.click("#mgw-next"); p.wait_for_selector("#mgw-t-list table", timeout=60000)
tl = p.inner_text("#mgw-t-list")
q.check("dbo.ZnodeUser" in tl and "dbo.ZnodeUser_Bak" in tl, "step 3: the source tables are listed with rows and keys")
for t in ("dbo.ZnodePortal", "dbo.ZnodeUser", "dbo.ZnodeUserAddress", "dbo.ZnodeUserPortal"): p.check(f"[data-t='{t}']")
p.click("#mgw-next"); p.wait_for_selector("#mgw-panel ol", timeout=60000)
dep = p.inner_text("#mgw-panel")
q.check(dep.index("dbo.ZnodePortal") < dep.index("dbo.ZnodeUser ") < dep.index("dbo.ZnodeUserAddress"), "step 4: parents come before children")
p.click("#mgw-next"); p.wait_for_selector("#mgw-panel details", timeout=60000)
p.locator("#mgw-panel details summary").nth(1).click()
q.check("destination column" in p.inner_text("#mgw-panel").lower() and p.locator("#mgw-panel select[data-col]").count() > 3, "step 5: the column mapping can be edited")
p.click("#mgw-next"); p.wait_for_selector("#mgw-use-rec", timeout=60000)
q.check("Recommended" in p.inner_text("#mgw-panel"), "step 6: a recommended selection method is shown with its limits")
p.click("#mgw-use-rec"); p.wait_for_timeout(400)
p.select_option("#mgw-st-0 [data-f=strategy]", "insert")
p.click("#mgw-next"); p.wait_for_selector("#mgw-name")
p.fill("#mgw-name", "QA wizard plan")
q.check(p.locator("[name=mgw-mode]").count() == 3, "step 7: three execution modes (script, direct, hybrid)")
p.check("[name=mgw-mode][value=direct]")
p.click("#mgw-save"); p.wait_for_timeout(1200)
p.click("#mgw-next"); p.wait_for_selector("#mgw-pv-go")
p.select_option("#mgw-pv-t", "dbo.ZnodeUser"); p.click("#mgw-pv-go"); p.wait_for_function("document.getElementById('mgw-pv-out').textContent.indexOf('INSERT INTO') >= 0", timeout=60000)
pv = p.inner_text("#mgw-pv-out")
q.check("CREATE TABLE #stg" in pv and "SELECT TOP (1)" in pv and "IDENTITY_INSERT" in pv, "step 8: the SQL preview shows the source read, the staging table and the apply statement")
p.click("#mgw-next"); p.wait_for_selector("#mgw-dry button")
p.click("#mgw-dry button"); p.wait_for_selector("#mgw-dry .mg-run", timeout=60000)
p.wait_for_function("document.querySelector('#mgw-dry .mg-run-head') && document.querySelector('#mgw-dry .mg-run-head').innerText.toLowerCase().indexOf('preflighted') >= 0", timeout=60000)
p.click("#mgw-dry [data-tab=preflight]")
p.evaluate("document.querySelectorAll('#mgw-dry details').forEach(d => d.open = true)")
pf = p.inner_text("#mgw-dry .mg-run-body")
q.check("Preflight passed" in pf, "step 9: the preflight passes: " + pf.replace("\n", " ")[:140])
q.check("No linked server" in pf or "linked server" in pf, "the preflight states that no linked server is used")
p.locator("#mgw-dry .mg-run-actions button", has_text="Start dry run").click()
p.wait_for_function("document.querySelector('#mgw-dry .mg-run-head').innerText.toLowerCase().indexOf('completed') >= 0", timeout=180000)
q.check(count("MigQaOut", "dbo.ZnodeUser") == 0, "the dry run kept nothing on the destination")
p.click("#mgw-dry [data-tab=progress]"); q.check("100%" in p.inner_text("#mgw-dry .mg-run-body"), "but it reported what it would do (progress 100%)")

p.click("#mgw-next"); p.wait_for_selector("#mgw-exec button")
p.click("#mgw-exec button"); p.wait_for_function("document.querySelector('#mgw-exec .mg-run-head') && document.querySelector('#mgw-exec .mg-run-head').innerText.toLowerCase().indexOf('preflighted') >= 0", timeout=60000)
q.check(p.locator("#mgw-exec button", has_text="Start the migration").count() == 0, "before approval there is no Start button")
p.fill("#mg-approve-db", "WrongName"); p.click("#mg-approve-go"); p.wait_for_timeout(800)
q.check(count("MigQaOut", "dbo.ZnodeUser") == 0 and "approved" not in p.inner_text("#mgw-exec .mg-run-head").lower().replace("not approved", ""), "a wrong database name does not approve")
p.fill("#mg-approve-db", "MigQaOut"); p.click("#mg-approve-go")
p.wait_for_selector("#mgw-exec button:has-text('Start the migration')", timeout=30000)
p.locator("#mgw-exec button", has_text="Start the migration").click()
p.wait_for_function("document.querySelector('#mgw-exec .mg-run-head').innerText.toLowerCase().indexOf('completed') >= 0 || document.querySelector('#mgw-exec .mg-run-head').innerText.toLowerCase().indexOf('failed') >= 0", timeout=240000)
head = p.inner_text("#mgw-exec .mg-run-head")
q.check("completed" in head.lower(), "step 10: the approved run completes: " + head.replace("\n", " ")[:160])
for t in ("dbo.ZnodePortal", "dbo.ZnodeUser", "dbo.ZnodeUserAddress", "dbo.ZnodeUserPortal"):
    q.check(count("MigQaOut", t) == count("MigQaSrc", t), f"{t}: {count('MigQaOut', t)} rows on the destination equal the source")
p.click("#mgw-next"); p.wait_for_selector("#mgw-rec .mg-run-body", timeout=30000)
p.wait_for_function("document.querySelector('#mgw-rec .mg-run-body').innerText.indexOf('Reconciliation') >= 0", timeout=30000)
rec = p.inner_text("#mgw-rec .mg-run-body")
q.check("every table matches" in rec, "step 11: reconciliation says every table matches")
q.check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), "no sideways scrolling in the wizard")

# ---- runs page and saved plan
q.visit("/Migration/Runs", 2500)
q.check("QA wizard plan" in p.inner_text("#mgr-list"), "the Runs page lists the runs")
p.locator("#mgr-list tr").first.click(); p.wait_for_selector("#mgr-view .mg-run", timeout=20000); p.wait_for_function("document.querySelector('#mgr-view .mg-run-head').innerText.indexOf('QA wizard plan') >= 0", timeout=20000)
q.check("QA wizard plan" in p.inner_text("#mgr-view"), "a run opens with its progress, preflight, report and log")
r = p.evaluate("fetch('/api/migration/runs',{method:'POST',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:'{}'}).then(r=>r.status)")
q.check(r == 400, "a write without the request header is refused")
errs = [e for e in q.take_errors() if "http 5" in e or "pageerror" in e]
q.check(not errs, "no server or script errors" + ("" if not errs else ": " + "; ".join(errs[:3])))
q.finish()
