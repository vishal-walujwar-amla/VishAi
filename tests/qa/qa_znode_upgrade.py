"""ZnodeUpgrade from 9x to 10x in a real browser, end to end, on a disposable LocalDB database (never a real one).

Needs: the app running against an application database on LocalDB ((localdb)\\MSSQLLocalDB), so the built-in instance "m:0" lists the LocalDB
databases, and a test administrator (QA_USER / QA_PASSWORD). The script creates QA_ZUP_DB (default ZupQaTgt) with a Znode-like ZnodeMultifront
table, uploads three upgrade files to the shared library, runs them, ignores one failing change with a reason and checks the result.
It removes the files it uploaded at the end.
"""
import os, subprocess, tempfile, time
from qa_common import Qa, BASE

DB = os.environ.get("QA_ZUP_DB", "ZupQaTgt")
LOCALDB = r"(localdb)\MSSQLLocalDB"


def sqlcmd(q, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-E", "-d", db, "-b", "-W", "-h", "-1", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError(r.stdout + r.stderr)
    return r.stdout.strip()


sqlcmd(f"IF DB_ID('{DB}') IS NOT NULL BEGIN ALTER DATABASE [{DB}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DB}]; END; CREATE DATABASE [{DB}];")
sqlcmd("""CREATE TABLE dbo.ZnodeMultifront (ZnodeMultifrontId int IDENTITY(1,1) PRIMARY KEY, VersionName varchar(100) NULL, Descriptions varchar(200) NULL, CreatedDate datetime NOT NULL DEFAULT GETDATE());
INSERT dbo.ZnodeMultifront (VersionName, Descriptions) VALUES ('9.0', 'Release 9.0'), ('9.1', 'Release 9.1');""", DB)

TAG = str(int(time.time()))[-6:]
S1, S2, S3 = f"qa{TAG}_z_step1.sql", f"qa{TAG}_m_step2.sql", f"qa{TAG}_a_step3.sql"
FILES = {
    S1: """IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.1') AND NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.2')
BEGIN
    CREATE TABLE dbo.QaUpg1 (Id int);
    INSERT INTO ZnodeMultifront (VersionName, Descriptions) VALUES ('9.2', 'Release 9.2');
END
GO
PRINT 'step 1 finished';
""",
    S2: """CREATE TABLE #carry (n int); INSERT #carry VALUES (7);
GO
CREATE TABLE dbo.QaUpg2 (n int);
GO
INSERT dbo.QaUpg2 SELECT n FROM #carry;
GO 2
""",
    S3: """IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.2') AND NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.3')
    INSERT INTO ZnodeMultifront (VersionName, Descriptions) VALUES ('9.3', 'Release 9.3');
GO
ALTER TABLE dbo.OmsSavedCart ADD QaExtra int;
GO
CREATE TABLE dbo.QaUpg3 (n int);
""",
}
tmp = tempfile.mkdtemp(prefix="zupqa")
paths = []
for name, text in FILES.items():
    path = os.path.join(tmp, name); open(path, "w", encoding="utf-8").write(text); paths.append(path)

qa = Qa("qa_znode_upgrade", bypass_csp=True)
p = qa.page


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch('/api/znode-upgrade' + u, {method: m, credentials: 'same-origin', headers: {'X-VishAi-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined}).then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])


def wait_text(sel, text, seconds=60):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if text.lower() in p.inner_text(sel).lower(): return True
        except Exception: pass
        p.wait_for_timeout(500)
    return False


qa.check(qa.login(), "sign in as administrator")
qa.visit("/Dashboard")
labels = [x.strip() for x in p.locator("#va-side .va-side-nav > a .lbl").all_inner_texts()]
qa.check("ZnodeUpgrade from 9x to 10x" in labels, "separate menu entry with the exact name: %s" % labels[:4])

qa.visit("/ZnodeUpgrade")
qa.check(p.locator("h3").first.inner_text().strip().endswith("ZnodeUpgrade from 9x to 10x"), "page title")
qa.check(p.locator("#zu-h1").count() == 1 and p.locator("#zu-h2").count() == 1 and p.locator("#zu-h3").count() == 1, "one page with Database, Upgrade and Result areas")
qa.check(p.locator("#zu-lib-box").evaluate("e => e.open") == (len([s for s in api("GET", "/scripts")["json"] if s.get("enabled")]) == 0), "script library opens by itself only while it is empty")

# one-time library setup
p.evaluate("document.getElementById('zu-lib-box').open = true")
p.set_input_files("#zu-files", paths); p.click("#zu-upload")
qa.check(wait_text("#zu-upload-msg", "3 file(s) added", 20), "three files uploaded to the shared library")
ids = {s["fileName"]: s["id"] for s in api("GET", "/scripts")["json"] if s["fileName"] in FILES}
qa.check(len(ids) == 3, "files listed")
others = [s["id"] for s in api("GET", "/scripts")["json"] if s["fileName"] not in FILES]
qa.check(api("POST", "/scripts/order", {"ids": others + [ids[S1], ids[S2], ids[S3]]})["status"] == 200, "execution order set (not by file name)")
lib = {s["fileName"]: s for s in api("GET", "/scripts")["json"]}
qa.check(lib[S1]["fromVersion"] == "9.1" and lib[S1]["toVersion"] == "9.2", "versions detected from the file's own checks")

# download to share: one script under its own name, and a zip of chosen scripts numbered in step order with a README
import io, zipfile
r = p.request.get(BASE + f"/api/znode-upgrade/scripts/{ids[S2]}/download")
qa.check(r.status == 200 and S2 in (r.headers.get("content-disposition") or "") and r.body().decode("utf-8-sig").replace("\r\n", "\n") == FILES[S2], "one script downloads under its own name with the same text")
r = p.request.get(BASE + "/api/znode-upgrade/scripts/download.zip?ids=" + ",".join(str(ids[n]) for n in (S1, S2, S3)))
z = zipfile.ZipFile(io.BytesIO(r.body())) if r.status == 200 else None
names = sorted(z.namelist()) if z else []
steps = {s["fileName"]: s["order"] for s in api("GET", "/scripts")["json"]}
qa.check(z and len(names) == 4 and "README.txt" in names and all(any(x.endswith("_" + n) for x in names) for n in FILES), "zip of the chosen scripts plus README: %s" % names)
qa.check(z and [x.split("_", 1)[1] for x in names if x != "README.txt"] == [S1, S2, S3] and all(int(x.split("_")[0]) == steps[x.split("_", 1)[1]] for x in names if x != "README.txt"), "files in the zip are numbered by their step")
qa.check(z and S3 in z.read("README.txt").decode("utf-8-sig") and "9.1 -> 9.2" in z.read("README.txt").decode("utf-8-sig"), "README lists files and versions")
qa.check(p.request.get(BASE + "/api/znode-upgrade/scripts/download.zip?ids=999999999").status == 400, "zip of unknown scripts refused")
qa.visit("/ZnodeUpgrade")
p.evaluate("document.getElementById('zu-lib-box').open = true")
p.wait_for_selector(f".zu-share[data-id='{ids[S1]}']", timeout=20000)
qa.check(p.locator("#zu-lib-zip").is_visible() and p.locator("#zu-lib-zip-sel").is_disabled(), "Download all shown, Download selected waits for a tick")
qa.check(p.locator(f"#zu-lib a[href='/api/znode-upgrade/scripts/{ids[S1]}/download']").count() == 1, "each row has its own download button")
p.check(f".zu-share[data-id='{ids[S1]}']"); p.check(f".zu-share[data-id='{ids[S3]}']")
qa.check(p.inner_text("#zu-lib-sel-n") == "2" and p.locator("#zu-lib-zip-sel").is_enabled(), "ticking scripts enables Download selected (2)")
with p.expect_download() as d: p.click("#zu-lib-zip-sel")
dz = zipfile.ZipFile(d.value.path())
qa.check(sorted(x.split("_", 1)[1] for x in dz.namelist() if x != "README.txt") == sorted([S1, S3]), "Download selected gives exactly the ticked scripts")

# database and version
qa.visit("/ZnodeUpgrade")
p.wait_for_function("document.querySelectorAll('#zu-inst option').length > 1", timeout=20000)
p.select_option("#zu-inst", "m:0"); p.wait_for_function("document.querySelectorAll('#zu-db option').length > 1", timeout=20000)
p.select_option("#zu-db", DB); p.click("#zu-check")
qa.check(wait_text("#zu-version", "Release 9.1", 20), "VersionName and Descriptions of the top record shown")
qa.check(p.locator("#zu-current-version tbody tr").count() == 1, "only one record displayed")
qa.check(wait_text("#zu-review", S1, 10), "applicable scripts listed")
qa.check(p.locator(f".zu-pick[data-id='{ids[S1]}']").is_checked() and p.locator(f".zu-pick[data-id='{ids[S3]}']").is_checked(), "path from 9.1 proposed and ticked")

# a gap is refused
p.uncheck(f".zu-pick[data-id='{ids[S2]}']")
qa.check(wait_text("#zu-valid", "sits between selected scripts", 10), "a gap in the sequence is refused")
p.check(f".zu-pick[data-id='{ids[S2]}']")
qa.check(wait_text("#zu-summary", "Original version", 10) and DB in p.inner_text("#zu-summary"), "instance, database, original version and order shown above Start")
p.wait_for_function("document.getElementById('zu-start') && !document.getElementById('zu-start').disabled", timeout=10000)
p.click("#zu-start")
qa.check(wait_text("#zu-run", "Stopped on error", 90), "run stops at the first error")
qa.check("OmsSavedCart" in p.inner_text("#zu-run") and "Step 3" in p.inner_text("#zu-run"), "failed script and SQL error shown")
qa.check(wait_text("#zu-context", "ALTER TABLE dbo.OmsSavedCart", 10), "SQL around the failure shown")

# "Znode is upgrading" pop-up on another page (second tab): the waiting run, its database, a link to it, minimise and back
p2 = qa.ctx.new_page(); p2.goto(BASE + "/Dashboard"); p2.wait_for_load_state("load")
card = p2.locator(".zun-card.zun-paused")
try: card.wait_for(timeout=25000); shown = True
except Exception: shown = False
qa.check(shown and DB in card.inner_text() and "waiting" in card.inner_text().lower(), "pop-up on another page shows the waiting upgrade and its database")
if shown and os.environ.get("QA_SHOT"): p2.wait_for_timeout(600); p2.screenshot(path=os.environ["QA_SHOT"])
qa.check(shown and "run=" in (card.locator("a.zun-open").get_attribute("href") or ""), "pop-up links to the run")
qa.check(p2.locator(".zun-gear").count() >= 1 and p2.evaluate("getComputedStyle(document.querySelector('.zun-gear')).animationName") == "zun-spin", "pop-up has the animated gear")
if shown:
    p2.click("[data-zun=min]"); qa.check(p2.locator(".zun-pill").is_visible() and DB in p2.inner_text(".zun-pill"), "minimise leaves a small pill with the database")
    p2.click(".zun-pill"); qa.check(p2.locator(".zun-card.zun-paused").is_visible(), "the pill opens the pop-up again")

# ignore this change with a reason
p.click("#zu-act-ignore"); p.wait_for_selector("#zu-ignore.show")
qa.check(wait_text("#zu-ignore-body", "Skip only the failed batch", 10), "ignore dialog shows exactly what will be skipped")
p.click("#zu-ignore-go")
qa.check(wait_text("#zu-ignore-msg", "", 2), "confirmation required")
p.fill("#zu-ireason", "OmsSavedCart is not used in this 10x project"); p.check("#zu-iconfirm"); p.click("#zu-ignore-go")
p.wait_for_selector("#zu-ignore.show", state="hidden")
qa.check(wait_text("#zu-result", "with exclusions", 90), "result says the database reached the version with exclusions")
try: p2.locator(".zun-card.zun-done").wait_for(timeout=30000); fin = p2.inner_text(".zun-card.zun-done")
except Exception: fin = ""
qa.check("finished" in fin.lower() and DB in fin, "when the run ends the pop-up says it finished: %r" % fin[:80])
p2.close()
real = sqlcmd("SELECT TOP 1 VersionName FROM ZnodeMultifront ORDER BY 1 DESC", DB)
qa.check(real == "9.3" and "9.3" in p.inner_text("#zu-current"), "current version re-read with the same query: %s" % real)
qa.check("Changes Not Applied (1)" in p.inner_text("#zu-result") and "not used in this 10x project" in p.inner_text("#zu-result"), "changes not applied listed with the reason")
qa.check(sqlcmd("SELECT COUNT(*) FROM dbo.QaUpg2 WHERE n = 7", DB) == "2", "temp table kept across GO and GO 2 ran twice")
qa.check(sqlcmd("SELECT COUNT(*) FROM sys.tables WHERE name = 'QaUpg3'", DB) == "1", "batches after the skipped one ran")

qa.visit("/ZnodeUpgrade/History")
qa.check(wait_text("#zu-history", DB, 20), "run listed in the history")
p.click("#zu-history a[data-run]")
qa.check(wait_text("#zu-result", "Changes Not Applied", 20), "history shows the result and changes not applied")
qa.check(not qa.take_errors(), "no page errors")

for i in ids.values(): api("DELETE", f"/scripts/{i}")
qa.finish()
