"""User management QA: create / edit / reset / invite link / set password / custom role / disable / delete, all through the real UI."""
import re, time
from qa_common import *

q = Qa("users"); p = q.page
q.check(q.login(), "admin can sign in")
stamp = str(int(time.time()))[-6:]
U = "qa.user" + stamp; PW1 = "Start-pass-1234"; PW2 = "Second-pass-5678"
INV = "qa.inv" + stamp

def row_for(name):
    return p.locator("tr", has=p.locator("td.fw-semibold", has_text=name)).first

def flash():
    q.page.wait_for_timeout(300)
    t = []
    for sel in (".alert-success", ".alert-danger"):
        for i in range(p.locator(sel).count()):
            t.append(p.locator(sel).nth(i).inner_text().strip())
    return " | ".join(t)

# ---- create with a password
q.visit("/Admin/Users")
q.check("Accounts" in p.inner_text("main"), "users page renders")
f = p.locator("form[action*='Create'], form:has(button:has-text('Create account'))").last
f.locator("[name=userName]").fill(U); f.locator("[name=displayName]").fill("QA User"); f.locator("[name=email]").fill(U + "@corp.test")
f.locator("[name=role]").select_option("Viewer"); f.locator("[name=password]").fill(PW1)
f.locator("button:has-text('Create account')").click(); p.wait_for_load_state("networkidle")
msg = flash(); q.check("Created" in msg, "create with password -> " + msg[:120])
q.check(row_for(U).count() == 1, "new account listed")

# ---- edit role / name via Manage
row_for(U).locator("button:has-text('Manage')").click(); p.wait_for_timeout(500)
form = p.locator(f"form[action*='Update']:visible").first
form.locator("[name=displayName]").fill("QA User Edited"); form.locator("[name=role]").select_option("Operator")
form.locator("button:has-text('Save changes')").click(); p.wait_for_load_state("networkidle")
msg = flash(); q.check("updated" in msg.lower(), "edit saved -> " + msg[:100])
q.check("QA User Edited" in p.inner_text("main"), "edited name shown")
q.check("Operator" in row_for(U).inner_text(), "role changed to Operator")

# ---- disable then enable
row_for(U).locator("button:has-text('Manage')").click(); p.wait_for_timeout(500)
form = p.locator("form[action*='Update']:visible").first
form.locator("input[type=checkbox][name=isActive]").uncheck(); form.locator("button:has-text('Save changes')").click(); p.wait_for_load_state("networkidle")
q.check("disabled" in row_for(U).inner_text().lower(), "account disabled")
row_for(U).locator("button:has-text('Manage')").click(); p.wait_for_timeout(500)
form = p.locator("form[action*='Update']:visible").first
form.locator("input[type=checkbox][name=isActive]").check(); form.locator("button:has-text('Save changes')").click(); p.wait_for_load_state("networkidle")
q.check("active" in row_for(U).inner_text().lower(), "account enabled again")

# ---- new user can sign in (separate browser context)
c2 = q.browser.new_context(ignore_https_errors=True); p2 = c2.new_page()
p2.goto(BASE + "/Login"); p2.fill("#Username", U); p2.fill("#pw", PW1); p2.click("button.btn-primary"); p2.wait_for_load_state("networkidle")
q.check("/Login" not in p2.url, "created user can sign in")
# change own password
p2.goto(BASE + "/Account"); p2.fill("[name=current]", PW1); p2.fill("[name=newPassword]", PW2); p2.fill("[name=confirm]", PW2)
p2.click("button:has-text('Change password')"); p2.wait_for_load_state("networkidle")
q.check("Password changed" in p2.inner_text("body"), "user can change own password")

# ---- admin reset
row_for(U).locator("button:has-text('Manage')").click(); p.wait_for_timeout(500)
rf = p.locator("form[action*='Reset']:visible").first
rf.locator("[name=newPassword]").fill("Admin-reset-9999"); rf.locator("button:has-text('Reset')").click(); p.wait_for_load_state("networkidle")
q.check("reset" in flash().lower(), "admin password reset")

# ---- invitation (no password): SMTP is not set up here, so the page must show the link instead of failing silently
q.visit("/Admin/Users")
f = p.locator("form:has(button:has-text('Create account'))").last
f.locator("[name=userName]").fill(INV); f.locator("[name=displayName]").fill("Invited"); f.locator("[name=email]").fill(INV + "@corp.test")
f.locator("[name=role]").select_option("Viewer"); f.locator("[name=password]").fill("")
f.locator("button:has-text('Create account')").click(); p.wait_for_load_state("networkidle")
msg = flash(); link = re.search(r"https?://\S+/Account/SetPassword\?token=[\w-]+", msg)
q.check(row_for(INV).count() == 1, "invited account created -> " + msg[:140])
q.check(bool(link) or "sent to" in msg, "invitation link produced (e-mailed or shown to admin)")
if link:
    c3 = q.browser.new_context(ignore_https_errors=True); p3 = c3.new_page()
    p3.goto(link.group(0)); q.check("Welcome to VishAi" in p3.inner_text("body"), "invitation page opens without sign-in")
    p3.fill("[name=newPassword]", "Invited-pass-777"); p3.fill("[name=confirm]", "Invited-pass-777"); p3.click("button:has-text('Save password')"); p3.wait_for_load_state("networkidle")
    q.check("password is set" in p3.inner_text("body"), "invited user sets a password")
    p3.goto(link.group(0)); q.check("not valid any more" in p3.inner_text("body"), "link cannot be reused")
    p3.goto(BASE + "/Login"); p3.fill("#Username", INV); p3.fill("#pw", "Invited-pass-777"); p3.click("button.btn-primary"); p3.wait_for_load_state("networkidle")
    q.check("/Login" not in p3.url, "invited user can sign in")

# ---- forgot password page responds the same for unknown users
c4 = q.browser.new_context(ignore_https_errors=True); p4 = c4.new_page()
p4.goto(BASE + "/Account/Forgot"); p4.fill("[name=identifier]", "nobody-" + stamp); p4.click("button:has-text('Send reset link')"); p4.wait_for_load_state("networkidle")
q.check("If an account matches" in p4.inner_text("body"), "forgot-password does not reveal unknown accounts")

# ---- custom role
q.visit("/Admin/Roles")
q.check("Custom roles" in p.inner_text("main"), "roles page renders")
rf = p.locator("form:has(button:has-text('Create role'))").last
role = "QA role " + stamp
rf.locator("[name=name]").fill(role); rf.locator("[name=description]").fill("qa")
rf.locator("input[value='view.reports']").uncheck(); rf.locator("input[value='view.monitor']").check(); rf.locator("button:has-text('Create role')").click(); p.wait_for_load_state("networkidle")
q.check("created" in flash().lower(), "custom role created")
q.visit("/Admin/Users")
q.check(role in p.inner_html("main"), "custom role offered in the user form")
row_for(U).locator("button:has-text('Manage')").click(); p.wait_for_timeout(500)
form = p.locator("form[action*='Update']:visible").first
form.locator("[name=role]").select_option(role); form.locator("button:has-text('Save changes')").click(); p.wait_for_load_state("networkidle")
q.check(role in row_for(U).inner_text(), "user moved to custom role")
time.sleep(1)
# that user (password reset by admin) signs in and sees only monitoring
c5 = q.browser.new_context(ignore_https_errors=True); p5 = c5.new_page()
p5.goto(BASE + "/Login"); p5.fill("#Username", U); p5.fill("#pw", "Admin-reset-9999"); p5.click("button.btn-primary"); p5.wait_for_load_state("networkidle")
q.check("/Login" not in p5.url, "custom-role user signs in")
r = p5.goto(BASE + "/Reports"); q.check("AccessDenied" in p5.url, "custom role cannot open Reports (no permission)")
p5.goto(BASE + "/Monitor"); q.check("AccessDenied" not in p5.url and "Command" in p5.inner_text("body"), "custom role can open Monitoring")
p5.goto(BASE + "/Admin/Users"); q.check("AccessDenied" in p5.url or "/Login" in p5.url, "custom role cannot open Users admin")
side = p5.locator("#va-side").text_content()
q.check("Reports" not in side and "Command center" in side, "menu shows only permitted tools")

# ---- cleanup: delete every QA account and QA role (also leftovers of interrupted runs)
def delete_users():
    for _ in range(20):
        q.visit("/Admin/Users", 800)
        rows = p.locator("tr", has=p.locator("td.fw-semibold", has_text=re.compile(r"^qa\.(user|inv|dbg)")))
        if rows.count() == 0: return True
        rows.first.locator("button:has-text('Manage')").click(); p.wait_for_timeout(400)
        p.once("dialog", lambda d: d.accept())
        p.locator("form[action*='Delete']:visible").first.locator("button").click(); p.wait_for_load_state("networkidle")
    return False
q.check(delete_users(), "QA accounts deleted")
for _ in range(10):
    q.visit("/Admin/Roles", 600)
    blk = p.locator("div.border-top", has_text="QA role")
    if blk.count() == 0: break
    blk.first.locator("button:has-text('Edit permissions')").click(); p.wait_for_timeout(400)
    p.once("dialog", lambda d: d.accept())
    blk.first.locator("form[action*='Delete'] button").click(); p.wait_for_load_state("networkidle")
q.visit("/Admin/Roles", 600)
q.check(p.locator("div.border-top", has_text="QA role").count() == 0, "QA roles deleted")
q.check(not [e for e in q.take_errors() if "http 5" in e], "no server errors during the run")
q.finish()
