"""Browser QA: Blob insights (leased / held / immutable files, largest, oldest, Azure portal links). Azurite only (never a real account),
app on a SCRATCH application database.

    npx -p azurite azurite-blob --loose --skipApiVersionCheck          (127.0.0.1:10000)
    app: ASPNETCORE_ENVIRONMENT=Development ... ConnectionStrings__SchedulerDb=<scratch> dotnet run --urls https://localhost:7191
    QA_BASE=https://localhost:7191 python tests/qa/qa_blob_insights.py
"""
import time
from urllib.parse import unquote
from azure.storage.blob import BlobServiceClient
from qa_common import Qa, BASE

AZ = "UseDevelopmentStorage=true"
SUB = "11111111-2222-3333-4444-555555555555"
svc = BlobServiceClient.from_connection_string(AZ)
C1, C2 = "qa-ins-sql", "qa-ins-bulk"
leases = []


def seed():
    for n in (C1, C2):
        try: svc.delete_container(n)
        except Exception: pass
    time.sleep(1)
    a = svc.create_container(C1)
    a.upload_blob("SRV1/Znode_Prod/FULL/Znode_Prod_FULL_20261101.bak", b"x" * 5000)
    a.upload_blob("SRV1/Znode_Prod/FULL/Znode_Prod_FULL_20261102.bak", b"x" * 4000)
    a.upload_blob("SRV1/Znode_Prod/FULL/Znode_Prod_FULL_20261201.bak", b"x" * 3000)
    # two backups left leased (as a failed BACKUP TO URL leaves them): listed, never broken by the app
    for n in ("SRV1/Znode_Prod/FULL/Znode_Prod_FULL_20261101.bak", "SRV1/Znode_Prod/FULL/Znode_Prod_FULL_20261102.bak"):
        leases.append((C1, n, svc.get_blob_client(C1, n).acquire_lease(lease_duration=-1)))
    b = svc.create_container(C2)
    for i in range(240):
        b.upload_blob(f"data/f{i:03d}.dat", b"y" * (100 + i))


qa = Qa("blob-insights")
p = qa.page
p.on("dialog", lambda d: d.accept())


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch('/api/azure-storage' + u, {method: m, credentials: 'same-origin', headers: {'X-VishAi-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined})
        .then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])


try:
    seed()
    qa.check(qa.login(), "admin signs in")
    p.goto(BASE + "/Storage/Insights"); p.wait_for_timeout(800)
    p.evaluate("localStorage.removeItem('azs-in-state')")
    accs = api("GET", "/accounts")["json"]
    acc = next((a for a in accs if a["name"] == "Insights emulator"), None)
    if not acc:
        r = api("POST", "/accounts", {"name": "Insights emulator", "authKind": "ConnectionString", "secret": AZ, "accountName": "devstoreaccount1", "subscription": SUB, "resourceGroup": "rg-qa", "enabled": True})
        qa.check(r["status"] == 200, f"connects the Azurite account ({r['status']} {r['json']})")
        acc = next(a for a in api("GET", "/accounts")["json"] if a["name"] == "Insights emulator")
    AID = acc["id"]

    # ---- the menu has the tile, the page loads
    p.goto(BASE + "/Storage/Insights"); p.wait_for_selector("#in-kpis", timeout=30000)
    qa.check(p.locator(".azs-tabs a[href='/Storage/Insights']").count() == 1, "Blob insights is a tab of Azure Storage")

    # ---- scan every account
    p.click("#in-scan")
    p.wait_for_selector("#azs-msg .alert", timeout=20000)
    qa.check("Started" in p.inner_text("#azs-msg"), "Scan all accounts starts the inventory scans")
    end = time.time() + 180
    while time.time() < end:
        d = api("GET", "/insights")["json"]
        if not any(a["scanning"] for a in d["accounts"]): break
        time.sleep(2)
    qa.check(not any(a["scanning"] for a in d["accounts"]), "the scans finish")
    p.wait_for_timeout(5000)   # the page notices on its own (refreshes while a scan runs)
    p.select_option("#in-acc", str(AID)); p.wait_for_timeout(800)

    # ---- KPIs and the protected tab
    kp = p.inner_text("#in-kpis")
    qa.check("leased backup files" in kp, "KPIs show leased backup files")
    p.click("#in-kpis [data-go='protected:leased:bk']"); p.wait_for_timeout(800)
    t = p.inner_text("#in-table")
    qa.check("Znode_Prod_FULL_20261101.bak" in t and "Znode_Prod_FULL_20261102.bak" in t and "Znode_Prod_FULL_20261201.bak" not in t, "the leased backups are listed, the free one is not")
    qa.check("Rows 1–2 of 2" in t, "exactly two leased backups")
    qa.check(p.is_checked("#in-bk") and p.input_value("#in-prot") == "leased", "the KPI set the filters")
    href = p.get_attribute("#in-table a:has-text('Open in Azure portal')", "href")
    qa.check(href and href.startswith("https://portal.azure.com/#view/Microsoft_Azure_Storage/BlobPropertiesBladeV2/storageAccountId/") and "devstoreaccount1" in unquote(href) and "rg-qa" in unquote(href)
             and C1 + "/SRV1/Znode_Prod/FULL/Znode_Prod_FULL_20261101.bak" in unquote(href), "each file opens on its own page in the Azure portal")
    qa.check(p.get_attribute("#in-table a:has-text('Open in Azure portal')", "target") == "_blank", "the portal opens in a new tab")
    qa.check(p.locator("#in-table a:has-text('Container ↗')").count() == 2, "the container has a portal link too")
    p.click("#in-table details summary >> nth=0"); p.wait_for_timeout(200)
    qa.check("az storage blob lease break" in p.inner_text("#in-table"), "How to release shows the Azure CLI command")
    sets = p.inner_text("#in-extra")
    qa.check("Leased backups by backup set" in sets, "leased backups are grouped by backup set")
    p.click("#in-sets summary"); p.wait_for_timeout(200)
    qa.check("BACKUP" in p.inner_text("#in-sets") and "TO URL" in p.inner_text("#in-sets"), "it explains the usual cause (a failed BACKUP TO URL)")

    csv = p.evaluate("u => fetch(u, {credentials:'same-origin'}).then(r => r.text())", p.get_attribute("#in-csv", "href"))
    qa.check("Znode_Prod_FULL_20261101.bak" in csv and "BlobPropertiesBladeV2" in csv and "lease break" in csv and "20261201" not in csv, "the CSV carries the filtered list, release command and portal link")

    # ---- largest: 200 kept, pages survive a reload and the live refresh
    p.click("[data-tab='largest']"); p.wait_for_timeout(800)
    p.uncheck("#in-bk"); p.wait_for_timeout(800)
    t = p.inner_text("#in-table")
    qa.check("of 200" in t, "200 largest files of the account are listed")
    first = p.inner_text("#in-table tbody tr:first-child td.name")
    qa.check("Znode_Prod_FULL_20261101.bak" in first, "the largest file is first")
    p.click("#in-table [data-pg='next']"); p.wait_for_timeout(600)
    qa.check("page 2 of 4" in p.inner_text("#in-table"), "page 2 opens")
    p.reload(); p.wait_for_selector("#in-table table", timeout=20000); p.wait_for_timeout(500)
    qa.check("page 2 of 4" in p.inner_text("#in-table") and p.locator("[data-tab='largest'].active").count() == 1, "tab and page are kept after a reload")
    api("POST", "/inventory", {"accountId": AID})       # a scan running makes the page refresh itself every 4 s
    p.wait_for_timeout(9000)
    qa.check("page 2 of 4" in p.inner_text("#in-table"), "the page stays on page 2 while it refreshes during a scan")
    p.fill("#in-q", "f23"); p.wait_for_timeout(1200)
    qa.check(p.evaluate("document.activeElement.id") == "in-q", "typing in the search keeps the focus")
    qa.check("f230.dat" in p.inner_text("#in-table"), "search narrows the list")
    p.fill("#in-q", ""); p.wait_for_timeout(1000)

    # ---- oldest
    p.click("[data-tab='oldest']"); p.wait_for_timeout(800)
    qa.check(p.input_value("#in-sort") == "oldest", "Oldest files are ordered oldest first")

    # ---- the app never broke a lease
    qa.check(all(svc.get_blob_client(c, n).get_blob_properties().lease.state == "leased" for c, n, _ in leases), "the leases are untouched")

    # ---- phone width
    p.set_viewport_size({"width": 390, "height": 800}); p.wait_for_timeout(800)
    qa.check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), "Blob insights does not scroll sideways at 390 px")
    p.set_viewport_size({"width": 1500, "height": 950})
    errs = [e for e in qa.errors if "pageerror" in e or "http 5" in e]
    qa.check(not errs, "no script or server errors: " + "; ".join(errs[:3]))
except BaseException as e:
    qa.check(False, "the script stopped: " + repr(e)[:400])
finally:
    for c, n, l in leases:
        try: l.release()
        except Exception: pass
    for n in (C1, C2):
        try: svc.delete_container(n)
        except Exception: pass
    qa.finish()
