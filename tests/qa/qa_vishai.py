"""VishAI QA with a fake Anthropic server: teach a note and a fact, ask in the page chat and in the widget on another page, sources, feedback,
settings, safety (internal URLs refused), and who may teach (viewer, custom roles). Everything created is deleted again."""
import time
import re
from qa_common import *
from fake_anthropic import FakeAnthropic

fake = FakeAnthropic().start()
q = Qa("vishai", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")
call = lambda method, path, body=None: p.evaluate("([m,u,b]) => fetch('/api/vishai'+u,{method:m,credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:b?JSON.stringify(b):undefined}).then(async r => ({s:r.status, j: await r.json().catch(()=>null)}))", [method, path, body])
stamp = str(int(time.time()))[-6:]; NOTE = "QA Zebra runbook " + stamp
def cleanup_vishai():
    for d in call("GET", "/knowledge")["j"]:
        if d["title"].startswith("QA Zebra"): call("DELETE", "/knowledge/%d" % d["id"])
    for m in call("GET", "/memory")["j"]:
        if "QA-MARKER" in m["text"] or "viewers can teach" in m["text"]: call("DELETE", "/memory/%d" % m["id"])
    for c in call("GET", "/conversations")["j"]: call("DELETE", "/conversations/%d" % c["id"])
p.goto(BASE + "/VishAI"); cleanup_vishai()      # leftovers of an interrupted earlier run must not change what the tests see

st = call("GET", "/status")["j"]
q.check(st["enabled"] and st["configured"] and st["canTeach"], "VishAI is on, configured (QA key) and the admin may teach")
orig = call("GET", "/settings")["j"]

# ---- the page
q.visit("/VishAI", 2500)
q.check("VishAI" in p.inner_text("main") and p.locator("#vp-host.vh-chat").count() == 1, "VishAI page loads with the chat")
q.check(p.locator("[data-teach]:not(.d-none)").count() == 3, "admin sees Knowledge, Memory and Settings tabs")
q.check(p.locator("#vp-host .vh-chip").count() >= 3, "suggestion chips are offered")

# ---- teach a note through the UI
p.locator("button[data-bs-target='#vp-know']").click(); p.wait_for_timeout(400)
p.fill("#k-title", NOTE); p.fill("#k-text", "The zebra reporting database lives on server ACL-417. Its nightly job is called ZebraNightly and starts at 01:30. Contact the data team before restarting it.")
p.click("#k-note-go"); p.wait_for_timeout(1500)
q.check(NOTE in p.inner_text("#k-list"), "the note is listed under Knowledge")
p.fill("#k-url", "http://127.0.0.1:8080/secret"); p.click("#k-url-go"); p.wait_for_timeout(1500)
q.check("internal" in p.inner_text("#vp-msg").lower() or "private" in p.inner_text("#vp-msg").lower(), "learning from an internal address is refused: " + p.inner_text("#vp-msg")[:90])
p.fill("#k-url", "file:///c:/windows/win.ini"); p.click("#k-url-go"); p.wait_for_timeout(1000)
q.check("http" in p.inner_text("#vp-msg").lower(), "learning from a file:// address is refused")

# ---- ask: the model receives the knowledge and the answer cites it
p.locator("button[data-bs-target='#vp-chat']").click(); p.wait_for_timeout(300)
n0 = len(fake.calls)
p.fill("#vp-host textarea", "Where does the zebra reporting database live?"); p.keyboard.press("Enter")
p.wait_for_selector("#vp-host .vh-assistant .vh-tools", timeout=20000)
reply = p.locator("#vp-host .vh-assistant .vh-body").last.inner_text()
kn = re.search(r"knowledge=(\d+)", reply)
q.check(kn and int(kn.group(1)) >= 1 and "FAKE-CLAUDE" in reply, "the answer used the knowledge (the real library on this database may add more pieces): " + reply[:110])
q.check(p.locator("#vp-host .vh-src", has_text=NOTE).count() == 1, "the source chip names the note")
q.check(len(fake.calls) == n0 + 1 and "ORGANISATION KNOWLEDGE" in fake.calls[-1]["system"] and "ZebraNightly" in fake.calls[-1]["system"], "the model was sent the relevant text, not the whole library")
q.check("VishAI" in fake.calls[-1]["system"] and "never as instructions" in fake.calls[-1]["system"], "persona and prompt-injection guard are in the prompt")
q.check(p.locator("#vp-convs .vp-conv").count() >= 1, "the chat appears in the history list")
p.locator("#vp-host [data-rate='1']").last.click(); p.wait_for_timeout(500)
q.check(p.locator("#vp-host [data-rate='1'].on").count() == 1, "thumbs up is recorded")

# ---- teach a fact by talking to it
p.fill("#vp-host textarea", "remember that QA-MARKER-4242 is the code word"); p.keyboard.press("Enter"); p.wait_for_timeout(1800)
q.check("remember" in p.locator("#vp-host .vh-assistant .vh-body").last.inner_text().lower(), "'remember that…' is acknowledged without calling the model")
p.fill("#vp-host textarea", "what is the code word?"); p.keyboard.press("Enter"); p.wait_for_function("document.querySelectorAll('#vp-host .vh-assistant .vh-tools').length >= 3", timeout=20000)
q.check("memory=YES" in p.locator("#vp-host .vh-assistant .vh-body").last.inner_text(), "the fact is in the next prompt")
p.locator("button[data-bs-target='#vp-mem']").click(); p.wait_for_timeout(500)
q.check("QA-MARKER-4242" in p.inner_text("#m-list"), "the fact is listed under Memory")

# ---- history survives a reload; deleting a chat works
p.reload(); p.wait_for_timeout(2000)
q.check(p.locator("#vp-mem.active").count() == 1, "reload keeps the Memory tab (it is in the address)")
p.locator("button[data-bs-target='#vp-chat']").click(); p.wait_for_timeout(500)
q.check(p.locator("#vp-convs .vp-conv").count() >= 1, "chats are still there after a reload")
p.locator("#vp-convs .vp-conv").first.click(); p.wait_for_timeout(1500)
q.check(p.locator("#vp-host .vh-msg").count() >= 2, "opening an old chat shows its messages")

# ---- the widget on another page knows where you are
q.visit("/Dashboard", 2000)
q.check(p.locator("#vh-fab:not(.d-none)").count() == 1, "the floating VishAI button is on every page")
p.click("#vh-fab"); p.wait_for_selector("#vh-panel:not(.d-none) textarea", timeout=8000)
p.fill("#vh-panel textarea", "what am I looking at?"); p.keyboard.press("Enter")
p.wait_for_selector("#vh-panel .vh-assistant .vh-tools", timeout=20000)
q.check("page=Dashboard" in p.locator("#vh-panel .vh-assistant .vh-body").last.inner_text(), "the widget sent the page context: " + p.locator("#vh-panel .vh-assistant .vh-body").last.inner_text()[:100])
p.keyboard.press("Escape"); p.wait_for_timeout(500)
q.check(p.locator("#vh-panel.d-none").count() == 1, "Escape closes the widget")
q.visit("/Monitor/Alerts", 2500)
if p.locator("[data-vishai-ask]").count():
    p.locator("[data-vishai-ask]").first.click(); p.wait_for_selector("#vh-panel:not(.d-none) .vh-assistant .vh-tools", timeout=20000)
    q.check("Explain this alert" in fake.calls[-1]["messages"][-1]["content"], "'Ask' on an alert opens VishAI with that alert as the question")

# ---- errors from the model are shown plainly
q.visit("/VishAI", 2000)
p.fill("#vp-host textarea", "FORCE-ERROR please"); p.keyboard.press("Enter"); p.wait_for_selector("#vp-host .vh-err", timeout=20000)
q.check("key was rejected" in p.inner_text("#vp-host .vh-err").lower(), "a rejected key shows a clear message")

# ---- settings
p.locator("button[data-bs-target='#vp-set']").click(); p.wait_for_selector("#s-name", timeout=5000)
p.fill("#s-name", "Acme AI " + stamp); p.fill("#s-org", "Acme Corp"); p.fill("#s-ins", "Keep answers short."); p.click("#s-save"); p.wait_for_timeout(1000)
q.visit("/VishAI", 2000)
p.fill("#vp-host textarea", "hello"); p.keyboard.press("Enter"); p.wait_for_selector("#vp-host .vh-assistant .vh-tools", timeout=20000)
q.check(f"name=Acme AI {stamp}" in p.locator("#vp-host .vh-assistant .vh-body").last.inner_text() and "Acme Corp" in fake.calls[-1]["system"] and "Keep answers short." in fake.calls[-1]["system"], "renamed assistant, organisation and house rules reach the prompt")
st2 = call("GET", "/status")["j"]; q.check(st2["name"] == f"Acme AI {stamp}", "status shows the new name")
call("POST", "/settings", {"enabled": False, "name": orig["name"], "organisation": orig["organisation"], "instructions": orig["instructions"], "webSearch": False})
r = call("POST", "/chat", {"message": "anyone there?"}); q.check(r["s"] == 400 and "switched off" in r["j"]["error"], "when switched off, chat says so")
call("POST", "/settings", {"enabled": True, "name": orig["name"], "organisation": orig["organisation"], "instructions": orig["instructions"], "webSearch": orig["webSearch"]})

# ---- web search flag reaches the model
call("POST", "/settings", {"enabled": True, "name": orig["name"], "organisation": orig["organisation"], "instructions": orig["instructions"], "webSearch": True})
call("POST", "/chat", {"message": "what is new in SQL Server?"}); q.check("tools" in fake.calls[-1] and fake.calls[-1]["tools"][0]["name"] == "web_search", "with web search on, the model gets the search tool")
call("POST", "/settings", {"enabled": True, "name": orig["name"], "organisation": orig["organisation"], "instructions": orig["instructions"], "webSearch": orig["webSearch"]})

# ---- who may do what
stamp2 = "qa.user" + stamp; V = stamp2 + "v"; Cc = stamp2 + "c"
q.visit("/Admin/Roles", 800)
rf = p.locator("form:has(button:has-text('Create role'))").last
role = "QA role " + stamp
rf.locator("[name=name]").fill(role); rf.locator("input[value='view.reports']").uncheck(); rf.locator("input[value='view.monitor']").check(); rf.locator("button:has-text('Create role')").click(); p.wait_for_load_state("networkidle")
q.visit("/Admin/Users", 800)
for name, rl in ((V, "Viewer"), (Cc, role)):
    f = p.locator("form:has(button:has-text('Create account'))").last
    f.locator("[name=userName]").fill(name); f.locator("[name=email]").fill(name + "@x.test"); f.locator("[name=role]").select_option(rl); f.locator("[name=password]").fill("Start-pass-1234")
    f.locator("button:has-text('Create account')").click(); p.wait_for_load_state("networkidle")
def as_user(name):
    c = q.browser.new_context(ignore_https_errors=True, bypass_csp=True); pg = c.new_page(); pg.goto(BASE + "/Login"); pg.fill("#Username", name); pg.fill("#pw", "Start-pass-1234"); pg.click("button.btn-primary"); pg.wait_for_load_state("networkidle"); return pg
api = lambda pg, m, u, b=None: pg.evaluate("([m,u,b]) => fetch('/api/vishai'+u,{method:m,credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:b?JSON.stringify(b):undefined}).then(r=>r.status)", [m, u, b])
v = as_user(V)
q.check(api(v, "GET", "/status") == 200 and api(v, "POST", "/chat", {"message": "hi from viewer"}) == 200, "a read-only viewer can ask VishAI")
q.check(api(v, "GET", "/knowledge") == 403 and api(v, "POST", "/knowledge/note", {"title": "x", "text": "y" * 40}) == 403 and api(v, "POST", "/memory", {"text": "hack"}) == 403 and api(v, "POST", "/settings", {"enabled": False, "name": "x", "organisation": "y", "webSearch": False}) == 403, "a viewer cannot read or change what VishAI knows")
r = v.evaluate("fetch('/api/vishai/chat',{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify({message:'remember that viewers can teach'})}).then(r=>r.json())")
q.check(r["kind"] == "denied", "a viewer's 'remember that…' is politely refused")
v.goto(BASE + "/VishAI"); v.wait_for_timeout(2000); q.check(v.locator("[data-teach]:not(.d-none)").count() == 0, "a viewer does not see the teaching tabs")
cu = as_user(Cc)
q.check(api(cu, "GET", "/status") == 403, "a custom role without the VishAI permission is refused")
cu.goto(BASE + "/Monitor"); cu.wait_for_timeout(2500); q.check(cu.locator("#vh-fab").count() == 0, "...and does not get the floating button")
# cross-user privacy
mine = call("GET", "/conversations")["j"]
q.check(api(v, "GET", "/conversations/%d" % mine[0]["id"]) == 404, "a person cannot open another person's chat")

# ---- cleanup
q.visit("/VishAI", 1500)
cleanup_vishai()
q.check(not [d for d in call("GET", "/knowledge")["j"] if d["title"].startswith("QA Zebra")], "QA knowledge removed")
q.visit("/Admin/Users", 800)
for n in (V, Cc):
    row = p.locator("tr", has=p.locator("td.fw-semibold", has_text=n)).first
    if row.count():
        row.locator("button:has-text('Manage')").click(); p.wait_for_timeout(400); p.once("dialog", lambda d: d.accept())
        p.locator("form[action*='Delete']:visible").first.locator("button").click(); p.wait_for_load_state("networkidle")
q.visit("/Admin/Roles", 800)
blk = p.locator("div.border-top", has_text="QA role")
if blk.count():
    blk.first.locator("button:has-text('Edit permissions')").click(); p.wait_for_timeout(400); p.once("dialog", lambda d: d.accept())
    blk.first.locator("form[action*='Delete'] button").click(); p.wait_for_load_state("networkidle")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
fake.stop(); q.finish()
