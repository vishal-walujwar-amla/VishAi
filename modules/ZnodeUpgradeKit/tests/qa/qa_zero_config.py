"""Browser QA: the standalone host started with NO configuration sets itself up from the Setup page (finds LocalDB, creates the database,
the administrator, loads the scripts bundle found next to the application), then Configuration changes restart it in place.

Prepare a folder <run>/app (published host, no connection string anywhere) and <run>/bundle (a setup bundle), make sure the database
QA_DB (default ZukZeroCfg) does NOT exist on LocalDB, start  dotnet Znode.UpgradeKit.Host.dll --urls https://localhost:7296  from <run>/app, then:
    QA_BASE=https://localhost:7296 QA_RUN=<run> python tests/qa/qa_zero_config.py
"""
import os, subprocess, sys, time
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
from playwright.sync_api import sync_playwright

BASE = os.environ.get("QA_BASE", "https://localhost:7296")
RUN = os.environ["QA_RUN"]
DB = os.environ.get("QA_DB", "ZukZeroCfg")
PW = "ZeroCfg-Admin-2026"
SMTP_SECRET = "Smtp-Secret-QA-777"
results, errors = [], []


def check(ok, text):
    results.append((bool(ok), text)); print(("  PASS " if ok else "  FAIL ") + text)


def sqlcmd(q, db="master"):
    r = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-d", db, "-b", "-W", "-h", "-1", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    return r.stdout.strip()


pw = sync_playwright().start()
browser = pw.chromium.launch(channel="chrome", headless=True, args=["--ignore-certificate-errors"])
ctx = browser.new_context(ignore_https_errors=True, viewport={"width": 1400, "height": 950}, bypass_csp=True)
p = ctx.new_page()
p.on("dialog", lambda d: d.accept())
p.on("pageerror", lambda e: errors.append("pageerror: " + str(e)[:200]))
p.on("response", lambda r: errors.append(f"http {r.status}: {r.url[:150]}") if r.status >= 500 else None)


def wait(cond, seconds=60, step=1.0):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if cond(): return True
        except Exception: pass
        p.wait_for_timeout(int(step * 1000))   # never time.sleep: Playwright would not see navigations meanwhile
    return False


def api(m, u, b=None):
    return p.evaluate("""([m,u,b]) => fetch(u,{method:m,credentials:'same-origin',headers:{'X-ZnodeUpgrade-Request':'1','Content-Type':'application/json'},body:b?JSON.stringify(b):undefined}).then(async r=>({status:r.status,json:await r.json().catch(()=>null)}))""", [m, u, b])


try:
    check(sqlcmd(f"SELECT ISNULL(DB_ID('{DB}'),0)") == "0", f"the database {DB} does not exist before setup")
    p.goto(BASE + "/ZnodeUpgrade"); p.wait_for_timeout(1500)
    check(p.url.rstrip("/").endswith("/Setup"), "any page leads to Setup while nothing is configured")
    check(api("GET", "/api/znode-upgrade/scripts")["status"] == 503, "APIs answer 'not set up yet'")
    errors.clear()   # that 503 was expected
    check(wait(lambda: "Found on this machine" in p.inner_text("#st-probes"), 30), "Setup finds a SQL Server on this machine")
    check(p.input_value("#st-server") != "", "the server is filled in by itself")
    check(wait(lambda: "SQL " in p.inner_text("#st-test-out"), 30), "the found server is tested by itself")
    check(wait(lambda: "upgrade script(s)" in p.inner_text("#st-scripts"), 10) and p.locator("#st-scripts input:checked").count() == 1, "the scripts bundle next to the application is found and chosen")
    p.fill("#st-db", DB); p.press("#st-db", "Tab")
    check(wait(lambda: "will be created" in p.inner_text("#st-test-out"), 30), "a new database name is tested again: it will be created")
    check(p.is_enabled("#st-apass"), "a new database asks for the first administrator")
    p.fill("#st-apass", PW); p.fill("#st-apass2", "different-1")
    p.click("#st-go"); p.wait_for_timeout(500)
    check("differ" in p.inner_text("#st-msg"), "different passwords are refused in the page")
    p.fill("#st-apass2", PW)
    t0 = time.time()
    p.click("#st-go")
    check(wait(lambda: "/Account/Login" in p.url, 240), f"after Set up the application restarts and opens sign-in ({int(time.time() - t0)} s)")
    check(sqlcmd(f"SELECT ISNULL(DB_ID('{DB}'),0)") != "0", "the database was created")
    p.fill("#un", "admin"); p.fill("#pw", PW); p.click("button[type=submit]"); p.wait_for_timeout(1500)
    check("/Account/Login" not in p.url, "the administrator made on the Setup page signs in")
    check(wait(lambda: (api("GET", "/api/host/import")["json"] or {}).get("finishedUtc") is not None, 300, 3), "the scripts load in the background after the start")
    imp = api("GET", "/api/host/import")["json"]
    check(not imp.get("error") and imp.get("problems") == 0, "the script load finished without problems: " + str(imp.get("error")))
    lib = api("GET", "/api/znode-upgrade/scripts")["json"]
    check(len(lib) == 19 and lib[0]["fileName"].startswith("UpgradeScriptFrom960") and "10x" in lib[-1]["fileName"], f"the library has the 19 upgrade scripts in order ({len(lib)})")
    check(p.goto(BASE + "/Setup") and "/Account/Admin/Configuration" in p.url, "Setup leads to Configuration once configured")
    p.wait_for_timeout(1500)
    check(DB in p.inner_text("#cf-db-now"), "Configuration shows the database")
    check("Configuration" in p.inner_text(".zuk-nav"), "the kit menu has Configuration")

    # e-mail password is kept encrypted, general change restarts in place
    p.fill("#cf-mhost", "smtp.example.invalid"); p.fill("#cf-muser", "kit"); p.fill("#cf-mpass", SMTP_SECRET)
    p.click("#cf-msave")
    check(wait(lambda: "restarting" in p.inner_text("#cf-msg").lower(), 10), "saving e-mail restarts the application")
    p.wait_for_timeout(6000)
    check(wait(lambda: "smtp.example.invalid" in p.input_value("#cf-mhost"), 60), "after the restart the page shows the saved e-mail server")
    settings = open(os.path.join(RUN, "app", "App_Data", "zuk-settings.json"), encoding="utf-8").read()
    check(SMTP_SECRET not in settings and "smtp.example.invalid" in settings, "the settings file holds the SMTP password only encrypted")
    p.fill("#cf-name", "Acme Upgrade Desk"); p.click("#cf-gsave")
    check(wait(lambda: "Acme Upgrade Desk" in p.title(), 90), "a new product name shows after the automatic restart")
    check(api("GET", "/api/znode-upgrade/scripts")["status"] == 200, "the session survives the restart")
    bad = [e for e in errors if "pageerror" in e or "http 5" in e]
    check(not bad, "no script or server errors: " + "; ".join(bad[:3]))
except BaseException as e:
    check(False, "the script stopped: " + repr(e)[:400])
finally:
    browser.close(); pw.stop()
    bad = [t for ok, t in results if not ok]
    print(f"\nqa_zero_config: {len(results) - len(bad)} passed, {len(bad)} failed")
    sys.exit(1 if bad else 0)
