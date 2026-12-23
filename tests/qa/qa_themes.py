"""Every page in every colour theme: text must be readable against what is behind it.

Opens each page with each theme (css/themes.css), lets it load, then measures the contrast of every visible text
element against its effective background (the first ancestor with a solid colour). Contrast under 3:1 is reported,
grouped by element and class so one bad style is listed once. Also checks the theme menu works.
Run against an app on a scratch application database (see CLAUDE.md, Testing notes).
Env: QA_THEMES=dark,midnight (default all), QA_PAGES=/Dashboard,/Monitor (default all), QA_MIN_RATIO (default 3).
"""
import os, json
from qa_common import Qa, BASE

PAGES = ["/Dashboard", "/Account", "/Admin/Database", "/Admin/Guardrails", "/Admin/Jobs", "/Admin/Roles", "/Admin/Users",
         "/Backups", "/Backups/Settings", "/Configure", "/Databases", "/Dba", "/Dba/Audit", "/Dba/Collectors", "/Dba/Incidents",
         "/Dba/Maintenance", "/Dba/Notifications", "/Dba/Policies", "/Dba/Recommendations", "/Dba/Rules", "/Downloads",
         "/Insights", "/Insights/Advisor", "/Insights/Assistant", "/Insights/Quality", "/Migration", "/Migration/Compare",
         "/Migration/Connections", "/Migration/Runs", "/Migration/Wizard", "/Monitor", "/Monitor/Agents", "/Monitor/Alerts",
         "/Monitor/Audit", "/Monitor/Changes", "/Monitor/Console", "/Monitor/Databases", "/Monitor/Investigate", "/Monitor/Settings",
         "/Monitor/Site24x7", "/Monitor/Traffic", "/Monitor/Tuning", "/Monitor/Users", "/PostMigration", "/PostMigration/History",
         "/Profiler", "/Profiler/Diagnostics", "/Profiler/History", "/Profiler/Review", "/Reports", "/Reports/Edit", "/Reports/History",
         "/ScriptJobs", "/Storage", "/Storage/Accounts", "/Storage/Audit", "/Storage/Backups", "/Storage/Cleanup", "/Storage/Explorer",
         "/Storage/Insights", "/Storage/Jobs", "/Tools/Toolkit", "/UpgradeCenter", "/VishAI", "/ZnodeUpgrade", "/ZnodeUpgrade/History"]
THEMES = ["light", "dark", "midnight", "dim", "sepia", "contrast"]
if os.environ.get("QA_THEMES"): THEMES = os.environ["QA_THEMES"].split(",")
if os.environ.get("QA_PAGES"): PAGES = os.environ["QA_PAGES"].split(",")
MIN = float(os.environ.get("QA_MIN_RATIO", "3"))

# Measured in the page: luminance contrast (WCAG) of each text element's colour (with its opacity) against the effective background.
PROBE = r"""(min) => {
  function rgba(s) { const m = s.match(/rgba?\(([^)]+)\)/); if (!m) return null; const p = m[1].split(/[ ,/]+/).filter(Boolean).map(Number); return [p[0], p[1], p[2], p.length > 3 ? p[3] : 1]; }
  function lum(c) { const f = v => { v /= 255; return v <= .03928 ? v / 12.92 : Math.pow((v + .055) / 1.055, 2.4); }; return .2126 * f(c[0]) + .7152 * f(c[1]) + .0722 * f(c[2]); }
  function blend(top, under) { const a = top[3]; return [top[0] * a + under[0] * (1 - a), top[1] * a + under[1] * (1 - a), top[2] * a + under[2] * (1 - a), 1]; }
  function bgOf(el) {
    const layers = [];
    for (let e = el; e; e = e.parentElement) {
      const s = getComputedStyle(e);
      if (s.backgroundImage && s.backgroundImage !== 'none' && !/gradient/.test(s.backgroundImage)) return null;   // a picture: cannot judge
      if (/gradient/.test(s.backgroundImage)) { const m = s.backgroundImage.match(/rgba?\([^)]+\)/); if (m) { layers.push(rgba(m[0])); if (layers[layers.length - 1][3] >= 1) break; } }
      const c = rgba(s.backgroundColor); if (c && c[3] > 0) { layers.push(c); if (c[3] >= 1) break; }
    }
    let base = rgba(getComputedStyle(document.body).backgroundColor) || [255, 255, 255, 1]; if (base[3] < 1) base = blend(base, [255, 255, 255, 1]);
    for (let i = layers.length - 1; i >= 0; i--) base = blend(layers[i], base);
    return base;
  }
  function opacity(el) { let o = 1; for (let e = el; e; e = e.parentElement) o *= Number(getComputedStyle(e).opacity); return o; }
  function sig(el) { const c = (el.className && el.className.baseVal === undefined ? String(el.className) : '').trim().split(/\s+/).filter(Boolean).slice(0, 3).join('.'); let p = el.parentElement, pc = ''; for (let i = 0; i < 3 && p && !pc; i++, p = p.parentElement) pc = (p.className && p.className.baseVal === undefined ? String(p.className) : '').trim().split(/\s+/)[0] || (p.id ? '#' + p.id : ''); return (pc ? pc + ' > ' : '') + el.tagName.toLowerCase() + (c ? '.' + c : ''); }
  const out = [];
  const all = document.querySelectorAll('body *');
  for (const el of all) {
    if (el.closest('svg,canvas,.maplibregl-map,script,style,noscript,[aria-hidden=true],.visually-hidden,.trf-map')) continue;
    let own = ''; for (const n of el.childNodes) if (n.nodeType === 3) own += n.textContent; own = own.trim(); if (!own) continue;
    const r = el.getBoundingClientRect(); if (r.width < 2 || r.height < 2) continue;
    const s = getComputedStyle(el); if (s.visibility === 'hidden' || s.display === 'none') continue;
    if (el.closest('[disabled],.disabled,:disabled')) continue;   // disabled text may be faint on purpose
    { const lab = el.closest('label'); const inp = lab && (lab.htmlFor ? document.getElementById(lab.htmlFor) : lab.querySelector('input,select,textarea')); if (inp && inp.disabled) continue; }
    const op = opacity(el); if (op < .3) continue;
    const bg = bgOf(el); if (!bg) continue;
    let fg = rgba(s.color); if (!fg) continue; fg = blend([fg[0], fg[1], fg[2], fg[3] * op], bg);
    const L1 = lum(fg), L2 = lum(bg), ratio = (Math.max(L1, L2) + .05) / (Math.min(L1, L2) + .05);
    if (ratio < min) out.push({ sig: sig(el), text: own.slice(0, 50), ratio: Math.round(ratio * 100) / 100, fg: s.color, bg: 'rgb(' + bg.slice(0, 3).map(Math.round).join(',') + ')' });
  }
  return out;
}"""

qa = Qa("Colour themes")
p = qa.page
qa.check(qa.login(), "sign in")
p.goto(BASE + "/Dashboard"); p.wait_for_load_state("networkidle")
# the theme menu
p.locator("[data-theme-toggle]:visible").first.click()
qa.check(p.locator(".va-theme-menu [data-theme-pick]").count() == 6, "the theme button opens a menu with six themes")
p.click(".va-theme-menu [data-theme-pick=midnight]")
qa.check(p.evaluate("document.documentElement.getAttribute('data-va-theme')") == "midnight" and p.evaluate("document.documentElement.getAttribute('data-bs-theme')") == "dark", "choosing Midnight applies it")
p.reload(); p.wait_for_load_state("networkidle")
qa.check(p.evaluate("document.documentElement.getAttribute('data-va-theme')") == "midnight", "the chosen theme stays after a reload")
p.keyboard.press("Escape")

report = {}
for theme in THEMES:
    p.evaluate(f"localStorage.setItem('vishai-theme', '{theme}')")
    bad_pages = 0
    for path in PAGES:
        try:
            p.goto(BASE + path, wait_until="domcontentloaded", timeout=60000)
            try: p.wait_for_load_state("networkidle", timeout=8000)
            except Exception: pass
            p.wait_for_timeout(700)
            if path == "/Monitor/Investigate":
                # no report in a scratch database: draw one of each report panel so their colours are measured too
                p.evaluate("""() => { const d = document.createElement('div'); d.id = 'qa-iv-sample';
                  d.innerHTML = '<div class="iv-verdict" style="border-color:#ea580c"><b>High-risk findings need explaining</b><div class="iv-meta">server · database</div><span class="iv-chip">1 High</span></div>' +
                    '<div class="iv-steps"><b>What to do next</b><ol><li>[High] Read each flagged script.</li></ol></div>' +
                    '<details class="iv-finding" open><summary>Finding <span class="iv-count">3</span></summary><div class="iv-fbody"><div class="iv-what">What it means</div><div class="iv-act">Action</div><div class="iv-msg">msg</div>' +
                    '<table class="iv-table"><tr><th>Head</th></tr><tr><td>Cell</td></tr></table></div></details>';
                  (document.querySelector('main') || document.body).appendChild(d); }""")
            hits = p.evaluate(PROBE, MIN)
        except Exception as ex:
            qa.check(False, f"{theme} {path}: could not open ({str(ex)[:80]})"); continue
        for h in hits:
            k = (theme, h["sig"])
            e = report.setdefault(k, {"n": 0, "pages": set(), "ex": h})
            e["n"] += 1; e["pages"].add(path)
            if h["ratio"] < e["ex"]["ratio"]: e["ex"] = h
        if hits: bad_pages += 1
    worst = sorted([(k, v) for k, v in report.items() if k[0] == theme], key=lambda kv: kv[1]["ex"]["ratio"])
    qa.check(not worst, f"{theme}: all text readable on {len(PAGES)} pages" + ("" if not worst else f" ({len(worst)} styles too faint on {bad_pages} pages)"))
    for (t, sg), v in worst[:40]:
        print(f"    {v['ex']['ratio']:>5}  {sg}  x{v['n']}  {sorted(v['pages'])[:3]}  text={v['ex']['text']!r} fg={v['ex']['fg']} bg={v['ex']['bg']}")
p.evaluate("localStorage.setItem('vishai-theme', 'light')")
out = os.environ.get("QA_THEMES_OUT")
if out:
    with open(out, "w", encoding="utf-8") as f:
        json.dump([{"theme": k[0], "sig": k[1], "n": v["n"], "pages": sorted(v["pages"]), "ex": v["ex"]} for k, v in report.items()], f, indent=1)
qa.take_errors()
qa.finish()
