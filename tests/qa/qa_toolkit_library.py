"""Query Toolkit library QA: the imported Znode tabs, renaming tabs, adding entries, importing a spreadsheet with a password in it, and the safety of imported scripts."""
import os, re, tempfile
from qa_common import *

q = Qa("toolkit-library"); p = q.page
q.check(q.login(), "admin can sign in")
call = lambda method, path, body=None: p.evaluate("([m,u,b]) => fetch('/api/toolkit'+u,{method:m,credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:b?JSON.stringify(b):undefined}).then(async r=>({status:r.status,json:await r.json().catch(()=>null)}))", [method, path, body])

def cleanup():
    for t in call("GET", "/tabs")["json"]:
        if t["name"].startswith("QA "): call("DELETE", f"/tabs/{t['id']}")
cleanup()

tabs = call("GET", "/tabs")["json"]; names = [t["name"] for t in tabs]
q.check(tabs[0]["kind"] == "library", "the built-in library is the first tab")
q.check("Znode scripts" in names and "DBA scripts" in names, "the imported spreadsheet created the Znode scripts and DBA scripts tabs: " + ", ".join(names))
q.check(sum(1 for t in tabs if t["count"] > 0) >= 8, "every tab has entries")
items = call("GET", "/queries")["json"]
q.check(not [i for i in items if i.get("custom") and ((i["sql"] or "") + (i["description"] or "")).count("Test@123") + ((i["sql"] or "")).count("qwPlmZx8Kt") > 0], "no password from the spreadsheet is in the library")
q.check(any(i["custom"] and i["changes"] for i in items) and all(not i["changes"] for i in items if not i["custom"]), "scripts that change data are marked, the built-in ones are read-only")

q.visit("/Tools/Toolkit", 2200)
nav = p.inner_text("#tk-tabs")
q.check("Query library" in nav and "Znode scripts" in nav and "Server vault" in nav and "Query window" in nav, "the tab strip shows the library, the Znode tabs, the vault and the query window")
p.click("#tk-tabs [data-libtab]:has-text('Znode scripts')"); p.wait_for_timeout(500)
q.check(p.inner_text("#tk-lib-title") == "Znode scripts" and p.locator("#tk-lib-list .card").count() >= 30, f"the Znode scripts tab lists {p.locator('#tk-lib-list .card').count()} entries")
q.check(p.locator("#tk-lib-list .badge:has-text('changes data')").count() >= 3, "data-changing scripts carry a warning badge")
q.check(p.locator("#tk-lib-list a[target=_blank][rel*=noopener]").count() >= 1, "link entries open in a new tab with noopener")
p.fill("#tk-lib-filter", "order"); p.wait_for_timeout(300)
q.check(0 < p.locator("#tk-lib-list .card").count() < 30, "the search box filters this tab")
p.fill("#tk-lib-filter", "")

# a script that changes data can never run without the gates
chg = p.locator("#tk-lib-list .card", has=p.locator(".badge:has-text('changes data')")).first
title = chg.locator("b").first.inner_text()
chg.locator("[data-use]").click(); p.wait_for_selector("#tk-win.active", timeout=4000); p.wait_for_timeout(400)
q.check(len(p.input_value("#tk-sql")) > 20, f"'Use in query window' loads '{title[:40]}' into the editor")
p.locator("#tk-srv-list input[data-ref='m:0']").check(); p.click("#tk-run"); p.wait_for_selector("#tk-out .card-header", timeout=60000); p.wait_for_timeout(400)
out = p.inner_text("#tk-out")
q.check("Refused" in out or "read-only" in out.lower() or "switched off" in out.lower() or "never allowed" in out.lower(), "running it without Allow changes is refused by the console guard")
p.locator("#tk-srv-list input[data-ref='m:0']").uncheck()

# tabs: add, rename, remove (dialogs answered by the test)
dialogs = []
def answer(text):
    def h(d): dialogs.append(d.message); d.accept(text)
    p.once("dialog", h)
p.click("#tk-tabs [data-libtab]:has-text('Query library')"); p.wait_for_timeout(300)
answer("QA tab"); p.click("#tk-tab-new"); p.wait_for_selector("#tk-tabs :text('QA tab')", timeout=6000)
q.check("QA tab" in p.inner_text("#tk-tabs"), "a new tab is added")
q.check(p.inner_text("#tk-lib-title") == "QA tab" and "empty" in p.inner_text("#tk-lib-list").lower(), "...and opens empty")
answer("QA renamed"); p.click("#tk-tab-rename"); p.wait_for_selector("#tk-tabs :text('QA renamed')", timeout=6000)
q.check("QA renamed" in p.inner_text("#tk-tabs") and "QA tab" not in p.inner_text("#tk-tabs"), "the tab is renamed")
answer("Core queries"); p.click("#tk-tabs [data-libtab]:has-text('Query library')"); p.click("#tk-tab-rename"); p.wait_for_selector("#tk-tabs :text('Core queries')", timeout=6000)
q.check(call("GET", "/tabs")["json"][0]["name"] == "Core queries", "the built-in library tab can be renamed too")
answer("Query library"); p.click("#tk-tab-rename"); p.wait_for_selector("#tk-tabs :text('Query library')", timeout=6000)
q.check(p.locator("#tk-tab-del").is_hidden(), "the built-in library tab has no Remove button")
dup = call("POST", "/tabs", {"name": "znode SCRIPTS"}); q.check(dup["status"] == 400, "a tab name that exists (any letter case) is refused")
bad = call("POST", "/tabs", {"name": "<img src=x>"}); q.check(bad["status"] == 400, "a tab name with markup is refused")

# add, edit and delete an entry
p.click("#tk-tabs [data-libtab]:has-text('QA renamed')"); p.click("#tk-add-entry"); p.wait_for_selector("#e-save", state="visible"); p.wait_for_timeout(400)
p.fill("#e-title", "QA row counts"); p.fill("#e-cat", "QA"); p.fill("#e-desc", "made by the QA test"); p.fill("#e-sql", "SELECT COUNT(*) AS n FROM sys.objects"); p.click("#e-save"); p.wait_for_timeout(1000)
q.check("QA row counts" in p.inner_text("#tk-lib-list"), "an entry added by hand shows in its tab")
bad = call("POST", "/queries", {"tabId": call("GET", "/tabs")["json"][-1]["id"], "title": "x", "url": "javascript:alert(1)"}); q.check(bad["status"] == 400, "a javascript: link is refused")
p.locator("#tk-lib-list [data-edit]").first.click(); p.wait_for_selector("#e-save", state="visible"); p.wait_for_timeout(300)
p.fill("#e-title", "QA row counts v2"); p.click("#e-save"); p.wait_for_timeout(900)
q.check("QA row counts v2" in p.inner_text("#tk-lib-list"), "an entry can be edited")
p.once("dialog", lambda d: d.accept()); p.locator("#tk-lib-list [data-del]").first.click(); p.wait_for_timeout(900)
q.check("QA row counts" not in p.inner_text("#tk-lib-list"), "an entry can be deleted")

# import a CSV that has a password in it
csv = os.path.join(tempfile.mkdtemp(), "QA import.csv")
open(csv, "w", encoding="utf-8").write('Script,Query,Remark\n'
    'QA readonly user,"CREATE LOGIN qa_reader WITH PASSWORD = N\'Qa-Secret-9\'; GO CREATE USER qa_reader FOR LOGIN qa_reader;",makes a read-only user\n'
    'QA good query,SELECT TOP (5) name FROM sys.objects,lists objects\n'
    'QA a link,https://learn.microsoft.com/sql,docs\n'
    'QA login only,someone@corp.test :: Hunter2-Hunter2,\n')
p.click("#tk-import"); p.wait_for_selector("#i-file", state="visible"); p.wait_for_timeout(400)
p.set_input_files("#i-file", csv); p.wait_for_selector("#i-preview table", timeout=15000)
pv = p.inner_text("#i-preview")
q.check("3 entries" in pv and "secret value" in pv and "skipped" in pv, "the preview says what will be imported: " + re.sub(r"\s+", " ", pv)[:130])
q.check("Qa-Secret-9" not in pv and "Hunter2" not in pv, "the preview never shows the secrets")
p.fill(".i-tab", "QA imported"); p.click("#i-go"); p.wait_for_selector("#tk-tabs :text('QA imported')", timeout=15000); p.wait_for_timeout(500)
p.click("#tk-tabs [data-libtab]:has-text('QA imported')"); p.wait_for_timeout(400)
body = p.inner_text("#tk-lib-list")
q.check("QA readonly user" in body and "QA good query" in body and "QA a link" in body and "QA login only" not in body, "the file's tab has the script, the query and the link, and not the login-only row")
items = call("GET", "/queries")["json"]; ru = [i for i in items if i["title"] == "QA readonly user"][0]
q.check("Qa-Secret-9" not in ru["sql"] and "<<password>>" in ru["sql"] and ru["sql"].startswith("-- NOTE"), "the password in the file was replaced by a marker before it was stored")
q.check(ru["changes"] is True and [i for i in items if i["title"] == "QA good query"][0]["changes"] is False, "the imported scripts are classified as changing data or read-only")
# importing the same file again updates instead of duplicating
pre = len([i for i in call("GET", "/queries")["json"] if i["custom"]])
p.click("#tk-import"); p.wait_for_selector("#i-file", state="visible"); p.set_input_files("#i-file", csv); p.wait_for_selector("#i-preview table", timeout=15000); p.fill(".i-tab", "QA imported"); p.click("#i-go"); p.wait_for_timeout(1500)
q.check(len([i for i in call("GET", "/queries")["json"] if i["custom"]]) == pre, "importing the same file twice does not duplicate entries")
bigfile = call("POST", "/import/rows", {"rows": []}); q.check(bigfile["status"] == 400, "an empty import is refused")


# a real .xlsx workbook with two sheets, a secret and a formula
import openpyxl
wb = openpyxl.Workbook(); a = wb.active; a.title = "QA sheet one"
a.append(["Script", "Link", "Remark"]); a.append(["QA xlsx select", "SELECT TOP (3) name, type_desc FROM sys.objects ORDER BY name", "from the workbook"]); a.append(["QA xlsx admin", "CREATE LOGIN qa_x WITH PASSWORD = 'Xlsx-Secret-77'; ALTER SERVER ROLE sysadmin ADD MEMBER qa_x;", ""])
b = wb.create_sheet("QA sheet two"); b.append(["QA xlsx doc", "https://example.test/runbook", "a document"]); b.append(["QA formula", "=1+1"])
xl = os.path.join(tempfile.mkdtemp(), "QA workbook.xlsx"); wb.save(xl)
p.click("#tk-tabs [data-libtab]:has-text('Query library')"); p.click("#tk-import"); p.wait_for_selector("#i-file", state="visible"); p.wait_for_timeout(300)
p.set_input_files("#i-file", xl); p.wait_for_selector("#i-preview table", timeout=15000)
rows = p.locator("#i-preview tbody tr"); q.check(rows.count() == 2, "an .xlsx workbook shows one row per sheet in the preview")
inputs = p.locator(".i-tab"); inputs.nth(0).fill("QA xlsx one"); inputs.nth(1).fill("QA xlsx two"); p.click("#i-go"); p.wait_for_selector("#tk-tabs :text('QA xlsx two')", timeout=15000)
items = call("GET", "/queries")["json"]
x1 = [i for i in items if i["title"] == "QA xlsx admin"][0]
q.check("Xlsx-Secret-77" not in x1["sql"] and x1["changes"], "a secret inside the workbook is removed too")
q.check(any(i["title"] == "QA xlsx doc" and i["url"] == "https://example.test/runbook" for i in items), "a link row from the second sheet becomes a link entry")
q.check(not any(i["title"] == "QA formula" for i in items), "a formula cell is not turned into a script")

# the quick panel on another page shows the new scripts and link entries
q.visit("/Monitor", 2500); p.click(".tkf-fab"); p.wait_for_selector(".tkf-tabs", timeout=8000); p.click(".tkf-tabs [data-tab=queries]"); p.wait_for_selector(".tkf-item", timeout=8000); p.fill(".tkf-search", "QA a link"); p.wait_for_timeout(400)
q.check("Open link" in p.inner_text(".tkf-body"), "the quick panel lists imported entries too (link entries open, not copy)")

cleanup()
q.check(not [t for t in call("GET", "/tabs")["json"] if t["name"].startswith("QA ")], "scratch tabs removed")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
