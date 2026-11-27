"""Nexus 100+ (application guide chatbot) QA: opens from the button, Ctrl+K and '/', understands menus / keywords / typos / Hinglish, jumps to the page,
offers choices, remembers recents, live suggestions, browse index, animations present, and only offers what the person may open."""
import time
from qa_common import *

q = Qa("sage"); p = q.page
q.check(q.login(), "admin can sign in")

def opened():
    return p.locator("#sg-panel:not(.d-none)").count() == 1

def ask(text, wait_nav=True):
    p.fill("#sg-panel .sg-input input", text); p.keyboard.press("Enter")

# ---- the button and the panel
q.visit("/Dashboard", 1500)
q.check(p.locator("#sg-fab").count() == 1, "the Nexus button is on the page")
box = p.locator("#sg-fab").bounding_box(); vb = p.viewport_size
side = p.evaluate("() => { const s = document.querySelector('.va-side'); return s ? s.getBoundingClientRect().right : 0; }")
q.check(box["x"] < side + 100 and box["y"] > vb["height"] - 120, f"it sits bottom-left, beside the side menu (VishAI is bottom-right; x={int(box['x'])}, menu ends at {int(side)})")
anim = p.evaluate("[getComputedStyle(document.querySelector('#sg-fab')).animationName, getComputedStyle(document.querySelector('#sg-fab .sg-ring')).animationName, getComputedStyle(document.querySelector('#sg-fab .sg-fab-ico')).animationName]")
q.check(all(a != "none" for a in anim), "button animations run (entrance, pulse ring, swinging compass): " + ",".join(anim))
p.click("#sg-fab"); p.wait_for_selector("#sg-panel:not(.d-none)", timeout=5000)
q.check(opened() and "Nexus" in p.inner_text("#sg-panel .sg-head") and "100+" in p.inner_text("#sg-panel .sg-head"), "panel opens with the Nexus name and the 100+ years badge")
q.check(p.evaluate("getComputedStyle(document.querySelector('#sg-panel')).animationName") == "sg-open", "panel opens with the spring animation")
q.check("100+ years" in p.inner_text("#sg-panel .sg-msgs") and "Good" in p.inner_text("#sg-panel .sg-msgs"), "greets by time of day and introduces itself")
p.wait_for_selector("#sg-panel .sg-chip", timeout=8000)
chips = p.locator("#sg-panel .sg-chip"); q.check(chips.count() >= 5, f"quick-access chips are shown ({chips.count()})")
q.check(p.evaluate("getComputedStyle(document.querySelector('#sg-panel .sg-chip')).animationName") == "sg-chip", "chips pop in with a staggered animation")
labels = " ".join(chips.all_inner_texts())
q.check("Alerts" in labels and "Backups" in labels, "chips include Alerts and Backups")
p.keyboard.press("Escape"); p.wait_for_timeout(300)
q.check(not opened(), "Esc closes it")
p.keyboard.press("Control+k"); p.wait_for_selector("#sg-panel:not(.d-none)", timeout=3000); q.check(opened(), "Ctrl+K opens it from anywhere")
p.keyboard.press("Control+k"); p.wait_for_timeout(300); q.check(not opened(), "Ctrl+K again closes it")
p.locator("main").first.click(position={"x": 5, "y": 5}); p.keyboard.press("/"); p.wait_for_selector("#sg-panel:not(.d-none)", timeout=3000); q.check(opened(), "'/' opens it when you are not typing")
p.keyboard.press("Escape")

# ---- typing a menu opens the screen
def goes_to(text, url_part, label=None):
    q.visit("/Dashboard", 700)
    p.keyboard.press("Control+k"); p.wait_for_selector("#sg-panel:not(.d-none)", timeout=3000)
    ask(text)
    p.wait_for_selector("#sg-panel .sg-dots", timeout=3000) if False else None
    p.wait_for_function if False else None
    try:
        p.wait_for_url(lambda u: url_part in u, timeout=9000)
        return True
    except Exception:
        return False

for text, part in (("alerts", "/Monitor/Alerts"), ("users", "/Admin/Users"), ("backups", "/Backups"), ("kholo sql jobs", "/Monitor/Agents"), ("change password", "/Account"),
                   ("connection check", "/Databases"), ("mobile app", "/Downloads"), ("create job", "/Monitor/Agents"), ("api key", "/Monitor/Settings"), ("vishai", "/VishAI"), ("slow queries", "/Insights/Advisor")):
    ok = goes_to(text, part)
    q.check(ok, f"typing '{text}' jumps to {part} (landed on {p.url.replace(BASE, '')})")

# ---- a typo gets "Did you mean...?" with the right answer first
q.visit("/Dashboard", 700); p.keyboard.press("Control+k"); p.wait_for_selector("#sg-panel:not(.d-none)"); ask("alrts"); p.wait_for_selector("#sg-panel .sg-card", timeout=8000)
q.check("Did you mean" in p.inner_text("#sg-panel .sg-msgs") and "Alerts" in p.locator("#sg-panel .sg-card").first.inner_text(), "a typo ('alrts') asks 'Did you mean Alerts?' and offers it first")
p.locator("#sg-panel .sg-card").first.click(); p.wait_for_url(lambda u: "/Monitor/Alerts" in u, timeout=9000); q.check(True, "...one click goes there")

# ---- the animated hand-off, and Stay here
q.visit("/Dashboard", 700); p.keyboard.press("Control+k"); p.wait_for_selector("#sg-panel:not(.d-none)"); ask("alerts")
p.wait_for_selector("#sg-panel .sg-dots", timeout=2000)
q.check(True, "the typing dots appear first")
p.wait_for_selector("#sg-panel .sg-prog i", timeout=5000)
q.check("Opening" in p.inner_text("#sg-panel .sg-msgs") and p.evaluate("getComputedStyle(document.querySelector('#sg-panel .sg-prog i')).animationName") == "sg-fill", "'Opening Alerts…' with an animated progress bar")
p.click("#sg-panel [data-stay]"); p.wait_for_timeout(1600)
q.check("/Monitor/Alerts" not in p.url and "staying here" in p.inner_text("#sg-panel").lower(), "'Stay here' cancels the jump")

# ---- several possible places: choose
ask("blocking"); p.wait_for_selector("#sg-panel .sg-card", timeout=8000)
cards = p.locator("#sg-panel .sg-card"); q.check(cards.count() >= 1, f"an ambiguous word offers {cards.count()} choice(s)")
first_title = cards.first.inner_text()
if "Blocking" in first_title:
    cards.first.click(); p.wait_for_url(lambda u: "panel=blocking" in u, timeout=9000)
    p.wait_for_selector("#panel-pills .btn-primary", timeout=20000)
    q.check("Blocking" in p.inner_text("#panel-pills .btn-primary"), "choosing a server's Blocking opens that server's Blocking panel")
else: print("  INFO no server in the fleet yet; per-server jump not exercised")

# ---- Ctrl+Enter opens a new tab, nonsense gets a helpful answer
q.visit("/Dashboard", 700); p.keyboard.press("Control+k"); p.wait_for_selector("#sg-panel:not(.d-none)")
p.fill("#sg-panel .sg-input input", "reports")
with p.context.expect_page() as newp:
    p.keyboard.press("Control+Enter")
q.check("/Reports" in newp.value.url, "Ctrl+Enter opens the screen in a new tab: " + newp.value.url.replace(BASE, "")); newp.value.close()
p.wait_for_timeout(600)
ask("qzxv wlkj"); p.wait_for_selector("#sg-panel [data-browse]", timeout=8000)
q.check(p.locator("#sg-panel [data-browse]").count() == 1, "nonsense gets an apology with 'Browse everything'")
ask("hello"); p.wait_for_timeout(2200); q.check("Nexus here" in p.inner_text("#sg-panel .sg-msgs") or "Hello" in p.inner_text("#sg-panel .sg-msgs"), "small talk is answered")
ask("who are you"); p.wait_for_timeout(2500); q.check("100+ years" in p.locator("#sg-panel .sg-bot").last.inner_text(), "'who are you' explains the 100+ years of experience")

# ---- live suggestions while typing, keyboard picking
p.fill("#sg-panel .sg-input input", ""); p.type("#sg-panel .sg-input input", "back", delay=40); p.wait_for_selector("#sg-panel .sg-sug:not(.d-none) .sg-row", timeout=5000)
q.check(p.locator("#sg-panel .sg-row").count() >= 2 and "Backup" in p.inner_text("#sg-panel .sg-sug"), "suggestions appear while typing")
p.keyboard.press("ArrowDown"); p.keyboard.press("Enter")
try: p.wait_for_url(lambda u: "Backups" in u or "Backup" in u or "Monitor/Instance" in u or "Reports" in u, timeout=9000); q.check(True, "arrow keys + Enter pick a suggestion: " + p.url.replace(BASE, ""))
except Exception: q.check(False, "arrow keys + Enter pick a suggestion")

# ---- recents become quick access; browse index
q.visit("/Dashboard", 800); p.keyboard.press("Control+k"); p.wait_for_selector("#sg-panel .sg-chip.rec", timeout=8000)
q.check(p.locator("#sg-panel .sg-chip.rec").count() >= 1, "places you opened come back as dashed 'recent' chips")
p.click("#sg-panel [data-tab='browse']"); p.wait_for_selector("#sg-panel .sg-bgroup", timeout=8000)
groups = p.locator("#sg-panel .sg-bgroup").all_inner_texts(); n_all = p.locator("#sg-panel .sg-blist .sg-card").count()
q.check(n_all >= 25 and any("monitor" in g.lower() for g in groups) and any("administer" in g.lower() for g in groups), f"Browse everything lists the whole index ({n_all} entries, groups: {', '.join(g.split()[0] for g in groups)})")
p.fill("#sg-panel .sg-bsearch", "backup"); p.wait_for_timeout(300); n_f = p.locator("#sg-panel .sg-blist .sg-card").count()
q.check(0 < n_f < n_all, f"the index filters as you type ({n_all} -> {n_f})")
p.locator("#sg-panel .sg-blist .sg-card", has=p.locator("b", has_text="Backups")).first.click()
try: p.wait_for_url(lambda u: "/Dashboard" not in u, timeout=9000)
except Exception: pass
q.check("/Dashboard" not in p.url, "clicking an index entry opens it: " + p.url.replace(BASE, ""))

# ---- the index follows permissions
q.visit("/Admin/Users", 600)
stamp = str(int(time.time()))[-6:]; V = "qa.user" + stamp
f = p.locator("form:has(button:has-text('Create account'))").last
f.locator("[name=userName]").fill(V); f.locator("[name=email]").fill(V + "@x.test"); f.locator("[name=role]").select_option("Viewer"); f.locator("[name=password]").fill("Viewer-pass-1234")
f.locator("button:has-text('Create account')").click(); p.wait_for_load_state("networkidle")
c = q.browser.new_context(ignore_https_errors=True); v = c.new_page()
v.goto(BASE + "/Login"); v.fill("#Username", V); v.fill("#pw", "Viewer-pass-1234"); v.click("button.btn-primary"); v.wait_for_load_state("networkidle")
idx = v.evaluate("fetch('/api/sage/index',{credentials:'same-origin'}).then(r=>r.json())")
urls = {d["url"] for d in idx}
q.check("/Admin/Users" not in urls and "/Monitor/Console" not in urls and "/Monitor/Settings" not in urls and "/Databases/Edit" not in urls, "a viewer's index leaves out Users, the console, settings and add-server")
q.check("/Monitor/Alerts" in urls and "/Dashboard" in urls, "...but keeps what a viewer may open")
r = v.evaluate("fetch('/api/sage/ask',{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify({text:'users'})}).then(r=>r.json())")
q.check(all(m["url"] != "/Admin/Users" for m in r["matches"]), "asking a viewer's Nexus for 'users' never offers the Users admin page")
r = v.evaluate("fetch('/api/sage/ask',{method:'POST',credentials:'same-origin',body:JSON.stringify({text:'alerts'})}).then(r=>r.status)")
q.check(r in (400, 415), "the ask API needs the anti-forgery header (answered " + str(r) + ")")
v.goto(BASE + "/Dashboard"); v.wait_for_timeout(1500); q.check(v.locator("#sg-fab").count() == 1, "viewers get Nexus too")
a = c.new_page(); anon = q.browser.new_context(ignore_https_errors=True).request
q.check(anon.get(BASE + "/api/sage/index", max_redirects=0, fail_on_status_code=False).status in (302, 401, 403), "a visitor who is not signed in cannot read the index")

# ---- small screens: full screen; reduced motion respected
q.visit("/Dashboard", 700); p.set_viewport_size({"width": 390, "height": 800}); p.wait_for_timeout(300)
p.click("#sg-fab"); p.wait_for_selector("#sg-panel:not(.d-none)"); p.wait_for_timeout(900); b2 = p.locator("#sg-panel").bounding_box()   # after the opening spring has settled
q.check(b2["width"] >= 385, f"on a phone the chat is full screen ({int(b2['width'])}x{int(b2['height'])})")
q.check(p.evaluate("document.documentElement.scrollWidth <= innerWidth + 1"), "and nothing scrolls sideways")
p.set_viewport_size({"width": 1500, "height": 950})

# ---- cleanup
q.visit("/Admin/Users", 600)
row = p.locator("tr", has=p.locator("td.fw-semibold", has_text=V)).first
if row.count():
    row.locator("button:has-text('Manage')").click(); p.wait_for_timeout(400); p.once("dialog", lambda d: d.accept())
    p.locator("form[action*='Delete']:visible").first.locator("button").click(); p.wait_for_load_state("networkidle")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e or "Content Security" in e], "no script, server or CSP errors")
q.finish()
