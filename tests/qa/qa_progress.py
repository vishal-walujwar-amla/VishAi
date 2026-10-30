"""VishAI progress QA: anything slow shows a card with what it is doing, the time spent and the time left; background jobs show up without being asked."""
import json, time
from qa_common import *

q = Qa("progress", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")
H = "{'X-VishAi-Request':'1','Content-Type':'application/json'}"
call = lambda method, path, body=None: p.evaluate("([m,u,b]) => fetch(u,{method:m,credentials:'same-origin',headers:" + H + ",body:b?JSON.stringify(b):undefined}).then(async r=>({status:r.status,json:await r.json().catch(()=>null)}))", [method, path, body])

# the time-left rule in the browser is the server's rule
rules = p.evaluate("() => { const e = window.VAProgress.eta; return [e(10000, 40000, null), e(60000, 40000, null), e(30000, null, 50), e(5000, null, null), window.VAProgress.clock(65000), window.VAProgress.median([10,20,30,1000,40])]; }")
q.check(rules[0]["rem"] == 30000 and rules[1]["over"] and rules[1]["rem"] is None and rules[2]["rem"] == 30000 and rules[3]["rem"] is None, "the browser's time-left rule matches the server's")
q.check(rules[4] == "1:05" and rules[5] == 30, "clock and typical-time helpers work")

q.visit("/Tools/Toolkit", 2500)
p.evaluate("localStorage.removeItem('va-op-history')")
p.locator("#tk-srv-list input[data-ref='m:0']").check()
SLOW = "WAITFOR DELAY '00:00:05'; SELECT 1 AS done"
p.fill("#tk-sql", SLOW); p.click("#tk-run")

# first time: a card appears once the request has run for a moment, with no estimate yet
p.wait_for_selector(".vp-card", timeout=8000); p.wait_for_timeout(900)
t1 = p.inner_text(".vp-card .vp-time"); title = p.inner_text(".vp-card .vp-title"); msg = p.inner_text(".vp-card .vp-msg")
q.check("VishAI" in title and "Running your statement" in title, "a VishAI card names the operation: " + title)
q.check("Elapsed" in t1 and ("no estimate yet" in t1 or "left" in t1), "the card says the time so far, and the time left once the server has seen this kind of run before: " + t1)
q.check("executing" in msg.lower() or "server" in msg.lower(), "and what is happening: " + msg[:70])
ops = call("GET", "/api/ops/active")["json"]
q.check(any(o["kind"] == "query" and o["state"] == "running" for o in ops), "the server also lists it as running (other tabs and refreshes can see it)")
p.wait_for_selector(".vp-card.vp-done", timeout=20000)
q.check("Done in 0:0" in p.inner_text(".vp-card .vp-time"), "when it ends the card says how long it took: " + p.inner_text(".vp-card .vp-time"))
hist = json.loads(p.evaluate("localStorage.getItem('va-op-history')") or "{}")
q.check(any(k.startswith("toolkit-run") and 4000 < v[-1] < 12000 for k, v in hist.items()), "the duration was remembered for next time")
p.wait_for_selector(".vp-card", state="detached", timeout=10000)
q.check(p.locator(".vp-card").count() == 0, "the finished card goes away by itself")

# second time: an estimate and the time left
p.click("#tk-run"); p.wait_for_selector(".vp-card", timeout=8000); p.wait_for_timeout(900)
t2 = p.inner_text(".vp-card .vp-time")
q.check("left" in t2 and "usually 0:0" in t2, "the second run estimates the time left from the first: " + t2)
bar = p.evaluate("document.querySelector('.vp-card .vp-bar > i').style.width"); q.check(bar not in ("", "0px"), "and the bar is determinate: " + bar)
p.wait_for_selector(".vp-card.vp-done", timeout=20000); p.wait_for_selector(".vp-card", state="detached", timeout=10000)

# a card can be hidden
p.click("#tk-run"); p.wait_for_selector(".vp-card", timeout=8000); p.click(".vp-card .vp-x"); p.wait_for_timeout(300)
q.check(p.locator(".vp-card:visible").count() == 0, "a card can be dismissed while the work carries on")
p.wait_for_function("document.querySelector('#tk-out .card-header') !== null", timeout=20000)

# server-reported steps: the one-click investigation says which check it is on
q.visit("/Monitor/Investigate", 2500); p.wait_for_function("document.querySelector('#iv-db') && document.querySelector('#iv-db').value", timeout=30000); p.select_option("#iv-target", "0"); p.wait_for_timeout(2500)
p.click("[data-iv-range='1']"); p.uncheck("#iv-data"); p.click("#iv-run")
seen = set(); step_seen = False
end = time.time() + 120
while time.time() < end and p.locator("#iv-out .iv-verdict").count() == 0:
    if p.locator(".vp-card .vp-msg").count():
        m = p.inner_text(".vp-card .vp-msg"); seen.add(m)
        if "…" in m and m != "Working…": step_seen = True
    p.wait_for_timeout(250)
q.check(step_seen, "the investigation card names the check it is running: " + "; ".join(sorted(seen))[:160])

# a background job: starting it from any page makes a card appear (with a queue message first), and it follows the scan to the end
q.visit("/Dashboard", 2500)
r = p.evaluate("fetch('/api/insights/runs/start',{method:'POST',credentials:'same-origin',headers:" + H + ",body:JSON.stringify({kind:'quality',targetId:0,database:null})}).then(async r=>({status:r.status,json:await r.json()}))")
q.check(r["status"] == 200, "a data quality scan is queued")
run_id = r["json"].get("Id") or r["json"].get("id")
p.wait_for_selector(".vp-card", timeout=20000)
card = p.inner_text(".vp-card")
q.check("Data quality scan" in card and "VishAI" in card, "the job's card appears without anyone asking for it: " + card.replace("\n", " | ")[:140])
msgs = set(); end = time.time() + 150
while time.time() < end:
    if p.locator(".vp-card .vp-msg").count(): msgs.add(p.inner_text(".vp-card .vp-msg"))
    if p.locator(".vp-card.vp-done").count(): break
    p.wait_for_timeout(300)
q.check(any(("Checking" in m or "Connecting" in m or "Looking" in m or "Scoring" in m or "Waiting" in m or "Running" in m) for m in msgs), "its status text follows the scan: " + "; ".join(sorted(msgs))[:200])
q.check(p.locator(".vp-card.vp-done").count() >= 1, "it finishes with a Done card")
q.check(p.locator(".vp-card").count() <= 2, "and there is one card for it, not a pile")
op = [o for o in call("GET", "/api/ops/active")["json"] if o["id"] == f"insight:{run_id}" and o["state"] == "running"]
q.check(not op, "the job is no longer listed as running when the run ends")
call("POST", "/api/insights/runs/delete", {"id": run_id})
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
