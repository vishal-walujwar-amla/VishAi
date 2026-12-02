"""Browser QA: Azure Storage maintenance (Storage jobs and Bulk cleanup pages) and Admin > Background jobs.

Run the app on a SCRATCH application database (it inserts storage runs), e.g. LocalDB database VishAiQaMaint, with a test administrator:
    ASPNETCORE_ENVIRONMENT=Development Admin__Username=qaadmin Admin__Password=... ConnectionStrings__SchedulerDb=<scratch> dotnet run --urls https://localhost:7191
    QA_BASE=https://localhost:7191 QA_DB="Server=(localdb)\\MSSQLLocalDB;Database=VishAiQaMaint;Integrated Security=True" python tests/qa/qa_maintenance.py
"""
import os, re, subprocess
from qa_common import Qa, BASE

DB = os.environ.get("QA_DB", "")
if "VishAiQa" not in DB:
    raise SystemExit("QA_DB must point at a scratch database whose name contains VishAiQa")
SERVER = re.search(r"Server=([^;]+)", DB).group(1)
NAME = re.search(r"Database=([^;]+)", DB).group(1)


def sql(q):
    out = subprocess.run(["sqlcmd", "-S", SERVER, "-d", NAME, "-E", "-I", "-b", "-h", "-1", "-W", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if out.returncode != 0:
        raise SystemExit("sqlcmd failed: " + out.stderr + out.stdout)
    return out.stdout.strip()


def seed():
    sql("DELETE FROM rpt.AzsRunItems; DELETE FROM rpt.AzsRuns;")
    rows = [
        ("Preview", "DryRun", "Queued", 1, "GETUTCDATE()"), ("Preview", "DryRun", "Queued", 1, "GETUTCDATE()"),
        ("Execute", "Delete", "Queued", 1, "GETUTCDATE()"), ("Execute", "Delete", "Running", 1, "GETUTCDATE()"),
        ("Inventory", "DryRun", "Succeeded", 0, "DATEADD(day,-40,GETUTCDATE())"), ("Execute", "Delete", "Failed", 0, "DATEADD(day,-40,GETUTCDATE())"),
        ("Preview", "DryRun", "Succeeded", 0, "DATEADD(hour,-2,GETUTCDATE())"),
    ]
    for k, m, st, act, created in rows:
        fin = "NULL" if act else created
        sql(f"INSERT rpt.AzsRuns (Kind, Mode, AccountId, AccountName, Container, Status, [Trigger], Active, StopRequested, Scanned, Matched, Eligible, Protected, Deleted, Skipped, FailedCount, BytesScanned, BytesEligible, BytesReclaimed, Truncated, CreatedUtc, FinishedUtc, HeartbeatUtc) "
            f"VALUES ('{k}', '{m}', 999, 'QA account', 'qa-{k.lower()}', '{st}', 'Manual', {act}, 0, 0,0,0,0,0,0,0,0,0,0,0, {created}, {fin}, GETUTCDATE())")
    sql("INSERT rpt.AzsRunItems (RunId, Container, BlobName, Size, Decision) SELECT Id, Container, 'f1', 1, 'Delete' FROM rpt.AzsRuns WHERE Active = 0;")
    # each queued run gets a parked background job ("Awaiting"), so the app's sweep leaves it alone instead of starting it for this fake account
    for rid in sql("SELECT Id FROM rpt.AzsRuns WHERE Status = 'Queued'").split():
        jid = sql("INSERT [HangFire].[Job] (StateName, InvocationData, Arguments, CreatedAt) OUTPUT INSERTED.Id VALUES ('Awaiting', '{}', '[]', GETUTCDATE());")
        sql(f"UPDATE rpt.AzsRuns SET HangfireJobId = '{jid}' WHERE Id = {rid};")


q = Qa("maintenance")
p = q.page
answers = []
# prompts take the next prepared answer (none left = cancel); plain confirm() dialogs are accepted
p.on("dialog", lambda d: (d.accept(answers.pop(0)) if answers else d.dismiss()) if d.type == "prompt" else d.accept())
try:
    seed()
    q.check(q.login(), "admin signs in")

    # ---------------- Storage jobs: maintenance panel
    p.goto(BASE + "/Storage/Jobs"); p.wait_for_selector("#azs-maint h5", timeout=20000)
    txt = p.inner_text("#azs-maint")
    q.check("Maintenance" in txt, "the Storage jobs page shows the Maintenance panel")
    q.check("2 queued · 0 running" in txt, "scan queue: 2 queued")
    q.check("1 queued · 1 running" in txt, "delete queue: 1 queued, 1 running")
    q.check("2 finished runs" in txt or "3 finished runs" in txt, "run history is counted")

    answers[:] = ["reset"]                                           # wrong word: refused, nothing changes
    p.select_option("#azm-scope", "scan"); p.click("#azm-reset"); p.wait_for_timeout(1200)
    q.check("Type RESET" in p.inner_text("#azm-msg"), "a wrong confirmation word is refused")
    q.check(sql("SELECT COUNT(*) FROM rpt.AzsRuns WHERE Status = 'Queued'") == "3", "nothing was stopped")

    answers[:] = ["RESET"]
    p.select_option("#azm-scope", "scan"); p.click("#azm-reset"); p.wait_for_timeout(1500)
    q.check("2 waiting run(s) removed" in p.inner_text("#azm-msg"), "scan queue reset stops the 2 waiting dry runs")
    q.check(sql("SELECT COUNT(*) FROM rpt.AzsRuns WHERE Kind = 'Preview' AND Status = 'Stopped' AND Error LIKE '%queue reset%'") == "2", "the dry runs are Stopped with a reason")
    q.check(sql("SELECT COUNT(*) FROM rpt.AzsRuns WHERE Kind = 'Execute' AND Status = 'Queued'") == "1", "the delete queue is untouched")

    answers[:] = ["RESET"]
    p.select_option("#azm-scope", "delete"); p.check("#azm-running"); p.click("#azm-reset"); p.wait_for_timeout(1500)
    q.check("1 waiting run(s) removed from the queue, 1 running run(s) stopping" in p.inner_text("#azm-msg"), "delete queue reset with running ticked")
    q.check(sql("SELECT COUNT(*) FROM rpt.AzsRuns WHERE Status = 'Running' AND StopRequested = 1") == "1", "the running delete is asked to stop")

    p.click("#azm-counters"); p.wait_for_timeout(1500)
    q.check("Counters restarted" in p.inner_text("#azm-msg"), "counters reset")
    q.check("since " in p.inner_text("#azs-maint"), "the panel shows the counters' start")

    answers[:] = ["DELETE"]
    p.fill("#azm-days", "30"); p.click("#azm-clear"); p.wait_for_timeout(1500)
    m = p.inner_text("#azm-msg")
    q.check("2 run(s) and 2 file row(s) deleted" in m, "history cleanup deletes the two 40-day-old runs: " + m)
    q.check(sql("SELECT COUNT(*) FROM rpt.AzsRuns WHERE Kind = 'Preview' AND Status = 'Succeeded'") == "1", "the 2-hour-old run is kept")
    q.check(int(sql("SELECT COUNT(*) FROM rpt.AzsAudit WHERE Operation IN ('QueueReset','CountersReset','HistoryCleared')")) >= 4, "every action is in the storage audit")

    answers[:] = ["DELETE"]
    p.fill("#azm-days", "0"); p.click("#azm-clear"); p.wait_for_timeout(1200)
    q.check("at least the last day" in p.inner_text("#azm-msg"), "0 days is refused")

    # ---------------- Overview counters label
    # (this scratch database has no storage account, so the page shows the connect card; the counters' data is checked on the API)
    ov = p.request.get(BASE + "/api/azure-storage/overview").json()
    q.check(ov["runs7"]["resetUtc"] is not None and ov["runs7"]["sinceUtc"] == ov["runs7"]["resetUtc"], "the overview counters count from the reset")

    # ---------------- Bulk cleanup page has the same panel
    p.goto(BASE + "/Storage/Cleanup"); p.wait_for_selector("#azs-maint h5", timeout=20000)
    q.check("Queue reset" in p.inner_text("#azs-maint"), "the Bulk cleanup page shows the Maintenance panel")

    # ---------------- Admin > Background jobs
    p.goto(BASE + "/Admin/Jobs"); p.wait_for_selector("#bj-queues table", timeout=20000)
    t = p.inner_text("#bj-root")
    for name in ["default", "storage", "storage_delete"]:
        q.check(name in t, f"queue {name} is listed")
    q.check("-storage-delete" in p.inner_text("#bj-servers"), "the storage-delete server is listed with its workers")
    p.click("#bj-counters-reset"); p.wait_for_timeout(1500)
    q.check("Counters restarted" in p.inner_text("#bj-msg"), "background counters reset")
    answers[:] = ["no"]
    p.click("#bj-history-clear"); p.wait_for_timeout(1200)
    q.check("Type DELETE" in p.inner_text("#bj-msg"), "history cleanup needs DELETE")
    answers[:] = ["DELETE"]
    p.click("#bj-history-clear"); p.wait_for_timeout(1500)
    q.check("finished job(s) deleted" in p.inner_text("#bj-msg"), "background history cleanup runs")
    q.check(int(sql("SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action IN ('JobCountersReset','JobHistoryCleared')")) >= 2, "background actions are audited")

    # the tile is in the menu for administrators
    p.goto(BASE + "/Dashboard"); p.wait_for_timeout(1000)
    q.check(p.locator("a[href='/Admin/Jobs']").count() > 0, "Background jobs is reachable from the menu")

    # phone width: nothing scrolls sideways
    for path in ["/Admin/Jobs", "/Storage/Jobs"]:
        p.set_viewport_size({"width": 390, "height": 800}); p.goto(BASE + path); p.wait_for_timeout(2000)
        q.check(p.evaluate("document.documentElement.scrollWidth <= window.innerWidth + 1"), f"{path} does not scroll sideways at 390 px")
    p.set_viewport_size({"width": 1500, "height": 950})
    q.check(not [e for e in q.errors if "pageerror" in e or "http 5" in e], "no script errors or server errors: " + "; ".join(q.errors[:3]))
except BaseException as e:
    q.check(False, "the script stopped: " + repr(e)[:400])
finally:
    q.finish()
