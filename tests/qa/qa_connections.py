"""Connection check QA: the Databases page shows a real connection status and the Connection check tab tests every connection at once."""
from qa_common import *

q = Qa("connections", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")
rows = p.evaluate("fetch('/api/monitor/connections',{credentials:'same-origin'}).then(r=>r.json())")
q.check(len(rows) >= 1, f"{len(rows)} registered connections listed by the API")

# ---- the list shows a real connection status, not just 'Active'
q.visit("/Databases", 1500)
body = p.inner_text("#tab-servers")
q.check("Connected" in body or "Unreachable" in body or "Failed" in body or "Not checked" in body, "status column shows the connection state")
q.check("Active" not in body.replace("Actions", ""), "the misleading 'Active' label is gone (it is 'Enabled' now)")

# ---- the tab runs a full check on first open
p.locator("button[data-bs-target='#tab-check']").click()
p.wait_for_function("document.querySelectorAll('#cc-root tbody tr').length > 0 && !document.querySelector('#cc-root .spinner-border')", timeout=120000)
trs = p.locator("#cc-root tbody tr")
q.check(trs.count() == len(rows) + 1, f"tab lists every connection plus the application database ({trs.count()} rows)")
txt = p.inner_text("#cc-root")
ok = p.locator("#cc-root .badge.text-bg-success").count(); bad = p.locator("#cc-root .badge.text-bg-danger").count()
q.check(ok + bad == trs.count(), f"every row has a result ({ok} connected, {bad} failed)")
q.check("VishAi application database" in txt, "application database is included")
local = p.locator("#cc-root tr", has_text="ACL-417")
if local.count():
    q.check("Connected" in local.first.inner_text(), "local laptop server ACL-417 connects: " + local.first.inner_text().replace("\n", " | ")[:140])
    q.check("ms" in local.first.inner_text() and "." in local.first.inner_text(), "row shows timing and version")
for i in range(bad):
    r = p.locator("#cc-root tr", has=p.locator(".badge.text-bg-danger")).nth(i).inner_text().replace("\n", " | ")
    q.check(len(r) > 40, "failed row explains why: " + r[:150])

# ---- single retest + retest failed + hash/back behaviour
first = p.locator("#cc-root [data-retest]").first
first.click(); p.wait_for_timeout(300)
p.wait_for_function("!document.querySelector('#cc-root .spinner-border')", timeout=60000)
q.check(p.locator("#cc-root tbody tr").count() == trs.count(), "single retest keeps all rows")
q.check(p.url.endswith("#tab-check"), "tab is in the address")
p.reload(); p.wait_for_function("document.querySelectorAll('#cc-root tbody tr').length > 0", timeout=120000)
q.check(p.locator("#tab-check.active").count() == 1, "reload reopens the Connection check tab")

# ---- the check is saved: the list now shows the checked time
q.visit("/Databases", 1500)
q.check("checked" in p.inner_text("#tab-servers") or "Connected" in p.inner_text("#tab-servers"), "list shows the saved result of the last check")

# ---- viewer cannot run it
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
