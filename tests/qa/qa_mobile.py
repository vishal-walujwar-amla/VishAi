"""Mobile app + responsive QA: the PWA on a phone-sized browser (install files, tabs, alerts, servers, fix sheet, ask, offline page) and
no sideways scrolling on a phone-width screen for the desktop pages."""
import json
from qa_common import *
from fake_anthropic import FakeAnthropic

fake = FakeAnthropic().start()
q = Qa("mobile", bypass_csp=True); q.page.close(); q.ctx.close()
# a phone: iPhone 13 metrics + a mobile user agent (Chrome engine, so the service worker works)
UA = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1"
q.ctx = q.browser.new_context(ignore_https_errors=True, viewport={"width": 390, "height": 844}, user_agent=UA, device_scale_factor=2, has_touch=True, is_mobile=True, bypass_csp=True)
p = q.page = q.ctx.new_page(); q.errors = []
p.on("console", lambda m: q.errors.append("console: " + m.text[:200]) if m.type == "error" else None)
p.on("pageerror", lambda e: q.errors.append("pageerror: " + str(e)[:200]))
p.on("response", lambda r: q.errors.append(f"http {r.status}: {r.url[:140]}") if r.status >= 500 else None)

# ---- install files
p.goto(BASE + "/Login?ReturnUrl=%2Fm"); p.fill("#Username", USER); p.fill("#pw", PASSWORD); p.click("button.btn-primary"); p.wait_for_load_state("networkidle")   # the app's own sign-in link (mobile.js)
q.check(p.url.rstrip("/").endswith("/m"), "signing in from the mobile app returns to the mobile app: " + p.url)
man = p.evaluate("fetch('/m.webmanifest').then(r=>r.json())")
q.check(man["start_url"] == "/m" and man["display"] == "standalone" and any(i["sizes"] == "512x512" and i["type"] == "image/png" for i in man["icons"]) and any(i.get("purpose") == "maskable" for i in man["icons"]), "manifest is installable (standalone, PNG + maskable icons)")
for icon in ("/img/icon-192.png", "/img/icon-512.png", "/img/icon-maskable-512.png", "/offline.html", "/sw.js"):
    q.check(p.evaluate("u => fetch(u).then(r => r.status)", icon) == 200, f"{icon} is served")
p.wait_for_timeout(2500)
q.check(p.evaluate("navigator.serviceWorker.getRegistration().then(r => !!(r && (r.active || r.installing || r.waiting)))"), "service worker registered")

# ---- tabs
p.wait_for_selector(".m-stat", timeout=30000)
q.check(p.locator(".m-stat").count() == 4 and p.locator(".m-nav a").count() == 5, "Home shows the four status tiles and the bottom navigation")
q.check(p.evaluate("document.documentElement.scrollWidth <= innerWidth + 1"), "Home has no sideways scrolling on a phone")
p.locator(".m-nav a[data-tab='alerts']").click(); p.wait_for_timeout(1500)
q.check(p.locator(".m-chip").count() >= 4 and "Active" in p.inner_text("#m-view"), "Alerts tab with filters")
cards = p.locator("[data-alert]")
if cards.count():
    cards.first.click(); p.wait_for_selector("#m-sheet:not(.d-none)", timeout=5000)
    q.check(p.locator("#m-sheet [data-clear]").count() == 1 and p.locator("#m-sheet [data-fix]").count() == 1 and p.locator("#m-sheet [data-askalert]").count() == 1, "alert sheet offers Fix, Acknowledge, Clear and Ask VishAI")
    p.locator("#m-sheet [data-fix]").click(); p.wait_for_function("document.querySelector('#m-fixbox') && !document.querySelector('#m-fixbox .spinner-border')", timeout=40000)
    fix_text = p.inner_text("#m-fixbox")
    q.check(len(fix_text.strip()) > 15, "Fix explains the repair before anything runs: " + fix_text[:100].replace("\n", " "))
    if p.locator("#m-act").count():                                     # an action fix: the sheet shows the preview from the server
        p.wait_for_function("!document.querySelector('#m-act .spinner-border')", timeout=40000)
        t = p.inner_text("#m-act")
        q.check("T-SQL" in t or "switched off" in t or "SQL" in t, "action fix previews on the server and gates on 'Allow changes'")
        q.check(p.locator("#m-run:not([disabled])").count() == 0, "nothing can run without the review tick")
    p.keyboard.press("Escape"); p.wait_for_timeout(500)
    q.check(p.locator("#m-sheet.d-none").count() == 1, "Escape/back closes the sheet")
else:
    print("  INFO no alerts to open on this run")
p.locator(".m-nav a[data-tab='servers']").click(); p.wait_for_selector("[data-server]", timeout=20000)
n = p.locator("[data-server]").count(); first_name = p.locator("[data-server] .m-t").first.inner_text(); p.fill("#m-sq", first_name[:4]); p.wait_for_timeout(500)
q.check(0 < p.locator("[data-server]").count() <= n, f"server search filters ({n} -> {p.locator('[data-server]').count()})")
p.fill("#m-sq", "ACL-417"); p.wait_for_timeout(500)       # the local server has SQL Agent jobs
if p.locator("[data-server]").count() == 0: p.fill("#m-sq", first_name[:4]); p.wait_for_timeout(500)
p.locator("[data-server]").first.click(); p.wait_for_selector("#m-sheet:not(.d-none) .m-kv, #m-sheet:not(.d-none) .m-note", timeout=5000)
q.check(p.locator("#m-sheet [data-askserver]").count() == 1, "server sheet opens with metrics and Ask VishAI")
if p.locator("#m-sheet [data-jobs]").count():
    p.locator("#m-sheet [data-jobs]").click(); p.wait_for_function("document.querySelector('#m-jobs') && !document.querySelector('#m-jobs .spinner-border')", timeout=40000)
    jt = p.inner_text("#m-jobs").lower()
    q.check("sql agent jobs" in jt or "no jobs" in jt or "agent" in jt, "SQL jobs of the server are listed")
    if p.locator("[data-runjob]").count():
        p.locator("[data-runjob]:not([disabled])").first.click(); p.wait_for_selector("#m-act", timeout=10000)
        p.wait_for_function("!document.querySelector('#m-act .spinner-border')", timeout=40000)
        q.check("Run on server" in p.inner_text("#m-sheet") or "switched off" in p.inner_text("#m-sheet"), "running a job goes through the same preview and confirmation")
        q.check(p.locator("#m-run:not([disabled])").count() == 0, "...and cannot run without the review tick")
p.keyboard.press("Escape"); p.wait_for_timeout(500)

p.locator(".m-nav a[data-tab='ask']").click(); p.wait_for_selector("#m-ask-host textarea", timeout=10000)
p.fill("#m-ask-host textarea", "how are my servers?"); p.keyboard.press("Enter"); p.wait_for_selector("#m-ask-host .vh-assistant .vh-tools", timeout=30000)
q.check("FAKE-CLAUDE" in p.inner_text("#m-ask-host .vh-assistant .vh-body >> nth=-1"), "VishAI answers inside the mobile app")
q.check(p.evaluate("document.documentElement.scrollWidth <= innerWidth + 1"), "Ask has no sideways scrolling")
p.locator(".m-nav a[data-tab='more']").click(); p.wait_for_timeout(800)
q.check("Install this app" in p.inner_text("#m-view") and p.locator("[data-theme]").count() == 1 and p.locator("[data-logout]").count() == 1, "More tab: install, theme, sign out")
q.check("never connects to your SQL servers" in p.inner_text("#m-view"), "More tab explains that the server does the work")
p.locator("[data-theme]").click(); p.wait_for_timeout(300); q.check(p.evaluate("document.documentElement.getAttribute('data-bs-theme')") == "dark", "dark theme toggles"); p.locator("[data-theme]").click()

# ---- back / forward between tabs
p.locator(".m-nav a[data-tab='home']").click(); p.wait_for_timeout(600); p.locator(".m-nav a[data-tab='servers']").click(); p.wait_for_timeout(600)
p.go_back(); p.wait_for_timeout(700); q.check(p.locator(".m-nav a.on[data-tab='home']").count() == 1, "Back goes to the previous tab")
p.go_forward(); p.wait_for_timeout(700); q.check(p.locator(".m-nav a.on[data-tab='servers']").count() == 1, "Forward returns to Servers")

# ---- offline: the app explains instead of showing a browser error
q.ctx.set_offline(True)
try:
    p.goto(BASE + "/Dashboard", wait_until="load", timeout=15000); p.wait_for_timeout(800)
    q.check("You are offline" in p.inner_text("body"), "offline page is shown by the service worker")
except Exception as ex:
    q.check(False, "offline page is shown by the service worker (" + str(ex)[:60] + ")")
q.ctx.set_offline(False)

# ---- Downloads page
p.goto(BASE + "/Downloads", wait_until="load"); p.wait_for_timeout(1500)
q.check(p.locator("#dl-qr svg").count() == 1 and "VishAi Mobile" in p.inner_text("main") and p.locator("#dl-copy").count() == 1, "Downloads page has the app card, install button and a QR code")
q.check("/m" in p.inner_text("#dl-url"), "QR/link points at the mobile app")

# ---- desktop pages on a phone-width screen: no sideways scroll, widget full screen
bad = []
for path in ("/Dashboard", "/Monitor", "/Monitor/Alerts", "/Databases", "/Reports", "/VishAI", "/Admin/Users", "/Insights", "/Monitor/Agents"):
    p.goto(BASE + path, wait_until="load"); p.wait_for_timeout(1800)
    over = p.evaluate("document.documentElement.scrollWidth - innerWidth")
    if over > 2: bad.append((path, over))
q.check(not bad, "no page scrolls sideways at phone width " + str(bad))
p.goto(BASE + "/Dashboard", wait_until="load"); p.wait_for_timeout(1500)
if p.locator("#vh-fab:not(.d-none)").count():
    p.click("#vh-fab"); p.wait_for_timeout(500); box = p.locator("#vh-panel").bounding_box()
    q.check(box["width"] >= 385 and box["height"] >= 800, f"the assistant is full screen on a phone ({int(box['width'])}x{int(box['height'])})")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors on the phone")
q.errors = [e for e in q.errors if "http 5" in e or "pageerror" in e]
fake.stop(); q.finish()
