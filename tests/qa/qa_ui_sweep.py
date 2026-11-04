"""UI sweep: every tool page at four widths. Reports sideways scrolling, elements that stick out of their card, and text clipped on top of other
controls; saves screenshots of the main pages for a visual review. Run against a scratch application database (it adds vault entries named "QA UI ...").
    python tests/qa/qa_ui_sweep.py            (screenshots go to %TEMP%/vishai-ui)"""
import re, tempfile
from qa_common import *

OUT = os.path.join(tempfile.gettempdir(), "vishai-ui"); os.makedirs(OUT, exist_ok=True)
nav = open(os.path.join(os.path.dirname(__file__), "..", "..", "src", "ReportScheduler", "Pages", "Shared", "NavCatalog.cs"), encoding="utf-8").read()
urls = sorted(set(u for u in re.findall(r'"(/[A-Za-z0-9/]+)",\s*[A-Z][A-Za-z]+[,)]', nav) if not u.startswith(("/api", "/hangfire"))))
SHOTS = ["/Dashboard", "/Tools/Toolkit", "/ZnodeUpgrade", "/Monitor", "/Reports", "/Backups", "/Migration/Wizard", "/Profiler", "/Insights", "/Dba"]
WIDTHS = [(1366, 800), (1024, 768), (768, 1024), (390, 844)]

q = Qa("ui-sweep", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")

def api(method, path, body=None):
    return p.evaluate("""([m, u, b]) => fetch(u, {method: m, credentials: 'same-origin', headers: {'X-VishAi-Request': '1', 'Content-Type': 'application/json'}, body: b ? JSON.stringify(b) : undefined}).then(async r => ({status: r.status, json: await r.json().catch(() => null)}))""", [method, path, body])

# long server names in the vault, to stress narrow columns
for name, host, allow in [("QA UI 9x-awct | Nutricia | UnitedElectric", "sql-batch1-pr-ep.database.windows.net", True),
                          ("QA UI 10X-PR-klrt-hyper", "hsql-klrt-pr.database.windows.net", True),
                          ("QA UI short", "localhost", False)]:
    api("POST", "/api/toolkit/vault", {"sheet": "9x", "name": name, "host": host, "database": "master", "userName": "qa_reader", "password": "Not-a-real-pw-1", "allowChanges": allow})

OVER = """() => { const vw = document.documentElement.clientWidth, out = [], clip = [];
  const skip = e => e.closest('.table-responsive, .tk-res, .overflow-auto, pre, textarea, .sql-editor, .modal, .dropdown-menu, .offcanvas, [data-scrollx]');
  for (const e of document.querySelectorAll('main *')) {
    const r = e.getBoundingClientRect(); if (!r.width || !r.height) continue;
    const cs = getComputedStyle(e); if (cs.position === 'fixed' || cs.visibility === 'hidden' || skip(e)) continue;
    if (r.right > vw + 2 && out.length < 4) out.push(e.tagName.toLowerCase() + (e.id ? '#' + e.id : '') + '.' + String(e.className).split(' ')[0] + ' right=' + Math.round(r.right));
    // a card's content must stay inside the card
    const card = e.parentElement && e.parentElement.closest('.card');
    if (card && !e.closest('.card .card') && clip.length < 4) { const c = card.getBoundingClientRect(); if (r.right > c.right + 3 && !skip(e)) clip.push(e.tagName.toLowerCase() + (e.id ? '#' + e.id : '') + '.' + String(e.className).split(' ')[0] + ' +' + Math.round(r.right - c.right) + 'px'); }
  }
  // buttons and badges that sit on top of each other
  const hits = [], els = [...document.querySelectorAll('main .badge, main .btn, main .tk-chip, main label')].filter(e => { const r = e.getBoundingClientRect(); return r.width && r.height && !skip(e) && (!e.checkVisibility || e.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })); });
  for (let i = 0; i < els.length && hits.length < 3; i++) for (let j = i + 1; j < els.length && hits.length < 3; j++) {
    const a = els[i], b = els[j]; if (a.contains(b) || b.contains(a)) continue;
    const r1 = a.getBoundingClientRect(), r2 = b.getBoundingClientRect();
    const ox = Math.min(r1.right, r2.right) - Math.max(r1.left, r2.left), oy = Math.min(r1.bottom, r2.bottom) - Math.max(r1.top, r2.top);
    if (ox > 4 && oy > 4) hits.push((a.textContent || '').trim().slice(0, 20) + ' ⨯ ' + (b.textContent || '').trim().slice(0, 20));
  }
  return { scroll: document.documentElement.scrollWidth, vw, out, clip, hits }; }"""

problems = {}
for (w, h) in WIDTHS:
    p.set_viewport_size({"width": w, "height": h})
    for u in urls:
        try: q.visit(u, 1500)
        except Exception: continue
        if "/Login" in p.url: continue
        if u == "/Tools/Toolkit":   # open a server's databases to check the list layout
            try:
                p.wait_for_selector("#tk-srv-list .tk-srv-row", timeout=8000)
                p.locator("#tk-srv-list input[data-ref]").first.check()
                p.locator("#tk-srv-list [data-dbtoggle]").first.click(); p.wait_for_timeout(1500)
            except Exception as e: problems.setdefault(u, []).append(f"{w}px: toolkit interaction failed: {str(e)[:80]}")
        r = p.evaluate(OVER)
        msgs = []
        if r["scroll"] > r["vw"] + 2: msgs.append(f"page {r['scroll']}>{r['vw']} ({'; '.join(r['out'])})")
        if r["clip"]: msgs.append("outside card: " + "; ".join(r["clip"]))
        if r["hits"]: msgs.append("overlap: " + "; ".join(r["hits"]))
        if msgs: problems.setdefault(u, []).append(f"{w}px: " + " | ".join(msgs))
        if u in SHOTS and w in (1366, 390): p.screenshot(path=os.path.join(OUT, f"{u.strip('/').replace('/', '_') or 'home'}_{w}.png"), full_page=False)
        errs = [e for e in q.take_errors() if "favicon" not in e]
        if errs: problems.setdefault(u, []).append(f"{w}px: errors: {errs[0][:140]}")
    q.check(not any(any(m.startswith(f"{w}px") for m in v) for v in problems.values()), f"{w}px: no overflow, clipping, overlap or page errors")
for u, v in sorted(problems.items()):
    print("  ", u)
    for m in v: print("      ", m[:400])
print("screenshots:", OUT)
q.finish()
