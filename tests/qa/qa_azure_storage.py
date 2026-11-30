"""Browser QA for the Azure Storage Command Center against the Azurite emulator (never a real account):
menu group, empty overview, guided connection wizard (test, save, secret never shown), explorer (container, upload, folders, details,
preview, rename, link, delete), backup center (inventory, sets, policy, dry run, delete the previewed files by typing the container),
storage jobs (inventory scan, deleting job waiting for approval, approval by typing the name), overview figures, audit + CSV,
developer/DBA level, and no sideways scrolling on a phone.

Needs: the app running against an application database on LocalDB with the QA administrator (QA_USER / QA_PASSWORD), and Azurite on
127.0.0.1:10000 (npx azurite-blob --loose --skipApiVersionCheck). Creates and removes the container qa-backups in Azurite.
"""
import os, re, time, json
from qa_common import Qa, BASE

SHOTS = os.environ.get("QA_SHOTS")
C = "qa-backups"
qa = Qa("qa_azure_storage", bypass_csp=True)
PAGE_BACKUPS = "/Storage/Backups"
p = qa.page
p.on("dialog", lambda d: d.accept())


def shot(name):
    if SHOTS: p.screenshot(path=os.path.join(SHOTS, name + ".png"), full_page=True)


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch('/api/azure-storage' + u, {method: m, credentials: 'same-origin', headers: {'X-VishAi-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined})
        .then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])


def no_errors(where):
    e = [x for x in qa.take_errors() if "favicon" not in x]
    qa.check(not e, f"{where}: no console/page errors" + (f" {e[:3]}" if e else ""))


def wait_for(fn, seconds=60, step=1.0):
    end = time.time() + seconds
    while time.time() < end:
        v = fn()
        if v: return v
        time.sleep(step)
    return None


qa.check(qa.login(), "signs in")

# ---- menu
qa.visit("/Storage")
side = p.inner_text("#va-side") if p.locator("#va-side").count() else p.inner_text("body")
for t in ["Azure Storage", "Storage overview", "Storage accounts", "Containers & files", "Backup center", "Storage jobs", "Storage audit"]:
    qa.check(t in side, f"menu shows {t}")
p.wait_for_selector("#azs-root .azs-kpis, #azs-root .azs-card", timeout=20000)
qa.check("No storage account connected yet" in p.inner_text("#azs-root") or "storage accounts" in p.inner_text("#azs-root"), "overview renders (empty state or figures)")
no_errors("overview")

# ---- clean slate: remove an account left by an earlier run
for a in (api("GET", "/accounts")["json"] or []):
    if a["name"] == "QA Azurite":
        for j in (api("GET", "/jobs")["json"] or []):
            if j["accountId"] == a["id"]: api("POST", f"/jobs/{j['id']}/remove")
        api("POST", f"/accounts/{a['id']}/remove", {"confirm": "QA Azurite"})

# ---- wizard
qa.visit("/Storage/Accounts?new=1")
qa.check(p.locator("#azs-dlg[open]").count() == 1, "?new=1 opens the connection wizard")
p.check("input[name=ak][value=ConnectionString]")
p.fill("#ac-name", "QA Azurite")
p.fill("#ac-secret", "UseDevelopmentStorage=true")
p.click("#azs-dlg-foot button:has-text('Test connection')")
p.wait_for_selector("#ac-test .alert", timeout=30000)
qa.check("Connected to" in p.inner_text("#ac-test"), "wizard test connects to the emulator: " + p.inner_text("#ac-test")[:80])
p.click("#azs-dlg-foot button:has-text('Save account')")
p.wait_for_selector("text=QA Azurite", timeout=20000)
p.wait_for_timeout(2500)
qa.visit("/Storage/Accounts")
row = p.locator("tr", has_text="QA Azurite").inner_text()
qa.check("Connected" in row, "account row shows Connected")
html = p.content()
qa.check("UseDevelopmentStorage" not in html and "Eby8vdM02xNOcqF" not in html, "the secret is not in the page")
acc = [a for a in api("GET", "/accounts")["json"] if a["name"] == "QA Azurite"][0]
qa.check("secretProtected" not in str(acc).lower() and "accountkey" not in str(acc).lower(), "the accounts API returns no secret")
AID = acc["id"]
shot("azs-accounts")
no_errors("accounts")

# ---- explorer: container + uploads
api("POST", "/containers/delete", {"accountId": AID, "name": C, "confirm": C})
qa.visit(f"/Storage/Explorer?account={AID}")
p.click("#ex-newc")
p.fill("#nc-n", C)
p.click("#azs-dlg-foot button:has-text('Create')")
p.wait_for_selector(f"#ex-conts button[data-c='{C}'].active", timeout=20000)
qa.check(True, "creates a container and opens it")
tmp = os.path.join(os.environ.get("TEMP", "."), "azs-qa"); os.makedirs(tmp, exist_ok=True)
files = []
for n, size in [("Sales_FULL_20261101_010000.bak", 3000), ("Sales_FULL_20261108_010000.bak", 3100), ("Sales_FULL_20261115_010000.bak", 3200), ("readme.txt", 40)]:
    path = os.path.join(tmp, n)
    with open(path, "wb") as f: f.write((b"hello from qa\n" * 300)[:size] if n.endswith(".txt") is False else b"VishAi storage QA readme\nline two\n")
    files.append(path)
# into a folder: open "New folder" first
p.click("#ex-folder"); p.fill("#nf-n", "SRV/Sales"); p.click("#azs-dlg-foot button:has-text('Open folder')")
p.wait_for_selector(".azs-crumbs:has-text('Sales')")
with p.expect_file_chooser() as fc: p.click("#ex-up")
fc.value.set_files(files[:3])
p.wait_for_selector("text=Sales_FULL_20261115_010000.bak", timeout=30000)
p.wait_for_selector("text=uploaded", timeout=30000)   # the summary appears once all three are done
n = p.locator("[data-sel]").count()
qa.check(n == 3, f"uploads three files into the virtual folder ({n})")
p.click(".azs-crumbs a[data-p='']")
p.wait_for_selector("a[data-p='SRV/']")
with p.expect_file_chooser() as fc: p.click("#ex-up")
fc.value.set_files(files[3])
p.wait_for_selector("a[data-f='readme.txt']", timeout=30000)
qa.check(p.locator("a[data-p='SRV/']").count() == 1, "folder (prefix) shows at the top level")
dup = api("POST", f"/files/upload?account={AID}&container={C}&name=readme.txt", None)
qa.check(dup["status"] in (400, 409), "uploading over an existing file without 'replace' is refused")
qa.take_errors()   # that refusal is expected

# details + preview
p.click("a[data-f='readme.txt']")
p.wait_for_selector("#azs-dlg[open] .azs-kv")
qa.check("not recognised as a backup" in p.inner_text("#azs-dlg"), "details say readme is not a backup")
p.click("#pm-prev"); p.wait_for_selector("#pm-out pre", timeout=15000)
qa.check("VishAi storage QA readme" in p.inner_text("#pm-out"), "text preview shows the content")
p.click("#azs-dlg [data-azs-close]")
# rename
p.check("[data-sel='readme.txt']")
p.click("[data-act='move']"); p.fill("#cp-n", "docs/readme.txt")
p.click("#azs-dlg-foot button:has-text('Rename / move')")
p.wait_for_selector("a[data-p='docs/']", timeout=20000)
qa.check(p.locator("a[data-f='readme.txt']").count() == 0, "rename moves the file into docs/ and removes the original")
# link
p.click("a[data-p='docs/']"); p.wait_for_selector("[data-sel='docs/readme.txt']")
p.check("[data-sel='docs/readme.txt']"); p.click("[data-act='link']"); p.click("#azs-dlg-foot button:has-text('Create link')")
p.wait_for_selector("#ln-u", timeout=15000)
link = p.input_value("#ln-u")
qa.check("sig=" in link and "readme.txt" in link, "creates a temporary read-only link")
p.click("#azs-dlg [data-azs-close]")
# delete single (no typed confirmation for one file)
p.check("[data-sel='docs/readme.txt']"); p.click("[data-act='delete']")
qa.check("Soft delete" in p.inner_text("#azs-dlg") or "soft-delete" in p.inner_text("#azs-dlg"), "delete dialog explains recovery")
p.click("#azs-dlg-foot button:has-text('Delete')")
p.wait_for_selector("text=1 deleted", timeout=20000)
qa.check(True, "deletes one file")
# search
p.fill("#ex-q", "*.bak"); p.click("#ex-search button")
p.wait_for_selector("#sx-out table", timeout=30000)
qa.check(p.locator("#sx-out tbody tr").count() == 3, "search *.bak finds the three backups")
shot("azs-explorer")
no_errors("explorer")

# ---- explorer: columns sort (name, size, modified), folders stay on top
qa.visit(f"/Storage/Explorer?account={AID}&container={C}&prefix=SRV/Sales/")
p.wait_for_selector("[data-sort-col='size']", timeout=20000)
def sizes(): return [int(x) for x in p.eval_on_selector_all("#ex-main tbody td[data-sort]", "els => els.map(e => e.getAttribute('data-sort'))")]
p.click("[data-sort-col='size']"); p.wait_for_timeout(300)
s1 = sizes(); qa.check(len(s1) >= 2 and s1 == sorted(s1, reverse=True), f"Size sorts largest first ({s1})")
p.click("[data-sort-col='size']"); p.wait_for_timeout(300)
s2 = sizes(); qa.check(s2 == sorted(s2), f"a second click sorts smallest first ({s2})")
qa.check(p.get_attribute("th:has([data-sort-col='size'])", "aria-sort") == "ascending", "the sorted column says so (aria-sort)")
p.click("[data-sort-col='name']"); p.wait_for_timeout(300)
names = p.eval_on_selector_all("#ex-main tbody a[data-f]", "els => els.map(e => e.textContent)")
qa.check(names == sorted(names, key=str.lower), f"Name sorts A to Z ({names})")
p.click("[data-sort-col='modified']"); p.wait_for_timeout(300)
qa.check(p.get_attribute("th:has([data-sort-col='modified'])", "aria-sort") == "descending", "Modified sorts newest first")
no_errors("explorer sorting")

# ---- backup center: 1 retention policy, 2 dry run, 3 delete, all on the same page
qa.visit(f"/Storage/Backups?account={AID}&container={C}")
p.wait_for_selector("#bk-out .azs-kpis", timeout=30000)
txt = p.inner_text("#bk-out")
qa.check(re.search(r"3\s*backup files", txt) is not None, "inventory counts 3 backup files")
qa.check("Sales" in p.inner_text("#bk-out table"), "backup sets table lists the Sales set")
qa.check("unverified" in txt, "recovery view says chains are unverified")
p.wait_for_selector("#fl-1b details", timeout=20000)
qa.check("No retention policy covers this container" in p.inner_text("#fl-1b"), "step 1 says no policy covers the container yet")
qa.check(p.locator("#fl-del").count() == 0, "no delete button before a dry run")
p.fill("#q-d", "0"); p.fill("#q-w", "1"); p.fill("#q-m", "0"); p.fill("#q-l", "1"); p.click("#q-save")
p.wait_for_function("() => document.querySelector('#fl-1s').textContent.indexOf('✔') === 0", timeout=20000)   # "✔ set" (not "not set")
qa.check("Retention: " + C in p.inner_text("#fl-1b"), "step 1 saves the retention for this container and lists it: " + p.inner_text("#fl-1b")[:200])
p.wait_for_function(r"() => /2\s*a cleanup would delete/.test(document.querySelector('#bk-out').innerText)", timeout=30000)
qa.check(True, "the inventory now shows 2 backups the policy would delete")
p.click("#fl-run")
p.wait_for_function("() => /done|failed/.test(document.querySelector('#fl-2s').textContent)", timeout=60000)
qa.check("2 backup(s) would be deleted" in p.inner_text("#fl-2b").replace("\n", " "), "step 2 shows the dry run result on the page (2 backups)")
qa.check(PAGE_BACKUPS in p.url, "the dry run did not leave the page")
p.wait_for_selector("#fl-list summary", timeout=15000)
qa.check("2 backup(s) the dry run would delete" in p.inner_text("#fl-list"), "the files to delete are listed")
csvl = p.get_attribute("#fl-2b a[href$='report.csv']", "href")
csv = p.evaluate("u => fetch(u).then(r => r.text())", csvl)
qa.check("Decision" in csv and "Sales_FULL" in csv, "the dry run's CSV downloads")
qa.check(p.locator("#fl-del").count() == 1, "step 3 offers 'Delete 2 backup(s)'")
run_id = int(re.search(r"runs/(\d+)/report", csvl).group(1))
p.click("#fl-del")
p.fill("#fl-confirm", "wrong"); p.click("#azs-dlg-foot button:has-text('Delete backups')"); p.wait_for_timeout(600)
qa.check("Type the container name" in p.inner_text("#azs-dlg-err"), "a wrong typed name is refused")
p.fill("#fl-confirm", C); p.click("#azs-dlg-foot button:has-text('Delete backups')")
p.wait_for_function("() => /done|Failed|Completed/.test(document.querySelector('#fl-3s').textContent)", timeout=60000)
qa.check("2 deleted" in p.inner_text("#fl-3b").replace("\n", " "), "step 3 reports 2 deleted on the same page")
left = api("GET", f"/list?account={AID}&container={C}&prefix=SRV/Sales/&flat=true")["json"]["items"]
names = [i["name"] for i in left]
qa.check(len(names) == 1, f"only one backup is left: {names}")
again = api("POST", f"/runs/{run_id}/execute", {"confirm": C})
qa.check(again["status"] == 400, "a dry run can be executed only once")
qa.take_errors()   # expected 400
qa.visit(f"/Storage/Backups?account={AID}&container={C}")
p.wait_for_function("() => /done/.test(document.querySelector('#fl-3s').textContent)", timeout=20000)
qa.check(True, "coming back to the page shows the finished delete")
shot("azs-backups-flow")
no_errors("backup center")

# ---- bulk cleanup: many containers, one dry run, one typed count
BULK = ["qa-bulk-a", "qa-bulk-b", "qa-bulk-c"]
for bc in BULK:
    api("POST", "/containers/delete", {"accountId": AID, "name": bc, "confirm": bc})
    qa.check(api("POST", "/containers", {"accountId": AID, "name": bc})["status"] == 200, f"creates container {bc}")
def put(container, name):
    return p.evaluate("([u]) => fetch(u, {method:'POST', credentials:'same-origin', headers:{'X-VishAi-Request':'1'}, body:'qa bulk backup'}).then(r => r.status)",
                      [f"/api/azure-storage/files/upload?account={AID}&container={container}&name={name}"])
for bc in BULK[:2]:
    for d in ("20261101", "20261108", "20261115"): put(bc, f"SRV/Db1/Db1_FULL_{d}_010000.bak")
put(BULK[2], "readme.txt")
pol = api("POST", "/policies", {"id": 0, "name": "QA bulk weekly", "enabled": True, "priority": 40, "accountId": AID, "containerPattern": "qa-bulk-*",
                               "keepDays": 0, "keepWeeks": 1, "keepMonths": 0, "keepYears": 0, "keepLatest": 1, "protect": False, "categories": ""})
qa.check(pol["status"] == 200, f"a retention policy for qa-bulk-* is saved ({pol['status']})")
qa.visit("/Storage/Cleanup", 1500)
qa.check("Bulk cleanup" in p.inner_text("#va-side") if p.locator("#va-side").count() else True, "the left menu lists Bulk cleanup")
p.wait_for_selector(f"[data-c='{AID}/qa-bulk-a']", timeout=30000)
qa.check(p.locator("#bc-run").is_disabled(), "the dry run button waits for a selection")
p.fill("#bc-q", "qa-bulk"); p.wait_for_timeout(300)
p.click("#bc-all")
qa.check("3 container(s)" in p.inner_text("#bc-count"), f"Select all ticks the 3 filtered containers ({p.inner_text('#bc-count')})")
p.check("input[name=cr-mode][value=pol]")
qa.check(p.is_checked("#cr-bk"), "retention policies keep 'backup files only'")
qa.check(p.input_value("#cr-age") == "", "choosing retention policies empties the 30-day age, so no hidden age limit is added")
p.click("#bc-run")
p.wait_for_selector("#bc-confirm", timeout=90000)
res = p.inner_text("#bc-res")
qa.check("3 of 3" in res and re.search(r"4 files", res) is not None, "one dry run covered the 3 containers and lists 4 files to delete")
qa.check(len(api("GET", f"/list?account={AID}&container=qa-bulk-a&prefix=SRV/&flat=true")["json"]["items"]) == 3, "the dry run deleted nothing")
qa.check(p.locator("#bc-del").is_disabled(), "Delete stays disabled until the count is typed")
p.fill("#bc-confirm", "3"); qa.check(p.locator("#bc-del").is_disabled(), "a wrong count keeps Delete disabled")
batch = re.search(r"batch=([a-z0-9]+)", p.url).group(1)
wrong = api("POST", f"/batches/{batch}/execute", {"confirm": "3"})
qa.check(wrong["status"] == 400, "the server refuses a wrong count too")
qa.take_errors()
p.fill("#bc-confirm", "4"); qa.check(not p.locator("#bc-del").is_disabled(), "typing 4 enables Delete 4 file(s)")
p.click("#bc-del")
p.wait_for_function("() => /Done:/.test(document.querySelector('#bc-res').innerText)", timeout=90000)
qa.check("4 file(s) deleted" in p.inner_text("#bc-res"), "one click deleted the 4 files in both containers")
for bc in BULK[:2]:
    left = api("GET", f"/list?account={AID}&container={bc}&prefix=SRV/&flat=true")["json"]["items"]
    qa.check(len(left) == 1, f"{bc}: the newest backup is kept ({[i['name'] for i in left]})")
qa.check(len(api("GET", f"/list?account={AID}&container=qa-bulk-c")["json"]["items"]) == 1, "qa-bulk-c (no backups) is untouched")
again = api("POST", f"/batches/{batch}/execute", {"confirm": "0"})
qa.check(again["status"] == 400, "a bulk cleanup deletes only once")
qa.take_errors()
qa.visit(f"/Storage/Cleanup?batch={batch}", 2500)
p.wait_for_function("() => /Done:/.test(document.querySelector('#bc-res').innerText)", timeout=20000)
qa.check(batch in p.inner_text("#bc-recent") or p.locator(f"#bc-recent [data-batch='{batch}']").count() == 1, "the recent list and the address reopen the finished cleanup")
audit = api("GET", f"/audit?account={AID}&take=100")
qa.check("qa-bulk-a" in json.dumps(audit["json"]) and "BlobDelete" in json.dumps(audit["json"]), "bulk deletes are in the storage audit")
shot("azs-bulk-cleanup")
no_errors("bulk cleanup")
for x in (api("GET", "/policies")["json"] or []):
    if x.get("name") == "QA bulk weekly": api("POST", f"/policies/{x['id']}/delete")
for bc in BULK: api("POST", "/containers/delete", {"accountId": AID, "name": bc, "confirm": bc})

# ---- jobs
qa.visit("/Storage/Jobs")
p.click("#jb-new")
p.fill("#jb-name", "QA nightly inventory"); p.select_option("#jb-kind", "Inventory"); p.fill("#jb-cron", "0 3 * * *")
p.click("#azs-dlg-foot button:has-text('Save job')")
p.wait_for_selector("text=QA nightly inventory", timeout=20000)
p.locator(".azs-card", has_text="QA nightly inventory").locator("[data-run]").click()
p.wait_for_selector("#jb-run h5", timeout=20000)
inv = wait_for(lambda: (lambda r: r if r and r["status"] not in ("Queued", "Running") else None)((api("GET", "/runs?kind=Inventory&take=1")["json"] or [None])[0]), 60)
qa.check(inv and inv["status"] == "Succeeded" and inv["scanned"] >= 1, "inventory job runs and lists the account")
p.click("#jb-new")
p.fill("#jb-name", "QA delete old"); p.fill("#jb-c", C); p.check("input[name=jb-mode][value=Delete]"); p.fill("#jb-cron", "")
p.click("#azs-dlg-foot button:has-text('Save job')")
p.wait_for_selector(".azs-card:has-text('QA delete old') >> text=Waiting for approval", timeout=20000)
card = p.locator(".azs-card", has_text="QA delete old")
qa.check(card.locator("[data-run]").is_disabled(), "an unapproved deleting job cannot be run")
card.locator("[data-approve]").click()
p.wait_for_selector("#ap-c")
qa.check("retention policies" in p.inner_text("#azs-dlg"), "approval dialog shows what decides the deletion")
p.fill("#ap-c", "QA delete old"); p.click("#azs-dlg-foot button:has-text('Approve')")
p.wait_for_selector(".azs-card:has-text('QA delete old') >> text=Deletes (approved)", timeout=20000)
qa.check(True, "approving by typing the name")
shot("azs-jobs")
no_errors("jobs")

# ---- overview with figures
qa.visit("/Storage")
p.wait_for_selector("#ov-detail .azs-bars", timeout=20000)
ov = p.inner_text("#azs-root")
qa.check(C in ov, "overview shows the container consumption")
qa.check("actual Azure values" in ov, "overview says where the numbers come from")
no_errors("overview with data")

# ---- audit
qa.visit("/Storage/Audit")
p.wait_for_selector("#au-out table", timeout=20000)
a = p.inner_text("#au-out")
qa.check("BlobDelete" in a, "the audit page lists the newest operations")
for op in ["AccountAdd", "BlobUpload", "BlobRename", "BlobLink", "BlobDelete", "ExecuteStart", "JobApprove"]:
    hit = api("GET", f"/audit?op={op}&take=5")["json"]
    qa.check(op in a or (op in json.dumps(hit)), f"audit lists {op}")   # the page shows the newest 100; older ones through the operation filter
p.select_option("#au-op", "BlobDelete"); p.click("#au-f button")
p.wait_for_timeout(1500)
qa.check(all("BlobDelete" in r for r in p.locator("#au-out tbody tr").all_inner_texts()), "audit filters by operation")
csv = p.evaluate("fetch('/api/azure-storage/audit.csv').then(r => r.text())")
qa.check(csv.startswith("﻿WhenUtc") or csv.startswith("WhenUtc"), "audit CSV downloads")
qa.check("UseDevelopmentStorage" not in csv and "AccountKey" not in csv, "audit holds no secrets")
no_errors("audit")

# ---- level switch
qa.visit("/Storage/Explorer?account=%d&container=%s" % (AID, C))
p.click("[data-azs-level=dev]")
qa.check(not p.locator("[data-act=tier]").is_visible(), "developer mode hides advanced actions")
p.click("[data-azs-level=dba]")
qa.check(p.locator("[data-act=tier]").is_visible(), "DBA mode shows them again")

# ---- phone width
p.set_viewport_size({"width": 390, "height": 844})
for path in ["/Storage", "/Storage/Accounts", f"/Storage/Explorer?account={AID}&container={C}", f"/Storage/Backups?account={AID}&container={C}", "/Storage/Cleanup", "/Storage/Jobs", "/Storage/Audit"]:
    qa.visit(path, settle=2000)
    w = p.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth")
    qa.check(w <= 1, f"{path.split('?')[0]}: no sideways scrolling at 390 px ({w})")
p.set_viewport_size({"width": 1500, "height": 950})

# ---- a DBA role with "delete backups": runs a dry run and deletes, cannot change retention (scratch database only)
ROLE, DBA, DPW = "QA role azs dba", "qa.azsdba", "Dba-delete-2026"
def drop_dba():
    qa.visit("/Admin/Users", 800)
    row = p.locator("tr", has=p.locator("td.fw-semibold", has_text=DBA)).first
    if row.count():
        row.locator("button:has-text('Manage')").click(); p.wait_for_timeout(400)
        p.locator("form[action*='Delete']:visible").first.locator("button").click(); p.wait_for_load_state("load")
    qa.visit("/Admin/Roles", 800)
    blk = p.locator("div.border-top", has_text=ROLE)
    if blk.count():
        blk.first.locator("button:has-text('Edit permissions')").click(); p.wait_for_timeout(400)
        blk.first.locator("form[action*='Delete'] button").click(); p.wait_for_load_state("load")
drop_dba()
qa.visit("/Admin/Roles", 800)
rf = p.locator("form:has(button:has-text('Create role'))").last
rf.locator("[name=name]").fill(ROLE); rf.locator("[name=description]").fill("qa")
for box in rf.locator("input[type=checkbox]:checked").all(): box.uncheck()
rf.locator("input[value='view.azstorage']").check(); rf.locator("input[value='azstorage.delete']").check()
rf.locator("button:has-text('Create role')").click(); p.wait_for_load_state("load")
qa.check(ROLE in p.inner_text("main"), "a custom role with 'Azure Storage: delete backups' can be created")
qa.visit("/Admin/Users", 800)
f = p.locator("form:has(button:has-text('Create account'))").last
f.locator("[name=userName]").fill(DBA); f.locator("[name=displayName]").fill("QA DBA"); f.locator("[name=email]").fill(DBA + "@corp.test")
f.locator("[name=role]").select_option(ROLE); f.locator("[name=password]").fill(DPW)
f.locator("button:has-text('Create account')").click(); p.wait_for_load_state("load")
cd = qa.browser.new_context(ignore_https_errors=True); pd = cd.new_page()
pd.goto(BASE + "/Login"); pd.fill("#Username", DBA); pd.fill("#pw", DPW); pd.click("button.btn-primary"); pd.wait_for_load_state("load")
pd.goto(BASE + f"/Storage/Backups?account={AID}&container={C}"); pd.wait_for_selector("#fl-1b", timeout=20000); pd.wait_for_timeout(2500)
qa.check("AccessDenied" not in pd.url, "the DBA role opens the Backup center")
qa.check(pd.locator("#q-save").count() == 0 and "Only a storage administrator can change retention" in pd.inner_text("#fl-1b"), "the DBA role sees the retention but cannot change it")
qa.check(pd.locator("#fl-run").count() == 1, "the DBA role can start a dry run")
pol = pd.evaluate("fetch('/api/azure-storage/policies',{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify({id:0,name:'x',enabled:true,keepDays:1,keepLatest:1})}).then(r=>r.status)")
qa.check(pol == 403, f"the server refuses a policy change from the DBA role ({pol})")
# Containers & files: the DBA role deletes chosen files (row 🗑, or tick and "Delete selected"), but cannot move or download.
for nm in ("dbadel/one.txt", "dbadel/two.txt", "dbadel/three.txt"):
    up = p.evaluate("([u]) => fetch(u, {method:'POST', credentials:'same-origin', headers:{'X-VishAi-Request':'1'}, body:'qa delete me'}).then(r => r.status)",
                    [f"/api/azure-storage/files/upload?account={AID}&container={C}&name={nm}"])
    qa.check(up == 200, f"an administrator uploads {nm} for the DBA to delete ({up})")
pd.goto(BASE + f"/Storage/Explorer?account={AID}&container={C}&prefix=dbadel/"); pd.wait_for_selector("[data-del='dbadel/one.txt']", timeout=20000)
qa.check(pd.locator("#ex-del").count() == 1 and pd.locator("[data-act='move']").count() == 0 and pd.locator("[data-act='download']").count() == 0,
         "the DBA role sees 🗑 Delete in Containers & files, not Rename/move or Download")
qa.check("to delete" in pd.inner_text("#ex-selbar"), "the selection bar tells how to delete")
pd.click("[data-del='dbadel/one.txt']"); pd.wait_for_selector("#azs-dlg[open]")
qa.check("dbadel/one.txt" in pd.inner_text("#azs-dlg") and pd.locator("#del-c").count() == 0, "row 🗑 asks about that one file (no typed name for one file)")
pd.click("#azs-dlg-foot button:has-text('Delete')"); pd.wait_for_selector("text=1 deleted", timeout=20000)
pd.wait_for_function("() => !document.querySelector(\"[data-del='dbadel/one.txt']\")", timeout=20000)
qa.check(True, "the DBA deletes one file with the row 🗑")
pd.check("[data-sel='dbadel/two.txt']"); pd.check("[data-sel='dbadel/three.txt']")
qa.check("2 selected" in pd.inner_text("#ex-selbar") and pd.locator("#ex-del-sel").is_visible(), "ticking files shows '2 selected' with 🗑 Delete selected")
pd.click("#ex-del-sel"); pd.wait_for_selector("#del-c")
pd.click("#azs-dlg-foot button:has-text('Delete')"); pd.wait_for_timeout(800)
qa.check(pd.locator("#azs-dlg[open]").count() == 1, "several files are not deleted without the typed container name")
pd.fill("#del-c", C); pd.click("#azs-dlg-foot button:has-text('Delete')"); pd.wait_for_selector("text=2 deleted", timeout=20000)
left = api("GET", f"/list?account={AID}&container={C}&prefix=dbadel/")
names = [i["name"] for i in ((left["json"] or {}).get("items") or [])]
qa.check(not [n for n in names if n.startswith("dbadel/")], f"the three files are gone from the container ({names})")
aud = api("GET", f"/audit?account={AID}&take=50")
qa.check("dbadel/two.txt" in json.dumps(aud["json"]) and DBA in json.dumps(aud["json"]), "each delete is in the storage audit with the DBA's name")
cd.close(); drop_dba()
# A developer role (files only) still cannot delete.
dev_del = None
ROLE2 = "QA role azs dev"
qa.visit("/Admin/Roles", 800)
rf = p.locator("form:has(button:has-text('Create role'))").last
rf.locator("[name=name]").fill(ROLE2); rf.locator("[name=description]").fill("qa")
for box in rf.locator("input[type=checkbox]:checked").all(): box.uncheck()
rf.locator("input[value='azstorage.files']").check(); rf.locator("button:has-text('Create role')").click(); p.wait_for_load_state("load")
qa.visit("/Admin/Users", 800)
f = p.locator("form:has(button:has-text('Create account'))").last
f.locator("[name=userName]").fill(DBA); f.locator("[name=displayName]").fill("QA dev"); f.locator("[name=email]").fill(DBA + "@corp.test")
f.locator("[name=role]").select_option(ROLE2); f.locator("[name=password]").fill(DPW)
f.locator("button:has-text('Create account')").click(); p.wait_for_load_state("load")
cd = qa.browser.new_context(ignore_https_errors=True); pd = cd.new_page()
pd.goto(BASE + "/Login"); pd.fill("#Username", DBA); pd.fill("#pw", DPW); pd.click("button.btn-primary"); pd.wait_for_load_state("load")
pd.goto(BASE + f"/Storage/Explorer?account={AID}&container={C}"); pd.wait_for_selector("#ex-selbar", timeout=20000)
qa.check(pd.locator("#ex-del").count() == 0 and pd.locator("[data-del]").count() == 0, "a developer role sees no Delete")
dev_del = pd.evaluate("([a,c]) => fetch('/api/azure-storage/files/delete',{method:'POST',credentials:'same-origin',headers:{'X-VishAi-Request':'1','Content-Type':'application/json'},body:JSON.stringify({accountId:a,container:c,files:[{name:'x.txt'}]})}).then(r=>r.status)", [AID, C])
qa.check(dev_del == 403, f"the server refuses a file delete from a developer role ({dev_del})")
cd.close()
ROLE = ROLE2; drop_dba()

# ---- cleanup
for j in (api("GET", "/jobs")["json"] or []):
    if j["accountId"] == AID: api("POST", f"/jobs/{j['id']}/remove")
api("POST", "/containers/delete", {"accountId": AID, "name": C, "confirm": C})
qa.finish()
