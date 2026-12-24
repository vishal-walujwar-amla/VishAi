"""Browser QA for the threat analysis window on Monitoring > Database traffic.

Plants a 6 GB read with a hands-on tool into rpt.TrafficBuckets of a SCRATCH application database, then opens the finding's Analyse window.
Run the app on that scratch database and set QA_SQL_SERVER / QA_SQL_DB to the same database (the script refuses to run without them):
    QA_SQL_SERVER="(localdb)\\MSSQLLocalDB" QA_SQL_DB=VishAiTrafficQa py tests/qa/qa_traffic_analysis.py
"""
import os, re, sys
from qa_common import Qa, BASE, sql

if not os.environ.get("QA_SQL_SERVER") or not os.environ.get("QA_SQL_DB"):
    sys.exit("Set QA_SQL_SERVER and QA_SQL_DB to the scratch application database the app runs on (this script writes traffic rows).")

ADDR = "203.0.113.77"            # documentation range: never a real client
DB = os.environ["QA_SQL_DB"]
GB = 1 << 30

qa = Qa("Traffic threat analysis")
p = qa.page
qa.check(qa.login(), "sign in")

# Six 5-minute buckets of SSMS reading 1 GB each from the application database server (id 0), ending now
sql("DELETE FROM rpt.TrafficBuckets WHERE ClientAddr = N'" + ADDR + "';" +
    "".join(f"INSERT rpt.TrafficBuckets (TargetId, BucketUtc, ClientAddr, HostName, ProgramName, LoginName, DatabaseName, PacketsIn, PacketsOut, BytesIn, BytesOut, CpuMs, LogicalReads, Writes, Connects, Sessions, Active, Samples) "
            f"VALUES (0, DATEADD(MINUTE, -5 * {i} - 5, DATEADD(MINUTE, DATEDIFF(MINUTE, 0, SYSUTCDATETIME()) / 5 * 5, 0)), N'{ADDR}', N'qa-laptop', N'Microsoft SQL Server Management Studio - Query', N'qa_reader', N'{DB}', 900, 140000, 3600000, {GB}, 4000, 2500000, 0, 1, 1, 1, 10);"
            for i in range(6)))

try:
    rep = p.request.get(BASE + "/api/monitor/traffic?range=1h&fresh=true", timeout=120000).json()["report"]
    th = [t for t in rep["threats"] if t.get("addr") == ADDR]
    qa.check(len(th) >= 1, f"the planted transfer is a finding ({[t['title'] for t in th]})")
    t = th[0]

    q = f"/api/monitor/traffic/analysis?targetId=0&addr={ADDR}&database={DB}&from={t['firstUtc']}&to={t['lastUtc']}"
    r = p.request.get(BASE + q, timeout=120000)
    qa.check(r.ok, f"the analysis answers ({r.status})")
    a = r.json()["analysis"]
    qa.check(a["bytesOut"] == 6 * GB, f"what moved is the stored traffic ({a['bytesOut']})")
    qa.check(a["byProgram"][0]["name"].startswith("Microsoft SQL Server Management Studio"), "the program is named")
    qa.check(a["level"] in ("review", "suspicious"), f"a hands-on tool moving 6 GB is not called clear ({a['level']})")
    qa.check(any("hands-on tool" in x for x in a["reasons"]), "the reason names the hands-on tool")
    qa.check(a["server"] and a["analysedDatabase"] == DB, "the server and database were read")
    qa.check(isinstance(a["statements"], list) and isinstance(a["notChecked"], list), "statements and not-checked parts are listed")
    qa.check(len(a["steps"]) >= 3, "next steps are given")
    txt = p.request.get(BASE + q + "&format=txt")
    qa.check(txt.ok and "text/plain" in txt.headers.get("content-type", "") and ADDR in txt.text() and "NEXT STEPS" in txt.text(), "the report downloads as text")
    bad = p.request.get(BASE + "/api/monitor/traffic/analysis?targetId=0&addr=not-an-ip&from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z")
    qa.check(bad.status == 400, "a bad address is refused")
    audit = sql("SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action = N'TrafficAnalysis' AND Detail LIKE N'%" + ADDR + "%'")
    qa.check(int(re.findall(r"\d+", audit)[0]) >= 2, "every analysis is audited")

    # ---- the page
    qa.visit("/Monitor/Traffic?range=1h", settle=2500)
    p.wait_for_selector("#trf-security .trf-sec-table", timeout=60000)
    row_btn = p.locator(f"#trf-security tr[data-threat]:has(code:text('{ADDR}')) button[data-analyse]").first
    qa.check(row_btn.count() == 1, "the finding has an Analyse button")
    row_btn.click()
    p.wait_for_selector("#trf-an.show", timeout=10000)
    p.wait_for_selector("#trf-an-body .trf-an-verdict", timeout=120000)
    body = p.locator("#trf-an-body").inner_text()
    qa.check("What moved" in body and "Which data most likely left" in body and "What to do next" in body, "the window has every section")
    qa.check("6.0 GB" in body or "6 GB" in body, "the amount sent is shown")
    qa.check(p.locator("#trf-an-body .trf-an-chart rect").count() >= 6, "the timeline draws a bar per 5 minutes")
    qa.check(p.locator("#trf-an-copy").is_enabled(), "Copy report is enabled")
    qa.check("format=txt" in (p.locator("#trf-an-txt").get_attribute("href") or ""), "Download .txt points at the text report")
    qa.check(not re.search(r"-\d+ s ago", p.locator("#trf-root").inner_text()), "no negative 'seconds ago' on the page")
    p.locator("#trf-an .btn-close").click()
    p.wait_for_timeout(800)
    qa.check(p.locator("#trf-an.show").count() == 0, "the window closes")

    # ---- readable in dark mode
    p.evaluate("window.VATheme && window.VATheme.apply('dark')")
    row_btn.click()
    p.wait_for_selector("#trf-an-body .trf-an-verdict", timeout=120000)
    low = p.evaluate("""() => {
      function rgb(s){ const m = s.match(/[\\d.]+/g); return m ? m.map(Number) : [0,0,0,0]; }
      function lum(c){ const f = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }; return 0.2126*f(c[0]) + 0.7152*f(c[1]) + 0.0722*f(c[2]); }
      function bg(el){ while (el) { const c = rgb(getComputedStyle(el).backgroundColor); if (c[3] === undefined || c[3] > 0.5) return c; el = el.parentElement; } return [255,255,255]; }
      const out = [];
      document.querySelectorAll('#trf-an-body *').forEach(el => {
        if (!el.childNodes.length || ![...el.childNodes].some(n => n.nodeType === 3 && n.textContent.trim())) return;
        const fg = rgb(getComputedStyle(el).color), b = bg(el), l1 = lum(fg), l2 = lum(b);
        const ratio = (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
        if (ratio < 3) out.push(el.className + ': ' + el.textContent.trim().slice(0, 30) + ' ' + ratio.toFixed(2));
      });
      return out.slice(0, 8);
    }""")
    qa.check(not low, f"every text in the window is readable in dark mode {low}")
    p.evaluate("window.VATheme && window.VATheme.apply('light')")
finally:
    sql("DELETE FROM rpt.TrafficBuckets WHERE ClientAddr = N'" + ADDR + "';")

qa.finish()
