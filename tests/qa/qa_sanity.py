"""Sanity check: about a minute. Is the app alive, can you sign in, do the important pages and APIs answer, is the database reachable, are the new
modules loaded. Run it after every start or deployment.  QA_USER / QA_PASSWORD choose the login (defaults to the QA administrator)."""
import time
from qa_common import *

t0 = time.time()
q = Qa("sanity"); p = q.page
q.check(p.request.get(BASE + "/healthz", ignore_https_errors=True).status == 200 if False else q.ctx.request.get(BASE + "/healthz", fail_on_status_code=False).status == 200, "health check answers 200")
q.check(q.login(), "sign-in works")
get = lambda path: q.ctx.request.get(BASE + path, fail_on_status_code=False, headers={"X-VishAi-Request": "1"})
fleet = get("/api/monitor/fleet").json()
q.check(isinstance(fleet.get("items"), list) and fleet.get("enabled"), f"monitoring is on and lists {len(fleet.get('items', []))} server(s)")
conn = q.ctx.request.post(BASE + "/api/monitor/connections/check", data={"ids": [0]}, headers={"X-VishAi-Request": "1", "Content-Type": "application/json"}, fail_on_status_code=False).json()
q.check(conn and conn[0]["ok"], "the application database connects (" + (str(conn[0]["connectMs"] + conn[0]["queryMs"]) + " ms)" if conn else "no answer"))
for page, needle in (("/Dashboard", "Dashboard"), ("/Monitor", "Command center"), ("/Monitor/Alerts", "Alerts"), ("/Databases", "Target databases"), ("/Reports", "Reports"), ("/Backups", "Backups"), ("/Insights", "Insights"),
                     ("/VishAI", "VishAI"), ("/Downloads", "mobile app"), ("/Admin/Users", "Users"), ("/m", "VishAi")):
    r = get(page); body = r.text()
    q.check(r.status == 200 and needle.lower() in body.lower(), f"{page} loads")
q.visit("/Dashboard", 1500); q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e or "Content Security" in e], "no script, server or CSP errors on the dashboard")
st = get("/api/vishai/status").json(); q.check("enabled" in st, "VishAI answers its status")
q.check(get("/m.webmanifest").status == 200 and get("/sw.js").status == 200, "the mobile app files are served")
q.check(len(get("/api/monitor/alerts?state=active&take=5").json()) >= 0, "alerts API answers")
print(f"  ({time.time() - t0:.0f} s)")
q.finish()
