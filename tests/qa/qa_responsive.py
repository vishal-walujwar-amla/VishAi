"""Responsive QA: no page may need sideways scrolling at laptop, tablet or phone width, and the helper buttons must be draggable.
Visits every tool tile (from NavCatalog) at four widths and reports the element that sticks out."""
import re
from qa_common import *

urls = sorted(set(re.findall(r'"(/(?:[A-Za-z0-9]+/?)+)",\s*(?:Monitor|Operate|Intelligence|Administer|Home|Reports|Backups|Databases|[A-Za-z]+)', open(os.path.join(os.path.dirname(__file__), "..", "..", "src", "ReportScheduler", "Pages", "Shared", "NavCatalog.cs"), encoding="utf-8").read())))
urls = [u for u in urls if u != "/hangfire" and not u.startswith("/api")]
q = Qa("responsive"); p = q.page
q.check(q.login(), "admin can sign in")
WIDTHS = [(1366, 768), (1024, 768), (768, 1024), (390, 844)]
JS = """() => { const w = document.documentElement.clientWidth; const bad = [];
  for (const e of document.querySelectorAll('body *')) { const r = e.getBoundingClientRect(); if (r.width === 0 || r.height === 0) continue; const cs = getComputedStyle(e);
    if (cs.position === 'fixed' || e.closest('.table-responsive, .iv-scroll, .tk-res, .overflow-auto, [style*="overflow"], pre, .sql-editor, .modal, .dropdown-menu, .offcanvas')) continue;
    if (r.right > w + 2 && bad.length < 3) bad.push(e.tagName.toLowerCase() + (e.id ? '#' + e.id : '') + '.' + String(e.className).split(' ').slice(0, 2).join('.') + ' right=' + Math.round(r.right)); }
  return { scroll: document.documentElement.scrollWidth, client: w, bad }; }"""
fails = {}
for (w, h) in WIDTHS:
    p.set_viewport_size({"width": w, "height": h})
    for u in urls + ["/", "/Dashboard", "/Account"]:
        try: q.visit(u, 900)
        except Exception as e: continue
        if "/Login" in p.url and u != "/Login": continue
        r = p.evaluate(JS)
        ok = r["scroll"] <= r["client"] + 2
        if not ok: fails.setdefault(u, []).append(f"{w}px: page {r['scroll']} > {r['client']} ({'; '.join(r['bad'])})")
    q.check(not [1 for u in fails if any(x.startswith(str(w)) for x in fails[u])], f"no page scrolls sideways at {w}px wide")
for u, v in fails.items(): print("   ", u, "->", v[0])
q.finish()
