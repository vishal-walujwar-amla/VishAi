"""A DBA can always take a backup from the server page: backups change no data, so they run on a server without Allow changes,
while real changes are still refused. Run against an app on a scratch application database (server 0 = that database)."""
import json, time, os, glob, tempfile
from qa_common import Qa, BASE
qa = Qa("backup e2e"); p = qa.page; qa.check(qa.login(), "sign in")
H = {"Content-Type": "application/json", "X-VishAi-Request": "1"}
def get(path): return p.request.get(BASE + path).json()
def post(path, body): r = p.request.post(BASE + path, headers=H, data=json.dumps(body)); return r.status, (r.json() if r.body() else {})
cat = get("/api/monitor/actions?targetId=0")
bk = [a for a in cat["actions"] if a["key"] == "backup"][0]
qa.check(cat["allowChanges"] is False, f"the QA server does not allow changes ({cat['allowChanges']})")
qa.check(bk["changesData"] is False, "the backup action is marked as changing no data")
db = os.environ.get("QA_SQL_DB", "VishAiTrafficQa"); f = os.path.join(tempfile.gettempdir(), f"qa-bk-{int(time.time())}.bak")
st, r = post("/api/monitor/actions/run", {"targetId": 0, "key": "backup", "values": {"database": db, "type": "Full", "target": f}, "database": db, "confirm": True})
qa.check(st == 200 and r.get("runId"), f"a backup is accepted with changes off ({st} {str(r)[:160]})")
run = {}
for _ in range(60):
    run = get(f"/api/monitor/actions/run/{r.get('runId')}") if r.get("runId") else {}
    if run.get("status") in ("Succeeded", "Failed"): break
    time.sleep(2)
qa.check(run.get("status") == "Succeeded", f"the backup ran and verified ({run.get('status')} {str(run.get('error'))[:160]})")
qa.check(os.path.exists(f), "the backup file exists")
st, r2 = post("/api/monitor/actions/run", {"targetId": 0, "key": "update_stats_all", "values": {"database": db}, "database": db, "confirm": True})
qa.check(st != 200 or not r2.get("runId"), f"a change is still refused ({st} {str(r2)[:140]})")
# the dialog: Run is offered for a backup on a server without Allow changes
p.goto(BASE + "/Monitor/Instance?id=0"); p.wait_for_timeout(4000)
p.evaluate("([db, f]) => window.VAMon.openAction('backup', {database: db, target: f}, 0)", [db, f]); p.wait_for_timeout(2500)
qa.check(p.locator("#am-reviewed").count() == 1, "the backup dialog asks to confirm instead of saying changes are off")
p.check("#am-reviewed"); p.wait_for_timeout(300)
qa.check(p.locator("#am-run").is_enabled(), "Run now is enabled for the backup")
for x in glob.glob(os.path.join(tempfile.gettempdir(), "qa-bk-*.bak")):
    try: os.remove(x)
    except OSError: pass
qa.finish()
