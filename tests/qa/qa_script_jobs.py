"""Browser QA for Scheduled script jobs and the Upgrade Center (ZnodeUpgrade menu): menu entry, a job of two steps on two databases, schedule builder, live flow diagram,
approval by typing the name, Run now, run viewer (flow, step timeline, log), a failing step that stops the job and Retry from that step,
the overview (counters, timeline, jobs, history), the schedule switch, and no sideways scrolling on a phone.

Needs: the app running against an application database on LocalDB with the QA administrator (QA_USER / QA_PASSWORD), sqlcmd on PATH.
Registers a LocalDB server "QA LocalDB jobs" with Allow changes, creates SjQaA and SjQaB, and drops the databases at the end.
"""
import os, re, subprocess, time, uuid
from qa_common import Qa, BASE

LOCALDB = r"(localdb)\MSSQLLocalDB"
A, B = "SjQaA", "SjQaB"
SHOTS = os.environ.get("QA_SHOTS")


def sqlcmd(q, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-E", "-d", db, "-b", "-W", "-h", "-1", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError(r.stdout + r.stderr)
    return r.stdout.strip()


def fresh(db, *sql):
    sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END; CREATE DATABASE [{db}];")
    for s in sql: sqlcmd(s, db)


fresh(A, "CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Synced bit NOT NULL DEFAULT 0); INSERT dbo.Orders (Id) VALUES (1),(2),(3);",
      "EXEC('CREATE PROCEDURE dbo.usp_Sync AS UPDATE dbo.Orders SET Synced = 1; PRINT ''orders synced'';')")
fresh(B, "CREATE TABLE dbo.Log (Msg varchar(100));")

qa = Qa("qa_script_jobs", bypass_csp=True)
p = qa.page
p.on("dialog", lambda d: d.accept())


def shot(name):
    if SHOTS: p.screenshot(path=os.path.join(SHOTS, name + ".png"), full_page=True)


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


def server_ref():
    """Registers (once) a LocalDB server that allows changes and returns its m: reference from the job instance list."""
    name = "QA LocalDB jobs"
    lst = p.evaluate("() => fetch('/api/script-jobs/instances').then(r => r.json())")
    hit = [x for x in lst if x["name"] == name]
    if hit: return hit[0]["ref"]
    qa.visit("/Databases/Edit")
    p.fill("#Input_Name", name)
    p.fill("#Input_Connection_Server", LOCALDB)
    p.fill("#Input_Connection_Database", "master")
    p.select_option("#cf-auth", "Windows")
    p.check("#Input_AllowChanges")
    p.click("button[type=submit].btn-primary")
    p.wait_for_load_state("load"); p.wait_for_timeout(1000)
    lst = p.evaluate("() => fetch('/api/script-jobs/instances').then(r => r.json())")
    return [x for x in lst if x["name"] == name][0]["ref"]


try:
    qa.check(qa.login(), "signed in")
    ref = server_ref()
    qa.check(ref.startswith("m:"), f"LocalDB registered as a server that allows changes ({ref})")

    # ---- ZnodeUpgrade master menu
    qa.visit("/UpgradeCenter", settle=2000)
    grp = p.locator('#va-side .va-side-group:has(.va-side-head:has-text("ZnodeUpgrade"))')
    links = [a.get_attribute("href") for a in grp.locator("a.va-side-link").all()]
    qa.check(links[:3] == ["/UpgradeCenter", "/ZnodeUpgrade", "/PostMigration"] and "/ScriptJobs" in links,
             f"ZnodeUpgrade master menu: Upgrade Center, ZnodeUpgrade from 9x to 10x, Post Migration Scripts (+ its menus), Scheduled script jobs ({links})")
    mig = p.locator('#va-side .va-side-group:has(a[href="/Migration/Wizard"])')
    qa.check(mig.count() == 1 and mig.locator('a[href="/ScriptJobs"]').count() == 0, "script jobs left the Migration menu")
    qa.check(p.locator("#uc-journey svg .va-node").count() == 3, "Upgrade Center draws the three-stage journey")
    no_errors("Upgrade Center")
    r = p.goto(BASE + "/Migration/Jobs", wait_until="load")
    qa.check(p.url.rstrip("/").endswith("/ScriptJobs"), "the old /Migration/Jobs address redirects to /ScriptJobs")

    qa.visit("/ScriptJobs")
    side = p.inner_text("#va-side")
    qa.check("Scheduled script jobs" in side, "left menu lists Scheduled script jobs")
    qa.check(p.locator("#sj-kpis .sj-kpi").count() >= 6, "overview shows the counters")
    no_errors("overview")

    # ---- new job
    name = "QA job " + uuid.uuid4().hex[:4]
    p.click("text=➕ New job"); p.wait_for_url(re.compile(r"/ScriptJobs/Edit$")); p.wait_for_timeout(1200)
    p.fill("#sj-name", name); p.fill("#sj-desc", "QA: sync orders then log")
    p.select_option("#sj-kind", "daily"); p.fill("#sj-time", "03:15")
    p.fill("#sj-tz", "UTC")
    p.select_option("#sj-notify", "never")
    card = p.locator(".sj-step").nth(0)
    card.locator('[data-k="name"]').fill("Sync orders")
    card.locator('[data-k="targetRef"]').select_option(ref)
    card.locator('[data-k="targetDb"]').fill(A)
    card.locator('[data-k="script"]').fill("EXEC dbo.usp_Sync;")
    card.locator('[data-act="test"]').click()
    qa.check(wait_text(".sj-step >> nth=0", "Connected", 20), "Test connection reports the platform and server")
    qa.check("SQL Server" in card.inner_text(), "step shows the detected platform (SQL Server)")
    p.click("#sj-add-step")
    card2 = p.locator(".sj-step").nth(1)
    qa.check(card2.locator('[data-k="targetRef"]').input_value() == ref, "a new step starts on the previous step's instance")
    card2.locator('[data-k="name"]').fill("Write log")
    card2.locator('[data-k="targetDb"]').fill(B)
    card2.locator('[data-k="script"]').fill("INSERT dbo.Log VALUES ('done');")
    p.wait_for_timeout(1500)
    qa.check(p.locator("#sj-flow svg .va-node").count() == 2, "the flow diagram draws both steps")
    qa.check("Daily at 03:15" in p.inner_text("#sj-sched-preview"), "schedule preview says Daily at 03:15")
    qa.check("No blocking problem" in p.inner_text("#sj-issues"), "validation finds no blocking problem")

    # a forbidden statement is refused live
    card2.locator('[data-k="script"]').fill("DROP DATABASE SjQaB;")
    qa.check(wait_text("#sj-issues", "DROP DATABASE", 10), "DROP DATABASE is reported as blocking")
    card2.locator('[data-k="script"]').fill("INSERT dbo.Log VALUES ('done');")
    p.wait_for_timeout(1200)
    shot("sj-edit-new")

    p.click("#sj-save")
    p.wait_for_url(re.compile(r"/ScriptJobs/Edit/\d+$"), timeout=20000); p.wait_for_timeout(1500)
    job_id = int(p.url.rsplit("/", 1)[1])
    qa.check("not been approved" in p.inner_text("#sj-approval"), "a saved job waits for approval")
    p.fill("#sj-confirm", "wrong"); p.click("#sj-approve"); p.wait_for_timeout(800)
    qa.check("Type the job name" in p.inner_text("#sj-msg"), "a wrong name is refused")
    qa.take_errors()   # the refusal is an expected 400
    p.fill("#sj-confirm", name); p.click("#sj-approve")
    qa.check(wait_text("#sj-approval", "Approved by", 15), "approved by typing the job name")
    qa.check("next" in p.inner_text("#sj-approval"), "approval panel shows the next scheduled run")
    no_errors("editor")

    # ---- run now
    p.click("#sj-run-now")
    p.wait_for_url(re.compile(r"/ScriptJobs/Run/\d+$"), timeout=20000)
    qa.check(wait_text("#sj-run-title", "Succeeded", 60), "run finishes Succeeded")
    p.wait_for_timeout(2500)
    qa.check(p.locator("#sj-flow svg .va-node.t-ok").count() == 2, "run flow shows both steps succeeded")
    qa.check(p.locator("#sj-gantt svg .va-bar").count() == 2, "step timeline draws both steps")
    qa.check("orders synced" in p.inner_text("#sj-log"), "PRINT output of the procedure is in the log")
    qa.check(sqlcmd("SELECT COUNT(*) FROM dbo.Orders WHERE Synced = 1", A) == "3" and sqlcmd("SELECT COUNT(*) FROM dbo.Log", B) == "1", "both databases were changed")
    shot("sj-run-ok")
    no_errors("run viewer")

    # ---- a failing step stops the job; retry starts at it
    qa.visit(f"/ScriptJobs/Edit/{job_id}")
    p.locator(".sj-step").nth(1).locator('[data-k="script"]').fill("INSERT dbo.Missing VALUES (1);")
    p.click("#sj-add-step")
    c3 = p.locator(".sj-step").nth(2)
    c3.locator('[data-k="name"]').fill("After")
    c3.locator('[data-k="targetDb"]').fill(B)
    c3.locator('[data-k="script"]').fill("INSERT dbo.Log VALUES ('after');")
    p.click("#sj-save")
    qa.check(wait_text("#sj-approval", "changed since they were approved", 15), "changing a script withdraws the approval")
    p.fill("#sj-confirm", name); p.click("#sj-approve"); qa.check(wait_text("#sj-approval", "Approved by", 15), "approved again")
    p.click("#sj-run-now"); p.wait_for_url(re.compile(r"/ScriptJobs/Run/\d+$"), timeout=20000)
    qa.check(wait_text("#sj-run-title", "Failed", 60), "run with a broken step ends Failed")
    p.wait_for_timeout(2500)
    qa.check(p.locator("#sj-flow svg .va-node.t-bad").count() == 1 and p.locator("#sj-flow svg .va-node.t-skip").count() == 1, "flow shows the failed step and the step that never ran")
    qa.check("Invalid object name" in p.inner_text("#sj-run-steps"), "the SQL error is shown on the step")
    qa.check(p.locator("#sj-retry").count() == 1 and "step 2" in p.inner_text("#sj-retry"), "Retry from step 2 is offered")
    shot("sj-run-failed")
    sqlcmd("CREATE TABLE dbo.Missing (x int);", B)
    p.click("#sj-retry"); p.wait_for_url(re.compile(r"/ScriptJobs/Run/\d+$"), timeout=20000)
    qa.check(wait_text("#sj-run-title", "Succeeded", 60), "after the fix the retry succeeds")
    p.wait_for_timeout(2500)
    qa.check("Skipped" in p.inner_text("#sj-run-steps") and "retry of" in p.inner_text("#sj-run-sub"), "the retry skipped step 1 and says what it retries")
    qa.check(sqlcmd("SELECT COUNT(*) FROM dbo.Log WHERE Msg = 'after'", B) == "1", "the last step ran once")

    # ---- overview
    qa.visit("/ScriptJobs", settle=2500)
    qa.check(name in p.inner_text("#sj-jobs"), "the job is listed")
    qa.check(p.locator("#sj-timeline svg .va-bar").count() >= 3, "timeline shows the runs of the last 24 hours")
    qa.check(p.locator("#sj-timeline svg .va-next").count() >= 1, "timeline shows the next scheduled run")
    qa.check(p.locator("#sj-runs tbody tr").count() >= 3, "run history lists the runs")
    shot("sj-overview")
    sw = p.locator(f'[data-enable="{job_id}"]')
    sw.uncheck(); p.wait_for_timeout(1500)
    qa.check("next" not in p.locator(f'#sj-jobs tr:has([data-enable="{job_id}"])').inner_text(), "turning the schedule off removes the next run")
    p.locator(f'[data-enable="{job_id}"]').check(); p.wait_for_timeout(1500)
    no_errors("overview after runs")

    # ---- the hub shows the runs
    qa.visit("/UpgradeCenter", settle=2500)
    qa.check(name in p.inner_text("#uc-activity"), "Upgrade Center lists the job's runs under Recent activity")
    qa.check(p.locator("#uc-journey svg .va-node.t-ok").count() >= 1, "the script-jobs stage is coloured by its last (successful) run")
    shot("uc-hub")
    no_errors("Upgrade Center with runs")

    # ---- phone width
    for path in ["/ScriptJobs", f"/ScriptJobs/Edit/{job_id}", "/UpgradeCenter"]:
        p.set_viewport_size({"width": 390, "height": 844}); qa.visit(path, settle=1800)
        sx = p.evaluate("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")
        qa.check(sx <= 1, f"{path}: no sideways scroll at 390 px ({sx})")
    p.set_viewport_size({"width": 1500, "height": 950})

    # ---- remove the job (history kept)
    qa.visit(f"/ScriptJobs/Edit/{job_id}")
    p.click("#sj-remove"); p.wait_for_url(re.compile(r"/ScriptJobs$"), timeout=20000); p.wait_for_timeout(1500)
    qa.check(name not in p.inner_text("#sj-jobs") and name in p.inner_text("#sj-runs"), "a removed job leaves the list but keeps its run history")
finally:
    try:
        for db in (A, B): sqlcmd(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END;")
    except Exception as e: print("cleanup:", e)
    qa.finish()
