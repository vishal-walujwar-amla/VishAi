"""SQL Profiler, SP Diagnostics, Fix Review and Fix History in a real browser, end to end.

Needs: the app running against an application database whose own server also holds two databases created from
sql/profiler/samples/sample-database.sql (QA_PROF_SRC, labelled Production here, and QA_PROF_TST, labelled Test), and a second administrator
(QA_REVIEWER / QA_REVIEWER_PASSWORD, or the password in the file named by QA_REVIEWER_PASSWORD_FILE) for the four-eyes approval.
Workload is generated with sql/profiler/samples/sample-workload.ps1 against QA_PROF_CS (the Src database).
"""
import os, re, subprocess, time
from qa_common import Qa, BASE

SRC = os.environ.get("QA_PROF_SRC", "ProfUiSrc")
TST = os.environ.get("QA_PROF_TST", "ProfUiTst")
CS = os.environ.get("QA_PROF_CS", r"Server=(localdb)\MSSQLLocalDB;Database=%s;Integrated Security=true;TrustServerCertificate=true" % SRC)
REV = os.environ.get("QA_REVIEWER", "qarev")
REV_PW = os.environ.get("QA_REVIEWER_PASSWORD") or open(os.path.expandvars(os.environ.get("QA_REVIEWER_PASSWORD_FILE", r"%TEMP%\qa_rev.txt"))).read().strip()
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

qa = Qa("qa_profiler")
p = qa.page


def wait_text(sel, text, seconds=60, page=None):
    pg = page or p
    end = time.time() + seconds
    while time.time() < end:
        try:
            if text.lower() in pg.inner_text(sel).lower():
                return True
        except Exception:
            pass
        pg.wait_for_timeout(500)
    return False


def state(sel, page=None):
    loc = (page or p).locator(sel + " [data-fix-state]")
    return loc.first.get_attribute("data-fix-state") if loc.count() else None


def wait_state(sel, want, seconds=60, page=None):
    pg = page or p
    end = time.time() + seconds
    while time.time() < end:
        if state(sel, pg) == want:
            return True
        pg.wait_for_timeout(500)
    return False


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch('/api/profiler' + u, {method: m, credentials: 'same-origin', headers: {'X-VishAi-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined}).then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])


qa.check(qa.login(), "sign in as administrator")

# ---------------------------------------------------------------- menu
qa.visit("/Dashboard")
labels = [x.strip() for x in p.locator("#va-side .va-side-nav > a .lbl").all_inner_texts()]
qa.check(labels[:2] == ["Dashboard", "SQL Profiler"] and "SP Diagnostics" not in labels, "one SQL Profiler menu entry right after Dashboard: %s" % labels[:3])
qa.visit("/Profiler")
tabs = [x.strip() for x in p.locator(".pf-tabs .nav-link").all_inner_texts()]
qa.check([t.split(" ", 1)[1] if " " in t else t for t in tabs][:4] == ["Trace", "SP Diagnostics", "Fix Review", "Fix History"], "module tabs: %s" % tabs)
qa.visit("/Profiler/Review")
qa.check(p.locator(".pf-tabs .nav-link.active", has_text="Fix Review").count() == 1 and p.locator("#va-side a.va-side-top.active").count() == 1, "inside the module the menu entry stays active and the tab is selected")

# ---------------------------------------------------------------- databases
qa.visit("/Profiler")
for f in (api("GET", "/fixes?queue=review")["json"] or []):   # leftovers of an earlier run must not change the badge count
    if f["state"] == "Awaiting Review":
        api("POST", "/fixes/%s/review" % f["id"], {"action": "reject", "note": "QA cleanup of an earlier run"})
for row in (api("GET", "/sessions")["json"] or []):          # a capture left running by an interrupted earlier run
    if row["state"] == "Running":
        api("POST", "/sessions/%s/stop" % row["id"], {})
# ---------------------------------------------------------------- one click from the database tab: trace everything, see the path
qa.visit("/Monitor/Databases", settle=4000)
link = p.locator("a[href*='/Profiler?ref=m:0&db=%s&start=1']" % SRC)
end = time.time() + 60
while time.time() < end and link.count() == 0:
    p.wait_for_timeout(1000)
qa.check(link.count() >= 1, "every database tab offers Profiler (database health page)")
qa.check(p.locator("a[href*='/Profiler?ref=m:0&db=master']").count() == 0, "no Profiler link on system databases")
link.first.click()
p.wait_for_load_state("load")
qa.check(wait_text("#pf-status", "Running", 40), "opening Profiler from the database starts tracing at once")
qa.check("every stored procedure" in p.inner_text("#pf-scope-note").lower(), "default scope: every stored procedure of the database, no selection needed")
r0 = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(ROOT, "sql", "profiler", "samples", "sample-workload.ps1"), "-ConnectionString", CS, "-Repeat", "1"], capture_output=True, text=True, timeout=180)
qa.check(wait_text("#pf-table", "usp_CustomerSummary", 60), "procedures captured without choosing any")
p.wait_for_timeout(6000)
qa.check(wait_text("#pf-table", "dbo.usp_CustomerSummary → dbo.usp_OrdersForCustomer", 20), "execution path shown in the call list")
qa.check("usp_SearchOrders" in p.inner_text("#pf-table") and "usp_GetOrder" in p.inner_text("#pf-table"), "unselected procedures of the database are traced too")
p.fill("#pf-q", "usp_CustomerSummary"); p.wait_for_timeout(1500)
p.locator("#pf-table tbody tr").first.click()
qa.check(wait_text("#pf-detail-body", "Execution path", 15) and p.locator("#pf-detail-body .pf-tree li li").count() >= 1, "call detail shows the path as a tree")
qa.check(p.locator("#pf-detail-body a", has_text="Analyze this call").count() == 1, "call-specific Analyze action")
p.click("#pf-detail .btn-close"); p.wait_for_timeout(500); p.evaluate("window.scrollTo(0, 0)")
p.fill("#pf-q", "")
p.once("dialog", lambda dlg: dlg.accept())
p.click("#pf-stop")
qa.check(wait_text("#pf-status", "Stopped", 30), "trace stopped")

for db, env in ((SRC, "Production"), (TST, "Test")):
    p.click("#pf-add summary")
    p.wait_for_selector("#pf-conn option[value='m:0']", state="attached", timeout=20000)
    p.select_option("#pf-conn", "m:0")
    end = time.time() + 20
    while time.time() < end and p.locator("#pf-db-list option").count() == 0:
        p.wait_for_timeout(300)
    p.fill("#pf-db", db)
    p.select_option("#pf-env", env)
    p.click("#pf-add-btn")
    p.wait_for_timeout(1200)
targets = p.locator("#pf-target option").all_inner_texts()
qa.check(any(SRC in t and "Production" in t for t in targets) and any(TST in t and "Test" in t for t in targets), "both databases registered with their environment labels")
src_val = p.locator("#pf-target option", has_text=SRC).first.get_attribute("value")
p.select_option("#pf-target", src_val)
p.wait_for_timeout(800)
p.click("#pf-opts summary")
p.click("#pf-check")
qa.check(wait_text("#pf-cap", "Session scope", 30), "connection, permission and capability check shown")
qa.check("SQL Server" in p.inner_text("#pf-cap") and "server" in p.inner_text("#pf-cap"), "platform and session scope reported")

# ---------------------------------------------------------------- scope
qa.check(not p.locator("#pf-start").is_disabled(), "Start tracing is available as soon as a database is chosen")
p.fill("#pf-proc-q", "usp_")
p.wait_for_timeout(1500)
for proc in ("dbo.usp_OrdersByYear", "dbo.usp_CustomerSummary", "dbo.usp_OrdersForCustomer", "dbo.usp_GetOrder", "dbo.usp_SlowReport", "dbo.usp_CustomerByCode"):
    p.check("[data-proc='%s']" % proc)
qa.check(p.locator("#pf-proc-sel .badge").count() == 6, "six procedures selected")
p.click("#pf-map-toggle")
p.fill("#pf-m-e", "Order"); p.fill("#pf-m-o", "ByCustomer"); p.select_option("#pf-m-k", "text"); p.fill("#pf-m-p", "FROM dbo.Orders o WHERE o.CustomerId = @c")
p.click("#pf-m-add")
p.wait_for_selector("[data-map]", timeout=10000)
p.check("[data-map]")
p.check("#pf-tags")
p.fill("#pf-name", "QA capture")
qa.check("only the 6 selected" in p.inner_text("#pf-scope-note").lower(), "the scope note says the trace is narrowed to the selection")
p.click("#pf-start")
qa.check(wait_text("#pf-status", "Running", 30), "capture running on the server")
xe = re.search(r"VishAi_Prof_\w+", p.inner_text("#pf-status"))
qa.check(xe is not None, "application-owned session name shown: %s" % (xe.group(0) if xe else None))

# ---------------------------------------------------------------- workload
r = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(ROOT, "sql", "profiler", "samples", "sample-workload.ps1"), "-ConnectionString", CS, "-Repeat", "2"], capture_output=True, text=True, timeout=180)
qa.check(r.returncode == 0, "sample workload ran: %s" % (r.stderr[-300:] if r.returncode else "ok"))
qa.check(wait_text("#pf-table", "usp_OrdersByYear", 60), "captured calls appear while the capture runs")
p.wait_for_timeout(7000)
qa.take_errors()
counts = p.inner_text("#pf-counts")
qa.check("Failed" in counts and "Cancelled" in counts, "failed and cancelled calls are visible: %s" % counts.replace("\n", " "))
tbl = p.inner_text("#pf-table")
qa.check("usp_CustomerSummary" in tbl and "+1 nested" in tbl, "nested call shown under its parent")
qa.check("Order.ByCustomer" in tbl and "Order.Load" in tbl, "mapped and instrumented entity calls shown")
qa.check("Total >" not in tbl, "unmapped SQL is not captured")

# grouping, sorting, pagination controls
p.click("label[for='pf-v-groups']")
qa.check(wait_text("#pf-table", "Median (ms)", 10), "grouped view by procedure / entity")
qa.check("Order.Load" in p.inner_text("#pf-table"), "entity operations grouped")
p.click("label[for='pf-v-calls']")
p.wait_for_timeout(1500)
p.click("button[data-sort='duration']")
p.wait_for_timeout(1500)
qa.check(p.locator("th[aria-sort='descending'] button[data-sort='duration']").count() == 1, "server-side sort by duration with aria-sort")
p.select_option("#pf-fs", "Failed")
p.wait_for_timeout(1500)
rows = p.locator("#pf-table tbody tr").count()
qa.check(rows >= 1 and "usp_GetOrder" in p.inner_text("#pf-table"), "status filter shows the failed calls")
p.select_option("#pf-fs", "")
p.wait_for_timeout(1000)

# pause display vs stop capture
p.click("#pf-pause")
qa.check(wait_text("#pf-status", "keeps running on the server", 5), "pausing the display says the capture keeps running")
p.click("#pf-pause")

# call detail
p.fill("#pf-q", "usp_OrdersByYear")
p.wait_for_timeout(1500)
p.locator("#pf-table tbody tr").first.click()
qa.check(wait_text("#pf-detail-body", "SQL and parameters", 15), "call detail opens")
d = p.inner_text("#pf-detail-body")
qa.check("@Year" in d and "input" in d, "parameter types and direction from metadata")
qa.check("@Year=?" in d or "@Year = ?" in d, "parameter values redacted by default")
p.click("#pf-raw")
qa.check(wait_text("#pf-detail-body", "2024", 10), "raw values on request for someone with the capture permission")
qa.check(p.locator("#pf-detail-body a", has_text="Analyze this call").count() == 1, "Analyze action on the call")
analyze_href = p.locator("#pf-detail-body a", has_text="Analyze this call").get_attribute("href")
p.click("#pf-detail .btn-close")
p.wait_for_timeout(600)
p.evaluate("window.scrollTo(0, 0)")

# stop
p.once("dialog", lambda dlg: dlg.accept())
p.click("#pf-stop")
qa.check(wait_text("#pf-status", "Stopped", 30), "capture stopped")
alive = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-h", "-1", "-Q", "SET NOCOUNT ON; SELECT COUNT(*) FROM sys.server_event_sessions WHERE name = '%s'" % xe.group(0)], capture_output=True, text=True)
qa.check(alive.stdout.strip() == "0", "the session is removed from the server after stop")
sid = re.search(r"session=(\d+)", analyze_href).group(1)
csv = p.evaluate("(u) => fetch(u, {credentials: 'same-origin'}).then(r => r.text())", "/api/profiler/sessions/%s/export?format=csv" % sid)
qa.check(csv.startswith("utc,source,procedure") and "@Year=?" in csv and "@Year=2024" not in csv, "CSV export is redacted")

# ---------------------------------------------------------------- diagnostics
qa.visit(analyze_href)
p.wait_for_timeout(1500)
qa.check(p.input_value("#pd-proc") == "dbo.usp_OrdersByYear" and p.input_value("#pd-session") == sid, "Analyze link pre-fills database, procedure and capture")
qa.check(wait_text("#pd-out", "finding(s)", 60), "opened from a call, the analysis runs by itself")
qa.check("Captured call #" in p.inner_text("#pd-out"), "the analysis shows the captured call it is about")
out = p.inner_text("#pd-out")
qa.check("SPD001" in out and "SPD002" in out, "NOCOUNT and YEAR() findings")
qa.check("Hypothesis" in out and "Confirmed" in out, "confirmed facts and hypotheses are labelled")
qa.check("captured execution(s)" in out, "captured evidence counted")
qa.check(p.locator(".pf-src tr.hl").count() >= 1, "finding lines highlighted in the definition")
for rule in ("SPD001", "SPD002"):
    p.locator(".pf-finding", has_text=rule).locator("[data-finding]").check()
p.click("#pd-mkfix")
qa.check(wait_text("#pd-fix", "Candidate v1", 60), "candidate generated from the automated rules")
fx = p.inner_text("#pd-fix")
qa.check("generated (AST rules)" in fx and "Candidate Ready" in fx, "candidate ready, generated")
qa.check(p.locator("#pd-fix .pf-code.add").count() >= 2 and p.locator("#pd-fix .pf-code.del").count() >= 1, "side-by-side diff with removed and added lines")
fix_id = re.search(r"Fix #(\d+)", fx).group(1)
qa.check("From captured call #" in fx, "the fix records the call it came from")
qa.check(wait_text("#pd-fix", "Captured call #", 10), "the call's parameter values became a test case")

# test case + run on the test copy
p.locator("#pd-fix details", has_text="Add a test case").locator("summary").click()
p.fill("#pfx-cn-%s" % fix_id, "2024 orders")
p.fill("#pfx-cp-%s" % fix_id, '{"@Year": 2024}')
p.click("#pd-fix [data-act='add-case']")
qa.check(wait_text("#pd-fix", "2024 orders", 15), "an extra test case added")

# copy procedure next to the original, compare both, share the files
qa.check(p.locator("#pd-fix .pf-copybar").count() == 1, "copy and share bar on the candidate")
p.once("dialog", lambda dlg: dlg.accept())
p.click("#pd-fix [data-act='copy']")
qa.check(wait_text("#pd-fix", "created in " + SRC, 30), "copy procedure created next to the original")
copy_def = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-d", SRC, "-y", "0", "-Q", "SET NOCOUNT ON; SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_OrdersByYear__fix_v1'))"], capture_output=True, text=True).stdout
orig_def = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-d", SRC, "-y", "0", "-Q", "SET NOCOUNT ON; SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_OrdersByYear'))"], capture_output=True, text=True).stdout
qa.check("DATEFROMPARTS" in copy_def and "YEAR(o.OrderDate)" in orig_def, "the copy holds the fix, the original is unchanged")
p.click("#pd-fix [data-act='compare']")
qa.check(wait_text("#pd-fix", "live copy", 20) and p.locator("#pd-fix [id^='pfx-cmp-'] .pf-code.add").count() >= 1, "both live procedures compared side by side")
html = p.evaluate("(u) => fetch(u, {credentials: 'same-origin'}).then(r => r.text())", "/api/profiler/fixes/%s/compare.html" % fix_id)
sqlf = p.evaluate("(u) => fetch(u, {credentials: 'same-origin'}).then(r => r.text())", "/api/profiler/fixes/%s/scripts.sql" % fix_id)
qa.check("<td class=del>" in html and "usp_OrdersByYear__fix_v1" in html, "differences downloadable as an HTML report")
qa.check("-- 1) COPY" in sqlf and "-- 3) ROLLBACK" in sqlf, "scripts downloadable as one .sql file")
opts = p.locator("#pfx-tt-%s option" % fix_id).all_inner_texts()
qa.check(not any(SRC in o for o in opts), "the Production database is not offered as a test database")
p.select_option("#pfx-tt-%s" % fix_id, label=[o for o in opts if TST in o][0])
p.click("#pd-fix [data-act='test']")
started = wait_text("#pd-fix", "Test run #", 30)
qa.check(started, "test run queued: %s" % ("" if started else p.evaluate("Array.from(document.querySelectorAll('.alert')).map(a => a.textContent).join(' | ')")))
qa.check(wait_state("#pd-fix", "Awaiting Review", 180), "test passed and the fix awaits review")
fx = p.inner_text("#pd-fix")
qa.check("identical" in fx and "Rollback script exercised" in fx, "correctness and rollback evidence shown")
qa.visit("/Dashboard")
p.wait_for_timeout(1500)
qa.check(p.inner_text("#va-fix-badge").strip() == "1", "the SQL Profiler menu badge shows 1 awaiting review")
qa.visit("/Profiler")
p.wait_for_timeout(1500)
qa.check(p.inner_text("#pf-tab-badge").strip() == "1", "the Fix Review tab shows the same count")

# ---------------------------------------------------------------- review: four eyes
qa.visit("/Profiler/Review?fix=%s" % fix_id)
qa.check(wait_text("#pr-detail", "Decision", 20), "fix open in Fix Review")
qa.check("SPD002" in p.inner_text("#pr-detail") and "Forward script" in p.inner_text("#pr-detail"), "review shows findings, diff and scripts")
p.once("dialog", lambda dlg: dlg.accept())
p.click("#pr-detail [data-review='approve']")
p.wait_for_timeout(1500)
qa.check(state("#pr-detail") == "Awaiting Review", "the author cannot approve a Production fix")

ctx2 = qa.browser.new_context(ignore_https_errors=True, viewport={"width": 1400, "height": 950})
rp = ctx2.new_page()
rp.goto(BASE + "/Login"); rp.fill("#Username", REV); rp.fill("#pw", REV_PW); rp.click("button.btn-primary"); rp.wait_for_load_state("networkidle")
rp.goto(BASE + "/Profiler/Review?fix=%s" % fix_id)
rp.wait_for_timeout(2500)
rp.fill("#pfx-note-%s" % fix_id, "Reviewed the diff and the test evidence.")
before = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-d", SRC, "-y", "0", "-Q", "SET NOCOUNT ON; SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_OrdersByYear'))"], capture_output=True, text=True).stdout
qa.check("YEAR(o.OrderDate)" in before, "nothing changed before the decision")

# approve and apply in one step: Production needs the database name typed
rp.click("#pr-detail [data-act='approve-apply']")
qa.check(rp.locator("#pfx-cenv-%s" % fix_id).count() == 0, "only the database name is asked, not the environment")
rp.fill("#pfx-cdb-%s" % fix_id, SRC + "x")
rp.click("#pr-detail [data-act='apply-go']")
rp.wait_for_timeout(2500)
qa.check(state("#pr-detail", rp) == "Approved", "a wrong database name is refused (approved, not applied)")
rp.click("#pr-detail [data-act='apply']")
rp.fill("#pfx-cdb-%s" % fix_id, SRC)
rp.click("#pr-detail [data-act='apply-go']")
qa.check(wait_state("#pr-detail", "Verifying", 60, rp), "applied and post-deployment checks passed")
after = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-d", SRC, "-y", "0", "-Q", "SET NOCOUNT ON; SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_OrdersByYear'))"], capture_output=True, text=True).stdout
qa.check("DATEFROMPARTS(@Year, 1, 1)" in after and "SET NOCOUNT ON" in after, "the approved candidate is live: %r" % after[:400])
bak = re.search(r"dbo\.usp_OrdersByYear__bak_\d{8}_\d{6}", rp.inner_text("#pr-detail"))
qa.check(bak is not None, "the backup procedure is named in the deployment")
bdef = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-d", SRC, "-y", "0", "-Q", "SET NOCOUNT ON; SELECT OBJECT_DEFINITION(OBJECT_ID('%s'))" % (bak.group(0) if bak else "x")], capture_output=True, text=True).stdout
qa.check("YEAR(o.OrderDate)" in bdef, "the backup procedure holds the previous version")
rp.once("dialog", lambda dlg: dlg.accept())
rp.click("#pr-detail [data-act='accept']")
rp.wait_for_timeout(2500)
qa.check(wait_state("#pr-detail", "Done", 20, rp), "reviewer acceptance marks it Done")
rp.click("#pr-detail [data-act='rollback']")
rp.fill("#pfx-rdb-%s" % fix_id, SRC)
rp.click("#pr-detail [data-act='rollback-go']")
rp.wait_for_timeout(3000)
qa.check(wait_state("#pr-detail", "Rolled Back", 30, rp), "rollback restores the original")
again = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-d", SRC, "-y", "0", "-Q", "SET NOCOUNT ON; SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_OrdersByYear'))"], capture_output=True, text=True).stdout
qa.check("YEAR(o.OrderDate)" in again, "original definition live again")
ctx2.close()

# ---------------------------------------------------------------- history
qa.visit("/Profiler/History?fix=%s" % fix_id)
qa.check(wait_text("#ph-detail", "rolled-back", 20), "history shows the whole timeline")
h = p.inner_text("#ph-detail")
qa.check(all(x in h for x in ("approve", "applied", "accept", REV, "qaadmin")), "history names actions and users")
qa.check("Deployments" in h and "Rolled back" in h, "deployments with outcomes")
qa.check(p.locator("#ph-list tbody tr").count() >= 1, "fix listed in Fix History")

# ---------------------------------------------------------------- phone width
p.set_viewport_size({"width": 390, "height": 860})
for path in ("/Profiler", "/Profiler/Diagnostics", "/Profiler/Review", "/Profiler/History"):
    qa.visit(path)
    sw = p.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth")
    qa.check(sw <= 1, "%s: no sideways scroll at 390 px (%s)" % (path, sw))
p.set_viewport_size({"width": 1500, "height": 950})

# ---------------------------------------------------------------- errors and access
errs = [e for e in qa.take_errors() if "favicon" not in e]
qa.check(not errs, "no console errors, page errors or 5xx: %s" % errs[:3])
anon = qa.browser.new_context(ignore_https_errors=True).new_page()
st = anon.evaluate("() => fetch('/api/profiler/badge').then(r => r.status)") if anon.goto(BASE + "/Login") else None
qa.check(st == 401, "anonymous API call gets 401")
qa.finish()
