"""Data Migration QA: records by business key, schema, row counts with a clean-up script, module diagram, module editor, layout.
Needs the app running on LocalDB (python qa_migration_env.py up creates the scratch databases MigQaSrc and MigQaDst and the app database; python qa_migration_env.py down removes them)."""
import subprocess, sys
from qa_common import *

q = Qa("migration", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")
errors = []

def pick(side, db):
    p.select_option(f"#mg-{side}-srv", "m:0")
    p.wait_for_function(f"document.querySelector('#mg-{side}-db').options.length > 1", timeout=20000)
    p.select_option(f"#mg-{side}-db", db)

q.visit("/Migration/Compare", 2500)
q.check("Compare databases" in p.inner_text("h3"), "the page opens")
q.check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), "no sideways scrolling at 1500 px")
pick("s", "MigQaSrc"); pick("d", "MigQaDst")

# ---- records
p.select_option("#mg-mod", label="Znode · Users")
p.click("#mg-run"); p.wait_for_selector("#mg-rec-out .mg-ent", timeout=60000)
txt = p.inner_text("#mg-rec-out")
users = p.locator("#mg-rec-out .mg-ent", has_text="Users").first.inner_text()
q.check("2 new in source" in users and "1 different" in users, "users: new and different found by user name: " + users.replace("\n", " ")[:160])
q.check("matched by UserName" in users, "the business key is shown")
p.locator("#mg-rec-out details summary", has_text="different").first.click()
q.check("Email" in p.locator("#mg-rec-out").inner_text(), "the changed column is named")
q.check("bob@x.com" in p.inner_text("#mg-rec-out") and "bob@other.com" in p.inner_text("#mg-rec-out"), "source and destination values are shown")
addr = p.locator("#mg-rec-out .mg-ent", has_text="User addresses").first.inner_text()
q.check("2 new in source" in addr and "1 identical" in addr and "row content" in addr, "addresses follow their user by name: " + addr.replace("\n", " ")[:170])
p.locator("#mg-rec-out button[data-script='insert']").first.click()
p.wait_for_function("document.getElementById('mg-script-text').value.indexOf('INSERT INTO') >= 0", timeout=60000)
sc = p.input_value("#mg-script-text")
q.check("INSERT INTO [dbo].[ZnodeUser]" in sc and "-- COMMIT TRANSACTION;" in sc and "O''Brien" in sc, "the insert script is escaped and does not commit by itself")
q.check("not run" in p.inner_text("#mg-script-modal") or "does not run" in p.inner_text("#mg-script-modal"), "the dialog says the tool does not run it")
p.click("#mg-script-modal .btn-close"); p.wait_for_timeout(700)

# a module whose tables are not there is skipped with a reason, never a wrong result
p.select_option("#mg-mod", label="Znode · Catalog"); p.click("#mg-run"); p.wait_for_selector("#mg-rec-out .mg-ent.is-bad, #mg-rec-out .mg-ent:has-text('Skipped')", timeout=60000)
q.check("Skipped" in p.inner_text("#mg-rec-out") and "not found" in p.inner_text("#mg-rec-out"), "a table that does not exist is skipped with a reason")

# ---- schema
p.click("button[data-bs-target='#mg-schema']"); p.click("#mg-schema-run")
p.wait_for_selector("#mg-schema-rows table tbody tr", timeout=60000)
st = p.inner_text("#mg-schema-out")
q.check("ZnodeUser.Extra" in st and "GetUser" in st, "a new column and a procedure only in the destination are listed")
p.fill("#mg-schema-filter", "GetUser"); p.wait_for_timeout(400)
q.check(p.locator("#mg-schema-rows tbody tr").count() == 1, "the filter narrows the list")
p.locator("#mg-schema-rows [data-code]").first.click()
q.check(p.locator(".mg-code-row pre").count() == 2, "the procedure code opens side by side")

# ---- counts
p.click("button[data-bs-target='#mg-counts']"); p.click("#mg-counts-run")
p.wait_for_selector("#mg-counts-out table tbody tr", timeout=60000)
cnt = p.inner_text("#mg-counts-out")
q.check("ZnodeUser_Bak" in cnt and "temporary, backup or dated copy" in cnt, "the leftover table is flagged with a reason")
q.check(p.locator("#mg-counts-out [data-clean]:checked").count() >= 1, "leftovers are pre-ticked")
p.click("#mg-clean-go"); p.wait_for_function("document.getElementById('mg-script-text').value.indexOf('DROP TABLE') >= 0", timeout=20000)
cs = p.input_value("#mg-script-text")
q.check("DROP TABLE [dbo].[ZnodeUser_Bak];" in cs and "-- COMMIT TRANSACTION;" in cs, "the clean-up script drops the leftover and waits for a person to commit")
p.click("#mg-script-modal .btn-close"); p.wait_for_timeout(700)

# ---- diagram
p.click("button[data-bs-target='#mg-diagram']"); p.select_option("#mg-dia-side", "d"); p.click("#mg-dia-run")
p.wait_for_selector("#mg-dia-out svg", timeout=60000)
q.check(p.locator("#mg-dia-out svg").count() >= 2, "a module map and a diagram per module are drawn")
dtxt = p.inner_text("#mg-dia-out")
q.check("Pim" in dtxt and "Oms" in dtxt and "Core tables" in dtxt, "modules are named and explained")
q.check(p.locator("#mg-dia-out svg line.mg-rel").count() >= 1, "the module map shows which modules depend on which")
q.check(p.locator("#mg-dia-out .mg-dia-t").count() >= 4 and p.locator("#mg-dia-out path.mg-rel").count() >= 2, "tables and relationship lines are drawn")
q.check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), "the wide diagram scrolls inside its frame, not the page")

# ---- modules
p.click("button[data-bs-target='#mg-modules']")
p.click("#mg-mod-new"); p.wait_for_selector("#mg-edit-modal.show", timeout=5000)
p.fill("#mg-e-name", "QA module"); p.fill("#mg-e-desc", "qa")
row = p.locator("#mg-e-table tbody tr").first
row.locator("[data-f=table]").fill("ZnodePortal"); row.locator("[data-f=key]").fill("StoreName")
p.click("#mg-e-save"); p.wait_for_timeout(1500)
q.check("QA module" in p.inner_text("#mg-mod-list"), "a new module is saved and listed")
q.check("QA module" in p.inner_text("#mg-mod"), "and offered in the Records tab")
p.click("#mg-mod-new"); p.wait_for_selector("#mg-edit-modal.show"); p.fill("#mg-e-name", "Bad one")
p.locator("#mg-e-table tbody tr").first.locator("[data-f=table]").fill("ZnodeUser"); p.click("#mg-e-save"); p.wait_for_timeout(800)
q.check("business key" in p.inner_text("#mg-e-err"), "a module without a business key is refused with an explanation")
p.click("#mg-edit-modal .btn-close"); p.wait_for_timeout(700)
p.once("dialog", lambda d: d.accept())
p.locator("button[data-mod-del]").first.click(); p.wait_for_timeout(1200)
q.check("QA module" not in p.inner_text("#mg-mod-list"), "a saved module can be deleted")

# ---- access: the API refuses a request without the page's header, and the page is in the tiles
r = p.evaluate("fetch('/api/migration/compare',{method:'POST',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:'{}'}).then(r=>r.status)")
q.check(r == 400, "a write without the request header is refused")
q.visit("/", 1500)
q.check(p.locator("a[href='/Migration/Compare']").count() >= 1, "the tool is on the tiles")

# ---- narrow screen
p.set_viewport_size({"width": 390, "height": 800}); q.visit("/Migration/Compare", 2000)
q.check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), "no sideways scrolling at 390 px")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
