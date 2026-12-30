"""Security investigation QA: plants a ransom-style table, a backdoor-looking procedure and an injection-shaped statement in the application database,
runs the one-click investigation through the real page, and checks the report finds them, explains them and downloads. Removes everything it planted."""
import re, os, atexit, time
from qa_common import *

TABLE = "QA_README_DECRYPT_tmp"; PROC = "qa_evil_proc"; SEARCH = "qa_search_proc"; FORM = "QA_FormInput"
def cleanup():
    try: sql(f"IF OBJECT_ID('dbo.{PROC}') IS NOT NULL DROP PROCEDURE dbo.{PROC}; IF OBJECT_ID('dbo.{TABLE}') IS NOT NULL DROP TABLE dbo.{TABLE}; IF OBJECT_ID('dbo.{SEARCH}') IS NOT NULL DROP PROCEDURE dbo.{SEARCH}; IF OBJECT_ID('dbo.{FORM}') IS NOT NULL DROP TABLE dbo.{FORM};")
    except Exception as e: print("cleanup problem:", e)
cleanup(); atexit.register(cleanup)

q = Qa("investigate"); p = q.page
q.check(q.login(), "admin can sign in")
call = lambda path, body: p.evaluate("([u,b]) => fetch(u,{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify(b)}).then(async r=>({status:r.status,json:await r.json().catch(()=>null)}))", [path, body])

# plant: nothing here runs the dangerous text, it only sits in a procedure body
sql(f"CREATE TABLE dbo.{TABLE} (id int, note nvarchar(50));")
sql(f"CREATE PROCEDURE dbo.{PROC} AS BEGIN SELECT 1 AS x; /* EXEC master..xp_cmdshell 'whoami'; WAITFOR DELAY '0:0:5' */ END")
# an injection entry point (text parameter glued into dynamic SQL) and attack text a form stored; nothing here runs them
sql(f"CREATE PROCEDURE dbo.{SEARCH} @term nvarchar(100) AS BEGIN DECLARE @s nvarchar(max) = N'SELECT name FROM sys.objects WHERE name = ''' + @term + N''''; EXEC (@s); END")
sql(f"CREATE TABLE dbo.{FORM} (id int, comment nvarchar(400)); INSERT dbo.{FORM} VALUES (1, N'nice shop'), (2, N'x'' OR 1=1--'), (3, N'<script>alert(1)</script>');")
p.evaluate("fetch('/api/monitor/console',{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify({targetId:0,sql:\"SELECT TOP (1) name FROM sys.objects WHERE name = 'zz' OR '1'='1'\",allowChanges:false})})")
time.sleep(1.5)

# the tab on the Change & delete audit page
q.visit("/Monitor/Changes", 1800)
q.check(p.locator("#tab-sec-btn").count() == 1 and "Security investigation" in p.inner_text("#tab-sec-btn"), "the Change & delete audit page has a Security investigation tab")
q.check("Data changes" in p.inner_text("#tab-data-btn") and p.locator("#a-run").count() == 1, "the existing data-change audit is still there")
p.click("#tab-sec-btn"); p.wait_for_selector("#iv-run", state="visible"); [p.wait_for_timeout(250) for _ in range(120) if not (p.input_value("#iv-db") and p.input_value("#iv-from"))]
p.select_option("#iv-target", "0"); p.wait_for_timeout(2500)
p.click("[data-iv-range='1']"); p.fill("#iv-kw", "qa_evil_proc, 203.0.113.99"); p.uncheck("#iv-data")
if p.is_checked("#iv-mailme"): p.uncheck("#iv-mailme")   # e-mail = background run; this check reads the report on the page
q.check(p.locator("#iv-deep").is_checked(), "the deep scan of table data is on by default")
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
ep = p.locator(".iv-finding", has_text="injection entry points").first
q.check(ep.count() == 1 and SEARCH in ep.text_content() and "@term" in ep.text_content(), "the procedure that glues @term into dynamic SQL is named as an injection entry point")
dt = p.locator(".iv-finding", has_text="Attack text stored in table data").first
q.check(dt.count() == 1 and FORM in dt.text_content() and "x' OR 1=1" not in dt.text_content() and "alert(1)" not in dt.text_content() and "nice shop" not in dt.text_content(), "the table holding attack text is found, with counts and never the values")
q.check(all(any(t.startswith(x) for t in titles) for x in ("Dangerous permissions", "Errors an injection attempt", "Last statement sent by each connected session")),
        "the permissions, injection-error and session-statement checks are in the report")
first_titles = sorted(titles)
# every injection is an incident: where it starts, where it comes from, who sent it, what it reached, and a report for the team
q.check(p.locator(".iv-hits .iv-sev").count() > 0 and not any(t.strip().isdigit() for t in p.locator(".iv-hits .iv-sev").all_inner_texts()), "rule badges show severity names, not numbers")
reg = p.locator("h5.iv-h", has_text="SQL injection incidents")
q.check(reg.count() == 1, "the report starts with a register of SQL injection incidents")
inc = st.locator("details.iv-det-inc").first
q.check(inc.count() == 1 and re.match(r"^SQLI-[0-9A-F]{8}", inc.get_attribute("id")[4:] or ""), "the injection statement opens as an incident with a stable id")
if inc.get_attribute("open") is None: inc.locator("summary").first.click()
p.wait_for_timeout(300)
q.check(inc.locator(".iv-split mark.iv-pay").count() == 1 and "OR" in inc.locator(".iv-split mark.iv-pay").inner_text(), "the incident shows where the injection starts, the injected text marked: " + inc.locator(".iv-split mark.iv-pay").inner_text()[:40])
body = inc.inner_text()
q.check(all(k in body for k in ("Where it comes from", "Who sent it", "How it ran", "Data at risk", "What to do")), "the incident says where it comes from, who sent it, how it ran, the data at risk and what to do")
q.check("Ad hoc SQL" in body or "stored procedure" in body or "prepared" in body, "the origin is named (ad hoc client SQL, prepared or a procedure)")
p.context.grant_permissions(["clipboard-read", "clipboard-write"])
inc.locator("[data-iv-copy]").first.click(); p.wait_for_timeout(300)
clip = p.evaluate("navigator.clipboard.readText()")
q.check(clip.startswith("SECURITY INCIDENT SQLI-") and "WHERE IT COMES FROM" in clip and "ACTIONS" in clip, "Copy report puts a ready-to-send incident report on the clipboard")
with p.expect_download(timeout=15000) as d3: inc.locator("[data-iv-txt]").first.click()
q.check(d3.value.suggested_filename.startswith("SQLI-") and d3.value.suggested_filename.endswith(".txt"), "one incident downloads as a text file")
with p.expect_download(timeout=15000) as d4: p.click("#iv-inc-csv")
icsv = open(d4.value.path(), encoding="utf-8-sig").read()
q.check(icsv.startswith('"Incident","Severity"') and "SQLI-" in icsv, "all incidents download as CSV")
p.screenshot(path=os.path.join(os.environ.get("QA_SHOTS", "."), "qa-investigate-incident.png"), full_page=False) if inc.scroll_into_view_if_needed() is None else None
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

# the bug the user reported: running it again must still show the injection (it used to vanish on a re-run)
p.click("#iv-run"); p.wait_for_selector(".iv-verdict", timeout=240000); p.wait_for_timeout(500)
st2 = p.locator(".iv-finding", has_text="look like SQL injection").first
q.check("always-true condition" in st2.text_content(), "running the investigation again still reports the injection statement")
q.check("sent by VishAi itself skipped" in st2.text_content() and "PWDCOMPARE" not in st2.text_content(), "the second run leaves out the first run's own catalog queries")
q.check(sorted(p.locator(".iv-finding summary b").all_inner_texts()) == first_titles, "the second run has the same findings as the first")
p.uncheck("#iv-deep"); p.click("#iv-run"); p.wait_for_selector(".iv-verdict", timeout=240000)
q.check(p.locator(".iv-finding", has_text="Attack text stored in table data").count() == 0, "with the deep scan off no table data is read")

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
