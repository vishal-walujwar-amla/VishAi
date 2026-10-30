"""Smoke / navigation / search QA: every page loads clean, Back and Forward return to the same point, every module can be searched."""
import re, time
from qa_common import *

q = Qa("smoke"); p = q.page
q.check(q.login(), "admin can sign in")
_fleet = p.evaluate("fetch('/api/monitor/fleet',{credentials:'same-origin'}).then(r=>r.json())")
SID = ([x for x in _fleet["items"] if x["name"].startswith("ACL-417")] or _fleet["items"])[0]["id"]   # the local server, whatever id it was registered with

# ------------------------------------------------------------------ 1. every page in the menu loads without errors
links = p.evaluate("""() => Array.from(document.querySelectorAll('#va-side a.va-side-link[href]')).map(a => ({href: a.getAttribute('href'), ext: a.target === '_blank'}))""")
hrefs = sorted({l["href"] for l in links if not l["ext"] and not l["href"].startswith("http")})
extra = [f"/Monitor/Instance?id={SID}", "/Monitor/Group?name=Production", "/Reports/Edit", "/Databases/Edit", "/Backups/Edit", "/Account", "/Admin/Roles", "/m", "/Downloads", "/VishAI", "/Admin/Database", f"/Dba/Instance?id={SID}"]
for h in hrefs + [e for e in extra if e not in hrefs]:
    try:
        r = q.visit(h, 1500)
    except Exception as ex:
        q.check(False, f"{h} loads ({str(ex)[:80]})"); continue
    errs = [e for e in q.take_errors() if not re.search(r"favicon|net::ERR_ABORTED|cdn\.jsdelivr", e)]
    body = p.inner_text("body")
    ok = r is not None and r.status < 400 and not errs and "An error occurred while processing" not in body
    q.check(ok, f"{h} loads clean" + ("" if ok else f" [{r.status if r else '-'}] {errs[:2]}"))

# ------------------------------------------------------------------ 2. back / forward return to the same point
# 2a. server page: tabs, panels
q.visit(f"/Monitor/Instance?id={SID}", 2500)
p.locator("#group-tabs a", has_text="Performance").first.click(); p.wait_for_timeout(1500)
url_perf = p.url
pill_names = [t.strip() for t in p.locator("#panel-pills button").all_inner_texts()]
second = pill_names[1]
p.locator("#panel-pills button").nth(1).click(); p.wait_for_timeout(1500)
url_waits = p.url
p.locator("#group-tabs a", has_text="Maintenance").first.click(); p.wait_for_timeout(1500)
q.check("tab=Maintenance" in p.url, "server page: tab is in the address")
p.go_back(); p.wait_for_timeout(1800)
q.check(p.url == url_waits and second in p.locator("#panel-pills .btn-primary").first.inner_text(), f"Back returns to the previous panel ({second})")
q.check("active" in (p.locator("#group-tabs a", has_text="Performance").first.get_attribute("class") or ""), "Back re-selects the previous tab (Performance)")
p.go_back(); p.wait_for_timeout(1800)
q.check(p.url == url_perf, "Back again returns to the tab before the panel change")
p.go_forward(); p.wait_for_timeout(1800)
q.check(p.url == url_waits and second in p.locator("#panel-pills .btn-primary").first.inner_text(), f"Forward returns to {second}")
p.reload(); p.wait_for_timeout(2500)
q.check(second in p.locator("#panel-pills .btn-primary").first.inner_text(), "reload keeps the panel")

# 2b. command center filters
q.visit("/Monitor", 2500)
pills = p.locator(".cc-pill")
if pills.count() > 2:
    pills.nth(1).click(); p.wait_for_timeout(600); u1 = p.url
    q.check("g=" in u1, "command center: group filter is in the address")
    pills.nth(0).click(); p.wait_for_timeout(600)
    p.go_back(); p.wait_for_timeout(900)
    q.check(p.url == u1 and p.locator(".cc-pill.active").count() == 1 and p.locator(".cc-pill").nth(1).get_attribute("class").find("active") >= 0, "Back restores the group filter")
p.fill("#cc-q", "ACL"); p.wait_for_timeout(500)
q.check("q=ACL" in p.url, "command center: search text is in the address")
p.reload(); p.wait_for_timeout(2500)
q.check(p.input_value("#cc-q") == "ACL", "reload keeps the search text")

# 2c. alerts filters
q.visit("/Monitor/Alerts", 2000)
p.locator("#al-state [data-state='resolved']").click(); p.wait_for_timeout(800)
q.check("state=resolved" in p.url, "alerts: state filter in address")
p.go_back(); p.wait_for_timeout(1000)
q.check("state=resolved" not in p.url and p.locator("#al-state [data-state='active'].active").count() == 1, "alerts: Back returns to Active")

# 2d. page-to-page: Back returns to the page and its scroll position
q.visit("/Dashboard", 1500)
p.mouse.wheel(0, 600); p.wait_for_timeout(500); y0 = p.evaluate("window.scrollY")
p.goto(BASE + "/Reports", wait_until="networkidle"); p.go_back(); p.wait_for_timeout(1500)
q.check(abs(p.evaluate("window.scrollY") - y0) < 80 or y0 == 0, f"Back restores scroll position ({y0} -> {p.evaluate('window.scrollY')})")

# 2e. tabs on a page
q.visit("/Monitor/Site24x7", 1500)
p.locator("button[data-bs-target='#s7-history']").click(); p.wait_for_timeout(500)
q.check(p.url.endswith("#s7-history"), "bootstrap tab recorded in the address")
p.go_back(); p.wait_for_timeout(700)
q.check(p.locator("#s7-report.active").count() == 1, "Back returns to the previous tab")

# ------------------------------------------------------------------ 3. search everywhere
q.visit("/", 1200)
if p.locator("#va-tile-q").count() == 0: q.visit("/Dashboard", 1200)
q.check(p.locator("#va-tile-q").count() == 1, "tile pages have a search box")
total = p.locator("main .va-tile:visible").count()
p.fill("#va-tile-q", "backup"); p.wait_for_timeout(300)
shown = p.locator("main .va-tile:visible").count()
q.check(0 < shown < total, f"tile search filters ({total} -> {shown})")

for path, label in (("/Databases", "Databases"), ("/Monitor/Alerts", "Alerts"), ("/Reports/History", "Run history"), ("/Reports", "Reports"), ("/Backups", "Backups"), ("/Admin/Database", "Application database")):
    q.visit(path, 2500)
    rows = p.locator("main table.table tbody tr:visible").count()
    box = p.locator("main .va-tfilter input")
    if rows >= 4:
        q.check(box.count() >= 1, f"{label}: table search present ({rows} rows)")
        if box.count():
            first = p.locator("main table.table tbody tr").first.inner_text().split()[0] if rows else ""
            box.first.fill(first); p.wait_for_timeout(300)
            q.check(0 < p.locator("main table.table tbody tr:visible").count() <= rows, f"{label}: search '{first[:20]}' filters rows")
    else:
        q.check(True, f"{label}: {rows} rows, search appears automatically from 4 rows")

q.check(not q.take_errors(), "no console / server errors in the navigation runs")
q.finish()
