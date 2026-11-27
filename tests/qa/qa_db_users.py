"""Users & roles QA: on a registered LocalDB instance, create a SQL login (generated password, never in the T-SQL or the audit), a database user
with a role, a custom role with a schema grant, add a member, revoke, drop everything again; sortable lists; no sideways scrolling on a phone.

Needs: the app running against a SCRATCH application database on LocalDB (never the real one) with the QA administrator, sqlcmd on PATH.
Registers "QA LocalDB users" (monitored, Allow changes) and creates the database DuQa, dropped at the end.
"""
import re, subprocess, time, uuid
from qa_common import Qa, BASE

LOCALDB = r"(localdb)\MSSQLLocalDB"
SERVER, DB = "QA LocalDB users", "DuQa"
LOGIN = "qa_du_" + uuid.uuid4().hex[:6]
ROLE = "qa_app_role"

def sqlcmd(q, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LOCALDB, "-E", "-d", db, "-b", "-W", "-h", "-1", "-Q", "SET NOCOUNT ON; " + q], capture_output=True, text=True)
    if r.returncode != 0: raise RuntimeError(r.stdout + r.stderr)
    return r.stdout.strip()

qa = Qa("qa_db_users", bypass_csp=True); p = qa.page
qa.check(qa.login(), "signs in")
sqlcmd(f"IF DB_ID(N'{DB}') IS NULL CREATE DATABASE [{DB}];")
sqlcmd("IF OBJECT_ID(N'dbo.Orders') IS NULL CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Amount money);", DB)

def no_errors(where):
    e = [x for x in qa.take_errors() if "favicon" not in x]
    qa.check(not e, f"{where}: no console/page errors" + (f" {e[:3]}" if e else ""))

def fleet(): return p.evaluate("() => fetch('/api/monitor/fleet',{credentials:'same-origin'}).then(r => r.json())")["items"]
def server_id():
    hit = [s for s in fleet() if s["name"] == SERVER]
    if hit: return hit[0]["id"]
    qa.visit("/Databases/Edit")
    p.fill("#Input_Name", SERVER); p.fill("#Input_Connection_Server", LOCALDB); p.fill("#Input_Connection_Database", "master")
    p.select_option("#cf-auth", "Windows"); p.check("#Input_MonitorEnabled"); p.check("#Input_AllowChanges")
    p.click("button[type=submit].btn-primary"); p.wait_for_load_state("load")
    for _ in range(60):
        hit = [s for s in fleet() if s["name"] == SERVER]
        if hit: return hit[0]["id"]
        time.sleep(2)
    raise RuntimeError("the registered server did not appear in the fleet")

SID = server_id()

def run_action(fill=None, typed=False):
    """The action dialog is open: fill fields, wait for the preview, tick 'reviewed', (type the server name), run, wait for the result."""
    p.wait_for_selector(".modal.show #am-sql", timeout=20000)
    if fill: fill()
    p.wait_for_function("() => { const s = document.querySelector('.modal.show #am-sql'); return s && s.textContent !== '…' && !s.classList.contains('text-danger'); }", timeout=20000)
    sql = p.inner_text(".modal.show #am-sql")
    p.check(".modal.show #am-reviewed")
    if typed: p.fill(".modal.show #am-typed", SERVER)
    p.click(".modal.show #am-run")
    p.wait_for_function("() => { const w = document.querySelector('.modal.show #am-warn'); return w && /Succeeded|Failed/.test(w.innerText); }", timeout=60000)
    out = p.inner_text(".modal.show #am-warn")
    p.wait_for_timeout(500); p.keyboard.press("Escape"); p.wait_for_timeout(700)
    return sql, out

# ---- page, instance and database pickers, tabs
qa.visit(f"/Monitor/Users?server={SID}&db={DB}", 2500)
qa.check("Database users & roles" in p.inner_text("main"), "the page opens from the menu address")
side = p.inner_text("#va-side") if p.locator("#va-side").count() else ""
qa.check("Database users & roles" in side, "the left menu lists Database users & roles")
p.wait_for_selector("#du-body table", timeout=20000)
qa.check(p.input_value("#du-server") == str(SID) and p.input_value("#du-db") == DB, "the instance and database from the address are selected")
qa.check(p.locator("#du-body tbody tr").count() >= 1, "the Logins tab lists the server's logins")
p.click("#du-body th:has-text('Login')"); p.wait_for_timeout(300)
qa.check(p.get_attribute("#du-body th:has-text('Login')", "aria-sort") in ("ascending", "descending"), "the list sorts by a column")
no_errors("logins")

# ---- new SQL login with a generated password
p.click("[data-du-act='sec_login_create']")
holder = {}
def fill_login():
    p.fill(".modal.show #af-login", LOGIN)
    p.uncheck(".modal.show #af-check_policy")
    p.click(".modal.show [data-pw-gen='af-password']")
    holder["pw"] = p.input_value(".modal.show #af-password")
sql, out = run_action(fill_login)
pw = holder["pw"]
qa.check(len(pw) == 20 and re.search(r"[A-Z]", pw) and re.search(r"[a-z]", pw) and re.search(r"\d", pw), "🎲 generates a strong 20-character password")
qa.check("QUOTENAME(@password" in sql and pw not in sql, "the T-SQL preview never contains the password")
qa.check("Succeeded" in out, f"the login is created ({out[:80]})")
qa.check(sqlcmd(f"SELECT COUNT(*) FROM sys.sql_logins WHERE name = N'{LOGIN}'") == "1", "the login exists on the server")
p.wait_for_function(f"() => document.querySelector('#du-body').innerText.indexOf('{LOGIN}') >= 0", timeout=20000)
qa.check(True, "the list shows the new login without a reload")

# ---- user in the database with a role
p.click("[data-du-tab='users']"); p.wait_for_selector("#du-body [data-du-act='sec_user_create']", timeout=20000)
p.click("[data-du-act='sec_user_create']")
sql, out = run_action(lambda: (p.fill(".modal.show #af-user", LOGIN), p.select_option(".modal.show #af-access", "db_datareader")))
qa.check("Succeeded" in out and "CREATE USER [" + LOGIN + "] FOR LOGIN" in sql, "a database user for the login is created in db_datareader")
p.wait_for_function(f"() => document.querySelector('#du-body').innerText.indexOf('{LOGIN}') >= 0", timeout=20000)
row = p.locator("#du-body tr", has_text=LOGIN)
qa.check("db_datareader" in row.inner_text(), "the user row shows its role")

# ---- custom role, grant, member, revoke
p.click("[data-du-tab='roles']"); p.wait_for_selector("#du-body [data-du-act='sec_role_create']", timeout=20000)
p.click("#du-body [data-du-act='sec_role_create']")
sql, out = run_action(lambda: p.fill(".modal.show #af-role", ROLE))
qa.check("Succeeded" in out, "a custom role is created")
p.wait_for_function(f"() => document.querySelector('#du-body').innerText.indexOf('{ROLE}') >= 0", timeout=20000)
p.locator("#du-body tr", has_text=ROLE).locator("[data-du-act='sec_permission']").click()
sql, out = run_action(lambda: p.select_option(".modal.show #af-permission", "SELECT"))
qa.check("Succeeded" in out and sql.strip() == f"GRANT SELECT ON SCHEMA::[dbo] TO [{ROLE}];", f"SELECT on schema dbo is granted to the role ({sql.strip()})")
p.locator("#du-body tr", has_text=ROLE).first.locator("[data-du-act='sec_role_member']").click()
sql, out = run_action(lambda: p.fill(".modal.show #af-user", LOGIN))
qa.check("Succeeded" in out, "the user is added to the role")
p.wait_for_timeout(1500)
qa.check(sqlcmd(f"SELECT COUNT(*) FROM sys.database_role_members m WHERE m.role_principal_id = DATABASE_PRINCIPAL_ID(N'{ROLE}') AND m.member_principal_id = DATABASE_PRINCIPAL_ID(N'{LOGIN}')", DB) == "1", "the membership exists on the server")
perm = p.locator("#du-body tr", has_text=ROLE).filter(has_text="SELECT")
qa.check(perm.count() >= 1, "the explicit permission is listed")
perm.first.locator("[data-du-act='sec_permission']").click()
sql, out = run_action()
qa.check("Succeeded" in out and sql.startswith("REVOKE SELECT ON SCHEMA::[dbo] FROM [" + ROLE + "]"), "Revoke takes the permission back")
no_errors("roles and permissions")

# ---- guards: a role with members cannot be dropped
p.wait_for_timeout(1200)
p.locator("#du-body tr", has_text=ROLE).first.locator("[data-du-act='sec_role_drop']").click()
sql, out = run_action(typed=True)
qa.check("Failed" in out and "still has members" in out, "a role that still has members is not dropped")
qa.take_errors()

# ---- clean up through the page: member out, role, user, login
p.locator("#du-body tr", has_text=ROLE).first.locator("[data-du-act='sec_role_member']").click()
sql, out = run_action(lambda: (p.fill(".modal.show #af-user", LOGIN), p.select_option(".modal.show #af-operation", "DROP")))
qa.check("Succeeded" in out, "the member is removed")
p.wait_for_timeout(1200)
p.locator("#du-body tr", has_text=ROLE).first.locator("[data-du-act='sec_role_drop']").click()
sql, out = run_action(typed=True); qa.check("Succeeded" in out, "the empty role is dropped")
p.click("[data-du-tab='users']"); p.wait_for_function(f"() => document.querySelector('#du-body').innerText.indexOf('{LOGIN}') >= 0", timeout=20000)
p.locator("#du-body tr", has_text=LOGIN).locator("[data-du-act='sec_user_drop']").click()
sql, out = run_action(typed=True); qa.check("Succeeded" in out, "the user is dropped (typed server name)")
p.click("[data-du-tab='logins']"); p.wait_for_function(f"() => document.querySelector('#du-body').innerText.indexOf('{LOGIN}') >= 0", timeout=20000)
p.locator("#du-body tr", has_text=LOGIN).locator("[data-du-act='sec_login_drop']").click()
sql, out = run_action(typed=True); qa.check("Succeeded" in out, "the login is dropped")
qa.check(sqlcmd(f"SELECT COUNT(*) FROM sys.sql_logins WHERE name = N'{LOGIN}'") == "0", "the login is gone from the server")

# ---- the password is nowhere in what the app keeps
audit = p.evaluate("() => fetch('/api/monitor/audit?take=200',{credentials:'same-origin'}).then(r => r.text())")
runs = p.evaluate(f"() => fetch('/api/monitor/actions/runs?targetId={SID}&take=50',{{credentials:'same-origin'}}).then(r => r.text())")
qa.check(pw not in audit and pw not in runs and LOGIN in runs, "the password is not in the audit log or the run history (the login name is)")

# ---- phone width
p.set_viewport_size({"width": 390, "height": 844})
for tab in ("logins", "users", "roles"):
    qa.visit(f"/Monitor/Users?server={SID}&db={DB}&tab={tab}", 2500)
    w = p.evaluate("document.documentElement.scrollWidth - document.documentElement.clientWidth")
    qa.check(w <= 1, f"{tab}: no sideways scrolling at 390 px ({w})")
p.set_viewport_size({"width": 1500, "height": 950})
no_errors("phone width")

try: sqlcmd(f"ALTER DATABASE [{DB}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DB}]; IF SUSER_ID(N'{LOGIN}') IS NOT NULL DROP LOGIN [{LOGIN}];")
except Exception as e: print("  INFO cleanup:", str(e)[:120])
qa.finish()
