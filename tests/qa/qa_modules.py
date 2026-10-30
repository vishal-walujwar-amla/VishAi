"""Functional QA per module: every monitoring panel, command-center drill-downs, one-click fix, Site24x7, Insights, role security."""
import re, time
from qa_common import *

q = Qa("modules"); p = q.page
q.check(q.login(), "admin can sign in")
fleet = p.evaluate("fetch('/api/monitor/fleet',{credentials:'same-origin'}).then(r=>r.json())")
local = wait_local(p); sid = local["id"]

# ---- 1. every panel of the local server returns data or a clear message (no script error, no 5xx)
meta = p.evaluate("id => fetch('/api/monitor/panels?targetId='+id,{credentials:'same-origin'}).then(r=>r.json())", sid)
broken = []
for pn in meta["panels"]:
    r = p.evaluate("([id,k]) => fetch('/api/monitor/panel?targetId='+id+'&panel='+k+'&database=master',{credentials:'same-origin'}).then(async r => ({s:r.status, j: await r.json().catch(()=>null)}))", [sid, pn["key"]])
    if r["s"] >= 500 or r["j"] is None: broken.append((pn["key"], r["s"]))
    elif r["j"].get("error") and not re.search(r"Permission|not available|Invalid object|master|Database|offline", r["j"]["error"], re.I): broken.append((pn["key"], r["j"]["error"][:80]))
q.check(not broken, f"all {len(meta['panels'])} panels answer for the local server " + str(broken[:4]))
for key in ("dbLoad", "dbRequests"):
    r = p.evaluate("([id,k]) => fetch('/api/monitor/panel?targetId='+id+'&panel='+k,{credentials:'same-origin'}).then(r=>r.json())", [sid, key])
    q.check(not r.get("error") and r["data"]["rows"], f"{key}: per-database rows returned ({len(r['data']['rows']) if r.get('data') else 0})")

# ---- 2. server page: open every tab and pill in the browser, no script errors
q.visit(f"/Monitor/Instance?id={sid}", 2500)
stuck = []
tabs = [t.strip() for t in p.locator("#group-tabs a").all_inner_texts()]
for name in tabs:
    try:
        p.locator("#group-tabs a", has_text=name).first.click(timeout=8000); p.wait_for_timeout(900)
        n = p.locator("#panel-pills button:visible").count()
        for i in range(min(n, 12)):
            p.locator("#panel-pills button:visible").nth(i).click(timeout=8000); p.wait_for_timeout(450)
    except Exception as ex:
        stuck.append((name, str(ex).splitlines()[0][:70]))
        p.keyboard.press("Escape")
q.check(not stuck, f"all {len(tabs)} server tabs and their panels can be opened " + str(stuck[:3]))
errs = [e for e in q.take_errors() if not re.search(r"favicon|ERR_ABORTED", e)]
q.check(not errs, "all server tabs and panels open without script/server errors " + str(errs[:2]))

def close_modal():
    p.wait_for_timeout(900); p.keyboard.press("Escape"); p.wait_for_function("!document.querySelector('.modal.show')", timeout=8000); p.wait_for_timeout(300)

# ---- 3. command center drill-downs
q.visit("/Monitor", 3500)
q.check(p.locator(".srv-tile").count() >= 1, "command center shows server tiles")
tile = p.locator(".srv-tile", has_text=local["name"]).first
tile.locator("[data-load='cpu']").first.click(force=True); p.wait_for_selector(".modal.show table", timeout=30000)
q.check("CPU by database" in p.inner_text(".modal.show .modal-title") and p.locator(".modal.show tbody tr").count() >= 1, "CPU gauge opens CPU by database")
close_modal()
tile.locator("[data-load='mem']").first.click(force=True); p.wait_for_selector(".modal.show table", timeout=30000)
q.check("Memory by database" in p.inner_text(".modal.show .modal-title"), "memory gauge opens memory by database")
close_modal()
tile.locator("[data-load='rpm']").first.click(force=True); p.wait_for_selector(".modal.show table", timeout=40000)
q.check("Requests per minute" in p.inner_text(".modal.show .modal-title") and p.locator(".modal.show tbody tr").count() >= 1, "RPM opens requests by database")
close_modal()
tile.locator("[data-load='jobs']").first.click(force=True); p.wait_for_selector(".modal.show table, .modal.show .text-muted", timeout=30000); p.wait_for_timeout(1500)
q.check("SQL Agent jobs" in p.inner_text(".modal.show .modal-title") and "syspolicy" in p.inner_text(".modal.show .modal-body"), "Jobs button lists the instance's jobs")
close_modal()
# busiest lists show every server
cpu_card = p.locator("[data-tile-id='cpu']").first
n_rows = cpu_card.locator("a").count(); n_srv = len([s for s in fleet["items"] if (s.get("metrics") or {}).get("cpu_pct") is not None])
q.check(n_rows >= min(n_srv, 8), f"CPU ranking lists all reporting servers ({n_rows} of {n_srv})")

# ---- 4. one-click fix on a real alert
alerts = p.evaluate("fetch('/api/monitor/alerts?state=open&take=50',{credentials:'same-origin'}).then(r=>r.json())")
q.check(isinstance(alerts, list), f"alerts list loads ({len(alerts)} open)")
if alerts:
    seen = {}
    for a in alerts:
        f = p.evaluate("id => fetch('/api/monitor/fix/'+id,{credentials:'same-origin'}).then(r=>r.json())", a["id"])
        seen[a["kind"]] = f["type"]
        q.check(f["type"] in ("action", "kill", "none") and f.get("title"), f"fix lookup for '{a['kind']}' alert -> {f['type']}: {f['title'][:60]}")
        if len(seen) >= 4: break
    q.visit("/Monitor/Alerts", 2500)
    b = p.locator("[data-fix]").first
    if b.count():
        b.click(); p.wait_for_selector(".modal.show #af-body", timeout=20000); p.wait_for_timeout(2500)
        q.check(len(p.inner_text(".modal.show #af-body").strip()) > 20, "Fix button explains the repair before anything runs")
        close_modal()

# ---- 5. Site24x7 (the full connect flow has its own suite, qa_site24x7.py)
q.visit("/Monitor/Site24x7", 2000)
q.check("Connect Site24x7" in p.inner_text("#s7-body") or p.locator("#s7-body table").count(), "Site24x7 page shows its empty state or a report")
p.locator("button[data-bs-target='#s7-settings']").click(); p.wait_for_selector("#c-dc, #c-disc", timeout=8000)
q.check(p.locator("#c-dc option").count() >= 9 or p.locator("#c-disc").count() == 1, "Site24x7 connect tab offers 'find it for me' plus every data center")

# ---- 6. Insights
q.visit("/Insights/Assistant", 3000)
q.check(p.locator("#as-browser").count() == 1, "AI Query Assistant has the browser-Claude button")
p.fill("#as-q", "top 10 customers by revenue"); p.wait_for_timeout(300)
with p.context.expect_page() as popup:
    p.click("#as-browser")
pg = popup.value
q.check("claude.ai" in pg.url, "browser-Claude button opens claude.ai with the prompt"); pg.close()
q.visit("/Insights/Quality", 2500); q.check(p.locator("#r-run").count() == 1, "Data Quality page loads")
q.visit("/Insights/Advisor", 2500); q.check(p.locator("#r-run").count() == 1, "Performance Advisor page loads")

# ---- 7. security: a read-only viewer cannot reach admin features
q.visit("/Admin/Users", 800)
stamp = str(int(time.time()))[-6:]; V = "qa.user" + stamp
f = p.locator("form:has(button:has-text('Create account'))").last
f.locator("[name=userName]").fill(V); f.locator("[name=email]").fill(V + "@x.test"); f.locator("[name=role]").select_option("Viewer"); f.locator("[name=password]").fill("Viewer-pass-1234")
f.locator("button:has-text('Create account')").click(); p.wait_for_load_state("networkidle")
c = q.browser.new_context(ignore_https_errors=True); v = c.new_page()
v.goto(BASE + "/Login"); v.fill("#Username", V); v.fill("#pw", "Viewer-pass-1234"); v.click("button.btn-primary"); v.wait_for_load_state("networkidle")
for path in ("/Admin/Users", "/Admin/Roles", "/Monitor/Console", "/Monitor/Settings", "/hangfire"):
    v.goto(BASE + path, wait_until="networkidle"); q.check("AccessDenied" in v.url or "/Login" in v.url or v.url.endswith("/hangfire") is False and "denied" in v.inner_text("body").lower(), f"viewer blocked from {path}")
def api_status(page, method, url, body=None):
    return page.evaluate("([m,u,b]) => fetch(u,{method:m,credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:b?JSON.stringify(b):undefined}).then(r=>r.status)", [method, url, body])
q.check(api_status(v, "GET", f"/api/monitor/fix/1") == 403, "viewer: /api/monitor/fix is forbidden")
q.check(api_status(v, "POST", "/api/monitor/actions/run", {"targetId": sid, "key": "job_delete", "values": {"job": "x"}}) == 403, "viewer cannot run DBA actions")
q.check(api_status(v, "POST", "/api/monitor/kill", {"targetId": sid, "sessionId": 99}) == 403, "viewer cannot kill sessions")
q.check(api_status(v, "POST", "/api/monitor/site24x7/collect", {}) == 403, "viewer cannot trigger Site24x7 collection")
q.check(api_status(v, "GET", "/api/monitor/site24x7/settings") == 403, "viewer cannot read Site24x7 settings")
q.check(api_status(v, "GET", "/api/monitor/fleet") == 200, "viewer can read the fleet")
q.check(v.locator("#va-tile-q, #va-side").count() >= 1, "viewer sees the menu")
# cleanup
q.visit("/Admin/Users", 600)
row = p.locator("tr", has=p.locator("td.fw-semibold", has_text=V)).first
if row.count():
    row.locator("button:has-text('Manage')").click(); p.wait_for_timeout(400); p.once("dialog", lambda d: d.accept())
    p.locator("form[action*='Delete']:visible").first.locator("button").click(); p.wait_for_load_state("networkidle")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors in the module run")
q.finish()
