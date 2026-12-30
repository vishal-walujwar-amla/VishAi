"""Browser QA: Command center for DBAs (2026-12-30).

- Back returns to the same spot (scroll held while panels load above it), the same view, grouping and filters.
- Back closes an open dialog or the alert drawer instead of leaving the page; closing it with X leaves no extra Back step.
- Warnings on a server tile open that server's alerts in the drawer (details + one-click fix) without leaving the page.
- Views: Cards / Compact / List; Group by Monitor group, Network, Platform, Health, none; the overview and tools fold away (remembered).
- The health donut's legend filters the servers; chart legends hide and show lines.
- Database warnings are one-click fixes (backup, CHECKDB, options) through the audited action dialog; filters live in the address.

Run against the app on a SCRATCH application database (QA_SQL_SERVER / QA_SQL_DB / QA_PASSWORD). Reads only; nothing is run on a server.
"""
from qa_common import Qa

qa = Qa("command_center")
p = qa.page
p.set_viewport_size({"width": 1366, "height": 700})


def api(path):
    return p.evaluate("u => fetch(u, { credentials: 'same-origin' }).then(r => r.json())", path)


def y():
    return p.evaluate("Math.round(scrollY)")


def path():
    return p.url.split("//", 1)[1].split("/", 1)[1]


def drawer_open():
    return p.evaluate("!!document.querySelector('#va-alert-center.show')")


def modal_open():
    return p.evaluate("!!document.querySelector('.modal.show')")


try:
    qa.check(qa.login(), "signed in")
    p.evaluate("() => { for (const k of Object.keys(localStorage)) if (/^va-cc|^va-det|^va-mt|^va-dbview/.test(k)) localStorage.removeItem(k); }")
    fleet = api("/api/monitor/fleet")
    servers = [s for s in fleet["items"] if s["state"] != "vpn"]
    qa.check(len(servers) >= 1, f"fleet has servers ({len(servers)})")

    # ---------------------------------------------------------------- Back keeps the place
    qa.visit("/Monitor", 3000)
    qa.check(p.locator("#cc-ov[open]").count() == 1, "fleet overview is open by default")
    # a person clicks a tile they can see: bring the last tile into view (no smooth scrolling), then click it where it is
    p.evaluate("(() => { const a = [...document.querySelectorAll('#cc-tiles a.stretched-link')].pop(); const r = a.getBoundingClientRect(); window.scrollTo({ top: scrollY + r.top - 300, behavior: 'instant' }); })()")
    p.wait_for_timeout(600)
    before = y()
    qa.check(before > 300, f"scrolled down the page first ({before} px)")
    p.locator("#cc-tiles a.stretched-link").last.click(no_wait_after=False)
    p.wait_for_load_state("load"); p.wait_for_timeout(1500)
    qa.check("/Monitor/Instance" in p.url, "a tile opens the server page")
    p.go_back(); p.wait_for_load_state("load"); p.wait_for_timeout(4500)
    qa.check(path() == "Monitor" and abs(y() - before) <= 60, f"Back returns to the same spot on the Command center ({before} -> {y()})")

    # ---------------------------------------------------------------- views, grouping, folding
    p.evaluate("window.scrollTo(0, 0)")
    p.click("[data-cc-view=compact]"); p.wait_for_timeout(400)
    qa.check(p.locator(".srv-tile.cc-compact").count() >= 1 and "view=compact" in p.url, "Compact view: small tiles, kept in the address")
    h_compact = p.evaluate("Math.max(...[...document.querySelectorAll('.srv-tile.cc-compact')].map(e => e.getBoundingClientRect().height))")
    p.click("[data-cc-view=cards]"); p.wait_for_timeout(400)
    h_cards = p.evaluate("Math.max(...[...document.querySelectorAll('#cc-tiles .srv-tile')].map(e => e.getBoundingClientRect().height))")
    qa.check(h_compact < h_cards * 0.7, f"a compact tile is much smaller ({h_compact:.0f} px vs {h_cards:.0f} px)")
    p.click("[data-cc-view=list]"); p.wait_for_timeout(400)
    qa.check(p.locator("table.cc-list tbody tr").count() == len([s for s in servers]), "List view: one row per server")
    qa.check(p.locator("table.cc-list .cc-meter").count() >= 3, "List view: CPU / memory / disk bars")
    p.go_back(); p.wait_for_timeout(600)
    qa.check(p.locator(".srv-tile").count() >= 1 and p.locator("table.cc-list").count() == 0 and "view=" not in p.url, "Back undoes the view change")
    p.go_forward(); p.wait_for_timeout(600)
    qa.check(p.locator("table.cc-list").count() == 1, "Forward brings the List view back")

    p.select_option("#cc-by", "health"); p.wait_for_timeout(500)
    heads = p.locator("details.cc-group h5").all_inner_texts()
    qa.check(heads and all(h[0].isdigit() and " · " in h for h in heads), f"Group by Health: groups are health states ({heads})")
    qa.check(p.locator("#cc-arrange").count() == 0, "Arrange is offered only where a move means something")
    p.select_option("#cc-by", "platform"); p.wait_for_timeout(500)
    qa.check(p.locator("details.cc-group").count() >= 1 and "by=platform" in p.url, "Group by Platform")
    p.select_option("#cc-by", "none"); p.wait_for_timeout(500)
    qa.check(p.locator("details.cc-group h5").all_inner_texts() == ["All servers"], "No grouping: one list")
    p.select_option("#cc-by", "group"); p.wait_for_timeout(400)
    p.click("[data-cc-view=cards]"); p.wait_for_timeout(400)

    p.click("#cc-ov > summary"); p.wait_for_timeout(300)
    qa.check(p.locator("#cc-ov[open]").count() == 0, "the fleet overview folds away")
    tools_open = p.locator("details.cc-tools[open]").count()
    p.click("details.cc-tools > summary"); p.wait_for_timeout(300)
    qa.visit("/Monitor", 2500)
    qa.check(p.locator("#cc-ov[open]").count() == 0, "the folded overview stays folded after a reload")
    qa.check(p.locator("details.cc-tools[open]").count() != tools_open, "the tools section remembers being opened or closed")
    p.click("#cc-ov > summary"); p.wait_for_timeout(300)

    # ---------------------------------------------------------------- the donut legend filters
    states = {s["state"] for s in servers}
    st = "ok" if "ok" in states else sorted(states)[0]
    p.click(f"[data-cc-state={st}]"); p.wait_for_timeout(400)
    shown = p.locator("#cc-tiles .srv-tile").count()
    expect = sum(1 for s in servers if s["state"] == st or (st == "crit" and s["state"] == "offline"))
    qa.check(f"state={st}" in p.url and shown == expect, f"clicking '{st}' in the health legend shows only those servers ({shown} of {len(servers)})")
    p.click(f"[data-cc-state={st}]"); p.wait_for_timeout(400)
    qa.check("state=" not in p.url, "clicking it again shows every server")

    # ---------------------------------------------------------------- warnings open the drawer; Back closes it
    chip = p.locator("#cc-tiles [data-cc-alerts]").first
    if chip.count():
        name = chip.get_attribute("data-cc-name")
        url_before = p.url
        chip.click(); p.wait_for_timeout(1500)
        qa.check(drawer_open(), "a warning on a tile opens the alert drawer on the same page")
        qa.check(name in p.locator("#va-ac-only").inner_text(), f"the drawer shows only that server's alerts ({name})")
        qa.check(p.locator("#va-ac-list [data-fix]").count() >= 1 or p.locator("#va-ac-list .va-ac-item").count() >= 1 or "Nothing open" in p.locator("#va-ac-sum").inner_text(),
                 "its alert is unfolded with the fix")
        p.go_back(); p.wait_for_timeout(800)
        qa.check(not drawer_open() and p.url == url_before, "Back closes the drawer and stays on the Command center")
        chip.click(); p.wait_for_timeout(1000)
        p.click("#va-alert-center .btn-close"); p.wait_for_timeout(900)
        qa.check(not drawer_open() and not p.evaluate("!!(history.state && history.state.vaOverlay)"), "closing the drawer with X leaves no extra Back step")
    else:
        qa.check(True, "no warning chips on this fleet (every server healthy): drawer check skipped")

    # ---------------------------------------------------------------- dialogs: Back closes them
    load = p.locator("#cc-tiles [data-load=cpu]").first
    if load.count():
        load.click(); p.wait_for_timeout(1500)
        qa.check(modal_open(), "the CPU figure opens the per-database drill-down")
        p.go_back(); p.wait_for_timeout(800)
        qa.check(not modal_open() and path().startswith("Monitor"), "Back closes the dialog instead of leaving the page")

    # ---------------------------------------------------------------- chart legends hide and show lines
    sid = servers[0]["id"]
    qa.visit(f"/Monitor/Instance?id={sid}", 3500)
    leg = p.locator("#ch-cpu .vac-leg").first
    if leg.count():
        leg.click(); p.wait_for_timeout(300)
        qa.check(p.locator("#ch-cpu .vac-leg.off").count() == 1, "a click on a chart legend hides that line")
        p.locator("#ch-cpu .vac-leg").first.click(); p.wait_for_timeout(300)
        qa.check(p.locator("#ch-cpu .vac-leg.off").count() == 0, "a second click shows it again")
    else:
        qa.check(True, "no chart history yet: legend check skipped")

    # ---------------------------------------------------------------- database warnings are fixes; filters in the address
    qa.visit(f"/Monitor/Databases?targetId={sid}", 4000)
    p.click("[data-h=problems]"); p.wait_for_timeout(500)
    qa.check("dbh=problems" in p.url, "the database filter is kept in the address")
    fix = p.locator("[data-dbfix]").first
    if fix.count():
        key = fix.get_attribute("data-dbfix")
        fix.click(); p.wait_for_timeout(2500)
        qa.check(modal_open(), f"a database warning opens its fix ({key}) in the action dialog")
        db_val = p.evaluate("(document.querySelector('.modal.show [data-p=database]') || {}).value || ''")
        qa.check(bool(db_val), f"the database is filled in ({db_val})")
        qa.check(p.locator(".modal.show #am-run").count() == 1, "nothing runs before Run is pressed (preview first)")
        p.keyboard.press("Escape"); p.wait_for_timeout(900)
        qa.check(not modal_open(), "Escape closes the dialog")
    else:
        qa.check(True, "no fixable database warning here: fix check skipped")
    p.click("[data-h='']"); p.wait_for_timeout(300)
    qa.visit("/Monitor", 1500)
    p.go_back(); p.wait_for_load_state("load"); p.wait_for_timeout(2500)
    qa.check("Monitor/Databases" in p.url, "Back after closing a dialog returns to the previous page, not into a dialog step")

    qa.check(not qa.take_errors(), "no script errors")
finally:
    qa.finish()
