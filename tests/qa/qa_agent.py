"""SQL Agent QA on the local server (ACL-417, changes allowed): create a throwaway job through the UI, see it, open History, survive the auto refresh, delete it.
The system jobs of the server are never started."""
import time
from qa_common import *

q = Qa("agent"); p = q.page
q.check(q.login(), "admin can sign in")
fleet = p.evaluate("fetch('/api/monitor/fleet',{credentials:'same-origin'}).then(r=>r.json())")
local = wait_local(p)
sid = local["id"]
CHANGES = p.evaluate("id => fetch('/api/monitor/actions?targetId='+id,{credentials:'same-origin'}).then(r=>r.json())", sid)["allowChanges"]
print("  (changes allowed on the local server: %s%s)" % (CHANGES, "" if CHANGES else " -> create/delete are checked as previews only"))
JOB = "QA throwaway " + str(int(time.time()))[-6:]

# every non-Azure server answers the jobs panel (or says clearly why not)
bad = []
for s in fleet["items"]:
    if s.get("platform") == "Azure SQL Database": continue
    r = p.evaluate("id => fetch('/api/monitor/panel?targetId='+id+'&panel=agentJobsFull',{credentials:'same-origin'}).then(r=>r.json())", s["id"])
    if r.get("error"): bad.append((s["name"][:25], r["error"][:90]))
# remote servers sit behind a VPN that is sometimes slow: report them, but only the local server must answer
local_bad = [b for b in bad if local["name"].startswith(b[0][:20])]
q.check(not local_bad, "agent jobs panel answers for the local server")
print(f"  INFO {len(bad)} remote server(s) did not answer the jobs panel this time (network): {[b[0][:14] for b in bad][:6]}" if bad else "  INFO all servers answered the jobs panel")


def run_dialog(timeout=40000):
    p.wait_for_selector("#am-reviewed", timeout=40000)
    p.locator("#am-reviewed").check()
    if p.locator("#am-typed").count():                      # disruptive actions ask for the server name
        p.fill("#am-typed", p.locator("#am-gate code").first.inner_text())
    p.wait_for_function("!document.querySelector('#am-run').disabled", timeout=8000)
    p.locator("#am-run").click()
    p.wait_for_function("document.querySelector('#am-warn .status-badge') && /Succeeded|Failed/.test(document.querySelector('#am-warn .status-badge').innerText)", timeout=timeout)
    return p.inner_text("#am-warn")

q.visit(f"/Monitor/Agents?targetId={sid}", 2500)
q.check(p.locator("#ag-new").count() == 1, "admin sees the + New job button")
q.check("Could not" not in p.locator("#ag-view").inner_text(), "agent page shows no 'could not reach' error")

# ---- create a job through the dialog
p.locator("#ag-new").click(); p.wait_for_selector("#af-job", timeout=40000)
p.fill("#af-job", JOB); p.fill("#af-description", "created by QA, safe to delete")
p.fill("#af-command", "SELECT 1;\nSELECT 2;")
p.select_option("#af-schedule", "Daily"); p.fill("#af-start_time", "03:30")
p.wait_for_timeout(1500)
sql = p.inner_text("#am-sql")
q.check("sp_add_job" in sql and "sp_add_jobstep" in sql and "sp_add_jobschedule" in sql and "sp_add_jobserver" in sql, "preview shows the four msdb calls")
q.check("@freq_type = 4" in sql and "@active_start_time = 33000" in sql, "daily 03:30 schedule is translated correctly")
if CHANGES:
    res = run_dialog()
    q.check("Succeeded" in res, "create action completes: " + res[:120].replace(chr(10), " "))
else:
    q.check("Changes are off" in p.inner_text("#am-gate") and p.locator("#am-run").is_disabled(), "with changes switched off the dialog previews but cannot run")
p.keyboard.press("Escape"); p.wait_for_timeout(2500)

# ---- the job is listed, History opens and stays open across a refresh
p.reload(); p.wait_for_timeout(3000)
row = p.locator("tr", has=p.locator("div.fw-semibold", has_text=JOB)).first
if not CHANGES: row = p.locator("tr", has=p.locator("div.fw-semibold", has_text="syspolicy_purge_history")).first   # nothing was created: use an existing job
q.check(row.count() == 1, "job is listed")
q.check("schedule" in row.inner_text().lower() or "daily" in row.inner_text().lower() or "purge" in row.inner_text().lower(), "job shows its schedule")
row.locator("[data-hist]").click(); p.wait_for_timeout(2500)
hist = p.locator(f"tr[data-histrow]:not(.d-none)")
q.check(hist.count() == 1 and len(hist.first.inner_text().strip()) > 10, "History opens and says something: " + hist.first.inner_text().strip()[:90].replace("\n", " "))
p.locator("#ag-refresh").click(); p.wait_for_timeout(3000)
q.check(p.locator("tr[data-histrow]:not(.d-none)").count() == 1, "History stays open after a refresh")
sysrow = p.locator("tr", has=p.locator("div.fw-semibold", has_text="syspolicy_purge_history")).first
if CHANGES and sysrow.count():   # with changes off the first history already was this job
    sysrow.locator("[data-hist]").click(); p.wait_for_timeout(2500)
    q.check("Succeeded" in p.locator("tr[data-histrow]:not(.d-none)").last.inner_text(), "History of a job that has run lists its runs")

# ---- failure keeps the data: break the next request, the table must stay
p.route("**/api/monitor/panel?*agentJobsFull*", lambda route: route.fulfill(status=200, content_type="application/json", body='{"panel":"agentJobsFull","error":"Could not reach the server (no answer)."}'))
p.locator("#ag-refresh").click(); p.wait_for_timeout(2000)
q.check(p.locator("[data-hist]").count() >= 1 and "Retry" in p.locator("#ag-view").inner_text(), "a failed refresh keeps the table and offers Retry")
p.unroute("**/api/monitor/panel?*agentJobsFull*")
p.locator("#ag-retry").first.click(); p.wait_for_timeout(2500)
q.check("Retry now" not in p.locator("#ag-view").inner_text(), "Retry recovers")

# ---- delete the throwaway job(s) through the UI (also clears leftovers from interrupted runs)
first = True
while CHANGES:
    row = p.locator("tr", has=p.locator("div.fw-semibold", has_text="QA throwaway")).first
    if row.count() == 0: break
    row.locator("button:has-text('Delete')").click(); p.wait_for_selector("#am-sql", timeout=40000); p.wait_for_timeout(1200)
    if first: q.check("sp_delete_job" in p.inner_text("#am-sql"), "delete preview shows sp_delete_job"); first = False
    res = run_dialog()
    q.check("Succeeded" in res, "delete action completes")
    p.keyboard.press("Escape"); p.wait_for_timeout(1500); p.reload(); p.wait_for_timeout(2500)
q.check(not CHANGES or p.locator("div.fw-semibold", has_text="QA throwaway").count() == 0, "throwaway job(s) removed")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
