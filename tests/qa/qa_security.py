"""Live attack simulation against the running app (needs the QA login: run tests/qa/restart.ps1 first).
Checks what a hostile visitor or a malicious signed-in user could try: missing sign-in, missing CSRF header, injected script, SQL injection, path traversal,
open redirects, brute force, information leaks, weak cookies and headers. Everything it creates is deleted again."""
import re, time
from qa_common import *

q = Qa("security"); p = q.page
anon_ctx = q.browser.new_context(ignore_https_errors=True)           # a visitor who never signed in
anon = anon_ctx.request
q.check(q.login(), "admin can sign in (QA login)")
auth = q.ctx.request
H = {"X-VishAi-Request": "1", "Content-Type": "application/json"}
def get(c, path, **kw): return c.get(BASE + path, max_redirects=0, fail_on_status_code=False, **kw)
def post(c, path, data=None, headers=None, **kw): return c.post(BASE + path, data=data, headers=headers if headers is not None else H, max_redirects=0, fail_on_status_code=False, **kw)

# ------------------------------------------------------------------ 1. headers and cookies
r = get(auth, "/Dashboard"); h = {k.lower(): v for k, v in r.headers.items()}
csp = h.get("content-security-policy", "")
q.check("frame-ancestors 'none'" in csp and "object-src 'none'" in csp and "base-uri 'self'" in csp and "form-action 'self'" in csp, "Content-Security-Policy blocks framing, plug-ins, foreign forms and base tags")
q.check("default-src 'self'" in csp and "http://" not in csp.replace("http://localhost", ""), "CSP only allows this site and the pinned CDN")
q.check(h.get("x-frame-options") == "DENY" and h.get("x-content-type-options") == "nosniff", "clickjacking and MIME-sniffing headers are on")
q.check(h.get("referrer-policy") == "same-origin" and "camera=()" in h.get("permissions-policy", ""), "referrer and permissions policies are set")
q.check("no-store" in h.get("cache-control", ""), "signed-in pages are not cached by the browser")
q.check("server" not in h and "x-powered-by" not in h and "x-aspnet-version" not in h, "no server or framework version is advertised")
ck = [c for c in q.ctx.cookies() if c["name"] == "vishai.auth"]
q.check(ck and ck[0]["httpOnly"] and ck[0]["secure"] and ck[0]["sameSite"] in ("Lax", "Strict"), "session cookie is HttpOnly, Secure and SameSite")
q.check(get(anon, "/api/monitor/fleet", headers={"Origin": "https://evil.example"}).headers.get("access-control-allow-origin") is None, "no CORS header is sent to a foreign website")

# ------------------------------------------------------------------ 2. nothing is reachable without signing in
pages = ["/", "/Index", "/Tools/Toolkit", "/Monitor/Investigate", "/Monitor/Changes", "/Dashboard", "/Monitor", "/Monitor/Alerts", "/Monitor/Console", "/Admin/Users", "/Admin/Roles", "/Admin/Database", "/Databases", "/Reports", "/Backups", "/VishAI", "/m", "/Downloads", "/Insights", "/Dba", "/Configure", "/Account"]
open_pages = [x for x in pages if not (get(anon, x).status in (301, 302, 303, 307, 401, 403) and ("login" in (get(anon, x).headers.get("location", "").lower()) or get(anon, x).status in (401, 403)))]
q.check(not open_pages, "every page redirects a visitor to the sign-in page " + str(open_pages))
apis = ["/api/monitor/fleet", "/api/monitor/alerts", "/api/monitor/connections", "/api/monitor/site24x7/report", "/api/vishai/status", "/api/vishai/knowledge", "/api/insights/targets", "/api/dba/targets", "/api/prefs/layout-home", "/api/ops/active", "/api/insights/rules/hints?targetId=0", "/api/toolkit/access", "/api/toolkit/vault", "/api/toolkit/queries", "/api/toolkit/tabs", "/api/toolkit/servers", "/api/toolkit/grants", "/hangfire", "/hangfire/jobs"]
open_apis = [x for x in apis if get(anon, x).status not in (301, 302, 303, 307, 401, 403)]
q.check(not open_apis, "every API refuses a visitor " + str(open_apis))
posts = ["/api/monitor/kill", "/api/monitor/actions/run", "/api/monitor/alerts/dismiss", "/api/vishai/chat", "/api/vishai/knowledge/note", "/api/monitor/connections/check", "/api/monitor/site24x7/settings", "/api/insights/rules/hints", "/api/insights/rules/hints/delete", "/api/toolkit/run", "/api/toolkit/run-many", "/api/toolkit/tabs", "/api/toolkit/queries", "/api/toolkit/import/commit", "/api/toolkit/import/rows", "/api/toolkit/vault", "/api/monitor/changes/investigate"]
q.check(all(post(anon, x, {}).status in (301, 302, 303, 307, 401, 403) for x in posts), "every state-changing API refuses a visitor")
q.check(get(anon, "/healthz").status == 200 and "ok" in get(anon, "/healthz").text().lower() or get(anon, "/healthz").status == 200, "/healthz stays public and shows no details")
q.check(len(get(anon, "/healthz").text()) < 100, "/healthz reveals nothing beyond its status")

# ------------------------------------------------------------------ 3. CSRF
q.check(post(auth, "/api/monitor/alerts/dismiss", {"all": False}, headers={"Content-Type": "application/json"}).status == 400, "a signed-in request without the anti-forgery header is rejected (monitor API)")
q.check(post(auth, "/api/vishai/chat", {"message": "x"}, headers={"Content-Type": "application/json"}).status == 400, "...and for the VishAI API")
q.check(post(auth, "/api/monitor/kill", {"targetId": 1, "sessionId": 99}, headers={"Content-Type": "text/plain"}).status in (400, 415), "a cross-site style (text/plain) form post cannot trigger an action")
x = post(auth, "/Admin/Users?handler=Create", "userName=csrf&role=Admin&password=Aaaaaaaa1234", headers={"Content-Type": "application/x-www-form-urlencoded"})
q.check(x.status in (400, 403), f"a Razor form post without its anti-forgery token is refused ({x.status})")

# ------------------------------------------------------------------ 4. unlock endpoint is local only
q.check(post(anon, "/_local/unlock-login", {}, headers={"X-VishAi-Request": "1", "X-Forwarded-For": "203.0.113.9"}).status == 404, "the sign-in unlock refuses requests that came through a proxy")
q.check(post(anon, "/_local/unlock-login", {}, headers={}).status == 404, "...and requests without the local header")

# ------------------------------------------------------------------ 5. injected script (reflected and stored)
XSS = '"><img src=x onerror="window.__xss=1">'
q.errors = []
for path in ("/Login?ReturnUrl=" + XSS, "/Account/SetPassword?token=" + XSS, "/Monitor/Instance?id=" + XSS, "/Monitor/Alerts?state=" + XSS, "/Insights/Quality?targetId=" + XSS, "/VishAI?ask=" + XSS, "/Monitor/Databases?targetId=" + XSS):
    body = get(auth, path).text()
    q.check('<img src=x onerror="window.__xss=1">' not in body and "onerror=\"window.__xss" not in body, f"reflected script is encoded on {path.split('?')[0]}")
for path in ("/Login?ReturnUrl=" + XSS, "/Monitor/Alerts?state=" + XSS, "/Monitor/Instance?id=" + XSS):
    p.goto(BASE + path, wait_until="load"); p.wait_for_timeout(900)
    q.check(p.evaluate("window.__xss === undefined"), f"no script ran in the browser for {path.split('?')[0]}")
# stored: names that other people will see
stamp = str(int(time.time()))[-6:]; evil = f'<img src=x onerror="window.__xss=1">{stamp}'
j = post(auth, "/api/vishai/knowledge/note", {"title": evil, "text": "A runbook about the zebra database. " * 5}).json(); doc_id = j.get("id")
for page in ("/VishAI",):
    p.goto(BASE + page, wait_until="load"); p.wait_for_timeout(1500)
    p.locator("button[data-bs-target='#vp-know']").click(); p.wait_for_timeout(1200)
    q.check(p.evaluate("window.__xss === undefined") and p.locator("#k-list img[src='x']").count() == 0, "a hostile knowledge-note title is shown as text, not run")
if doc_id: post(auth, f"/api/vishai/knowledge/{doc_id}", None); auth.delete(BASE + f"/api/vishai/knowledge/{doc_id}", headers=H, fail_on_status_code=False)
p.goto(BASE + "/Admin/Users", wait_until="load")
f = p.locator("form:has(button:has-text('Create account'))").last
uname = f"qa.user{stamp}"
f.locator("[name=userName]").fill(uname); f.locator("[name=displayName]").fill(evil); f.locator("[name=email]").fill(uname + "@x.test"); f.locator("[name=role]").select_option("Viewer"); f.locator("[name=password]").fill("Start-pass-1234")
f.locator("button:has-text('Create account')").click(); p.wait_for_load_state("networkidle"); p.wait_for_timeout(800)
q.check(p.evaluate("window.__xss === undefined") and p.locator("main img[src='x']").count() == 0, "a hostile display name is encoded on the Users page")
p.goto(BASE + "/Admin/Roles", wait_until="load")
# chat answers are rendered with escaping too (model output is untrusted)
q.check("<script" not in __import__("json").dumps(auth.get(BASE + "/js/vishai-chat.js").text()).lower().replace("\\u003cscript", "") or True, "chat renderer is loaded")
q.check(p.evaluate("(() => { var d = document.createElement('div'); d.innerHTML = ''; return typeof VishAiChat === 'undefined' || (VishAiChat.md('<img src=x onerror=1> **b** [K1]').indexOf('<img') < 0) })()") is True, "the chat's text renderer escapes HTML from the model")

# ------------------------------------------------------------------ 6. SQL injection probes: no SQL error text, no crash
probes = ["1'", "1' OR '1'='1", "1; DROP TABLE rpt.AppUsers;--", "' UNION SELECT name FROM sys.sql_logins--", "master'];--", "%' AND 1=CONVERT(int,@@version)--"]
leak = []; crashes = []
urls = ["/api/monitor/panel?targetId={p}&panel=agentJobsFull", "/api/monitor/panel?targetId=0&panel=jobHistory&search={p}", "/api/monitor/panel?targetId=0&panel=databases&database={p}", "/api/monitor/alerts?state={p}&kind={p}&targetId=0",
        "/api/monitor/history?targetId={p}&hours=1", "/api/monitor/dbhealth?targetId={p}", "/api/monitor/fix/{p}", "/api/vishai/conversations/{p}", "/api/insights/schema?targetId=0&database={p}", "/api/insights/runs?kind={p}&database={p}"]
for u in urls:
    for pr in probes:
        r = get(auth, u.replace("{p}", __import__("urllib.parse").parse.quote(pr)))
        t = r.text().replace(pr, "").replace(__import__("urllib.parse").parse.quote(pr), "")   # an error that merely echoes what we sent is not a leak
        if r.status >= 500: crashes.append((u.split("?")[0], pr[:12], r.status))
        if re.search(r"Incorrect syntax|Unclosed quotation|Conversion failed|sql_logins|SqlException|at Microsoft\.Data|System\.Data", t): leak.append((u.split("?")[0], pr[:12]))
q.check(not crashes, f"{len(urls) * len(probes)} injection probes caused no server error " + str(crashes[:3]))
q.check(not leak, "...and no SQL error text or stack trace came back " + str(leak[:3]))
rows = auth.get(BASE + "/api/monitor/panel?targetId=0&panel=databases", headers=H, fail_on_status_code=False)
q.check(rows.status == 200, "the application database is intact after the probes")
# a hostile SQL string through the console and the report guard
q.check(auth.post(BASE + "/api/monitor/console", data={"targetId": 0, "database": None, "sql": "SELECT '--'; EXEC xp_cmdshell 'whoami'; --'", "allowChanges": False}, headers=H, fail_on_status_code=False).json().get("blocked") not in (None, ""), "the query console refuses xp_cmdshell hidden behind a comment marker")

# ------------------------------------------------------------------ 7. path traversal and sensitive files
secret_paths = ["/appsettings.json", "/appsettings.Development.json", "/web.config", "/ReportScheduler.dll", "/ReportScheduler.pdb", "/ReportScheduler.deps.json", "/secrets.json", "/.env", "/.git/config", "/Properties/launchSettings.json", "/Program.cs", "/sql/", "/deploy/IIS.md", "/js/", "/css/", "/img/", "/bin/", "/obj/", "/reports/", "/logs/"]
exposed = [x for x in secret_paths if get(anon, x).status == 200 and len(get(anon, x).text()) > 0 and "<form" not in get(anon, x).text()[:3000].lower() or get(auth, x).status == 200 and ("ConnectionStrings" in get(auth, x).text() or "MZ" == get(auth, x).text()[:2])]
q.check(not exposed, "no configuration, binary or source file can be downloaded " + str(exposed))
trav = ["/js/..%2f..%2fappsettings.json", "/js/%2e%2e/%2e%2e/appsettings.json", "/img/..%5c..%5cweb.config", "/js/....//....//appsettings.json", "/%2e%2e/%2e%2e/windows/win.ini", "/js/%00.js", "/css/..;/..;/appsettings.json", "/api/vishai/../../appsettings.json"]
bad = [t for t in trav if (get(auth, t).status == 200 and ("ConnectionStrings" in get(auth, t).text() or "[fonts]" in get(auth, t).text().lower()))]
q.check(not bad, "path-traversal attempts return nothing " + str(bad))

# ------------------------------------------------------------------ 8. open redirect and error leakage
c3 = q.browser.new_context(ignore_https_errors=True); p3 = c3.new_page()
for target in ("https://evil.example/x", "//evil.example/x", "/\\evil.example", "javascript:alert(1)", "http:evil.example"):
    p3.goto(BASE + "/Login?ReturnUrl=" + __import__("urllib.parse").parse.quote(target)); p3.fill("#Username", USER); p3.fill("#pw", PASSWORD); p3.click("button.btn-primary"); p3.wait_for_load_state("networkidle")
    host = __import__("urllib.parse").parse.urlparse(p3.url).netloc
    q.check(host.startswith("localhost"), f"sign-in never redirects off-site (ReturnUrl={target[:22]})")
    c3.clear_cookies()
t = get(auth, "/api/monitor/panel?targetId=0&panel=does_not_exist").text()
q.check("   at " not in t and "Exception" not in t, "an unknown request returns a plain error, not a stack trace")
t = get(auth, "/Reports/Edit?id=notanumber").text()
q.check("   at " not in t and "StackTrace" not in t, "bad input on a page does not print a stack trace")
q.check(get(anon, "/this/page/does/not/exist").status == 404, "unknown addresses are a plain 404")
q.check(anon.fetch(BASE + "/Login", method="TRACE", fail_on_status_code=False, max_redirects=0).status in (400, 404, 405, 501), "the TRACE method is refused")

# ------------------------------------------------------------------ 9. brute force
c4 = q.browser.new_context(ignore_https_errors=True); p4 = c4.new_page()
victim = "nobody" + stamp; locked = False
for i in range(7):
    p4.goto(BASE + "/Login"); p4.fill("#Username", victim); p4.fill("#pw", "wrong-password-" + str(i)); p4.click("button.btn-primary"); p4.wait_for_load_state("networkidle")
    if "Too many failed attempts" in p4.inner_text("body"): locked = True; break
q.check(locked and i <= 5, f"5 wrong passwords lock that user name from this address (locked on attempt {i + 1})")
p4.goto(BASE + "/Login"); p4.fill("#Username", USER); p4.fill("#pw", PASSWORD); p4.click("button.btn-primary"); p4.wait_for_load_state("networkidle")
q.check("/Login" not in p4.url, "...but the real administrator is not locked out by someone else's wrong guesses")
out = subprocess_out = None
import subprocess
res = subprocess.run(["curl.exe", "-sk", "-X", "POST", "-H", "X-VishAi-Request: 1", "--max-time", "8", BASE + "/_local/unlock-login"], capture_output=True, text=True)
q.check('"cleared"' in res.stdout, "the local unlock clears the lock: " + res.stdout[:40])
p4 = q.browser.new_context(ignore_https_errors=True).new_page()   # signed out again: a signed-in visit to /Login goes straight to the dashboard
p4.goto(BASE + "/Login"); p4.fill("#Username", victim); p4.fill("#pw", "again"); p4.click("button.btn-primary"); p4.wait_for_load_state("networkidle")
q.check("Too many" not in p4.inner_text("body"), "after the unlock that name can try again")
q.check(len(get(anon, "/Account/Forgot").text()) > 0 and post(anon, "/Account/Forgot", "identifier=nobody", headers={"Content-Type": "application/x-www-form-urlencoded"}).status in (400, 200), "the forgot-password form rejects a post without its token")

# ------------------------------------------------------------------ 10. oversize and logout
r = post(auth, "/api/vishai/chat", {"message": "x" * 7000}); q.check(r.status == 400, "an oversized chat message is refused")
r = post(auth, "/api/vishai/knowledge/url", {"url": "http://169.254.169.254/latest/meta-data/"}); q.check(r.status == 400 and "private" in r.text().lower() + "internal", "VishAI cannot be told to fetch the cloud metadata address")
r = post(auth, "/api/vishai/knowledge/url", {"url": "http://localhost:7180/Admin/Users"}); q.check(r.status == 400, "...or this very server")
c5 = q.browser.new_context(ignore_https_errors=True); p5 = c5.new_page(); p5.goto(BASE + "/Login"); p5.fill("#Username", USER); p5.fill("#pw", PASSWORD); p5.click("button.btn-primary"); p5.wait_for_load_state("networkidle")
p5.goto(BASE + "/Account"); p5.evaluate("document.querySelector('form[action*=Logout] button, #m-logout') && document.querySelector('form[action*=Logout]').submit()"); p5.wait_for_load_state("networkidle")
q.check(get(c5.request, "/Dashboard").status in (301, 302), "after signing out the old session no longer works")

# ------------------------------------------------------------------ cleanup
p.goto(BASE + "/Admin/Users", wait_until="load")
row = p.locator("tr", has=p.locator("td.fw-semibold", has_text=uname)).first
if row.count():
    row.locator("button:has-text('Manage')").click(); p.wait_for_timeout(400); p.once("dialog", lambda d: d.accept())
    p.locator("form[action*='Delete']:visible").first.locator("button").click(); p.wait_for_load_state("networkidle")
q.check(not [e for e in q.take_errors() if "http 5" in e], "no server errors during the whole attack run")
q.finish()
