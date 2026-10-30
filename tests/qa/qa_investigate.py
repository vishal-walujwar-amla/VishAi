"""Security investigation QA: plants a ransom-style table, a backdoor-looking procedure and an injection-shaped statement in the application database,
runs the one-click investigation through the real page, and checks the report finds them, explains them and downloads. Removes everything it planted."""
import re, atexit, time
from qa_common import *

TABLE = "QA_README_DECRYPT_tmp"; PROC = "qa_evil_proc"
def cleanup():
    try: sql(f"IF OBJECT_ID('dbo.{PROC}') IS NOT NULL DROP PROCEDURE dbo.{PROC}; IF OBJECT_ID('dbo.{TABLE}') IS NOT NULL DROP TABLE dbo.{TABLE};")
    except Exception as e: print("cleanup problem:", e)
cleanup(); atexit.register(cleanup)

q = Qa("investigate"); p = q.page
q.check(q.login(), "admin can sign in")
call = lambda path, body: p.evaluate("([u,b]) => fetch(u,{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify(b)}).then(async r=>({status:r.status,json:await r.json().catch(()=>null)}))", [path, body])

# plant: nothing here runs the dangerous text, it only sits in a procedure body
sql(f"CREATE TABLE dbo.{TABLE} (id int, note nvarchar(50));")
sql(f"CREATE PROCEDURE dbo.{PROC} AS BEGIN SELECT 1 AS x; /* EXEC master..xp_cmdshell 'whoami'; WAITFOR DELAY '0:0:5' */ END")
p.evaluate("fetch('/api/monitor/console',{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify({targetId:0,sql:\"SELECT TOP (1) name FROM sys.objects WHERE name = 'zz' OR '1'='1'\",allowChanges:false})})")
time.sleep(1.5)

# the tab on the Change & delete audit page
q.visit("/Monitor/Changes", 1800)
q.check(p.locator("#tab-sec-btn").count() == 1 and "Security investigation" in p.inner_text("#tab-sec-btn"), "the Change & delete audit page has a Security investigation tab")
q.check("Data changes" in p.inner_text("#tab-data-btn") and p.locator("#a-run").count() == 1, "the existing data-change audit is still there")
p.click("#tab-sec-btn"); p.wait_for_selector("#iv-run", state="visible"); p.wait_for_function("document.querySelector('#iv-db') && document.querySelector('#iv-db').value && document.querySelector('#iv-from').value", timeout=30000)
p.select_option("#iv-target", "0"); p.wait_for_timeout(2500)
p.click("[data-iv-range='1']"); p.fill("#iv-kw", "qa_evil_proc, 203.0.113.99"); p.uncheck("#iv-data")
p.click("#iv-run"); p.wait_for_selector(".iv-verdict", timeout=240000); p.wait_for_timeout(500)
out = p.inner_text("#iv-out")
q.check("Critical" in p.inner_text(".iv-verdict") or "High" in p.inner_text(".iv-verdict"), "the verdict reflects the planted problems: " + p.inner_text(".iv-verdict .iv-sev") + " · " + p.inner_text(".iv-verdict b")[:70])
titles = p.locator(".iv-finding summary b").all_inner_texts()
q.check(len(titles) >= 12, f"the report has {len(titles)} findings (objects, code, statements, accounts, config, jobs, sign-ins, events, connections)")
q.check(any("Tables created" in t for t in titles) and any("Risky code" in t for t in titles) and any("injection" in t.lower() for t in titles), "tables, code and statement findings are all present")
tbl = p.locator(".iv-finding", has_text="Tables created or changed").first
q.check(TABLE.lower() in tbl.text_content().lower() and "ransom-style" in tbl.text_content().lower(), "the ransom-style table is found and named as such")
code = p.locator(".iv-finding", has_text="Risky code in procedures").first
q.check(PROC in code.inner_text() and "xp_cmdshell" in code.inner_text(), "the backdoor-looking procedure is flagged for xp_cmdshell")
code.locator("summary").first.click() if code.get_attribute("open") is None else None
det = code.locator("details.iv-det summary", has_text="Read the script").first; det.click(); p.wait_for_timeout(300)
q.check("whoami" in code.locator("pre.iv-pre").first.inner_text() and code.locator("pre.iv-pre mark").count() >= 1, "clicking 'Read the script' shows the whole script with the flagged words highlighted")
q.check("search term" in code.inner_text().lower() or "your search term" in out.lower(), "the typed search term also matched the procedure")
st = p.locator(".iv-finding", has_text="look like SQL injection").first
q.check("always-true condition" in st.text_content() and "1" in st.text_content(), "the injection-shaped statement that ran is caught in the statement history")
q.check(p.locator(".iv-finding", has_text="Who is connected right now").count() == 1 and p.locator("#iv-tl-sev").count() == 1, "connections and the timeline filter are present")
q.check("Coverage and limits" in out and "default trace" in out.lower(), "coverage and limits say what could not be checked")
nc = p.locator(".iv-finding", has_text="Not checked").count()
si = p.locator(".iv-finding", has_text="Failed sign-ins, grouped").first
q.check("Not checked" not in si.inner_text(), "the sign-in check reads the error log on this server" + ("" if "Not checked" not in si.inner_text() else ": " + si.text_content()[:160]))
print(f"  (info: {nc} check(s) could not run on this login/server)")
# the timeline records who and from where for the created objects
p.select_option("#iv-tl-sev", "Info"); p.wait_for_timeout(300)
tl = p.inner_text("#iv-tl"); q.check(TABLE in tl or PROC in tl, "the timeline lists the planted objects with who / from where columns")
# downloads
with p.expect_download(timeout=15000) as d: p.click("#iv-dl")
html = open(d.value.path(), encoding="utf-8").read()
q.check(d.value.suggested_filename.endswith(".html") and "Security investigation" in html and TABLE.lower() in html.lower() and "<script" not in html.lower(), "the HTML report downloads as one standalone file without scripts")
with p.expect_download(timeout=15000) as d2: p.click("#iv-csv")
csv = open(d2.value.path(), encoding="utf-8-sig").read()
q.check(csv.startswith('"Time"') and TABLE in csv, "the timeline downloads as CSV")

# the standalone page and access
q.visit("/Monitor/Investigate", 1500); q.check("Security investigation" in p.inner_text("main") and p.locator("#iv-run").count() == 1, "the standalone Security investigation page opens")
bad = call("/api/monitor/changes/investigate", {"targetId": 0, "database": "x", "from": "2026-01-01T00:00", "to": "2026-01-01T00:00", "keywords": []})
q.check(bad["status"] == 400, "an empty time range is refused")
bad = call("/api/monitor/changes/investigate", {"targetId": 0, "from": "2026-01-01T00:00", "to": "2026-10-01T00:00", "keywords": []})
q.check(bad["status"] == 400, "a range over 92 days is refused")
aud = p.evaluate("fetch('/api/monitor/audit?take=60',{credentials:'same-origin'}).then(r=>r.json())")
q.check(any(a["action"] == "SecurityScan" for a in aud), "every investigation is written to the audit log")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
cleanup()
q.finish()
