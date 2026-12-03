"""Browser QA of the standalone Znode UpgradeKit host, end to end, on disposable LocalDB databases only (never a real one).

Start the host on a scratch application database with one configured connection to LocalDB (reference s:qa-local, AllowChanges on), and two users:
    dotnet run -- user add --name qaadmin --role Admin                                  (ZUK_PASSWORD=...)
    dotnet run -- user add --name qaviewer --role User --perm view.znode,view.postmig   (ZUK_PASSWORD=...)
    dotnet run --urls https://localhost:7290
Then:  QA_BASE=https://localhost:7290 QA_ADMIN_PW=... QA_VIEWER_PW=... python tests/qa/qa_kit.py
Covers sign-in, the kit menu, Connections, the ZnodeUpgrade flow (upload, check version, run, error, ignore, result, history),
Post Migration Scripts (menu, upload, run), Scheduled script jobs (create, approve, run), rights of a view-only user, phone width.
"""
import os, re, subprocess, sys, tempfile, time, uuid
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
from playwright.sync_api import sync_playwright

BASE = os.environ.get("QA_BASE", "https://localhost:7290")
ADMIN_PW = os.environ.get("QA_ADMIN_PW", "QaAdmin12345")
VIEWER_PW = os.environ.get("QA_VIEWER_PW", "QaUser123456")
LOCALDB = r"(localdb)\MSSQLLocalDB"
REF = "s:qa-local"
TAG = uuid.uuid4().hex[:5]
UPG, PMT, SJA = "ZukQaUpg" + TAG, "ZukQaPm" + TAG, "ZukQaSj" + TAG

results, errors = [], []


def check(ok, text):
    results.append((bool(ok), text)); print(("  PASS " if ok else "  FAIL ") + text)


def sqlcmd(q, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-E", "-d", db, "-b", "-W", "-h", "-1", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError(r.stdout + r.stderr)
    return r.stdout.strip()


def fresh(db, sql=None):
    sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END; CREATE DATABASE [{db}];")
    if sql: sqlcmd(sql, db)


def drop(db):
    try: sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END;")
    except Exception: pass


fresh(UPG, """CREATE TABLE dbo.ZnodeMultifront (ZnodeMultifrontId int IDENTITY(1,1) PRIMARY KEY, VersionName varchar(100) NULL, Descriptions varchar(200) NULL, CreatedDate datetime NOT NULL DEFAULT GETDATE());
INSERT dbo.ZnodeMultifront (VersionName, Descriptions) VALUES ('9.0', 'Release 9.0'), ('9.1', 'Release 9.1');""")
fresh(PMT, "CREATE TABLE dbo.ZnodeUser (Id int PRIMARY KEY, Migrated bit NOT NULL DEFAULT 0); INSERT dbo.ZnodeUser (Id) VALUES (1),(2),(3);")
fresh(SJA, "CREATE TABLE dbo.Log (Msg varchar(50));")

S1, S2 = f"qa{TAG}_a_step1.sql", f"qa{TAG}_b_step2.sql"
FILES = {
    S1: """IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.1') AND NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.2')
BEGIN
    CREATE TABLE dbo.QaUpg1 (Id int);
    INSERT INTO ZnodeMultifront (VersionName, Descriptions) VALUES ('9.2', 'Release 9.2');
END
GO
PRINT 'step 1 finished';
""",
    S2: """IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.2') AND NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.3')
    INSERT INTO ZnodeMultifront (VersionName, Descriptions) VALUES ('9.3', 'Release 9.3');
GO
ALTER TABLE dbo.OmsSavedCart ADD QaExtra int;
GO
CREATE TABLE dbo.QaUpg3 (n int);
""",
}
PM_FILE = "01_mark_users.sql"
tmp = tempfile.mkdtemp(prefix="zukqa")
paths = []
for name, text in list(FILES.items()) + [(PM_FILE, "UPDATE dbo.ZnodeUser SET Migrated = 1;\nGO\nPRINT 'users marked';\n")]:
    path = os.path.join(tmp, name); open(path, "w", encoding="utf-8").write(text); paths.append(path)

pw = sync_playwright().start()
browser = pw.chromium.launch(channel="chrome", headless=True, args=["--ignore-certificate-errors"])
ctx = browser.new_context(ignore_https_errors=True, viewport={"width": 1500, "height": 950}, bypass_csp=True)   # only so Playwright can evaluate its wait conditions
p = ctx.new_page()
p.on("dialog", lambda d: d.accept())   # "Run now?" and similar confirmations
p.on("pageerror", lambda e: errors.append("pageerror: " + str(e)[:220]))
p.on("console", lambda m: errors.append("console: " + m.text[:220]) if m.type == "error" else None)
p.on("response", lambda r: errors.append(f"http {r.status}: {r.url[:160]}") if r.status >= 500 or r.status == 404 else None)


def visit(path, settle=1200):
    p.goto(BASE + path, wait_until="load", timeout=60000); p.wait_for_timeout(settle)


def no_errors(where):
    global errors
    e, errors = errors, []
    check(not e, f"{where}: no script or server errors " + "; ".join(e[:3]))


def wait_text(sel, text, seconds=60):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if text.lower() in p.inner_text(sel).lower(): return True
        except Exception: pass
        p.wait_for_timeout(500)
    return False


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch(u, {method: m, credentials: 'same-origin', headers: {'X-ZnodeUpgrade-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined})
        .then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])


def login(user, password):
    p.goto(BASE + "/Account/Login"); p.fill("#un", user); p.fill("#pw", password); p.click("button[type=submit]")
    p.wait_for_load_state("load"); p.wait_for_timeout(800)
    return "/Account/Login" not in p.url


try:
    # ---- sign-in
    r = p.goto(BASE + "/ZnodeUpgrade/Upgrade")
    check("/Account/Login" in p.url and "ReturnUrl" in p.url, "a kit page asks for sign-in first")
    check(api("GET", "/api/znode-upgrade/scripts")["status"] == 401, "an API call without a session gets 401")
    check(not login("qaadmin", "wrong-password-1"), "a wrong password is refused")
    check("Wrong user name or password" in p.inner_text("body"), "the refusal does not say which part was wrong")
    check(login("qaadmin", ADMIN_PW), "administrator signs in")
    errors.clear()   # the refused calls above were expected
    visit("/ZnodeUpgrade")
    nav = p.inner_text(".zuk-nav")
    for item in ["Upgrade Center", "ZnodeUpgrade 9x → 10x", "Post Migration Scripts", "Scheduled script jobs", "Connections", "Audit", "Users", "Background jobs"]:
        check(item in nav, f"kit menu has {item}")
    check(p.locator(".uc-hero, #uc-flow, .uc-tag").count() >= 1, "Upgrade Center renders")
    no_errors("Upgrade Center")
    check(api("POST", "/api/zuk/connections", {"name": "x"})["status"] == 400, "a write without the request header is refused")

    # ---- connections
    visit("/ZnodeUpgrade/Connections")
    check(wait_text("#zc-list", "QA LocalDB", 15), "the configured connection is listed")
    p.locator("#zc-list tr", has_text="QA LocalDB").locator("[data-test]").click()
    check(wait_text("#zc-list", "ms, SQL", 20), "Test on a configured connection connects")
    cname = "QA saved " + TAG
    p.click("#zc-new"); p.wait_for_selector("#zc-dlg.show")
    p.fill("#zc-name", cname); p.fill("#zc-server", LOCALDB); p.select_option("#zc-auth", "windows"); p.uncheck("#zc-enc")
    p.click("#zc-test"); check(wait_text("#zc-test-out", "Connected", 20), "Test in the dialog connects")
    p.click("#zc-save"); p.wait_for_selector("#zc-dlg.show", state="hidden")
    check(wait_text("#zc-list", cname, 10), "a saved connection is listed")
    conns = api("GET", "/api/zuk/connections")["json"]
    saved = next(c for c in conns["saved"] if c["name"] == cname)
    check("Password" not in str(saved) and "Integrated" not in str(saved), "the list never carries the connection string")
    p.click("#zc-new"); p.wait_for_selector("#zc-dlg.show")
    p.fill("#zc-name", "bad " + TAG); p.fill("#zc-server", "remote.example.com"); p.select_option("#zc-auth", "windows"); p.uncheck("#zc-enc")
    p.click("#zc-save"); check(wait_text("#zc-test-out", "only be turned off for a server on this machine", 10), "encryption off is refused for a remote server")
    errors.clear()
    p.keyboard.press("Escape"); p.wait_for_timeout(400)
    no_errors("Connections")

    # ---- ZnodeUpgrade: library, check version, run, error, ignore, result
    # files left by an earlier, interrupted QA run would join the proposed path: remove them first
    for s_ in api("GET", "/api/znode-upgrade/scripts")["json"] or []:
        if re.match(r"^qa[0-9a-f]{5}_[ab]_step[12]\.sql$", s_["fileName"]): api("DELETE", f"/api/znode-upgrade/scripts/{s_['id']}")
    visit("/ZnodeUpgrade/Upgrade")
    check(p.locator("#zu-h1").count() == 1 and p.locator("#zu-h2").count() == 1, "upgrade page has the Database and Upgrade areas")
    p.evaluate("document.getElementById('zu-lib-box').open = true")
    p.set_input_files("#zu-files", paths[:2]); p.click("#zu-upload")
    check(wait_text("#zu-upload-msg", "2 file(s) added", 30), "two upgrade files uploaded to the shared library")
    lib = api("GET", "/api/znode-upgrade/scripts")["json"]
    ids = {s["fileName"]: s["id"] for s in lib if s["fileName"] in FILES}
    others = [s["id"] for s in lib if s["fileName"] not in FILES]
    check(api("POST", "/api/znode-upgrade/scripts/order", {"ids": others + [ids[S1], ids[S2]]})["status"] == 200, "execution order saved")
    # download to share: one script under its own name, a zip numbered in step order with a README, and the same from the page
    import io, zipfile
    r = p.request.get(BASE + f"/api/znode-upgrade/scripts/{ids[S1]}/download")
    check(r.status == 200 and S1 in (r.headers.get("content-disposition") or "") and r.body().decode("utf-8-sig").replace("\r\n", "\n") == FILES[S1], "one script downloads under its own name with the same text")
    r = p.request.get(BASE + f"/api/znode-upgrade/scripts/download.zip?ids={ids[S1]},{ids[S2]}")
    z = zipfile.ZipFile(io.BytesIO(r.body())) if r.status == 200 else None
    names = sorted(z.namelist()) if z else []
    check(z and [x.split("_", 1)[1] for x in names if x != "README.txt"] == [S1, S2] and "README.txt" in names and S2 in z.read("README.txt").decode("utf-8-sig"), "zip of the chosen scripts, numbered in step order, with a README: %s" % names)
    visit("/ZnodeUpgrade/Upgrade")
    p.evaluate("document.getElementById('zu-lib-box').open = true")
    p.wait_for_selector(f".zu-share[data-id='{ids[S1]}']", timeout=20000)
    check(p.locator(f"#zu-lib a[href$='/api/znode-upgrade/scripts/{ids[S1]}/download']").count() == 1 and p.locator("#zu-lib-zip-sel").is_disabled(), "each row has a download button; Download selected waits for a tick")
    p.check(f".zu-share[data-id='{ids[S2]}']")
    with p.expect_download() as d: p.click("#zu-lib-zip-sel")
    check([x.split("_", 1)[1] for x in zipfile.ZipFile(d.value.path()).namelist() if x != "README.txt"] == [S2], "Download selected gives exactly the ticked script")
    visit("/ZnodeUpgrade/Upgrade")
    p.wait_for_function("document.querySelectorAll('#zu-inst option').length > 1", timeout=20000)
    p.select_option("#zu-inst", REF); p.wait_for_function("document.querySelectorAll('#zu-db option').length > 1", timeout=20000)
    p.select_option("#zu-db", UPG); p.click("#zu-check")
    check(wait_text("#zu-version", "Release 9.1", 20), "Check Version reads the last ZnodeMultifront record")
    check(wait_text("#zu-review", S1, 10), "applicable scripts proposed")
    p.wait_for_function("document.getElementById('zu-start') && !document.getElementById('zu-start').disabled", timeout=15000)
    p.click("#zu-start")
    check(wait_text("#zu-run", "Stopped on error", 90), "the run stops at the failing script")
    check("OmsSavedCart" in p.inner_text("#zu-run"), "the SQL error is shown")
    # "Znode is upgrading" pop-up on another kit page (second tab)
    p2 = ctx.new_page(); p2.goto(BASE + "/ZnodeUpgrade/Audit"); p2.wait_for_load_state("load")
    card = p2.locator(".zun-card.zun-paused")
    try: card.wait_for(timeout=25000); shown = True
    except Exception: shown = False
    check(shown and UPG in card.inner_text() and "/ZnodeUpgrade/Upgrade?run=" in (card.locator("a.zun-open").get_attribute("href") or ""), "pop-up on another kit page shows the waiting upgrade with a link to it")
    p.click("#zu-act-ignore"); p.wait_for_selector("#zu-ignore.show")
    p.fill("#zu-ireason", "OmsSavedCart is not used in this project"); p.check("#zu-iconfirm"); p.click("#zu-ignore-go")
    p.wait_for_selector("#zu-ignore.show", state="hidden")
    check(wait_text("#zu-result", "with exclusions", 90), "result: reached the version with exclusions")
    try: p2.locator(".zun-card.zun-done").wait_for(timeout=30000); fin = p2.inner_text(".zun-card.zun-done")
    except Exception: fin = ""
    check("finished" in fin.lower(), "when the run ends the pop-up says it finished: %r" % fin[:80])
    p2.close()
    check(sqlcmd("SELECT TOP 1 VersionName FROM ZnodeMultifront ORDER BY ZnodeMultifrontId DESC", UPG) == "9.3", "the database is at 9.3")
    check(sqlcmd("SELECT COUNT(*) FROM sys.tables WHERE name = 'QaUpg3'", UPG) == "1", "batches after the ignored one ran")
    href = p.get_attribute("#zu-result a[href*='report.csv']", "href") or ""
    check(href.startswith("/api/znode-upgrade/runs/"), "report links point at the kit API")
    visit("/ZnodeUpgrade/Upgrade/History")
    check(wait_text("#zu-history", UPG, 20), "the run is in the upgrade history")
    no_errors("ZnodeUpgrade")

    # ---- Post Migration Scripts
    visit("/ZnodeUpgrade/PostMigration")
    mname = "QA Users " + TAG
    p.fill("#pm-new-icon", "👤"); p.fill("#pm-new-name", mname); p.click("#pm-add")
    p.wait_for_url(re.compile(r"/ZnodeUpgrade/PostMigration/\d+$"), timeout=20000); p.wait_for_timeout(1000)
    menu_id = int(p.url.rstrip("/").split("/")[-1])
    check(mname in p.inner_text("#pm-title"), "a new post-migration menu opens on its own page")
    visit(f"/ZnodeUpgrade/PostMigration/{menu_id}")
    p.click(".zuk-nav .dropdown-toggle"); p.wait_for_timeout(300)
    check(p.locator(f'.zuk-nav a[href="/ZnodeUpgrade/PostMigration/{menu_id}"]').count() == 1, "the new menu is listed under Post Migration Scripts")
    p.keyboard.press("Escape")
    p.set_input_files("#pm-file", [paths[2]])
    check(wait_text("#pm-upload-msg", "Uploaded", 30), "a post-migration script uploaded")
    p.select_option("#pm-t-inst", REF); p.wait_for_function("document.querySelector('#pm-t-db').options.length > 1", timeout=20000)
    p.select_option("#pm-t-db", PMT)
    p.click("#pm-validate"); check(wait_text("#pm-check-out", "Ready", 20), "Check before running says Ready")
    p.fill("#pm-confirm", PMT); p.click("#pm-start")
    check(wait_text("#pm-run-sum", "Completed", 90), "the post-migration run completes")
    check(sqlcmd("SELECT COUNT(*) FROM dbo.ZnodeUser WHERE Migrated = 1", PMT) == "3", "the script changed the target database")
    no_errors("Post Migration Scripts")

    # ---- Scheduled script jobs
    visit("/ZnodeUpgrade/ScriptJobs")
    jname = "QA job " + TAG
    p.click("text=➕ New job"); p.wait_for_url(re.compile(r"/ZnodeUpgrade/ScriptJobs/Edit$")); p.wait_for_timeout(1200)
    p.fill("#sj-name", jname); p.select_option("#sj-notify", "never")
    card = p.locator(".sj-step").nth(0)
    card.locator('[data-k="name"]').fill("Write log")
    card.locator('[data-k="targetRef"]').select_option(REF)
    card.locator('[data-k="targetDb"]').fill(SJA)
    card.locator('[data-k="script"]').fill("INSERT dbo.Log VALUES ('done'); PRINT 'logged';")
    p.wait_for_timeout(1500)
    check("No blocking problem" in p.inner_text("#sj-issues"), "the job validates")
    p.click("#sj-save"); p.wait_for_url(re.compile(r"/ZnodeUpgrade/ScriptJobs/Edit/\d+$"), timeout=20000); p.wait_for_timeout(1500)
    check("not been approved" in p.inner_text("#sj-approval"), "a saved job waits for approval")
    p.fill("#sj-confirm", jname); p.click("#sj-approve")
    check(wait_text("#sj-approval", "Approved by", 15), "approved by typing the job name")
    p.click("#sj-run-now"); p.wait_for_url(re.compile(r"/ZnodeUpgrade/ScriptJobs/Run/\d+$"), timeout=20000)
    check(wait_text("#sj-run-title", "Succeeded", 60), "the job run succeeds")
    check(sqlcmd("SELECT COUNT(*) FROM dbo.Log", SJA) == "1", "the job changed its database")
    no_errors("Scheduled script jobs")
    visit("/ZnodeUpgrade", settle=2500)
    check(UPG in p.inner_text("body") and jname in p.inner_text("body"), "Upgrade Center shows the latest upgrade and job")

    # ---- audit
    visit("/ZnodeUpgrade/Audit")
    check(wait_text("#za-list", "ConnectionAdded", 15), "the audit trail lists the connection change")
    no_errors("Audit")

    # ---- phone width
    p.set_viewport_size({"width": 390, "height": 844})
    for path in ["/ZnodeUpgrade", "/ZnodeUpgrade/Upgrade", "/ZnodeUpgrade/Connections"]:
        visit(path)
        check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), f"{path} does not scroll sideways at 390 px")
    p.set_viewport_size({"width": 1500, "height": 950})

    # ---- a view-only user
    p.click("text=Sign out"); p.wait_for_timeout(800)
    check(login("qaviewer", VIEWER_PW), "view-only user signs in")
    visit("/ZnodeUpgrade")
    nav = p.inner_text(".zuk-nav")
    check("Scheduled script jobs" not in nav and "Audit" not in nav and "Users" not in nav, "the menu hides what the user may not open")
    check(api("GET", "/api/znode-upgrade/runs")["status"] == 200, "the viewer may read upgrade runs")
    check(api("POST", "/api/znode-upgrade/scripts/order", {"ids": []})["status"] == 403, "the viewer may not change the script library")
    check(api("GET", "/api/script-jobs/overview")["status"] == 403, "the viewer may not open script jobs")
    check(api("POST", "/api/zuk/connections", {"name": "x"})["status"] == 403, "the viewer may not add connections")
    r = p.goto(BASE + "/Account/Admin/Users"); p.wait_for_timeout(500)
    check("/Account/Admin/Users" not in p.url or r.status == 403, "the viewer cannot open Users")
    check(api("GET", "/hangfire")["status"] in (401, 403), "the viewer cannot open the Hangfire dashboard")
except BaseException as e:
    check(False, "the script stopped: " + repr(e)[:400])
finally:
    try:   # leave the shared library as it was
        for s_ in api("GET", "/api/znode-upgrade/scripts")["json"] or []:
            if s_["fileName"] in FILES: api("DELETE", f"/api/znode-upgrade/scripts/{s_['id']}")
    except Exception: pass
    browser.close(); pw.stop()
    for db in (UPG, PMT, SJA): drop(db)
    bad = [t for ok, t in results if not ok]
    print(f"\nqa_kit: {len(results) - len(bad)} passed, {len(bad)} failed")
    sys.exit(1 if bad else 0)
