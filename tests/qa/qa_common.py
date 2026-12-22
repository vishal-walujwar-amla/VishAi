"""Shared helpers for the browser QA suite (Playwright, Python).

Run the app first, with a known test administrator (never commit these values). Admin__Username/Admin__Password are copied once into the
database as an ordinary account on the first start (legacy migration); after that the account signs in from its database row:
    ASPNETCORE_ENVIRONMENT=Development Admin__Username=qaadmin Admin__Password=QaAdmin-2026-pw1 dotnet run --no-launch-profile --urls "https://localhost:7180;http://localhost:5180"
Then:  python tests/qa/qa_smoke.py   (every script exits non-zero when a check fails)
"""
import os, sys, json
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
from playwright.sync_api import sync_playwright

BASE = os.environ.get("QA_BASE", "https://localhost:7180")
USER = os.environ.get("QA_USER", "qaadmin")
PASSWORD = os.environ.get("QA_PASSWORD", "QaAdmin-2026-pw1")


class Qa:
    def __init__(self, name, bypass_csp=False):
        self.name = name
        self.results = []          # (ok, text)
        self.pw = sync_playwright().start()
        self.browser = self.pw.chromium.launch(channel="chrome", headless=True, args=["--ignore-certificate-errors"])   # lets the service worker run on the dev certificate
        self.ctx = self.browser.new_context(ignore_https_errors=True, viewport={"width": 1500, "height": 950}, bypass_csp=bypass_csp)   # bypass only where the test tool itself needs eval (wait_for_function with a string); the real pages are CSP-checked by smoke, sanity and security
        self.page = self.ctx.new_page()
        self.errors = []           # console errors + failed requests + page errors, per navigation
        self.page.on("console", lambda m: self.errors.append("console: " + m.text[:220]) if m.type == "error" else None)
        self.page.on("pageerror", lambda e: self.errors.append("pageerror: " + str(e)[:220]))
        self.page.on("response", lambda r: self.errors.append(f"http {r.status}: {r.url[:160]}") if r.status >= 500 else None)

    def login(self, user=None, password=None):
        p = self.page
        p.goto(BASE + "/Login")
        p.fill("#Username", user or USER)
        p.fill("#pw", password or PASSWORD)
        p.click("button.btn-primary")
        p.wait_for_load_state("networkidle")
        return "/Login" not in p.url

    def check(self, ok, text):
        self.results.append((bool(ok), text))
        print(("  PASS " if ok else "  FAIL ") + text)

    def take_errors(self):
        e, self.errors = self.errors, []
        return e

    def visit(self, path, settle=1200):
        self.take_errors()
        r = self.page.goto(BASE + path, wait_until="load", timeout=60000)   # pages keep polling, so "network idle" never comes on a slow network
        self.page.wait_for_timeout(settle)
        return r

    def finish(self):
        bad = [t for ok, t in self.results if not ok]
        print(f"\n{self.name}: {len(self.results) - len(bad)} passed, {len(bad)} failed")
        self.browser.close(); self.pw.stop()
        sys.exit(1 if bad else 0)


def wait_local(page, seconds=150):
    """A SQL Server on this laptop to test against: the registered ACL-417 if there is one, otherwise the built-in application-database server.
    It shows up in the fleet once its first poll has finished, which after a restart takes a moment."""
    import time
    end = time.time() + seconds
    while time.time() < end:
        items = page.evaluate("fetch('/api/monitor/fleet',{credentials:'same-origin'}).then(r=>r.json())")["items"]
        for pick in (lambda s: s["name"].startswith("ACL-417"), lambda s: s["id"] == 0, lambda s: s.get("platform") == "SQL Server" and s["state"] != "offline"):
            hit = [s for s in items if pick(s)]
            if hit: return hit[0]
        time.sleep(3)
    raise RuntimeError("no local SQL Server appeared in the fleet")


def sql(query):
    """Runs a statement against the application database with sqlcmd, using the connection saved in user-secrets (QA helper: used to put settings back exactly as they were)."""
    import subprocess, json
    if os.environ.get("QA_SQL_SERVER"):
        # a scratch application database (for example on LocalDB) with Windows authentication: QA_SQL_SERVER + QA_SQL_DB
        r = subprocess.run(["sqlcmd", "-S", os.environ["QA_SQL_SERVER"], "-d", os.environ["QA_SQL_DB"], "-C", "-b", "-W", "-Q", query], capture_output=True, text=True)
        if r.returncode != 0: raise RuntimeError("sqlcmd failed: " + (r.stdout + r.stderr)[:300])
        return r.stdout
    sec = json.load(open(os.path.expandvars(r"%APPDATA%\Microsoft\UserSecrets\report-scheduler-6c1f2e7a\secrets.json"), encoding="utf-8-sig"))
    kv = dict(x.split("=", 1) for x in sec["ConnectionStrings:SchedulerDb"].split(";") if "=" in x)
    r = subprocess.run(["sqlcmd", "-S", kv.get("Server") or kv.get("Data Source"), "-U", kv.get("User ID"), "-P", kv.get("Password"), "-d", kv.get("Database") or kv.get("Initial Catalog"), "-C", "-b", "-W", "-Q", query], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError("sqlcmd failed: " + (r.stdout + r.stderr)[:300])
    return r.stdout
