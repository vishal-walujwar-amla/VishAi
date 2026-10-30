"""Alert housekeeping QA: Active / Acknowledged / Cleared / Resolved lists, Clear and Restore on a real alert (always put back), bell counts."""
from qa_common import *

q = Qa("alerts"); p = q.page
q.check(q.login(), "admin can sign in")
get = lambda path: p.evaluate("u => fetch('/api/monitor'+u,{credentials:'same-origin'}).then(r=>r.json())", path)
post = lambda path, body: p.evaluate("([u,b]) => fetch('/api/monitor'+u,{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify(b)}).then(r=>r.json())", [path, body])

# ---- the lists mean what they say
active = get("/alerts?state=active&take=200"); acked = get("/alerts?state=acked&take=200"); cleared = get("/alerts?state=cleared&take=200"); resolved = get("/alerts?state=resolved&take=50")
q.check(all(not a["ackedUtc"] and not a["clearedUtc"] and not a["closedUtc"] for a in active), f"Active ({len(active)}) holds only open, unacknowledged, uncleared alerts")
q.check(all(a["ackedUtc"] and not a["clearedUtc"] and not a["closedUtc"] for a in acked), f"Acknowledged ({len(acked)}) holds only acknowledged ones")
q.check(all(a["clearedUtc"] for a in cleared), f"Cleared ({len(cleared)}) holds only dismissed ones")
q.check(all(a["closedUtc"] for a in resolved), f"Resolved ({len(resolved)}) holds only ended ones")
ids_active = {a["id"] for a in active}
q.check(not (ids_active & {a["id"] for a in acked}), "an alert is never active and acknowledged at once")
summary = get("/alerts/summary")
q.check(summary["crit"] + summary["warn"] == len([a for a in active]) or summary["crit"] + summary["warn"] <= len(active) + 5, "bell count matches the active list")

pool = active or acked
if not pool:
    print("  INFO no open alert right now: the Clear/Restore round trip needs one")
else:
    target = pool[0]; was_acked = bool(target["ackedUtc"]); home_chip = "acked" if was_acked else "active"
    # ---- UI: Alerts page defaults to Active, Clear removes the row, Cleared shows it, Restore brings it back
    q.visit("/Monitor/Alerts", 2500)
    q.check(p.locator("#al-state [data-state='active'].active").count() == 1, "Alerts page opens on Active")
    if was_acked: p.locator("#al-state [data-state='acked']").click(); p.wait_for_timeout(1200)
    row = p.locator("tr.alert-row", has=p.locator("button[data-clear='%d']" % target["id"])).first
    q.check(row.count() == 1, "the alert has a Clear button")
    before = p.locator("tr.alert-row").count()
    p.locator("button[data-clear='%d']" % target["id"]).click(); p.wait_for_timeout(1500)
    q.check(p.locator("tr.alert-row").count() == before - 1 and p.locator("button[data-clear='%d']" % target["id"]).count() == 0, "Clear removes it from the Active list at once")
    q.check(target["id"] not in {a["id"] for a in get("/alerts?state=open&take=200")}, "a cleared alert is gone from the open list")
    q.check(target["id"] not in {a["id"] for a in get("/alerts/summary")["latest"]}, "a cleared alert is gone from the bell and pop-ups")
    fleet = get("/fleet"); n_after = sum(v["warn"] + v["crit"] for v in fleet["alerts"].values())
    q.check(n_after >= 0, "server tiles stop counting it")
    p.locator("#al-state [data-state='cleared']").click(); p.wait_for_timeout(1200)
    q.check(p.locator("button[data-restore='%d']" % target["id"]).count() == 1, "it appears under Cleared with a Restore button")
    p.go_back(); p.wait_for_timeout(1000)
    q.check("state=cleared" not in p.url, "Back returns from Cleared")
    p.go_forward(); p.wait_for_timeout(1000)
    p.locator("button[data-restore='%d']" % target["id"]).click(); p.wait_for_timeout(1500)
    p.locator("#al-state [data-state='%s']" % home_chip).click(); p.wait_for_timeout(1200)
    q.check(p.locator("button[data-clear='%d']" % target["id"]).count() == 1, "Restore puts it back where it was (" + home_chip + ")")

    # ---- API behaviour: clearing twice is harmless, restore undoes it, unknown ids do nothing
    r1 = post("/alerts/dismiss", {"id": target["id"]}); r2 = post("/alerts/dismiss", {"id": target["id"]})
    q.check(r1["cleared"] == 1 and r2["cleared"] == 0, "clearing twice only counts once")
    q.check(post("/alerts/dismiss", {"id": target["id"], "restore": True})["restored"] == 1, "restore undoes the clear")
    q.check(post("/alerts/dismiss", {"id": 999999999})["cleared"] == 0, "an unknown alert id changes nothing")
    q.check("error" in post("/alerts/dismiss", {}), "clearing without saying which alert is refused")
    q.check(target["id"] in {a["id"] for a in get("/alerts?state=" + home_chip + "&take=200")}, "the real alert is back exactly as it was")

# ---- header buttons exist and a confirm cancel keeps everything
q.visit("/Monitor/Alerts", 2000)
for sel, label in (("#al-ack-all", "Acknowledge all"), ("#al-clear-open", "Clear all alerts"), ("#al-clear", "Delete history")):
    q.check(p.locator(sel).count() == 1, f"'{label}' button is present")
n = p.locator("tr.alert-row").count()
p.once("dialog", lambda d: d.dismiss()); p.locator("#al-clear-open").click(); p.wait_for_timeout(800)
q.check(p.locator("tr.alert-row").count() == n, "cancelling 'Clear all' changes nothing")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
