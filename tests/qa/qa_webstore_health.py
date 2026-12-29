"""Browser QA: Webstore health on the Website traffic page (database-side load per webstore, findings, details, VishAI brief, themes).

Run against the app on a SCRATCH application database (QA_SQL_SERVER / QA_SQL_DB / QA_PASSWORD). Plants two webstores on a made-up
server id (990001) with 8 days of hourly traffic: "qadown" is usually busy and silent in the last hour, "qaok" is steady. Removes them at the end.
"""
import traceback
from qa_common import Qa, sql

qa = Qa("webstore_health")
p = qa.page
TID = 990001

PLANT = f"""
SET NOCOUNT ON;
DELETE FROM rpt.WebSites WHERE Domain LIKE N'%.qa-health.test';
DELETE FROM rpt.TrafficBuckets WHERE TargetId = {TID};
DELETE FROM rpt.TrafficHourly WHERE TargetId = {TID};
INSERT INTO rpt.WebSites (Domain, Client, TargetId, DatabaseName, IsActive, Manual, FirstSeenUtc, LastSeenUtc, BeaconKey)
VALUES (N'shop.qadown.qa-health.test', N'qadown', {TID}, N'wbst_qadown_pr', 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME(), N'aa11aa11aa11aa11aa11aa11aa11aa11'),
       (N'www.qadown.qa-health.test', N'qadown', {TID}, N'wbst_qadown_pr', 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME(), N'aa22aa22aa22aa22aa22aa22aa22aa22'),
       (N'shop.qaok.qa-health.test', N'qaok', {TID}, N'wbst_qaok_pr', 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME(), N'aa33aa33aa33aa33aa33aa33aa33aa33');
DECLARE @last DATETIME2(0) = DATEADD(hour, DATEDIFF(hour, '2000-01-01', SYSUTCDATETIME()) - 1, CAST('2000-01-01' AS DATETIME2(0)));
DECLARE @h DATETIME2(0) = DATEADD(day, -8, @last);
WHILE @h <= @last
BEGIN
    DECLARE @down BIGINT = CASE WHEN @h = @last THEN 0 ELSE 1200 END;
    INSERT INTO rpt.TrafficBuckets (TargetId, BucketUtc, ClientAddr, HostName, ProgramName, LoginName, DatabaseName, PacketsIn, PacketsOut, BytesIn, BytesOut, CpuMs, LogicalReads, Writes, Connects, Sessions, Active, Samples)
    VALUES ({TID}, @h, N'10.9.9.1', N'QA-WEB01', N'Znode Webstore', N'znode_app', N'wbst_qadown_pr', @down, @down, @down * 4096, @down * 4096, @down, @down * 20, @down / 10, 3, 6, 1, 1),
           ({TID}, @h, N'10.9.9.2', N'QA-WEB02', N'Znode Webstore', N'znode_app', N'wbst_qaok_pr', 800, 800, 800 * 4096, 800 * 4096, 800, 16000, 80, 2, 4, 1, 1);
    INSERT INTO rpt.TrafficHourly (TargetId, HourUtc, ClientAddr, HostName, ProgramName, LoginName, DatabaseName, PacketsIn, PacketsOut, BytesIn, BytesOut, CpuMs, LogicalReads, Writes, Connects, Sessions, Active)
    VALUES ({TID}, @h, N'10.9.9.1', N'QA-WEB01', N'Znode Webstore', N'znode_app', N'wbst_qadown_pr', @down, @down, @down * 4096, @down * 4096, @down, @down * 20, @down / 10, 3, 6, 1),
           ({TID}, @h, N'10.9.9.2', N'QA-WEB02', N'Znode Webstore', N'znode_app', N'wbst_qaok_pr', 800, 800, 800 * 4096, 800 * 4096, 800, 16000, 80, 2, 4, 1);
    SET @h = DATEADD(hour, 1, @h);
END;
"""
CLEAN = f"""
SET NOCOUNT ON;
DELETE FROM rpt.WebSites WHERE Domain LIKE N'%.qa-health.test';
DELETE FROM rpt.TrafficBuckets WHERE TargetId = {TID};
DELETE FROM rpt.TrafficHourly WHERE TargetId = {TID};
"""


def api(method, path):
    return p.evaluate("""([m, u]) => fetch(u, { method: m, credentials: 'same-origin' }).then(r => r.json().then(j => ({ status: r.status, body: j })))""", [method, path])


try:
    qa.check(qa.login(), "signed in")
    sql(PLANT)

    res = api("GET", "/api/monitor/web/health?fresh=true")
    qa.check(res["status"] == 200, f"GET /api/monitor/web/health answers ({res['status']})")
    rows = {r["client"]: r for r in res["body"]["report"]["rows"] if r["client"] in ("qadown", "qaok")}
    qa.check(set(rows) == {"qadown", "qaok"}, "both planted webstores are listed (domains grouped per database)")
    d, o = rows.get("qadown", {}), rows.get("qaok", {})
    qa.check(len(d.get("domains", [])) == 2, "the two domains of one database form one webstore")
    qa.check(d.get("level") == "crit" and any(f["code"] == "down" for f in d.get("findings", [])), f"a usually busy webstore silent for an hour is critical ({d.get('level')})")
    qa.check(d.get("usualHour") == 1200 and d.get("reqHour") == 0, f"last hour vs usual read right ({d.get('reqHour')} / {d.get('usualHour')})")
    qa.check(o.get("level") == "ok" and o.get("req24") == 24 * 800 and o.get("trendPct") == 0, f"a steady webstore is normal ({o.get('level')}, {o.get('req24')}, {o.get('trendPct')}%)")
    qa.check(o.get("historyDays") == 7 and len(o.get("series", [])) == 24, "7 days of history, 24 hourly values")
    qa.check(any(h["host"] == "QA-WEB02" for h in o.get("hosts", [])), "client machines are listed")

    qa.visit("/Monitor/WebTraffic", settle=3000)
    qa.check(p.locator("#wh-card").count() == 1, "the page opens with the Webstore health card")
    p.fill("#wh-find", "qa"); p.wait_for_timeout(300)
    p.select_option("#wh-show", "all"); p.wait_for_timeout(300)
    qa.check(p.locator('[data-wh-row]').count() == 2, "search + All webstores show the two planted webstores")
    qa.check("stopped talking" in p.inner_text("#wh-list"), "the critical finding is shown in the row")
    qa.check(p.locator(".wh-spark").count() == 2, "each row has a 24 h sparkline with the usual level")
    p.select_option("#wh-show", "attention"); p.wait_for_timeout(300)
    qa.check(p.locator('[data-wh-row]').count() == 1, "Needs attention keeps only the silent webstore")
    p.click('[data-wh-row]'); p.wait_for_timeout(300)
    det = p.inner_text(".wh-detail") if p.locator(".wh-detail").count() else ""
    qa.check("QA-WEB01" in det and "www.qadown.qa-health.test" in det and "CPU per 1000 requests" in det, "clicking a row shows facts, domains and client machines")
    qa.check(p.locator("[data-wh-cpu]").count() == 1, "details offer ⚡ CPU & activity")
    kp = p.inner_text("#wh-kpis").lower()
    qa.check("need attention" in kp and "down or unreachable" in kp, "KPI row: attention and down counts")

    p.click("#wh-ai")
    p.wait_for_selector(".wh-brief-text", timeout=60000)
    txt = p.inner_text("#wh-brief")
    qa.check("qadown" in txt, "Ask VishAI writes a brief that names the silent webstore")
    audit = sql("SET NOCOUNT ON; SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action = N'WebstoreBrief'").split()[-1]
    qa.check(int(audit) >= 1, "the brief is audited")
    errs = [e for e in qa.errors if "favicon" not in e and "tile.openstreetmap" not in e and "gibs" not in e.lower()]
    qa.check(not errs, "no browser errors " + str(errs[:3]))

    # dark theme: the card stays readable
    p.evaluate("window.VATheme && VATheme.apply('dark')"); p.wait_for_timeout(400)
    ok = p.evaluate("""() => { const el = document.querySelector('.wh-detail'); if (!el) return true;
        const c = getComputedStyle(el); return c.backgroundColor !== 'rgb(255, 255, 255)'; }""")
    qa.check(ok, "dark theme: the details panel is not a fixed white box")
    p.evaluate("window.VATheme && VATheme.apply('light')")
except Exception:
    traceback.print_exc()
    qa.check(False, "script ran without an exception")
finally:
    try: sql(CLEAN)
    except Exception: pass
qa.finish()
