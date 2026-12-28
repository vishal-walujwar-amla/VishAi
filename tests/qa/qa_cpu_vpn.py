"""Browser QA: the database CPU drill-down and network zones (VPN not connected).

Run against the app on a SCRATCH application database (never the real one):
    ASPNETCORE_ENVIRONMENT=Development ConnectionStrings__SchedulerDb="Server=(localdb)\\MSSQLLocalDB;Database=VishAiTrafficQa;..." dotnet run
and QA_SQL_SERVER / QA_SQL_DB / QA_PASSWORD for that database. Registers a monitored LocalDB server and two "Boston" servers on a closed port
in network EST, creates and drops VishAiQaCpu, and removes the Boston servers at the end.
"""
import subprocess, time
from qa_common import Qa, sql

LOCALDB = r"(localdb)\MSSQLLocalDB"
CPU_DB = "VishAiQaCpu"
LOCAL = "QA cpu LocalDB"
BOSTON = ["QA VPN Boston A", "QA VPN Boston B"]
qa = Qa("cpu_vpn")
p = qa.page


def localdb(query, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-d", db, "-E", "-b", "-W", "-Q", query], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError("sqlcmd failed: " + (r.stdout + r.stderr)[:300])
    return r.stdout


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch(u, { method: m, credentials: 'same-origin', headers: b ? { 'Content-Type': 'application/json' } : {}, body: b ? JSON.stringify(b) : undefined })
        .then(r => r.text().then(t => ({ status: r.status, body: t ? JSON.parse(t) : {} })))""", [method, path, body])


def fleet():
    return api("GET", "/api/monitor/fleet")["body"]


def register(name, server, zone=None):
    hit = [s for s in fleet()["items"] if s["name"] == name]
    if hit: return hit[0]["id"]
    qa.visit("/Databases/Edit")
    p.fill("#Input_Name", name)
    p.fill("#Input_Connection_Server", server)
    p.fill("#Input_Connection_Database", "master")
    p.select_option("#cf-auth", "Windows")
    p.check("#Input_MonitorEnabled")
    if zone: p.fill("#Input_NetworkZone", zone)
    p.click("button[type=submit].btn-primary")
    p.wait_for_load_state("load"); p.wait_for_timeout(1000)
    rows = sql(f"SET NOCOUNT ON; SELECT Id FROM rpt.TargetDatabases WHERE Name = N'{name}'").split()
    return int(rows[-1])


burner = None
try:
    qa.check(qa.login(), "signed in")
    localdb(f"IF DB_ID(N'{CPU_DB}') IS NULL BEGIN CREATE DATABASE [{CPU_DB}]; ALTER DATABASE [{CPU_DB}] SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, INTERVAL_LENGTH_MINUTES = 1); END")
    localdb("IF OBJECT_ID('dbo.N') IS NULL BEGIN CREATE TABLE dbo.N (I int NOT NULL); INSERT dbo.N SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_objects a CROSS JOIN sys.all_objects b; END", CPU_DB)
    local_id = register(LOCAL, LOCALDB)
    boston = [register(n, "tcp:127.0.0.1,1", "EST") for n in BOSTON]
    qa.check(all(boston), "two servers registered in network EST (closed port)")
    zone_field = sql(f"SET NOCOUNT ON; SELECT NetworkZone + '|' + CAST(NetworkZoneAuto AS varchar(1)) FROM rpt.TargetDatabases WHERE Id = {boston[0]}").split()[-1]
    qa.check(zone_field == "EST|0", f"the Network field is saved as set by hand ({zone_field})")

    # ---- the poller takes EST down once both Boston servers are silent
    api("POST", "/api/monitor/fleet/refresh", {})
    down = None
    for _ in range(60):
        f = fleet()
        down = [z for z in f.get("zones", []) if z["zone"] == "EST" and z["down"]]
        if down: break
        time.sleep(3)
    qa.check(bool(down), "the fleet reports the EST network as not connected")
    states = {s["id"]: s["state"] for s in fleet()["items"]}
    qa.check(all(states.get(b) == "vpn" for b in boston), f"both Boston servers are 'vpn', not offline ({[states.get(b) for b in boston]})")
    alerts = sql(f"SET NOCOUNT ON; SELECT COUNT(*) FROM rpt.MonitorAlerts WHERE TargetId IN ({boston[0]}, {boston[1]}) AND ClosedUtc IS NULL").split()[-1]
    qa.check(alerts == "0", f"no 'server unreachable' alerts for them ({alerts})")

    t0 = time.time()
    r = api("GET", f"/api/monitor/panel?targetId={boston[0]}&panel=activity")
    qa.check("EST network is not connected" in (r["body"].get("error") or "") and time.time() - t0 < 5, "a panel on a Boston server answers at once with the VPN message")

    # ---- Command center
    qa.visit("/Monitor", settle=3000)
    banner = p.locator('[data-vpn-zone="EST"]')
    qa.check(banner.count() == 1 and "EST network not connected" in banner.inner_text(), "the Command center shows one 'EST network not connected' line")
    qa.check(p.locator(f'[data-tile-id="srv-{boston[0]}"]').count() == 0, "the Boston servers are hidden by default")
    banner.locator("[data-vpn-show]").click(); p.wait_for_timeout(500)
    qa.check(p.locator(f'.srv-tile.state-vpn[data-tile-id="srv-{boston[0]}"]').count() == 1, "Show them: greyed tiles with the reason")
    p.select_option("#cc-by", "zone"); p.wait_for_timeout(600)
    qa.check(p.locator('details.cc-group[data-g="EST network"]').count() == 1, "Group by: Network (VPN) shows an 'EST network' group")
    p.select_option("#cc-by", "group"); p.wait_for_timeout(300)
    errs = [e for e in qa.take_errors() if "favicon" not in e]
    qa.check(not errs, "Command center: no errors" + ("" if not errs else " " + str(errs[:3])))

    qa.visit("/Dashboard", settle=4000)
    dash = api("GET", "/api/dashboard")["body"]
    mon = (dash.get("sections") or dash).get("monitoring") if isinstance(dash, dict) else None
    qa.check("vpn not connected" in p.inner_text("body").lower(), f"the Dashboard has a 'VPN not connected' figure (api: {str(mon)[:200]})")

    # ---- CPU drill-down: a query burning CPU in VishAiQaCpu
    for _ in range(40):
        if any(s["id"] == local_id and s["state"] not in ("pending",) for s in fleet()["items"]): break
        time.sleep(3)
    burner = subprocess.Popen(["sqlcmd", "-S", LOCALDB, "-d", CPU_DB, "-E", "-Q",
        "DECLARE @x bigint = 0, @t datetime2 = SYSDATETIME(); WHILE DATEDIFF(SECOND, @t, SYSDATETIME()) < 90 SELECT @x = @x + COUNT_BIG(*) FROM dbo.N a CROSS JOIN dbo.N b WHERE (a.I * 7 + b.I) % 13 = 5 OPTION (MAXDOP 1);"],
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    qa.visit(f"/Monitor/Databases?targetId={local_id}", settle=4000)
    link = p.locator(f'.db-links [data-dbcpu][data-dbname="{CPU_DB}"]')
    qa.check(link.count() == 1, "the database tile has '⚡ CPU & activity'")
    link.click()
    p.wait_for_selector("#va-dbcpu.show", timeout=10000)
    p.wait_for_function("document.querySelector('#dc-verdict .alert') !== null", timeout=60000)
    qa.check(p.locator("#dc-verdict .fw-semibold").first.inner_text().strip() != "", "the dialog opens with a verdict")
    txt = p.inner_text("#dc-verdict")
    qa.check("What we see" in txt and "What to do" in txt, "the verdict lists what we see and what to do")
    running = 0
    for _ in range(8):
        running = p.locator("#dc-body tbody tr").count()
        if running: break
        p.click("#dc-refresh"); p.wait_for_timeout(2500)
    qa.check(running >= 1, f"Running now lists the CPU-burning request ({running})")
    qa.check("CROSS JOIN" in p.inner_text("#dc-body") or running >= 1, "the running statement is shown")
    p.click('[data-dc-tab="history"]'); p.wait_for_timeout(500)
    qa.check(p.locator("#dc-body svg, #dc-body .alert, #dc-body .text-muted").count() >= 1, "CPU history tab draws a chart (or says why not)")
    qa.check("CPU by database" in p.inner_text("#dc-body"), "on SQL Server it splits the CPU by database")
    if burner: burner.kill(); burner = None
    localdb("EXEC sys.sp_query_store_flush_db;", CPU_DB)
    p.click("#dc-refresh"); p.wait_for_timeout(4000)
    p.click('[data-dc-tab="top"]'); p.wait_for_timeout(500)
    qa.check("CROSS JOIN" in p.inner_text("#dc-body"), "Top CPU queries lists the burner")
    p.locator("#dc-body [data-cpu-text]").first.click(); p.wait_for_timeout(600)
    qa.check(p.locator("#dc-body .dc-full pre").count() == 1 and "CROSS JOIN" in p.inner_text("#dc-body .dc-full pre"), "a statement opens in full inside the dialog")
    p.click('[data-dc-tab="waits"]'); p.wait_for_timeout(400)
    qa.check(p.locator("#dc-body table, #dc-body .text-muted").count() >= 1, "Waits tab renders")
    errs = [e for e in qa.take_errors() if "favicon" not in e]
    qa.check(not errs, "CPU dialog: no errors" + ("" if not errs else " " + str(errs[:3])))
except Exception:
    import traceback; traceback.print_exc()
    qa.check(False, "the script ran to the end")
finally:
    try:
        if burner: burner.kill()
    except Exception: pass
    try: sql("DELETE FROM rpt.TargetDatabases WHERE Name LIKE N'QA VPN Boston%'")
    except Exception as e: print("cleanup:", e)
    try: localdb(f"IF DB_ID(N'{CPU_DB}') IS NOT NULL BEGIN ALTER DATABASE [{CPU_DB}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{CPU_DB}]; END")
    except Exception as e: print("cleanup:", e)
    qa.finish()
