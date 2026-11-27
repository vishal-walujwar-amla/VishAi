"""Browser QA for Post 10x Migration: menus in the left menu, script upload and order, target + source databases, a run that reads the
source by name, a failing script that is skipped, history, rename/remove, and no sideways scrolling on a phone.

Needs: the app running against an application database on LocalDB ((localdb)\\MSSQLLocalDB), so the built-in instance "m:0" lists the
LocalDB databases, and the QA administrator (QA_USER / QA_PASSWORD). Creates PmQaTgt and PmQaSrc and drops them at the end.
"""
import os, re, subprocess, tempfile, time, uuid
from qa_common import Qa

TGT, SRC = "PmQaTgt", "PmQaSrc"
LOCALDB = r"(localdb)\MSSQLLocalDB"


def sqlcmd(q, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-E", "-d", db, "-b", "-W", "-h", "-1", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError(r.stdout + r.stderr)
    return r.stdout.strip()


def fresh(db, sql):
    sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END; CREATE DATABASE [{db}];")
    sqlcmd(sql, db)


def drop(db):
    sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END;")


fresh(TGT, "CREATE TABLE dbo.ZnodeUser (Id int PRIMARY KEY, Email varchar(100) NOT NULL UNIQUE, Migrated bit NOT NULL DEFAULT 0);")
fresh(SRC, "CREATE TABLE dbo.ZNodeUser (UserId int PRIMARY KEY, Email varchar(100) NOT NULL, Moved bit NOT NULL DEFAULT 0); INSERT dbo.ZNodeUser (UserId, Email) VALUES (1,'a@x.test'),(2,'b@x.test'),(3,'c@x.test');")

files = {
    "01_copy_users.sql": "INSERT INTO dbo.ZnodeUser (Id, Email)\nSELECT UserId, Email FROM [$(SourceDb)].dbo.ZNodeUser;\nGO\nPRINT 'users copied';\n",
    "02_flag_source.sql": "UPDATE dbo.ZNodeUser SET Moved = 1;\n",
    "03_mark.sql": "UPDATE dbo.ZnodeUser SET Migrated = 1;\n",
    "04_duplicate.sql": "INSERT dbo.ZnodeUser (Id, Email) VALUES (1, 'dup@x.test');\n",
}
tmp = tempfile.mkdtemp(prefix="pmqa-")
paths = {}
for n, t in files.items():
    paths[n] = os.path.join(tmp, n)
    with open(paths[n], "w", encoding="utf-8") as f: f.write(t)

qa = Qa("qa_post_migration", bypass_csp=True)   # wait_for_function with a string needs eval; the page itself is CSP-checked by qa_smoke
p = qa.page
answers = {"prompt": "skipped in QA"}
p.on("dialog", lambda d: d.accept(answers["prompt"]) if d.type == "prompt" else d.accept())


def wait_text(sel, text, seconds=60):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if text.lower() in p.inner_text(sel).lower(): return True
        except Exception: pass
        p.wait_for_timeout(500)
    return False


def no_errors(where):
    e = [x for x in qa.take_errors() if "favicon" not in x]
    qa.check(not e, f"{where}: no page errors" + ("" if not e else " " + str(e[:3])))


try:
    qa.check(qa.login(), "signed in")
    qa.visit("/PostMigration")
    side = p.inner_text("#va-side")
    qa.check("ZnodeUpgrade" in side and "Post Migration Scripts" in side, "left menu has Post Migration Scripts under the ZnodeUpgrade menu")
    no_errors("overview")

    name = "QA Users " + uuid.uuid4().hex[:4]
    p.fill("#pm-new-icon", "👤"); p.fill("#pm-new-name", name); p.fill("#pm-new-desc", "QA: users from 9x")
    p.click("#pm-add")
    p.wait_for_url(re.compile(r"/PostMigration/\d+$"), timeout=20000)
    menu_id = int(p.url.rstrip("/").split("/")[-1])
    p.wait_for_timeout(1000)
    qa.check(name in p.inner_text("#pm-title"), "new menu page opens with its name")
    link = p.locator(f'#va-side a[href="/PostMigration/{menu_id}"]')
    qa.check(link.count() == 1 and "active" in (link.get_attribute("class") or ""), "the new menu is listed (and highlighted) under Post Migration Scripts in the left menu")

    # upload four scripts at once (one request each)
    p.set_input_files("#pm-file", [paths[n] for n in files])
    qa.check(wait_text("#pm-upload-msg", "Uploaded", 30), "scripts uploaded")
    p.wait_for_function("document.querySelectorAll('#pm-script-rows tr').length === 4", timeout=15000)
    rows = p.locator("#pm-script-rows tr").all_inner_texts()
    qa.check([r.split("\n")[0].strip() for r in rows] == [] or all(n in " ".join(rows) for n in files), "the four scripts are listed")
    # 02 runs on the source
    s02 = p.locator("#pm-script-rows tr", has_text="02_flag_source.sql")
    s02.locator("select[data-runs-on]").select_option("Source")
    p.wait_for_timeout(1200)
    qa.check(p.locator("#pm-script-rows tr", has_text="02_flag_source.sql").locator("select[data-runs-on]").input_value() == "Source", "Runs on can be set to Source")
    # move 04 up and back down with the buttons (order is saved)
    p.locator("#pm-script-rows tr", has_text="04_duplicate.sql").locator('[data-move="up"]').click(); p.wait_for_timeout(1200)
    order = [t.split("\t")[0] for t in p.locator("#pm-script-rows tr td:nth-child(4)").all_inner_texts()]
    qa.check("04_duplicate.sql" in order[2], "▲ moves a script up and the order is saved")
    p.locator("#pm-script-rows tr", has_text="04_duplicate.sql").locator('[data-move="down"]').click(); p.wait_for_timeout(1200)
    # run the first three only
    p.locator("#pm-script-rows tr", has_text="04_duplicate.sql").locator("[data-sel]").uncheck()
    qa.check("3 of 4" in p.inner_text("#pm-sel-sum"), "selection summary says 3 of 4")

    # databases: target + source on the same LocalDB server
    p.select_option("#pm-t-inst", "m:0"); p.wait_for_function("document.querySelector('#pm-t-db').options.length > 1", timeout=20000)
    p.select_option("#pm-t-db", TGT)
    p.check("#pm-use-src")
    p.select_option("#pm-s-inst", "m:0"); p.wait_for_function("document.querySelector('#pm-s-db').options.length > 1", timeout=20000)
    p.select_option("#pm-s-db", SRC)
    p.click("#pm-test")
    qa.check(wait_text("#pm-test-out", "same server", 20), "Test connections: both reachable, cross-database names possible")

    p.click("#pm-validate")
    qa.check(wait_text("#pm-check-out", "Ready", 20), "Check before running says Ready")
    qa.check(p.locator("#pm-start").is_disabled(), "Run stays disabled until the database name is typed")
    p.fill("#pm-confirm", TGT)
    qa.check(p.locator("#pm-start").is_enabled(), "typing the target database name enables Run")
    p.click("#pm-start")
    qa.check(wait_text("#pm-run-sum", "✅ Completed", 90), "the run completes")
    qa.check(sqlcmd("SELECT COUNT(*) FROM dbo.ZnodeUser WHERE Migrated = 1", TGT) == "3", "target: three users copied from the source and marked")
    qa.check(sqlcmd("SELECT COUNT(*) FROM dbo.ZNodeUser WHERE Moved = 1", SRC) == "3", "source: the Source script ran in the source database")
    p.click("#pm-log-box summary")
    qa.check("users copied" in p.inner_text("#pm-log"), "PRINT output appears in the log")
    run1 = p.inner_text("#pm-run-no").strip()
    no_errors("first run")

    # a failing script: the run waits; skip it with a reason
    for n in ["01_copy_users.sql", "02_flag_source.sql", "03_mark.sql"]:
        p.locator("#pm-script-rows tr", has_text=n).locator("[data-sel]").uncheck()
    p.locator("#pm-script-rows tr", has_text="04_duplicate.sql").locator("[data-sel]").check()
    p.click("#pm-validate"); wait_text("#pm-check-out", "Ready", 20)
    p.fill("#pm-confirm", TGT); p.click("#pm-start")
    qa.check(wait_text("#pm-run-sum", "Stopped on error", 60), "a failing script stops the run on the error")
    qa.check("PRIMARY KEY" in p.inner_text("#pm-run-steps") or "duplicate" in p.inner_text("#pm-run-steps").lower(), "the SQL error is shown on the step")
    qa.check(p.locator("#pm-continue").count() == 1 and p.locator("#pm-skip").count() == 1, "Continue and Skip are offered")
    run2 = p.inner_text("#pm-run-no").strip()
    qa.check(run2 != run1, "the second run has its own number")
    p.click("#pm-skip")
    qa.check(wait_text("#pm-run-sum", "✅ Completed", 60), "after Skip the run completes")
    qa.check("skipped in QA" in p.inner_text("#pm-run-steps"), "the skip reason is kept on the step")

    # reopen after navigating away
    qa.visit("/Dashboard"); qa.visit(f"/PostMigration/{menu_id}?run={run2.lstrip('#')}")
    qa.check(wait_text("#pm-run-no", run2, 15), "reopening the menu with ?run= shows that run")
    remembered = False
    for _ in range(20):   # the database lists load after the page (one call per instance)
        if p.locator("#pm-t-db").input_value() == TGT and p.locator("#pm-s-db").input_value() == SRC: remembered = True; break
        p.wait_for_timeout(500)
    qa.check(remembered, f"the menu remembers its target and source databases ({p.locator('#pm-t-db').input_value()} / {p.locator('#pm-s-db').input_value()})")
    qa.check(p.locator("#pm-history tbody tr").count() >= 2, "the menu lists its runs")
    no_errors("menu page")

    qa.visit("/PostMigration/History")
    qa.check(name in p.inner_text("#pm-history"), "run history lists the runs of every menu")
    no_errors("history")

    # phone width: nothing scrolls sideways
    p.set_viewport_size({"width": 390, "height": 840})
    qa.visit(f"/PostMigration/{menu_id}")
    wide = p.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth")
    qa.check(wide <= 1, f"no sideways scrolling at 390 px ({wide}px)")
    p.set_viewport_size({"width": 1500, "height": 950})

    # rename, then remove: it leaves the left menu, the history stays
    answers["prompt"] = name + " renamed"
    qa.visit(f"/PostMigration/{menu_id}")
    p.click("#pm-edit-menu")
    p.wait_for_load_state("load"); p.wait_for_timeout(1500)
    qa.check("renamed" in p.inner_text(f'#va-side a[href="/PostMigration/{menu_id}"]'), "rename shows in the left menu")
    p.click("#pm-del-menu")
    p.wait_for_url(re.compile(r"/PostMigration$"), timeout=15000); p.wait_for_timeout(800)
    qa.check(p.locator(f'#va-side a[href="/PostMigration/{menu_id}"]').count() == 0, "a removed menu leaves the left menu")
    qa.visit("/PostMigration/History")
    qa.check(name in p.inner_text("#pm-history"), "its runs stay in the history")
    no_errors("after remove")
except Exception as ex:
    import traceback; traceback.print_exc()
    qa.check(False, "script error: " + str(ex)[:300])
finally:
    for db in (TGT, SRC):
        try: drop(db)
        except Exception as ex: print("cleanup:", ex)
    qa.finish()
