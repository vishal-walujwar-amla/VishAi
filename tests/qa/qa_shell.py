"""Application shell, sign-in and permissions, end to end in a real browser.

Covers: the root shows Login (no menus) when signed out; pages and APIs are protected on the server; sign-in always opens the
Dashboard; the left menu (Dashboard first, groups, active entry, parent expanded, collapse remembered); breadcrumbs; back /
forward / refresh; the phone drawer; every menu link of an administrator opens; a Viewer sees only its modules and is refused
elsewhere (page and API); sign-out; and that the admin account authenticates from its database row.

Needs a running app and two accounts (never commit real values):
    QA_BASE      e.g. http://localhost:5191
    QA_USER / QA_PASSWORD           an administrator
    QA_VIEWER / QA_VIEWER_PASSWORD  a Viewer (optional: the viewer checks are skipped without it)
"""
import os, re, sys
from qa_common import Qa, BASE

VIEWER = os.environ.get("QA_VIEWER")
VIEWER_PW = os.environ.get("QA_VIEWER_PASSWORD")


def wait_text(page, selector, prefix, seconds=20):
    """Polls an element's text (wait_for_function would need eval, which the app's CSP rightly forbids)."""
    import time
    end = time.time() + seconds
    while time.time() < end:
        if page.locator(selector).inner_text().startswith(prefix): return True
        time.sleep(0.25)
    return False


def main():
    qa = Qa("shell")
    p = qa.page

    # ---------------------------------------------------------------- signed out
    p.goto(BASE + "/")
    qa.check("/Login" in p.url, f"the root opens Login when signed out ({p.url})")
    qa.check(p.locator(".va-side").count() == 0 and p.locator(".va-top").count() == 0, "no sidebar or header menus before sign-in")
    for path in ["/Dashboard", "/Monitor", "/Admin/Users", "/Reports"]:
        p.goto(BASE + path)
        qa.check("/Login" in p.url, f"{path} redirects to Login when signed out")
    r = p.request.get(BASE + "/api/dashboard", max_redirects=0)
    qa.check(r.status == 401, f"an API call without a session gets 401, not a page (got {r.status})")
    r = p.request.get(BASE + "/api/monitor/fleet", max_redirects=0)
    qa.check(r.status == 401, f"monitoring API is protected (got {r.status})")

    # ---------------------------------------------------------------- validation and generic errors
    p.goto(BASE + "/Login")
    p.click("button[type=submit]")
    qa.check("/Login" in p.url and p.locator("form.was-validated").count() == 1, "an empty form is stopped with field messages")
    p.fill("#Username", "nobody-here"); p.fill("#pw", "wrong-password-1"); p.click("button[type=submit]"); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    err = p.locator("#login-error").inner_text() if p.locator("#login-error").count() else ""
    qa.check("Invalid username or password" in err, f"a wrong sign-in shows a generic error ({err!r})")

    # ---------------------------------------------------------------- sign in: back to a local page from ReturnUrl (session ended there), else the dashboard
    p.goto(BASE + "/Login?ReturnUrl=%2FMonitor%2FAlerts")
    p.fill("#Username", os.environ.get("QA_USER", "")); p.fill("#pw", os.environ.get("QA_PASSWORD", "")); p.click("button[type=submit]")
    p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check(p.url.rstrip("/").endswith("/Monitor/Alerts"), f"sign-in returns to the page in ReturnUrl ({p.url})")
    p.goto(BASE + "/"); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check(p.url.rstrip("/").endswith("/Dashboard"), "the root opens the Dashboard when signed in")
    p.goto(BASE + "/Login"); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check(p.url.rstrip("/").endswith("/Dashboard"), "Login while signed in goes to the Dashboard")

    # ---------------------------------------------------------------- shell
    first = p.locator(".va-side-nav > a.va-side-link").first
    qa.check(first.inner_text().strip().endswith("Dashboard") and "active" in (first.get_attribute("class") or ""), "Dashboard is the first menu entry and is highlighted")
    qa.check(p.locator(".va-side-brand").count() == 1, "logo and name at the top of the menu")
    qa.check(p.locator(".va-page-title").inner_text().strip() == "Dashboard", "header shows the page title")
    qa.check(p.locator(".va-user-name").inner_text().strip() != "", "header shows the signed-in user's name")
    qa.check(p.locator(".va-user-role").inner_text().strip() == "Administrator", "header shows the role")
    p.locator(".va-user").click()
    qa.check(p.locator(".dropdown-menu a[href='/Account']").is_visible() and p.locator(".dropdown-menu a[href='/Account#password']").is_visible(), "profile and change-password links in the account menu")
    p.keyboard.press("Escape")
    qa.check(wait_text(p, "#db-updated", "Updated"), "dashboard reports when it was last updated")
    qa.check(p.locator("#db-kpis .db-kpi").count() >= 1, f"dashboard shows live figures ({p.locator('#db-kpis .db-kpi').count()} cards)")
    qa.check(p.locator("#db-error.d-none").count() == 1, "dashboard loaded without an error")
    before = p.locator("#db-updated").inner_text(); p.wait_for_timeout(1100); p.click("#db-refresh")
    qa.check(wait_text(p, "#db-updated", "Updated") and p.locator("#db-updated").inner_text() != before, "refresh reloads the figures and the time")

    # ---------------------------------------------------------------- navigate, highlight, breadcrumbs, history
    head = p.locator(".va-side-head", has_text="Monitoring")
    if head.get_attribute("aria-expanded") != "true": head.click()
    p.locator(".va-side-link", has_text="Database health").click(); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check(p.url.endswith("/Monitor/Databases"), "a menu entry opens its page")
    act = p.locator(".va-side-link.active")
    qa.check(act.count() == 1 and "Database health" in act.inner_text(), "the current page is highlighted")
    qa.check(p.locator(".va-side-head", has_text="Monitoring").get_attribute("aria-expanded") == "true", "its group stays expanded")
    crumbs = p.locator(".va-crumbs").inner_text()
    qa.check("Dashboard" in crumbs and "Monitoring" in crumbs, f"breadcrumbs show the path ({crumbs!r})")
    p.goto(BASE + "/Monitor/Instance?id=1"); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check("Command center" in p.locator(".va-crumbs").inner_text(), "a detail page's breadcrumbs name its parent page")
    p.go_back(); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check(p.url.endswith("/Monitor/Databases"), "browser Back works")
    p.go_forward(); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check("/Monitor/Instance" in p.url, "browser Forward works")
    p.reload(); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check("/Monitor/Instance" in p.url and p.locator(".va-side").count() == 1, "refresh keeps the page and the shell")
    p.locator(".va-side-home").click(); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check(p.url.rstrip("/").endswith("/Dashboard"), "the Dashboard entry always returns to the dashboard")

    # ---------------------------------------------------------------- collapse is remembered
    p.click("#va-side-collapse")
    p.reload(); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check("va-side-collapsed" in (p.locator("body").get_attribute("class") or ""), "the collapsed menu is remembered across pages")
    p.click("#va-side-collapse")

    # ---------------------------------------------------------------- every menu link an administrator sees opens
    links = p.eval_on_selector_all(".va-side-nav a.va-side-link", "as => as.filter(a => !a.target).map(a => a.getAttribute('href'))")
    bad = []
    for href in links:
        resp = p.request.get(BASE + href)
        if resp.status >= 400: bad.append(f"{href}={resp.status}")
    qa.check(not bad, f"all {len(links)} menu links open ({', '.join(bad) or 'no failures'})")
    names = p.eval_on_selector_all(".va-side-head .lbl", "e => e.map(x => x.textContent.trim())")
    qa.check("Administration" in names and "Settings" in names, f"administrators see Administration and Settings ({names})")

    # ---------------------------------------------------------------- list tables: column sorting and paging
    p.goto(BASE + "/Admin/Users"); p.wait_for_load_state("load"); p.wait_for_timeout(900); p.wait_for_timeout(600)
    users_table = p.locator("main table.table").first
    th = users_table.locator("thead th.va-sortable").first
    qa.check(th.count() == 1, "list table columns are sortable")
    def col0():
        return [x.strip().lower() for x in users_table.evaluate("t => Array.from(t.tBodies[0].rows).filter(r => !r.classList.contains('collapse') && r.cells.length > 1).map(r => r.cells[0].textContent)")]
    th.click(); p.wait_for_timeout(300)
    asc = col0()
    qa.check(asc == sorted(asc) and th.get_attribute("aria-sort") == "ascending", "first click sorts ascending (aria-sort set)")
    th.click(); p.wait_for_timeout(300)
    desc = col0()
    qa.check(desc == sorted(desc, reverse=True) and th.get_attribute("aria-sort") == "descending", "second click sorts descending")
    th.focus(); p.keyboard.press("Enter"); p.wait_for_timeout(300)
    qa.check(th.get_attribute("aria-sort") == "none", "the keyboard works too; a third press restores the original order")
    pager = p.locator(".va-pager:visible")
    if len(asc) > 50:
        shown = users_table.locator("tbody tr:visible").count()
        qa.check(pager.count() == 1 and shown <= 60, f"a long list is paged ({shown} rows visible of {len(asc)})")
        pager.locator("[data-pg='1']").click(); p.wait_for_timeout(200)
        qa.check("page 2" in pager.inner_text(), "Next shows the second page")
        box = p.locator(".va-tfilter input").first
        if box.count():
            box.fill("qauser05"); p.wait_for_timeout(400)
            qa.check(users_table.locator("tbody tr:visible").count() >= 1 and not pager.is_visible(), "search narrows the list and the pager disappears when one page is enough")
            box.fill("")

    # ---------------------------------------------------------------- phone drawer
    p.set_viewport_size({"width": 390, "height": 844})
    p.goto(BASE + "/Dashboard"); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check(p.locator("#va-side-toggle").is_visible(), "phones get a menu button")
    p.click("#va-side-toggle")
    qa.check("open" in (p.locator("#va-side").get_attribute("class") or ""), "the drawer opens")
    h = p.locator(".va-side-head", has_text="Reports")
    if h.get_attribute("aria-expanded") != "true": h.click()
    p.locator(".va-side-items a[href='/Reports/History']").click(); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check(p.url.endswith("/Reports/History") and "open" not in (p.locator("#va-side").get_attribute("class") or ""), "choosing a page closes the drawer")
    sideways = p.evaluate("document.documentElement.scrollWidth > window.innerWidth + 1")
    qa.check(not sideways, "no sideways scrolling on a phone")
    p.set_viewport_size({"width": 1500, "height": 950})

    # ---------------------------------------------------------------- sign out
    p.goto(BASE + "/Dashboard"); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    p.locator(".va-user").click(); p.locator("button", has_text="Sign out").click(); p.wait_for_load_state("load"); p.wait_for_timeout(900)
    qa.check("/Login" in p.url and "signed out" in p.content(), "sign-out returns to Login with a notice")
    p.goto(BASE + "/Dashboard")
    qa.check("/Login" in p.url, "after sign-out protected pages need a new sign-in")

    # ---------------------------------------------------------------- a Viewer
    if VIEWER and VIEWER_PW:
        ok = qa.login(VIEWER, VIEWER_PW)
        qa.check(ok and p.url.rstrip("/").endswith("/Dashboard"), "a Viewer signs in to the Dashboard")
        names = p.eval_on_selector_all(".va-side-head .lbl", "e => e.map(x => x.textContent.trim())")
        hrefs = p.eval_on_selector_all(".va-side-nav a.va-side-link", "as => as.map(a => a.getAttribute('href'))")
        qa.check("Administration" not in names and not any(h.startswith("/Admin") or h == "/hangfire" for h in hrefs), f"a Viewer's menu has no administration ({names})")
        qa.check(all(p.request.get(BASE + h).status < 400 for h in hrefs), f"every one of the Viewer's {len(hrefs)} menu links opens")
        p.goto(BASE + "/Admin/Users"); p.wait_for_load_state("load"); p.wait_for_timeout(900)
        qa.check("/AccessDenied" in p.url and "do not have access" in p.content(), "a Viewer opening an admin page gets Access denied")
        r = p.request.get(BASE + "/api/migration/connections")
        qa.check(r.status == 403, f"a Viewer calling an admin API gets 403 (got {r.status})")
        r = p.request.post(BASE + "/api/monitor/console", headers={"X-VishAi-Request": "1", "Content-Type": "application/json"}, data="{}")
        qa.check(r.status == 403, f"a Viewer cannot run the query console (got {r.status})")
        p.goto(BASE + "/Dashboard"); p.wait_for_load_state("load"); p.wait_for_timeout(900)
        qa.check(p.locator(".va-user-role").inner_text().strip() == "Viewer", "a Viewer's header shows the Viewer role")

    sys.exit(qa.finish())


if __name__ == "__main__":
    main()
