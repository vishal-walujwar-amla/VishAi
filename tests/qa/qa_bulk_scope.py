"""Browser QA: Bulk cleanup folder scope, protected files (lease) with how to release them, and the results table's own pages and order
that survive the live refresh. Runs against Azurite only (never a real account) and an app on a SCRATCH application database.

    npx -p azurite azurite-blob --loose --skipApiVersionCheck          (127.0.0.1:10000)
    app: ASPNETCORE_ENVIRONMENT=Development ... ConnectionStrings__SchedulerDb=<scratch> dotnet run --urls https://localhost:7191
    QA_BASE=https://localhost:7191 python tests/qa/qa_bulk_scope.py
"""
import time
from azure.storage.blob import BlobServiceClient
from qa_common import Qa, BASE

AZ = "UseDevelopmentStorage=true"
svc = BlobServiceClient.from_connection_string(AZ)
N = 30                                   # more containers than one page of 25
NAMES = [f"qa-pg-{i:02d}" for i in range(N)]


def seed():
    for n in NAMES:
        try: svc.delete_container(n)
        except Exception: pass
    time.sleep(1)
    for n in NAMES:
        c = svc.create_container(n)
        c.upload_blob("SRV/LOG/a.trn", b"log")
        c.upload_blob("SRV/FULL/f1.bak", b"full")
        c.upload_blob("other/b.bak", b"other")
    # a lease on one file of the first container: the dry run must list it as protected, never delete or break it
    lease = svc.get_blob_client(NAMES[0], "SRV/LOG/a.trn").acquire_lease(lease_duration=-1)
    return lease


qa = Qa("bulk-scope")
p = qa.page
answers = []
p.on("dialog", lambda d: d.accept())


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch('/api/azure-storage' + u, {method: m, credentials: 'same-origin', headers: {'X-VishAi-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined})
        .then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])


try:
    lease = seed()
    qa.check(qa.login(), "admin signs in")
    p.goto(BASE + "/Storage/Cleanup"); p.wait_for_timeout(1000)
    accs = api("GET", "/accounts")["json"]
    acc = next((a for a in accs if a["name"] == "Scope emulator"), None)
    if not acc:
        r = api("POST", "/accounts", {"name": "Scope emulator", "authKind": "ConnectionString", "secret": AZ, "subscription": "11111111-2222-3333-4444-555555555555", "resourceGroup": "rg-qa", "enabled": True})
        qa.check(r["status"] == 200, f"connects the Azurite account ({r['status']})")
        acc = next(a for a in api("GET", "/accounts")["json"] if a["name"] == "Scope emulator")
    AID = acc["id"]
    p.goto(BASE + "/Storage/Cleanup"); p.wait_for_selector("[data-c]", timeout=60000)

    # ---- step 1: tick 30 containers, limit the first one to SRV/LOG/ with the folder picker
    p.fill("#bc-q", "qa-pg-"); p.wait_for_timeout(500)
    p.check(f"[data-acc='{AID}']"); p.wait_for_timeout(500)   # only this account (another QA account may point at the same emulator)
    qa.check("30 container(s)" in p.inner_text("#bc-count"), "30 containers selected")
    qa.check("whole container" in p.inner_text("#bc-scope"), "the scope list shows whole containers by default")
    p.click("#bc-scope summary")                      # with many containers the scope list starts folded
    p.locator(f"[data-scope='{AID}/{NAMES[0]}']").click()
    p.wait_for_selector("#azs-dlg[open] [data-f]", timeout=20000)
    qa.check(p.locator("#azs-dlg [data-f='SRV/']").count() == 1 and p.locator("#azs-dlg [data-f='other/']").count() == 1, "the picker lists the top folders")
    p.click("#azs-dlg [data-go='SRV/']"); p.wait_for_selector("#azs-dlg [data-f='SRV/LOG/']", timeout=20000)
    p.check("#azs-dlg [data-f='SRV/LOG/']"); p.wait_for_timeout(500)
    p.click("#azs-dlg-foot button:has-text('Use the ticked folders')"); p.wait_for_timeout(500)
    qa.check("📁 SRV/LOG/" in p.inner_text("#bc-scope"), "the container is limited to SRV/LOG/")

    # ---- step 2: age-only dry run (files are new: age 1 day keeps them, but the scan counts are what matters here)
    p.check("input[name=cr-mode][value=age]"); p.fill("#cr-age", "1"); p.uncheck("#cr-bk")
    p.click("#bc-run")
    p.wait_for_selector("#bc-table table", timeout=60000)
    end = time.time() + 120
    while time.time() < end and "Dry runs finished: 30 of 30" not in p.inner_text("#bc-res"): time.sleep(1)
    qa.check("Dry runs finished: 30 of 30" in p.inner_text("#bc-res"), "all 30 dry runs finish")
    batch = p.evaluate("new URLSearchParams(location.search).get('batch')")
    b = api("GET", f"/batches/{batch}")["json"]
    first = next(r["preview"] for r in b["rows"] if r["preview"]["container"] == NAMES[0])
    other = next(r["preview"] for r in b["rows"] if r["preview"]["container"] == NAMES[1])
    qa.check(first["scanned"] == 1 and first["prefix"] == "SRV/LOG/", f"the limited container scanned only SRV/LOG/ ({first['scanned']} file)")
    qa.check(other["scanned"] == 3, f"a whole container scanned all its files ({other['scanned']})")
    qa.check(first["protected"] == 1, "the leased file is protected")

    # ---- the results table: own pages that survive the refresh, and order
    txt = p.inner_text("#bc-table")
    qa.check("page 1 of 2" in txt and "Rows 1–25 of 30" in txt, "30 rows in pages of 25")
    p.click("#bc-table [data-pg='next']"); p.wait_for_timeout(300)
    qa.check("page 2 of 2" in p.inner_text("#bc-table"), "page 2 opens")
    p.click("#bc-refresh"); p.wait_for_timeout(2500)
    qa.check("page 2 of 2" in p.inner_text("#bc-table"), "page 2 stays after a refresh (it used to jump back to page 1)")
    p.select_option("#bc-order", "container"); p.wait_for_timeout(300)
    names = p.eval_on_selector_all("#bc-table tbody tr td:nth-child(2)", "els => els.map(e => e.childNodes[0].textContent)")
    qa.check(names == sorted(names), "order by container sorts the rows")
    p.fill("#bc-filter", "qa-pg-0"); p.wait_for_timeout(300)
    qa.check("Rows 1–10 of 10" in p.inner_text("#bc-table"), "the filter narrows the rows and keeps focus")
    qa.check(p.evaluate("document.activeElement.id") == "bc-filter", "typing in the filter keeps the focus")
    p.fill("#bc-filter", "")

    # ---- protected files: why and how to release
    p.click("#bc-prot summary"); p.wait_for_selector("#bc-prot-body table", timeout=20000)
    pt = p.inner_text("#bc-prot-body")
    qa.check("Leased" in pt and "SRV/LOG/a.trn" in pt, "the protected list names the leased file")
    qa.check("Break lease" in pt and "az storage blob lease break" in pt, "it says how to release it in the portal and with Azure CLI")
    qa.check(p.locator("#bc-prot-body a[href*='portal.azure.com']").count() == 1, "a link opens the account in the Azure portal")
    csv = p.evaluate("u => fetch(u, {credentials:'same-origin'}).then(r => r.text())", f"/api/azure-storage/batches/{batch}/protected.csv")
    qa.check("az storage blob lease break" in csv and "SRV/LOG/a.trn" in csv, "the CSV carries the file and the release command")
    props = svc.get_blob_client(NAMES[0], "SRV/LOG/a.trn").get_blob_properties()
    qa.check(props.lease.state == "leased", "the app never broke the lease")

    # ---- phone width
    p.set_viewport_size({"width": 390, "height": 800}); p.wait_for_timeout(800)
    qa.check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), "Bulk cleanup does not scroll sideways at 390 px")
    p.set_viewport_size({"width": 1500, "height": 950})
    errs = [e for e in qa.errors if "pageerror" in e or "http 5" in e]
    qa.check(not errs, "no script or server errors: " + "; ".join(errs[:3]))
except BaseException as e:
    qa.check(False, "the script stopped: " + repr(e)[:400])
finally:
    try:
        svc.get_blob_client(NAMES[0], "SRV/LOG/a.trn").get_blob_lease_client(lease.id).release()
    except Exception: pass
    for n in NAMES:
        try: svc.delete_container(n)
        except Exception: pass
    qa.finish()
