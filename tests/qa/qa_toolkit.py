"""Query Toolkit QA: library, Server vault (9x / 10x sheets), query window on one and on many servers, and who may use it.
Makes its own scratch vault rows and one scratch Viewer account and removes them again."""
import re, time
from qa_common import *

q = Qa("toolkit"); p = q.page
q.check(q.login(), "admin can sign in")
H = "{'X-VishAi-Request':'1','Content-Type':'application/json'}"
call = lambda page, method, path, body=None: page.evaluate(
    "([m,u,b]) => fetch('/api/toolkit'+u,{method:m,credentials:'same-origin',headers:" + H + ",body:b?JSON.stringify(b):undefined}).then(async r => ({status:r.status, json: await r.json().catch(()=>null)}))", [method, path, body])
stamp = str(int(time.time()))[-6:]
PW = "Qa-Vault-Pw!" + stamp
VIEWER = "qa.user" + stamp + "tk"; VPW = "Start-pass-1234"

def clean_users():
    for _ in range(10):
        q.visit("/Admin/Users", 700)
        rows = p.locator("tr", has=p.locator("td.fw-semibold", has_text=re.compile(r"^qa\.user\d+tk")))
        if rows.count() == 0: return True
        rows.first.locator("button:has-text('Manage')").click(); p.wait_for_timeout(400)
        p.once("dialog", lambda d: d.accept()); p.locator("form[action*='Delete']:visible").first.locator("button").click(); p.wait_for_load_state("networkidle")
    return False
def clean_vault():
    for x in call(p, "GET", "/vault")["json"]:
        if x["name"].startswith("QA Znode"): call(p, "DELETE", f"/vault/{x['id']}")
clean_vault(); clean_users()      # leftovers of an interrupted run

# ---- access and library
a = call(p, "GET", "/access")["json"]; q.check(a["allowed"] and a["admin"] and a["canRun"] and a["canReveal"], "administrators have full toolkit access")
q.check("9x" in a["defaultSheets"] and "10x" in a["defaultSheets"], "9x and 10x are the default credential sheets")
lib = [i for i in call(p, "GET", "/queries")["json"] if not i.get("custom")]; q.check(len(lib) >= 25, f"the library offers {len(lib)} ready-made queries")

q.visit("/Tools/Toolkit", 1800)
q.check(p.locator("#tk-main").is_visible() and "Query Toolkit" in p.inner_text("#tk-root"), "the Toolkit page opens")
q.check(p.locator(".tkf-fab").count() == 0, "the quick button is not repeated on the Toolkit page itself")
p.click("#tk-tab-lib"); p.wait_for_timeout(300)
q.check(p.locator("#tk-lib-list .card").count() >= 25, "library tab lists the queries as cards")
p.fill("#tk-lib-filter", "blocking"); p.wait_for_timeout(300)
q.check(p.locator("#tk-lib-list .card").count() >= 1 and "Blocking" in p.inner_text("#tk-lib-list"), "library search finds 'blocking'")
p.fill("#tk-lib-filter", ""); p.locator("#tk-lib-list [data-use='top-cpu-queries']").click(); p.wait_for_timeout(400)
q.check("dm_exec_query_stats" in p.input_value("#tk-sql") and p.locator("#tk-win.active").count() == 1, "'Use in query window' loads the SQL and switches tab")

# ---- vault: add on both sheets through the UI
p.click("#tk-tab-vault"); p.wait_for_timeout(300)
def add(sheet, name, host, user="qa_reader", pw=PW):
    p.click("#tk-v-add"); p.wait_for_selector("#m-save", state="visible"); p.wait_for_timeout(400)
    p.fill("#m-sheet", sheet); p.fill("#m-name", name); p.fill("#m-host", host); p.fill("#m-db", "Znode"); p.fill("#m-user", user); p.fill("#m-pass", pw); p.fill("#m-env", "QA"); p.fill("#m-notes", "qa note")
    p.click("#m-save"); p.wait_for_timeout(1200)
add("9x", "QA Znode 9x", "qa-nohost-9x.invalid,1433")
q.check("QA Znode 9x" in p.inner_text("#tk-v-table"), "a server added on sheet 9x is listed")
add("10x", "QA Znode 10x", "qa-nohost-10x.invalid")
q.check("QA Znode 10x" in p.inner_text("#tk-v-table") and "QA Znode 9x" not in p.inner_text("#tk-v-table"), "10x has its own tab and does not show the 9x server")
p.click("#tk-sheets [data-sheet='9x']"); p.wait_for_timeout(300)
q.check("QA Znode 9x" in p.inner_text("#tk-v-table") and "QA Znode 10x" not in p.inner_text("#tk-v-table"), "switching back to the 9x tab shows only 9x")
vault = call(p, "GET", "/vault")["json"]
q.check(PW not in str(vault) and all(v["hasPassword"] for v in vault if v["name"].startswith("QA Znode")), "the vault list never contains the password")
# password only on demand, and hides again
row = p.locator("#tk-v-table tr", has_text="QA Znode 9x")
row.locator("[data-act=reveal]").click(); p.wait_for_timeout(700)
q.check(PW in row.inner_text(), "pressing 👁 shows the saved password")
row.locator("[data-act=test]").click(); p.wait_for_timeout(5000)
# bad host is refused (connection-string smuggling)
bad = call(p, "POST", "/vault", {"sheet": "9x", "name": "evil", "host": "x;Password=1", "userName": "u", "database": "d", "allowChanges": False, "trustCert": True})
q.check(bad["status"] == 400, "a host that tries to add connection-string options is refused")
noLogin = call(p, "POST", "/vault", {"sheet": "9x", "name": "nologin", "host": "h", "userName": "", "allowChanges": False, "trustCert": True})
q.check(noLogin["status"] == 400, "a server without a SQL login is refused")
nocsrf = p.evaluate("fetch('/api/toolkit/vault',{method:'POST',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:'{}'}).then(r=>r.status)")
q.check(nocsrf == 400, "a write without the request header is refused")
# edit keeps password
row.locator("[data-act=edit]").click(); p.wait_for_selector("#m-save", state="visible"); p.wait_for_timeout(400)
p.fill("#m-env", "QA edited"); p.click("#m-save"); p.wait_for_timeout(1000)
sid = [v["id"] for v in call(p, "GET", "/vault")["json"] if v["name"] == "QA Znode 9x"][0]
rv = call(p, "POST", f"/vault/{sid}/reveal")["json"]
q.check(rv["password"] == PW and rv["userName"] == "qa_reader", "editing with a blank password keeps the saved password")
aud = p.evaluate("fetch('/api/monitor/audit?take=100',{credentials:'same-origin'}).then(r=>r.json())")
q.check(any(x["action"] == "VaultReveal" and "QA Znode 9x" in (x["detail"] or "") for x in aud) and PW not in str(aud), "every reveal is in the audit log, without the password")
q.check(any(x["action"] == "VaultSave" for x in aud), "adding servers is audited")

# ---- the query window
srv = call(p, "GET", "/servers")["json"]
q.check(any(s["ref"] == "m:0" for s in srv) and any(s["ref"] == f"v:{sid}" for s in srv), "the query window lists registered servers and the vault servers")
r = call(p, "POST", "/run", {"ref": "m:0", "sql": "SELECT @@SERVERNAME AS s, DB_NAME() AS d", "allowChanges": False})["json"]
q.check(not r.get("error") and r["sets"] and r["sets"][0]["rows"], "one statement runs on one server")
w = call(p, "POST", "/run", {"ref": "m:0", "sql": "UPDATE rpt.UserPreferences SET Json = Json", "allowChanges": False})["json"]
q.check(w.get("blocked"), "a write is refused while Allow changes is off")
w2 = call(p, "POST", "/run", {"ref": "m:0", "sql": "UPDATE rpt.UserPreferences SET Json = Json", "allowChanges": True})["json"]
q.check(w2.get("blocked") and "switched off" in w2["blocked"], "even with the tick, a server that does not allow changes refuses")
f = call(p, "POST", "/run", {"ref": "m:0", "sql": "SHUTDOWN", "allowChanges": True})["json"]; q.check(f.get("blocked"), "SHUTDOWN is always refused")
# every library query must at least compile and run read-only on a real server
broken = []
for item in lib:
    out = call(p, "POST", "/run", {"ref": "m:0", "database": None, "sql": item["sql"], "allowChanges": False})["json"]
    err = (out.get("error") or "") + (out.get("blocked") or "")
    if re.search(r"Incorrect syntax|Invalid column|Invalid object|Ambiguous|Must declare|not a valid|Blocked|contains", err, re.I): broken.append(item["id"] + ": " + err[:120])
q.check(not broken, "all %d library queries compile and run read-only on this server%s" % (len(lib), "" if not broken else " (" + "; ".join(broken) + ")"))

# many servers at once
refs = [s["ref"] for s in srv if s["ref"].startswith("m:")][:3] + [f"v:{sid}", "v:99999"]
many = call(p, "POST", "/run-many", {"refs": refs, "sql": "SELECT @@SERVERNAME AS server_name, GETDATE() AS at"})
q.check(many["status"] == 200 and len(many["json"]) == len(refs), f"one statement ran across {len(refs)} servers and came back per server")
good = [x for x in many["json"] if x["ok"]]; failed = [x for x in many["json"] if not x["ok"]]
q.check(len(good) >= 1 and len(failed) >= 2, "reachable servers return rows, the unreachable vault entry and the unknown one fail without stopping the others")
ro = call(p, "POST", "/run-many", {"refs": refs[:1], "sql": "DELETE FROM rpt.UserPreferences"})["json"]
q.check(ro[0]["blocked"], "running a change on many servers is always refused")
q.check(call(p, "POST", "/run-many", {"refs": [], "sql": "SELECT 1"})["status"] == 400 and call(p, "POST", "/run-many", {"refs": ["m:0"] + [f"v:{i}" for i in range(1, 40)], "sql": "SELECT 1"})["status"] == 400, "no servers, or more than 25, is refused")
# UI: select two servers and run
q.visit("/Tools/Toolkit", 1800)
regs = p.locator("#tk-srv-list input[data-ref^='m:']")
for i in range(min(2, regs.count())): regs.nth(i).check()
p.locator("#tk-srv-list input[data-ref='v:%d']" % sid).check()
p.fill("#tk-sql", "SELECT @@SERVERNAME AS server_name"); p.click("#tk-run"); p.wait_for_selector("#tk-out .card-header", timeout=60000); p.wait_for_timeout(500)
q.check("Combined" in p.inner_text("#tk-out") and p.locator("#tk-csv").count() == 1, "several servers: a combined table with a CSV download appears")
q.check(p.locator("#tk-out .badge.text-bg-danger").count() >= 1 and p.locator("#tk-out .badge.text-bg-success").count() >= 1, "each server shows its own OK or Failed status")
q.check(p.locator("#tk-allow-wrap.d-none").count() == 1, "Allow changes is hidden while several servers are selected")

# ---- the quick panel on any other page
q.visit("/Monitor", 2500)
q.check(p.locator(".tkf-fab").count() == 1, "the 🧰 quick button is on every other page")
p.click(".tkf-fab"); p.wait_for_selector(".tkf-item", timeout=8000)
q.check("QA Znode 9x" in p.inner_text(".tkf-body") and p.locator(".tkf-sheets button").count() >= 2, "the quick panel lists the credential sheets")
p.click(".tkf-tabs [data-tab=queries]"); p.wait_for_timeout(300)
q.check(p.locator(".tkf-body .tkf-item").count() >= 25, "...and the query library")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors so far")

# ---- who may use it: a Viewer gets nothing until granted, then only what was granted
q.visit("/Admin/Users")
fm = p.locator("form:has(button:has-text('Create account'))").last
fm.locator("[name=userName]").fill(VIEWER); fm.locator("[name=displayName]").fill("QA Toolkit Viewer"); fm.locator("[name=email]").fill(VIEWER + "@corp.test")
fm.locator("[name=role]").select_option("Viewer"); fm.locator("[name=password]").fill(VPW)
fm.locator("button:has-text('Create account')").click(); p.wait_for_load_state("networkidle")
class _V:                       # a second, separate browser session (own cookies) on the same browser
    def __init__(self):
        self.ctx = q.browser.new_context(ignore_https_errors=True, viewport={"width": 1500, "height": 950}); self.page = self.ctx.new_page()
    def login(self, user, pw):
        self.page.goto(BASE + "/Login"); self.page.fill("#Username", user); self.page.fill("#pw", pw); self.page.click("button.btn-primary"); self.page.wait_for_load_state("networkidle"); return "/Login" not in self.page.url
    def visit(self, path, settle=1200): self.page.goto(BASE + path, wait_until="load", timeout=60000); self.page.wait_for_timeout(settle)
v = _V(); vp = v.page
ok = v.login(VIEWER, VPW); q.check(ok, "the scratch viewer can sign in")
va = call(vp, "GET", "/access")["json"]; q.check(not va["allowed"], "a viewer without a grant has no toolkit access")
q.check(call(vp, "GET", "/vault")["status"] == 403 and call(vp, "GET", "/queries")["status"] == 403 and call(vp, "POST", "/run", {"ref": "m:0", "sql": "SELECT 1"})["status"] == 403, "vault, library and run are all refused (403)")
v.visit("/Monitor", 2000); q.check(vp.locator(".tkf-fab").count() == 0, "no quick button for someone without access")
v.visit("/Tools/Toolkit", 1500); q.check(vp.locator("#tk-denied").is_visible(), "the page tells them to ask an administrator")
# admin grants: run + reveal on 9x only
g = call(p, "PUT", "/grants", {"userName": VIEWER, "canRun": True, "canReveal": False, "sheets": "9x"}); q.check(g["status"] == 200, "administrator grants run access on the 9x sheet")
va = call(vp, "GET", "/access")["json"]; q.check(va["allowed"] and va["canRun"] and not va["canReveal"] and va["sheets"] == ["9x"] and not va["admin"], "the viewer's rights are exactly what was granted")
names = [x["name"] for x in call(vp, "GET", "/vault")["json"]]; q.check("QA Znode 9x" in names and "QA Znode 10x" not in names, "they see the 9x servers and not 10x")
q.check(call(vp, "POST", f"/vault/{sid}/reveal")["status"] == 403, "without the reveal right the password is refused")
sv = [s["ref"] for s in call(vp, "GET", "/servers")["json"]]; q.check(f"v:{sid}" in sv and not any(x.startswith("m:") for x in sv), "the query window offers them vault servers only, never the registered servers")
q.check(call(vp, "POST", "/run", {"ref": "m:0", "sql": "SELECT 1"})["status"] == 404, "running on a registered server is refused for them")
id10 = [x["id"] for x in call(p, "GET", "/vault")["json"] if x["name"] == "QA Znode 10x"][0]
q.check(call(vp, "POST", "/run", {"ref": f"v:{id10}", "sql": "SELECT 1"})["status"] == 404, "running on a 10x server is refused for them")
q.check(call(vp, "POST", "/vault", {"sheet": "9x", "name": "x", "host": "h", "userName": "u", "allowChanges": False, "trustCert": True})["status"] == 403 and call(vp, "GET", "/grants")["status"] == 403 and call(vp, "PUT", "/grants", {"userName": VIEWER, "canRun": True, "canReveal": True})["status"] == 403 and call(vp, "DELETE", f"/vault/{sid}")["status"] == 403, "they cannot add, delete or change who has access")
v.visit("/Monitor", 2500); q.check(vp.locator(".tkf-fab").count() == 1, "the quick button appears once access is granted")
call(p, "PUT", "/grants", {"userName": VIEWER, "canRun": True, "canReveal": True, "sheets": "9x"})
q.check(call(vp, "POST", f"/vault/{sid}/reveal")["json"]["password"] == PW, "with the reveal right they can see the password (and it is audited)")
call(p, "DELETE", "/grants/" + VIEWER)
q.check(not call(vp, "GET", "/access")["json"]["allowed"], "removing the grant removes access straight away")
v.ctx.close()

# ---- cleanup
clean_vault()
q.check(not [x for x in call(p, "GET", "/vault")["json"] if x["name"].startswith("QA Znode")], "scratch vault rows removed")
q.check(clean_users(), "scratch viewer account removed")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
