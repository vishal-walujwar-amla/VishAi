"""Alert drawer QA: the bell and the pop-ups open alerts beside the current page (an Azure Storage page here) without leaving it:
list, details with evidence, Fix (the fix dialog and the DBA action preview open on top, nothing is run), Clear and Restore on a real alert
(always put back), Escape returns focus to the bell, Ctrl+click still opens the full page, phone width; and a session that ends sends you
back to the same page after signing in again (only for local pages: an outside ReturnUrl still goes to the Dashboard).
Needs the app running (restart.ps1) with at least one open alert on a monitored server for the detail/fix part."""
import time
from qa_common import Qa, BASE

qa = Qa("qa_alert_drawer"); p = qa.page
p.on("dialog", lambda d: d.accept())
qa.check(qa.login(), "admin can sign in")
mon = lambda path: p.evaluate("u => fetch('/api/monitor'+u,{credentials:'same-origin',headers:{'X-VishAi-Request':'1'}}).then(r=>r.json())", path)
post = lambda path, body: p.evaluate("([u,b]) => fetch('/api/monitor'+u,{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify(b)}).then(r=>r.json())", [path, body])


def no_errors(where):
    e = [x for x in qa.take_errors() if "favicon" not in x]
    qa.check(not e, f"{where}: no console/page errors" + (f" {e[:3]}" if e else ""))


# ---------------------------------------------------------------- the page underneath keeps its state
PAGE = "/Storage/Explorer"
qa.visit(PAGE, 2000)
p.evaluate("() => { window.__qaMarker = 'still here'; window.scrollTo(0, 120); }")
url0 = p.url
active = [a for a in mon("/alerts?state=active&take=100") if not a.get("closedUtc")]
print(f"  INFO {len(active)} active alert(s)")

p.click("#va-bell")
p.wait_for_selector("#va-alert-center.show", timeout=5000)
p.wait_for_function("() => !document.querySelector('#va-ac-list .spinner-border')", timeout=15000)
qa.check(p.url == url0, f"the bell opens the drawer and stays on {PAGE}")
qa.check(p.evaluate("() => window.__qaMarker") == "still here", "the page underneath was not reloaded")
qa.check(p.get_attribute("#va-bell", "aria-expanded") == "true", "the bell reports the drawer as open (aria-expanded)")
n_items = p.locator("#va-alert-center .va-ac-item").count()
qa.check(n_items == min(len(active), 100) or abs(n_items - len(active)) <= 2, f"the drawer lists the active alerts ({n_items} shown, {len(active)} in the API)")
if not active:
    qa.check("No alert needs attention" in p.inner_text("#va-ac-list"), "an empty list says so")
else:
    first = p.locator("#va-alert-center [data-ac-toggle]").first
    aid = int(first.get_attribute("data-ac-toggle"))
    first.click(); p.wait_for_timeout(1500)
    qa.check(p.locator(f"#va-ac-d-{aid}").is_visible(), "Details open inline in the drawer")
    qa.check(first.get_attribute("aria-expanded") == "true", "the expanded alert says so (aria-expanded)")
    det = p.inner_text(f"#va-ac-d-{aid}")
    qa.check(len(det) > 20, "the details show what is wrong")
    qa.check(p.locator(f"#va-ac-d-{aid} .va-ac-actions [data-fix='{aid}']").count() == 1, "an administrator sees a Fix button in the drawer")

    # ---- Fix: dialog on top of the page, then the DBA action preview (never run here)
    p.click(f"#va-ac-d-{aid} .va-ac-actions [data-fix='{aid}']")
    p.wait_for_selector(".modal.show .modal-title", timeout=10000); p.wait_for_timeout(700)   # let the opening animation finish (Bootstrap ignores Escape during it)
    qa.check("Resolve this alert" in p.inner_text(".modal.show .modal-title"), "Fix opens the 'Resolve this alert' dialog on the same page")
    p.wait_for_function("() => !document.querySelector('.modal.show #af-body .spinner-border')", timeout=60000)
    go = p.locator(".modal.show #af-go")
    if go.count() and "Preview" in go.inner_text():
        go.click()
        p.wait_for_selector(".modal.show #am-sql", timeout=20000)
        p.wait_for_function("() => { const s = document.querySelector('.modal.show #am-sql'); return s && s.textContent !== '…'; }", timeout=30000); p.wait_for_timeout(500)
        qa.check(p.url == url0, "Preview & run opens the DBA action dialog here instead of jumping to the server page")
        sql_text = p.inner_text(".modal.show #am-sql")
        qa.check(len(sql_text) > 5, "the action dialog shows the T-SQL that would run")
        qa.check(p.locator(".modal.show #am-run").is_disabled(), "Run stays disabled until the SQL is reviewed (nothing ran)")
        p.keyboard.press("Escape"); p.wait_for_timeout(600)
    else:
        print("  INFO the fix for this alert is advice only or a session kill: closing without running it")
        p.keyboard.press("Escape"); p.wait_for_timeout(600)
    qa.check(p.locator(".modal.show").count() == 0, "Escape closes the fix dialog")
    qa.check(p.locator("#va-alert-center.show").count() == 1 and p.url == url0, "the drawer and the page are still there after the dialog")

    # ---- Clear and Restore on a real alert (put back at once)
    p.locator(f"#va-ac-d-{aid} [data-ac-clear='{aid}']").click(); p.wait_for_timeout(1500)
    qa.check(p.locator(f"#va-alert-center [data-ac-id='{aid}']").count() == 0, "Clear removes the alert from the drawer")
    r = post("/alerts/dismiss", {"id": aid, "restore": True})
    qa.check(r.get("restored") == 1, "the cleared alert was restored (QA puts it back)")
    p.click("#va-alert-center [data-ac-reload]"); p.wait_for_timeout(1500)
    qa.check(p.locator(f"#va-alert-center [data-ac-id='{aid}']").count() == 1, "Refresh shows it again")

# ---- tabs, Escape, focus back to the bell
p.click("#va-alert-center [data-ac-state='open']"); p.wait_for_timeout(1200)
qa.check(p.get_attribute("#va-alert-center [data-ac-state='open']", "aria-pressed") == "true", "the 'All open' tab can be chosen")
p.focus("#va-alert-center .btn-close"); p.keyboard.press("Escape"); p.wait_for_timeout(700)
qa.check(p.locator("#va-alert-center.show").count() == 0, "Escape closes the drawer")
qa.check(p.evaluate("() => document.activeElement && document.activeElement.id") == "va-bell", "focus returns to the bell")
qa.check(p.url == url0 and p.evaluate("() => window.__qaMarker") == "still here", "after closing, the same page is still open")
no_errors("drawer on an Azure Storage page")

# ---- a pop-up click opens the drawer on that alert, not another page
if active:
    p.evaluate("() => localStorage.setItem('va-alerts-known', '{}')")
    settings = mon("/settings/alerts")["current"]
    if settings.get("popups") and settings.get("alertsEnabled"):
        qa.visit(PAGE, 500)
        try:
            p.wait_for_selector("#va-toasts .va-toast", timeout=20000)
            p.locator("#va-toasts .va-toast .t-sub").first.click()
            p.wait_for_selector("#va-alert-center.show", timeout=5000); p.wait_for_timeout(1200)
            qa.check(PAGE in p.url, "clicking a pop-up opens the drawer and stays on the page")
            qa.check(p.locator("#va-alert-center .va-ac-item.open").count() >= 1, "the pop-up's alert is opened in the drawer")
            p.keyboard.press("Escape")
        except Exception as e:
            qa.check(False, "a pop-up appears for a new alert: " + str(e)[:120])
    else:
        print("  INFO pop-ups are switched off in the alert settings: pop-up click not tested")

# ---- Ctrl+click still opens the full Alerts page in a new tab
with qa.ctx.expect_page() as newp:
    p.click("#va-bell", modifiers=["Control"])
np = newp.value; np.wait_for_load_state()
qa.check("/Monitor/Alerts" in np.url, "Ctrl+click on the bell opens the full Alerts page in a new tab")
np.close()

# ---- phone width
p.set_viewport_size({"width": 390, "height": 844}); qa.visit(PAGE, 1200)
p.click("#va-bell"); p.wait_for_selector("#va-alert-center.show", timeout=5000); p.wait_for_timeout(1500)
w = p.evaluate("() => [document.querySelector('#va-alert-center').getBoundingClientRect().width, document.documentElement.scrollWidth, innerWidth]")
qa.check(w[0] <= w[2] + 1 and w[1] <= w[2] + 1, f"on a phone the drawer fits the screen without sideways scrolling ({w})")
p.keyboard.press("Escape"); p.set_viewport_size({"width": 1500, "height": 950})
no_errors("phone width")

# ---- session: an ended session comes back to the same page after signing in again
TARGET = "/Storage/Explorer?qa=1"
qa.visit(TARGET, 1200)
qa.ctx.clear_cookies()
p.evaluate("() => fetch('/api/monitor/alerts/summary', {credentials: 'same-origin', headers: {'X-VishAi-Request': '1'}})")
p.wait_for_url("**/Login**", timeout=20000); p.wait_for_load_state()
qa.check("expired=1" in p.url and "ReturnUrl=" in p.url, f"an ended session goes to sign-in and remembers the page ({p.url[len(BASE):][:80]})")
qa.check("continue where you left off" in p.inner_text("body"), "the sign-in page says the session ended")
p.fill("#Username", __import__("qa_common").USER); p.fill("#pw", __import__("qa_common").PASSWORD); p.click("button.btn-primary"); p.wait_for_load_state()
qa.check(p.url == BASE + TARGET, f"signing in again returns to the same page ({p.url[len(BASE):]})")
qa.ctx.clear_cookies()
for bad in ("https://evil.example/x", "//evil.example/x", "/%5cevil.example", "/api/monitor/alerts"):
    p.goto(BASE + "/Login?ReturnUrl=" + __import__("urllib.parse").parse.quote(bad, safe=""))
    p.fill("#Username", __import__("qa_common").USER); p.fill("#pw", __import__("qa_common").PASSWORD); p.click("button.btn-primary"); p.wait_for_load_state()
    qa.check(p.url.rstrip("/") == BASE + "/Dashboard", f"ReturnUrl {bad} is refused: the Dashboard opens")
    qa.ctx.clear_cookies()
qa.finish()
