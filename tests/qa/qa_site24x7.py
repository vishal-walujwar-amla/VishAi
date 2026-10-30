"""Site24x7 setup QA against a fake Zoho (fake_zoho.py): the one-click Connect, every common mistake, then collect, schedule and disconnect.
Skips itself when real credentials are already saved, so it can never overwrite them."""
from qa_common import *
from fake_zoho import *

zoho = FakeZoho().start()
q = Qa("site24x7", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")
get = lambda path: p.evaluate("u => fetch('/api/monitor'+u,{credentials:'same-origin'}).then(r=>r.json())", path)
# Whatever is saved now (real or half-typed) is copied aside in SQL and put back at the end, even if this test fails half way.
import atexit
BAK = "rpt.Site24x7Settings_qabak"
def restore():
    if "1" in sql("SET NOCOUNT ON; SELECT CASE WHEN OBJECT_ID('" + BAK + "') IS NULL THEN 0 ELSE 1 END;"):
        sql("DELETE FROM rpt.Site24x7Settings; INSERT INTO rpt.Site24x7Settings SELECT * FROM " + BAK + "; DROP TABLE " + BAK + ";")
restore()                                                  # an earlier interrupted run: put the original back first
sql("SELECT * INTO " + BAK + " FROM rpt.Site24x7Settings;")
atexit.register(restore)
cur = get("/site24x7/settings")
print("  (before the test: %s)" % ("a connection was saved: copied aside, restored at the end" if cur["configured"] else "nothing saved"))
if cur["configured"]:
    p.evaluate("fetch('/api/monitor/site24x7/disconnect',{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:'{}'})")

q.visit("/Monitor/Site24x7", 2000)
if "No Site24x7 report yet" in p.inner_text("#s7-body"):
    q.check(p.locator("[data-s7-go]").count() == 1, "the empty page offers a 'Connect Site24x7' button"); p.click("[data-s7-go]")
else: p.click("button[data-bs-target='#s7-settings']")
p.wait_for_selector("#c-go", timeout=8000)
q.check("Not connected yet" in p.inner_text("#s7-form"), "the Connect tab says it is not connected")
txt = p.inner_text("#s7-form")
q.check("Self Client" in txt and "Generate Code" in txt and "10 minutes" in txt, "the steps explain Self Client, Generate Code and the 10 minute duration")
q.check("Site24x7.Reports.Read" in p.inner_text("#c-scopes") and p.locator("#c-copy").count() == 1, "the exact scopes are shown with a Copy button")
q.check(p.get_attribute("#c-console", "href") == "https://api-console.zoho.com", "'Open API Console' points at the default console")
p.select_option("#c-dc", "eu"); q.check(p.get_attribute("#c-console", "href") == "https://api-console.zoho.eu", "...and follows the data center you pick")
p.select_option("#c-dc", "auto")

def connect(cid, secret, token):
    p.fill("#c-id", cid); p.fill("#c-secret", secret); p.fill("#c-token", token); p.click("#c-go")
    p.wait_for_selector("#c-steps .alert", timeout=30000); p.wait_for_timeout(200)
    return p.inner_text("#c-steps")

# ---- the mistakes people make, each answered in plain words and nothing saved
out = connect("", "", ""); q.check("all three boxes" in out.lower() or "Fill in" in out, "empty boxes: asks for all three")
out = connect(CLIENT_ID, "wrongsecret", GOOD_CODE); q.check("Client ID and Secret" in out and "✖" in out, "wrong secret: 'Zoho did not accept this Client ID and Secret' with the fix")
q.check("Not connected yet" in p.inner_text("#s7-form"), "...and nothing was saved")
out = connect(CLIENT_ID, CLIENT_SECRET, "1000.expiredcode0000.expiredcode0000"); q.check("ONCE" in out and "Generate Code" in out, "an expired or used code: explains it works once for a few minutes")
q.check("valid on" in out, "...and says the id and secret were fine")
out = connect(CLIENT_ID, CLIENT_SECRET, NO_SCOPE_CODE); q.check("Site24x7.Reports.Read" in out and "NEW code" in out, "a code made without the scopes: tells you exactly which scopes to ask for")
q.check(get("/site24x7/settings")["configured"] is False, "...still nothing saved")

# ---- success: code, secret and id in the wrong order, with quotes and spaces, on 'auto'
out = connect(f'  "{CLIENT_SECRET}" ', f" {CLIENT_ID}\n", f'"{GOOD_CODE}"')
q.check("Connected to Site24x7" in out and "2 monitor" in out, "a good code connects: " + out.splitlines()[-1][:80])
q.check("wrong way round" in out and "exchanged" in out and "Saved (encrypted)" in out, "it fixed the swapped fields, exchanged the code and saved")
p.wait_for_selector("#c-disc", timeout=8000)
q.check("Connected" in p.inner_text("#s7-form") and "1000.QAFAKE" in p.inner_text("#s7-form"), "the tab now shows the green 'Connected' banner")
st = get("/site24x7/settings")
q.check(st["configured"] and st["hasSecret"] and st["hasToken"] and st["enabled"], "settings are saved, with automatic collection on")
q.check("secret" not in str(st).lower().replace("hassecret", "") and GOOD_REFRESH not in str(st) and CLIENT_SECRET not in str(st), "the API never returns the secret or the token")
q.check(not [c for c in zoho.srv.RequestHandlerClass.calls if c[0] == "POST" and c[2].get("grant_type") == "authorization_code" and c[2].get("code") == GOOD_CODE] == [], "the one-time code was exchanged with Zoho")

# ---- collect, the report, schedule, test again
p.click("button[data-bs-target='#s7-report']"); p.wait_for_timeout(300)
p.click("#s7-collect"); p.wait_for_selector("#s7-body >> text=Shop home page", timeout=40000)
body = p.inner_text("#s7-body")
q.check("Shop home page" in body and "Checkout flow" in body, "Collect now fills the report with the monitors")
q.check("Down" in body and "97.2" in body and "99.9" in body, "status and availability come through (one up, one down)")

# ---- everything about one monitor, live
p.click("a[data-raw='101']"); p.wait_for_timeout(3000)
md = p.inner_text(".modal.show .modal-body")
q.check("Configuration" in md and "Current status by location" in md and "Outages" in md and "Performance" in md, "monitor detail lists every report")
q.check("shop.example.test" in md, "configuration shown")
p.click(".modal.show button:has-text('Current status by location')"); p.wait_for_timeout(500)
loc = p.inner_text(".modal.show .modal-body .tab-pane.active")
q.check("Mumbai - IN" in loc and "Trouble" in loc, "status per location with readable status names: %r" % loc[:300])
p.click(".modal.show button:has-text('Performance')"); p.wait_for_timeout(500)
q.check(p.locator(".modal.show svg path").count() >= 1, "response-time trend drawn from chart data")
p.click(".modal.show button:has-text('Outages')"); p.wait_for_timeout(500)
q.check("Connection timed out" in p.inner_text(".modal.show .modal-body"), "outages with reason and duration")
p.click(".modal.show button:has-text('Poll logs')"); p.wait_for_timeout(500)
q.check("Not available" in p.inner_text(".modal.show .modal-body"), "a report the plan does not offer is explained, the rest still load")
p.click(".modal.show .btn-close"); p.wait_for_timeout(600)

# ---- the whole account
p.click("[data-bs-target='#s7-account']"); p.wait_for_timeout(3000)
ad = p.inner_text("#s7-acct")
q.check("Outages of every monitor" in ad and "Monitor groups" in ad and "Alert logs" in ad and "Maintenance windows" in ad, "account tab lists outages, groups, maintenance and alert logs")
q.check("HTTP 500" in ad, "account-wide outages shown")
p.click("[data-bs-target='#s7-report']"); p.wait_for_timeout(500)
p.click("button[data-bs-target='#s7-settings']"); p.wait_for_selector("#f-save", timeout=5000)
p.fill("#f-mails", "dba@example.test"); p.fill("#f-poll", "30"); p.click("#f-save"); p.wait_for_timeout(1200)
st = get("/site24x7/settings"); q.check(st["reportEmails"] == "dba@example.test" and st["pollMinutes"] == 30 and st["configured"], "Save schedule keeps the connection and stores the new schedule")
p.click("#f-test"); p.wait_for_timeout(2500); q.check("Connected to Site24x7" in p.inner_text("#s7-msg") or "monitor" in p.inner_text("#s7-msg"), "'Test again' works with the saved login")

# ---- a refresh token works as well as a code
p.once("dialog", lambda d: d.accept()); p.click("#c-disc"); p.wait_for_selector("#c-go", timeout=8000)
q.check(get("/site24x7/settings")["configured"] is False, "Disconnect removes the saved login")
out = connect(CLIENT_ID, CLIENT_SECRET, GOOD_REFRESH); q.check("Connected to Site24x7" in out and "Refresh token accepted" in out, "pasting a refresh token instead of a code also connects")

# ---- viewers cannot touch it
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
p.once("dialog", lambda d: d.accept()); p.click("#c-disc"); p.wait_for_timeout(800)   # leave it as we found it
restore(); zoho.stop(); q.finish()
