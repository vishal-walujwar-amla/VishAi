"""Browser QA: Pain points (root-cause view) on Database traffic and Website traffic, trusted addresses, the repeated table search box,
and "Create index" on the server page's Missing indexes panel.

Run the app on a SCRATCH application database (QA_SQL_SERVER / QA_SQL_DB / QA_PASSWORD) that monitors LocalDB, with Traffic__PollSeconds=10.
The script creates the database VishAiQaRca on LocalDB, holds a transaction open in it from a sleeping session (so the collector sees
"a transaction left open"), plants failed sign-ins from 10.250.9.9, and removes everything at the end.
"""
import os, json, time, traceback
import pyodbc
from qa_common import Qa, BASE, sql

H = {"X-VishAi-Request": "1", "Content-Type": "application/json"}
qa = Qa("traffic_rca")
p = qa.page
LOCALDB = os.environ.get("QA_LOCALDB", r"(localdb)\MSSQLLocalDB")
TID = int(os.environ.get("QA_RCA_TARGET", "3"))
DB = "VishAiQaRca"
holder = None


def api(method, path, body=None):
    r = p.request.fetch(BASE + path, method=method, headers=H, data=json.dumps(body) if body is not None else None, timeout=120000)
    try:
        return r.status, r.json()
    except Exception:
        return r.status, None


def local(q, db="master"):
    c = pyodbc.connect(f"Driver={{ODBC Driver 18 for SQL Server}};Server={LOCALDB};Database={db};Trusted_Connection=yes;TrustServerCertificate=yes", autocommit=True)
    try:
        c.cursor().execute(q)
    finally:
        c.close()


def cleanup():
    global holder
    try:
        if holder:
            holder.rollback(); holder.close()
    except Exception:
        pass
    holder = None
    try:
        local(f"IF DB_ID(N'{DB}') IS NOT NULL BEGIN ALTER DATABASE [{DB}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DB}]; END")
    except Exception as e:
        print("cleanup db:", e)
    sql("SET NOCOUNT ON; DELETE FROM rpt.TrafficLoginFailures WHERE ClientAddr = N'10.250.9.9'; DELETE FROM rpt.TrafficTrusted WHERE Note LIKE N'QA %';")


try:
    cleanup()
    # ---- a database with a table that wants an index, and a session asleep inside a transaction
    local(f"CREATE DATABASE [{DB}]")
    # The second index gives the optimizer a choice; with only the key every plan is "trivial" and no missing index is recorded.
    local("CREATE TABLE dbo.Orders (Id INT IDENTITY PRIMARY KEY, CustomerCode INT NOT NULL, Note NVARCHAR(50) NOT NULL); CREATE INDEX IX_Note ON dbo.Orders(Note);"
          "INSERT INTO dbo.Orders (CustomerCode, Note) SELECT TOP (20000) ABS(CHECKSUM(NEWID())) % 500, N'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b;", DB)
    for i in range(30):
        local(f"SELECT Note FROM dbo.Orders WHERE CustomerCode = {i};", DB)
    holder = pyodbc.connect(f"Driver={{ODBC Driver 18 for SQL Server}};Server={LOCALDB};Database={DB};Trusted_Connection=yes;TrustServerCertificate=yes;APP=QA RCA holder;WSID=QA-HOLDER01", autocommit=False)
    holder.cursor().execute("UPDATE dbo.Orders SET Note = N'y' WHERE Id = 1;")   # transaction open, session goes to sleep
    sql("SET NOCOUNT ON; INSERT INTO rpt.TrafficLoginFailures (TargetId, BucketUtc, ClientAddr, LoginName, Reason, Source, Failures, FirstUtc, LastUtc) "
        f"SELECT {TID}, DATEADD(minute, -10, SYSUTCDATETIME()), N'10.250.9.9', v.n, N'Password did not match', N'qa', 40, DATEADD(minute, -12, SYSUTCDATETIME()), DATEADD(minute, -5, SYSUTCDATETIME()) "
        "FROM (VALUES (N'sa'), (N'admin'), (N'app'), (N'sql'), (N'root')) v(n);")
    started = time.time()

    qa.check(qa.login(), "sign in")

    # ---- trusted addresses: rules, audit, effect on findings
    st, j = api("POST", "/api/monitor/traffic/trusted", {"address": "0.0.0.0/0", "note": "QA everything"})
    qa.check(st == 400 and "switch the security checks off" in (j or {}).get("error", ""), "trusting every address is refused")
    st, j = api("POST", "/api/monitor/traffic/trusted", {"address": "8.0.0.0/8", "note": "QA provider"})
    qa.check(st == 400 and "public range" in (j or {}).get("error", ""), "a wide public range is refused")
    st, j = api("POST", "/api/monitor/traffic/trusted", {"address": "10.250.1.7", "note": ""})
    qa.check(st == 400, "a reason is required")

    st, rep = api("GET", "/api/monitor/traffic?range=24h&fresh=true")
    before = [t for t in rep["report"]["threats"] if t.get("addr") == "10.250.9.9"]
    qa.check(len(before) > 0, f"planted sign-in guessing from 10.250.9.9 is a finding ({len(before)})")

    st, j = api("POST", "/api/monitor/traffic/trusted", {"address": "10.250.9.9", "note": "QA vulnerability scanner of the security team"})
    qa.check(st == 200 and j.get("cidr") == "10.250.9.9/32", "an internal address can be trusted")
    st, rep = api("GET", "/api/monitor/traffic?range=24h")
    after = [t for t in rep["report"]["threats"] if t.get("addr") == "10.250.9.9"]
    qa.check(not after and rep["report"]["security"]["trusted"] >= 1, "its findings are gone at once and counted as trusted")
    aud = sql("SET NOCOUNT ON; SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action = N'TrafficAddressTrusted' AND Detail LIKE N'10.250.9.9/32%';")
    qa.check(aud.strip().splitlines()[-1].strip() != "0", "trusting is audited")

    # ---- the page: pain points card, no stacked search boxes
    qa.visit("/Monitor/Traffic", 4000)
    p.wait_for_selector("#trf-rca .card-header", timeout=30000)
    qa.check("Pain points" in p.inner_text("#trf-rca .card-header"), "Database traffic opens with the pain points card")
    qa.check("1 finding hidden" in p.inner_text("#trf-rca .card-header") or "findings hidden" in p.inner_text("#trf-rca .card-header"), "the card says findings are hidden by trust")
    for _ in range(3):
        p.click("#trf-refresh"); p.wait_for_timeout(2500)
    qa.check(p.locator("#trf-live-card .va-tfilter").count() == 0, "open connections table has only its own filter (no generic search box)")
    stacked = p.evaluate("() => [...document.querySelectorAll('main .va-tfilter')].filter(b => b.nextElementSibling && b.nextElementSibling.classList.contains('va-tfilter')).length")
    qa.check(stacked == 0, "no search box is stacked on another after refreshes")

    # ---- the held transaction becomes a pain point once the collector has seen it asleep for a minute
    found = None
    while time.time() - started < 200 and not found:
        st, j = api("GET", "/api/monitor/traffic/rca")
        found = next((x for x in (j or {}).get("items", []) if x["kind"] == "tran" and x["database"] == DB), None)
        if not found:
            p.wait_for_timeout(5000)
    qa.check(found is not None, "a session asleep with an open transaction is a pain point")
    if found:
        qa.check(found["host"] == "QA-HOLDER01" and found["program"] == "QA RCA holder", "it names the machine and program")
        qa.check("open_transaction_count > 0" in found["sql"], "it gives the read-only query to find the session")
        p.click("#trf-rca [data-rca-reload]"); p.wait_for_timeout(2500)
        item = p.locator(f'#trf-rca [data-rca="{found["id"]}"]')
        if item.count() == 0 and p.locator("#trf-rca [data-rca-all]").count():
            p.click("#trf-rca [data-rca-all]"); p.wait_for_timeout(300)
        qa.check(item.count() == 1, "the pain point is shown on the page")
        item.locator("[data-rca-open]").click(); p.wait_for_timeout(300)
        txt = item.inner_text()
        qa.check("Likely cause" in txt and "What to do" in txt and "open_transaction_count" in txt, "details show cause, steps and the query")
        item.locator("[data-rca-cpu]").click()
        p.wait_for_timeout(2500)
        qa.check(p.locator(".modal.show").count() == 1, "CPU & activity opens from the pain point")
        p.keyboard.press("Escape"); p.wait_for_timeout(600)

    # ---- trusted list in the dialog: shows the entry, removes it, audited
    p.click("#trf-rca [data-rca-trusted]"); p.wait_for_selector("#va-trust-dlg.show", timeout=5000); p.wait_for_timeout(800)
    qa.check("10.250.9.9/32" in p.inner_text("#va-trust-list"), "the trusted list shows the address and reason")
    p.fill("#va-trust-addr", "172.19.204.0/22"); p.fill("#va-trust-note", "QA web farm subnet"); p.click("#va-trust-save"); p.wait_for_timeout(1500)
    qa.check("172.19.204.0/22 is trusted" in p.inner_text("#va-trust-msg"), "an internal subnet can be trusted from the dialog")
    p.once("dialog", lambda d: d.accept())
    p.click('#va-trust-list [data-cidr="10.250.9.9/32"]'); p.wait_for_timeout(1500)
    qa.check("10.250.9.9/32" not in p.inner_text("#va-trust-list"), "removing an address takes it off the list")
    p.keyboard.press("Escape"); p.wait_for_timeout(500)
    st, rep = api("GET", "/api/monitor/traffic?range=24h")
    qa.check(any(t.get("addr") == "10.250.9.9" for t in rep["report"]["threats"]), "its findings come back after removal")
    aud = sql("SET NOCOUNT ON; SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action = N'TrafficAddressUntrusted';")
    qa.check(aud.strip().splitlines()[-1].strip() != "0", "removing is audited")

    # Trust button on the finding row opens the dialog with the address filled in
    p.wait_for_timeout(1000); p.click("#trf-refresh"); p.wait_for_timeout(3000)
    btn = p.locator('#trf-security [data-trust-addr="10.250.9.9"]')
    qa.check(btn.count() >= 1, "findings have a ✓ Trust button")
    if btn.count():
        btn.first.click(); p.wait_for_selector("#va-trust-dlg.show", timeout=5000)
        qa.check(p.input_value("#va-trust-addr") == "10.250.9.9", "Trust fills the address in")
        p.keyboard.press("Escape"); p.wait_for_timeout(500)

    # ---- Website traffic: the same card, scoped to webstore databases
    qa.visit("/Monitor/WebTraffic", 4000)
    p.wait_for_selector("#wt-rca .card-header", timeout=30000)
    qa.check("Pain points" in p.inner_text("#wt-rca .card-header"), "Website traffic opens with the pain points card")
    st, j = api("GET", "/api/monitor/traffic/rca?scope=webstores")
    qa.check(st == 200 and all(x["database"].lower().startswith("wbst_") for x in j["items"] if x["kind"] != "sec"), "website pain points cover webstore databases only")

    # ---- server page: Create index from Missing indexes
    qa.visit(f"/Monitor/Instance?id={TID}", 3000)
    if p.locator(f'#db-pick option[value="{DB}"]').count():
        p.select_option("#db-pick", DB); p.wait_for_timeout(1500)
    p.click('[data-group="Performance"]'); p.wait_for_timeout(800)
    p.click('[data-panel="missingIndexes"]'); p.wait_for_timeout(4000)
    cr = p.locator('tr', has_text='[Orders]').locator('[data-act="index_create"]')
    qa.check(cr.count() >= 1, "Missing indexes rows have a Create index button")
    if cr.count():
        cr.first.click(); p.wait_for_timeout(2500)
        form = p.inner_text("#am-body") if p.locator("#am-body").count() else ""
        qa.check(p.locator(".modal.show").count() == 1, "Create index opens the action dialog")
        vals = p.evaluate("() => [...document.querySelectorAll('#am-form input, #am-form select')].map(e => e.value)")
        qa.check("Orders" in vals and any("CustomerCode" in v for v in vals) and DB in vals, "database, table and key columns are filled in" + ("" if "Orders" in vals else " " + json.dumps(vals)))
        p.keyboard.press("Escape"); p.wait_for_timeout(500)

    # Switching panels redraws the table each time: one search box at most, never a stack of them.
    for key in ["topWaits", "missingIndexes", "topQueries", "missingIndexes"]:
        if p.locator(f'[data-panel="{key}"]').count():
            p.click(f'[data-panel="{key}"]'); p.wait_for_timeout(2500)
    n = p.locator("main .va-tfilter").count()
    qa.check(n <= 1, f"one table search box after switching panels ({n})")

    errs = qa.take_errors()
    qa.check(not errs, "no browser errors" + ("" if not errs else ": " + "; ".join(errs[:3])))
except Exception:
    qa.check(False, "unexpected error: " + traceback.format_exc().splitlines()[-1])
    traceback.print_exc()
finally:
    cleanup()
    qa.finish()
