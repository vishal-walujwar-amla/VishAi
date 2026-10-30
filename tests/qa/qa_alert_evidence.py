"""Alert clarity QA: an alert says which databases / session, why it matters and what to do; it shows on the server page the tile leads to; a Fix button can only act on what the alert named.
Plants one alert row with evidence (the shape the poller writes), checks the pages, then removes it. Also looks at what the real poll produced for the local server."""
import json, atexit, time
from qa_common import *

TITLE = "QA No recent full backup: SalesQA, ReportingQA"
def cleanup():
    try: sql(f"DELETE FROM rpt.MonitorAlerts WHERE Title LIKE N'QA %';")
    except Exception as e: print("cleanup problem:", e)
cleanup(); atexit.register(cleanup)

ev = {
    "what": "2 databases have had no full or differential backup for more than 26 h (the limit set in Monitoring settings).",
    "why": "Without a recent backup, a failed disk or a mistaken delete can only be undone back to the last restore point.",
    "columns": ["Database", "Recovery model", "Last full backup", "Why it is flagged"],
    "rows": [["SalesQA", "FULL", "2026-10-20 02:00", "Last backup 6 d 10 h ago; the limit is 26 h"], ["ReportingQA", "SIMPLE", "never", "Never backed up"]],
    "rowTargets": ["db:SalesQA", "db:ReportingQA"],
    "steps": [{"text": "Find out why the backup did not run: open the Agent jobs.", "sql": None},
              {"text": "Take a backup now:", "sql": "BACKUP DATABASE [SalesQA] TO DISK = N'<backup folder>\\SalesQA_full.bak' WITH COPY_ONLY, COMPRESSION, CHECKSUM;"}],
    "note": "Databases created in the last 26 h are not listed.",
}
sql("INSERT rpt.MonitorAlerts (TargetId, TargetName, Kind, AlertKey, Severity, Title, Detail, Value, OpenedUtc, LastSeenUtc, Occurrences, Notified, ResolvedNotified, EvidenceJson) "
    "VALUES (0, N'VishAi scheduler database', N'backup', N'backup', N'warn', N'" + TITLE + "', N'2 database(s) without a full backup in 26 h: SalesQA, ReportingQA.', 2, SYSUTCDATETIME(), SYSUTCDATETIME(), 3, 1, 1, CAST(0x" + json.dumps(ev).encode("utf-16-le").hex() + " AS nvarchar(max)));")   # hex, so no quote ever has to survive the command line

tev = {"what": "Session 87 is idle (sleeping): its last request ended at 10:12, but it never committed or rolled back.", "why": "An open transaction keeps its locks and stops the transaction log from being reused.",
       "columns": ["Session", "Login", "Host", "Database", "Open for"], "rows": [["87", "svc_web", "WEB01", "Znode_Prod", "40 min"]], "rowTargets": ["session:87"],
       "steps": [{"text": "See what it last ran:", "sql": "DBCC INPUTBUFFER(87);"}], "note": None}
sql("INSERT rpt.MonitorAlerts (TargetId, TargetName, Kind, AlertKey, Severity, Title, Detail, Value, OpenedUtc, LastSeenUtc, Occurrences, Notified, ResolvedNotified, EvidenceJson) "
    "VALUES (0, N'VishAi scheduler database', N'opentran', N'opentran', N'warn', N'QA Session 87 (svc_web) has had a transaction open for 40 min in Znode_Prod', N'x', 2400, SYSUTCDATETIME(), SYSUTCDATETIME(), 3, 1, 1, CAST(0x" + json.dumps(tev).encode("utf-16-le").hex() + " AS nvarchar(max)));")

q = Qa("alert-evidence", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")
H = "{'X-VishAi-Request':'1','Content-Type':'application/json'}"
call = lambda method, path, body=None: p.evaluate("([m,u,b]) => fetch(u,{method:m,credentials:'same-origin',headers:" + H + ",body:b?JSON.stringify(b):undefined}).then(async r=>({status:r.status,json:await r.json().catch(()=>null)}))", [method, path, body])
rows = call("GET", "/api/monitor/alerts?state=active&targetId=0&take=50")["json"]
mine = [a for a in rows if a["title"] == TITLE]
q.check(len(mine) == 1 and mine[0]["evidenceJson"] and "SalesQA" in mine[0]["evidenceJson"], "the alerts API returns the evidence with the alert")
aid = mine[0]["id"]
tr = [a for a in rows if a["title"] == "QA Session 87 (svc_web) has had a transaction open for 40 min in Znode_Prod"]
q.check(len(tr) == 1, "the open-transaction alert with its evidence is listed too")
tid = tr[0]["id"]

# the Alerts page: the objects at a glance, the whole picture one click away
q.visit("/Monitor/Alerts?server=0", 2500)
row = p.locator("tr.alert-row", has_text=TITLE).first
q.check("Databases: SalesQA, ReportingQA" in row.inner_text(), "the alert row names the databases right in the list")
detail = p.locator(f"tr[data-detail-for='{aid}']")
txt = detail.inner_text()
q.check("no full or differential backup" in txt and "Why it matters" in txt, "the details say what is wrong and why it matters")
q.check("ReportingQA" in txt and "Never backed up" in txt and "Last backup 6 d 10 h ago" in txt, "...with one line per database and the reason it is flagged")
q.check("What to do" in txt and "BACKUP DATABASE [SalesQA]" in txt and detail.locator("[data-ev-copy]").count() == 1, "...and the steps with T-SQL that can be copied")
q.check(detail.locator("[data-fix][data-fix-db='SalesQA']").count() == 1 and detail.locator("[data-fix][data-fix-db='ReportingQA']").count() == 1, "each database has its own 'Back up now' button")
p.locator(f"[data-detail='{aid}']").click(); p.wait_for_timeout(300)
q.check("d-none" in (detail.get_attribute("class") or ""), "Details hides and shows the full picture")

# the server page (where a tile click lands): what needs attention is at the top, already open
q.visit("/Monitor/Instance?id=0", 3000)
box = p.locator("#inst-attention")
q.check("Needs attention" in box.inner_text() and "SalesQA" in box.inner_text() and "ReportingQA" in box.inner_text(), "the server page opens with 'Needs attention' and the databases named")
q.check(box.locator("[data-fix-db='SalesQA']").count() == 1 and box.locator("[data-fix-db='ReportingQA']").count() == 1, "with a button per database")

# a fix may only act on what the alert named
unlisted = call("GET", f"/api/monitor/fix/{aid}?db=master")["json"]
q.check(unlisted["type"] == "none" and "not one of the databases" in unlisted["explain"], "a fix for a database the alert did not list is refused: " + unlisted["explain"][:60])
inject = call("GET", f"/api/monitor/fix/{aid}?db=" + "x'; DROP DATABASE y;--")["json"]
q.check(inject["type"] == "none", "a database name with SQL in it is refused")
named = call("GET", f"/api/monitor/fix/{aid}?db=SalesQA")["json"]
q.check(named["type"] == "action" and named["actionKey"] == "backup" and named["values"]["database"] == "SalesQA", "a listed database gets the audited backup action, pre-filled: " + named["title"])
sess = call("GET", f"/api/monitor/fix/{tid}?session=99")["json"]
q.check(sess["type"] == "none" and "not one of the sessions" in sess["explain"], "a session the alert did not list is refused: " + sess["explain"][:60])
gone = call("GET", f"/api/monitor/fix/{tid}?session=87")["json"]
q.check(gone["type"] == "none" and "no longer has an open transaction" in gone["explain"], "a listed session that has finished is reported as finished, not killed: " + gone["explain"][:60])

# what the real poll produced for the local server: evidence, and no noise from tiny system logs
end = time.time() + 240          # an alert from before the change resolves after two clear polls
while True:
    live = [a for a in call("GET", "/api/monitor/alerts?state=open&take=200")["json"] if not a["title"].startswith("QA ")]
    msdb = [a for a in live if a["kind"] == "log" and a["alertKey"] in ("log:msdb", "log:model", "log:master") and not a.get("evidenceJson")]
    if not msdb or time.time() > end: break
    p.wait_for_timeout(10000)
q.check(not msdb, "no 'msdb log is full' alert is raised on the real servers" + ("" if not msdb else ": " + msdb[0]["title"]))
withEv = [a for a in live if a.get("evidenceJson")]
print(f"  (info: {len(live)} open alert(s) on the real servers, {len(withEv)} carry evidence: " + "; ".join(a["title"][:70] for a in withEv[:4]) + ")")
vague = [a for a in live if a["kind"] == "backup" and not a.get("evidenceJson")]
q.check(not vague, "a backup alert on a real server names its databases" + ("" if not vague else ": " + vague[0]["title"]))

# settings carry the new thresholds
q.visit("/Monitor/Settings", 2500)
form = p.inner_text("#al-form")
q.check("Ignore a log smaller than" in form and "Full backup older than" in form and "No backup for" in form, "the alert settings list the new thresholds")
cleanup()
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
