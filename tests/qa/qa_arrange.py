"""Browser QA: arranging servers on the Command center (move between groups, new group, rename, group order, move to a network).

Run against the app on a SCRATCH application database (QA_SQL_SERVER / QA_SQL_DB / QA_PASSWORD). Registers "QA arrange A" and
"QA arrange B" (LocalDB) and removes them at the end.
"""
import time
from qa_common import Qa, sql

LOCALDB = r"(localdb)\MSSQLLocalDB"
qa = Qa("arrange")
p = qa.page


def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch(u, { method: m, credentials: 'same-origin', headers: b ? { 'Content-Type': 'application/json' } : {}, body: b ? JSON.stringify(b) : undefined })
        .then(r => r.text().then(t => ({ status: r.status, body: t ? JSON.parse(t) : {} })))""", [method, path, body])


def register(name, group):
    rows = sql(f"SET NOCOUNT ON; SELECT Id FROM rpt.TargetDatabases WHERE Name = N'{name}'").split()
    if len(rows) > 2: return int(rows[-1])
    qa.visit("/Databases/Edit")
    p.fill("#Input_Name", name)
    p.fill("#Input_Connection_Server", LOCALDB)
    p.fill("#Input_Connection_Database", "master")
    p.select_option("#cf-auth", "Windows")
    p.check("#Input_MonitorEnabled")
    p.fill("#Input_MonitorGroup", group)
    p.click("button[type=submit].btn-primary")
    p.wait_for_load_state("load"); p.wait_for_timeout(800)
    return int(sql(f"SET NOCOUNT ON; SELECT Id FROM rpt.TargetDatabases WHERE Name = N'{name}'").split()[-1])


def col(id_, column):
    out = sql(f"SET NOCOUNT ON; SELECT ISNULL(CAST({column} AS nvarchar(100)), N'(null)') FROM rpt.TargetDatabases WHERE Id = {id_}")
    return out.strip().splitlines()[-1].strip()


def html5_drag(src_sel, dst_sel):
    """Fires dragstart/dragover/drop/dragend with one DataTransfer: Playwright's mouse drag does not always start an HTML5 drag."""
    p.evaluate("""([s, d]) => {
        const src = document.querySelector(s), dst = document.querySelector(d), dt = new DataTransfer();
        const fire = (el, type) => el.dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: dt }));
        fire(src, 'dragstart'); fire(dst, 'dragenter'); fire(dst, 'dragover'); fire(dst, 'drop'); fire(src, 'dragend');
    }""", [src_sel, dst_sel])


def arrange_on():
    if p.locator("#cc-arrange").inner_text().strip().startswith("⇄"): p.click("#cc-arrange"); p.wait_for_timeout(500)


try:
    qa.check(qa.login(), "signed in")
    a = register("QA arrange A", "QA Dev")
    b = register("QA arrange B", "QA Prod")
    sql(f"UPDATE rpt.TargetDatabases SET MonitorGroup = N'QA Dev', NetworkZone = NULL, NetworkZoneAuto = 1 WHERE Id = {a}; UPDATE rpt.TargetDatabases SET MonitorGroup = N'QA Prod' WHERE Id = {b};")
    api("POST", "/api/monitor/fleet/refresh", {})
    for _ in range(40):
        items = api("GET", "/api/monitor/fleet")["body"]["items"]
        if sum(1 for s in items if s["id"] in (a, b) and s["state"] != "pending") == 2: break
        time.sleep(3)

    qa.visit("/Monitor", settle=2500)
    qa.check(p.locator("#cc-arrange").count() == 1, "an administrator sees '⇄ Arrange servers'")
    arrange_on()
    qa.check(p.locator(f'[data-arr-id="{a}"][draggable="true"]').count() == 1, "arranging: server tiles are draggable")
    qa.check(p.locator("[data-drop-new]").count() == 1 and p.locator(".cc-selbar").count() == 1, "arranging: '+ New group' drop zone and the selection bar")

    # drag A from QA Dev onto QA Prod
    p.locator(f'[data-arr-id="{a}"]').drag_to(p.locator('details.cc-group[data-g="QA Prod"] summary'))
    p.wait_for_timeout(1500)
    qa.check(col(a, "MonitorGroup") == "QA Prod", f"dragging a server onto another group moves it ({col(a, 'MonitorGroup')})")
    audit = sql("SET NOCOUNT ON; SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action = N'ServerGroupChanged' AND Detail LIKE N'%QA arrange A%'").split()[-1]
    qa.check(int(audit) >= 1, "the move is audited")
    qa.check(p.locator(f'details.cc-group[data-g="QA Prod"] [data-arr-id="{a}"]').count() == 1, "the tile now sits in QA Prod")

    # tick both, Move to a new group
    p.locator(f'[data-pick="{a}"]').check(); p.wait_for_timeout(300)
    p.locator(f'[data-pick="{b}"]').check(); p.wait_for_timeout(300)
    qa.check("2 selected" in p.inner_text(".cc-selbar"), "two servers ticked")
    p.select_option("#cc-moveto", "__new")
    p.once("dialog", lambda d: d.accept("QA Moved"))
    p.click("#cc-moveto-go"); p.wait_for_timeout(1500)
    qa.check(col(a, "MonitorGroup") == "QA Moved" and col(b, "MonitorGroup") == "QA Moved", "Move to › New group moves both")

    # rename the group
    p.once("dialog", lambda d: d.accept("QA Renamed"))
    p.click('[data-grename="QA Moved"]'); p.wait_for_timeout(1500)
    qa.check(col(a, "MonitorGroup") == "QA Renamed" and col(b, "MonitorGroup") == "QA Renamed", "✎ Rename renames the group for its servers")
    qa.check(p.locator('details.cc-group[data-g="QA Renamed"]').count() == 1, "the page shows the renamed group")

    # drop on "+ New group"
    p.once("dialog", lambda d: d.accept("QA Solo"))
    html5_drag(f'[data-arr-id="{a}"]', "[data-drop-new]")
    p.wait_for_timeout(1500)
    qa.check(col(a, "MonitorGroup") == "QA Solo", "dropping on '+ New group' makes a group")

    # group order
    keys = p.eval_on_selector_all("details.cc-group", "els => els.map(e => e.getAttribute('data-g'))")
    first = keys[0]
    p.click(f'[data-gmove="1"][data-gkey="{first}"]'); p.wait_for_timeout(800)
    keys2 = p.eval_on_selector_all("details.cc-group", "els => els.map(e => e.getAttribute('data-g'))")
    qa.check(keys2[1] == first, f"▼ moves a group down ({keys[:3]} → {keys2[:3]})")
    p.wait_for_timeout(800)
    saved = sql("SET NOCOUNT ON; SELECT COUNT(*) FROM rpt.UserPreferences WHERE [Key] = N'command-group-order'").split()[-1]
    qa.check(int(saved) >= 1, "the group order is saved for the user")
    qa.visit("/Monitor", settle=2500)
    keys3 = p.eval_on_selector_all("details.cc-group", "els => els.map(e => e.getAttribute('data-g'))")
    qa.check(keys3[:2] == keys2[:2], "the order is kept after a reload")

    # by network: move B to a new network CST
    p.select_option("#cc-by", "zone"); p.wait_for_timeout(500)
    arrange_on()
    p.locator(f'[data-pick="{b}"]').check(); p.wait_for_timeout(300)
    p.select_option("#cc-moveto", "__new")
    p.once("dialog", lambda d: d.accept("CST"))
    p.click("#cc-moveto-go"); p.wait_for_timeout(1500)
    qa.check(col(b, "NetworkZone") == "CST" and col(b, "NetworkZoneAuto") == "0", "grouped by network, Move to sets the server's network (kept by hand)")
    p.select_option("#cc-by", "group"); p.wait_for_timeout(300)

    # done: tiles navigate again
    p.click("#cc-arrange"); p.wait_for_timeout(400)
    qa.check(p.locator("[data-arr-id]").count() == 0 and p.locator(".cc-arranging").count() == 0, "Done arranging returns to the normal view")
    errs = [e for e in qa.take_errors() if "favicon" not in e]
    qa.check(not errs, "no errors" + ("" if not errs else " " + str(errs[:3])))
    r = api("POST", "/api/monitor/servers/move", {"ids": [a], "group": "<b>x</b>"})
    qa.check(r["status"] == 400, "a group name with < > is refused")
except Exception:
    import traceback; traceback.print_exc()
    qa.check(False, "the script ran to the end")
finally:
    try:
        sql("DELETE FROM rpt.TargetDatabases WHERE Name LIKE N'QA arrange %'; DELETE FROM rpt.UserPreferences WHERE [Key] = N'command-group-order'")
    except Exception as e: print("cleanup:", e)
    qa.finish()
