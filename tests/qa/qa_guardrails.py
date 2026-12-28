"""Browser QA: guardrails (Admin › Guardrails, the write gate in the console, the request header, the lock switch, the audit chain).

Needs: the app running against a SCRATCH application database on LocalDB (never the real one), for example
    ASPNETCORE_ENVIRONMENT=Development ConnectionStrings__SchedulerDb="Server=(localdb)\\MSSQLLocalDB;Database=VishAiTrafficQa;Trusted_Connection=True;Encrypt=False"
    dotnet run --no-launch-profile --urls "https://localhost:7180;http://localhost:5180"
and QA_USER / QA_PASSWORD for an administrator of that database. Creates and drops its own target database VishAiGuardQaTarget.
"""
import subprocess, time
from qa_common import Qa, BASE

LOCALDB = r"(localdb)\MSSQLLocalDB"
TARGET_DB = "VishAiGuardQaTarget"
SERVER = "QA-guard | LocalDB CWAC |Munro | Pipe"   # pipes and uneven spaces, like real server names
qa = Qa("guardrails")
p = qa.page


def localdb(query, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-d", db, "-E", "-b", "-W", "-Q", query], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError("sqlcmd failed: " + (r.stdout + r.stderr)[:300])
    return r.stdout


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch(u, { method: m, credentials: 'same-origin', headers: b ? { 'Content-Type': 'application/json' } : {}, body: b ? JSON.stringify(b) : undefined })
        .then(r => r.text().then(t => ({ status: r.status, body: t ? JSON.parse(t) : {} })))""", [method, path, body])


def console(target, sql, allow=True, confirm=None, db=TARGET_DB):
    return api("POST", "/api/monitor/console", {"targetId": target, "database": db, "sql": sql, "allowChanges": allow, "confirmText": confirm})["body"]


def register():
    """A LocalDB server registered through the Databases page; returns its numeric id."""
    g = api("GET", "/api/admin/guardrails")["body"]
    hit = [t for t in g["targets"] if t["name"] == SERVER]
    if hit: return int(hit[0]["ref"][2:])
    qa.visit("/Databases/Edit")
    p.fill("#Input_Name", SERVER)
    p.fill("#Input_Connection_Server", LOCALDB)
    p.fill("#Input_Connection_Database", "master")
    p.select_option("#cf-auth", "Windows")
    p.click("button[type=submit].btn-primary")
    p.wait_for_load_state("load"); p.wait_for_timeout(1000)
    g = api("GET", "/api/admin/guardrails")["body"]
    return int([t for t in g["targets"] if t["name"] == SERVER][0]["ref"][2:])


try:
    localdb(f"IF DB_ID(N'{TARGET_DB}') IS NULL CREATE DATABASE [{TARGET_DB}];")
    qa.check(qa.login(), "signed in")
    tid = register()
    ref = f"m:{tid}"

    # ---- the page
    qa.visit("/Admin/Guardrails", settle=2500)
    qa.check(p.locator("#gr-targets table tbody tr").count() >= 1, "Guardrails lists the servers")
    row = p.locator(f'#gr-targets tr:has([data-allow="{ref}"])')
    qa.check(row.count() == 1 and not row.locator("[data-allow]").is_checked(), "a newly registered server starts with Allow changes off")
    qa.check(row.locator("[data-prod]").is_checked() and "(default)" in row.inner_text(), "a registered server is production by default")
    qa.check(p.locator('a.va-side-link[href="/Admin/Guardrails"]').count() + p.locator('a[href="/Admin/Guardrails"]').count() >= 1, "Guardrails is in the menu")
    errs = [e for e in qa.take_errors() if "favicon" not in e]
    qa.check(not errs, "Guardrails page: no errors" + ("" if not errs else " " + str(errs[:3])))

    # ---- refused while Allow changes is off
    r = console(tid, "CREATE TABLE dbo.GuardQa (Id int)")
    qa.check(r.get("guard") == "not_allowed" and "Allow changes" in (r.get("blocked") or ""), f"a change is refused while Allow changes is off ({r.get('guard')})")

    # ---- allow changes through the page: the switch asks for the server name
    p.once("dialog", lambda d: d.accept(SERVER))
    row.locator("[data-allow]").check()
    p.wait_for_timeout(1500)
    g = api("GET", "/api/admin/guardrails")["body"]
    qa.check([t for t in g["targets"] if t["ref"] == ref][0]["allowChanges"], "Allow changes switched on with one confirmation (name with | and spaces)")
    qa.check(p.locator('[data-all="on"]').count() == 1 and p.locator('[data-all="off"]').count() == 1, "the page offers Allow changes on / off for every server")
    ok = api("POST", "/api/admin/guardrails/target", {"ref": ref, "production": False, "confirm": "qa-guard|localdb cwac|munro|pipe"})
    qa.check(ok["status"] == 200, f"a typed name matches whatever the spaces and capitals ({ok['status']})")
    api("POST", "/api/admin/guardrails/target", {"ref": ref, "production": True})
    bad = api("POST", "/api/admin/guardrails/target", {"ref": ref, "production": False, "confirm": "wrong"})
    qa.check(bad["status"] == 400 and bad["body"].get("needsConfirm"), "marking a server as not production needs its name")

    # ---- production: the database name must be typed
    r = console(tid, "CREATE TABLE dbo.GuardQa (Id int)")
    qa.check(r.get("needsConfirm") and r.get("confirmTarget") == TARGET_DB, f"production server: the change asks for the database name ({r.get('guard')})")
    r = console(tid, "CREATE TABLE dbo.GuardQa (Id int)", confirm=TARGET_DB)
    qa.check(not r.get("blocked") and not r.get("error") and r.get("changed"), "with the database name typed the change runs")
    qa.check("GuardQa" in localdb("SELECT name FROM sys.tables", TARGET_DB), "the table exists on the target")

    # ---- forbidden: never, even hidden and read-only
    r = console(tid, "EXEC('xp_' + 'cmdshell ''dir''')", allow=False)
    qa.check(r.get("guard") == "forbidden", f"xp_cmdshell split across strings is refused on a read-only run ({r.get('guard')})")
    r = console(tid, "EXEC sp_executesql N'DROP DATABASE [VishAiGuardQaTarget]'", confirm=TARGET_DB)
    still = TARGET_DB in localdb("SELECT name FROM sys.databases")
    qa.check(r.get("guard") == "forbidden" and still, f"DROP DATABASE in dynamic SQL is refused, the database is still there ({r.get('guard')})")

    # ---- destructive on a non-production server still asks
    api("POST", "/api/admin/guardrails/target", {"ref": ref, "production": False, "confirm": SERVER})
    r = console(tid, "DELETE FROM dbo.GuardQa")
    qa.check(r.get("needsConfirm") and "DELETE without WHERE" in (r.get("blocked") or ""), "DELETE without WHERE asks for the name even on a non-production server")
    r = console(tid, "INSERT INTO dbo.GuardQa VALUES (1)")
    qa.check(r.get("changed") and not r.get("blocked"), "an ordinary change on a non-production server runs without typing")

    # ---- the application's own database
    r = console(0, "UPDATE rpt.AppUsers SET IsActive = IsActive WHERE 1 = 0", db=None)
    qa.check(bool(r.get("blocked")), f"the application's own database is refused ({r.get('guard')})")

    # ---- lock all changes
    lock = api("POST", "/api/admin/guardrails/lock", {"lock": True, "reason": "QA freeze", "confirm": "LOCK"})
    qa.check(lock["status"] == 200, "Lock all changes with LOCK typed")
    time.sleep(6)   # the setting is cached for 5 s
    r = console(tid, "INSERT INTO dbo.GuardQa VALUES (2)")
    qa.check(r.get("guard") == "locked" and "QA freeze" in (r.get("blocked") or ""), "while locked every change is refused, with the reason")
    qa.visit("/Admin/Guardrails", settle=2000)
    qa.check("All changes are locked" in p.locator("#gr-lock").inner_text(), "the page shows the lock")
    p.once("dialog", lambda d: d.accept("UNLOCK"))
    p.click("#gr-unlock"); p.wait_for_timeout(1500)
    qa.check(not api("GET", "/api/admin/guardrails")["body"]["locked"], "unlocked from the page with UNLOCK typed")

    # ---- request header and rate limit answers
    raw = p.request.post(BASE + "/api/monitor/console", data={"targetId": tid, "sql": "SELECT 1"}, ignore_https_errors=True)
    qa.check(raw.status == 400 and "header" in raw.text().lower(), f"a changing API call without the request header is refused ({raw.status})")

    # ---- decisions and the audit trail
    ev = api("GET", "/api/admin/guardrails/events?take=50&kind=refused")["body"]
    qa.check(any("locked" in (e.get("detail") or "") for e in ev), "refusals are listed with their reason")
    time.sleep(25)   # the sealer runs every 15 s and waits 5 s for new rows
    v = api("GET", "/api/admin/guardrails/verify")["body"]
    mon = [t for t in v["tables"] if t["table"] == "rpt.MonitorAudit"][0]
    qa.check(v["ok"] and mon["sealed"] > 0, f"the audit trail is sealed and intact ({mon['verdict']}, {mon['sealed']} sealed)")
    qa.visit("/Admin/Guardrails", settle=2000)
    p.click("#gr-verify"); p.wait_for_selector("#gr-verify-out .alert", timeout=30000)
    qa.check("Intact." in p.locator("#gr-verify-out").inner_text(), "Check the audit trail on the page says intact")

    # ---- the job monitor is read-only
    p.goto(BASE + "/hangfire/recurring", wait_until="load")
    qa.check(p.locator("button.js-jobs-list-command").count() == 0, "the job monitor offers no trigger or delete buttons")
finally:
    try:
        api("POST", "/api/admin/guardrails/lock", {"lock": False, "confirm": "UNLOCK"})
        api("POST", "/api/admin/guardrails/target", {"ref": f"m:{tid}", "allowChanges": False, "production": True})
    except Exception:
        pass
    try: localdb(f"IF DB_ID(N'{TARGET_DB}') IS NOT NULL BEGIN ALTER DATABASE [{TARGET_DB}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{TARGET_DB}]; END")
    except Exception as e: print("cleanup:", e)
    qa.finish()
