"""Browser QA for Monitoring > Database traffic (/Monitor/Traffic).

Run the app on a scratch application database (never production), with a short traffic interval so real samples arrive quickly:
    Traffic__PollSeconds=10 ConnectionStrings__SchedulerDb="Server=(localdb)\\MSSQLLocalDB;Database=VishAiTrafficQa;..." dotnet run ...
Optional: QA_GEOIP_FILE=<dbip-country-lite-YYYY-MM.csv.gz> uploads that IP-to-country table first. QA_SHOTS=<folder> saves screenshots.
"""
import os, json, time
from qa_common import Qa, BASE

H = {"X-VishAi-Request": "1"}
qa = Qa("Database traffic")
p = qa.page
qa.check(qa.login(), "sign in")


def api(method, path, body=None, raw=None, ctype="application/json"):
    headers = dict(H)
    if raw is not None:
        headers["Content-Type"] = "application/octet-stream"
        r = p.request.fetch(BASE + path, method=method, headers=headers, data=raw, timeout=180000)
    elif body is not None:
        headers["Content-Type"] = ctype
        r = p.request.fetch(BASE + path, method=method, headers=headers, data=json.dumps(body))
    else:
        r = p.request.fetch(BASE + path, method=method, headers=headers)
    return r


# ---- settings API: validation, named networks, server places
cfg = api("GET", "/api/monitor/traffic/config").json()
qa.check(cfg.get("canEdit") is True, "administrator may edit the traffic settings")
qa.check(len(cfg.get("servers", [])) >= 1, f"monitored servers listed ({len(cfg.get('servers', []))})")
qa.check(len(cfg.get("azureRegions", [])) > 30, "Azure region list offered")
r = api("POST", "/api/monitor/traffic/networks", {"cidr": "not-a-range", "label": "x"})
qa.check(r.status == 400, "a bad CIDR is refused")
r = p.request.fetch(BASE + "/api/monitor/traffic/networks", method="POST", headers={"Content-Type": "application/json"}, data=json.dumps({"cidr": "10.0.0.0/8", "label": "x"}))
qa.check(r.status == 400, "a write without the CSRF header is refused")
r = api("POST", "/api/monitor/traffic/networks", {"cidr": "10.77.1.9/16", "label": "QA web tier", "kind": "app", "iso": "nl", "city": "Amsterdam", "lat": 52.37, "lon": 4.9})
qa.check(r.ok and r.json().get("cidr") == "10.77.0.0/16", "a network is saved with its range normalised")
net_id = r.json().get("id") if r.ok else None
r = api("POST", "/api/monitor/traffic/networks", {"cidr": "10.77.0.0/16", "label": "dup"})
qa.check(r.status == 409, "the same range cannot be named twice")
r = api("POST", "/api/monitor/traffic/sites", {"targetId": cfg["servers"][0]["id"], "azureRegion": "westeurope"})
qa.check(r.ok, "a server is placed in an Azure region")
r = api("POST", "/api/monitor/traffic/sites", {"targetId": -1, "lat": 123, "lon": 5})
qa.check(r.status == 400, "an impossible latitude is refused")
cfg = api("GET", "/api/monitor/traffic/config").json()
qa.check(cfg["servers"][0]["place"]["source"] == "set" and cfg["servers"][0]["place"]["azureRegion"] == "westeurope", "the server's place is stored")

geo_file = os.environ.get("QA_GEOIP_FILE")
if geo_file and os.path.exists(geo_file):
    with open(geo_file, "rb") as f:
        r = api("POST", "/api/monitor/traffic/geoip/upload?name=" + os.path.basename(geo_file), raw=f.read())
    qa.check(r.ok and r.json().get("ranges", 0) > 100000, f"IP-to-country table uploaded ({r.json().get('ranges') if r.ok else r.text()[:120]})")
r = api("POST", "/api/monitor/traffic/geoip/upload?name=junk.csv", raw=b"hello,world\n")
qa.check(r.status == 400, "a file that is not an IP table is refused")

# ---- real samples: an outside client (sqlcmd, its own connection, one batch a second) is counted; this app's own sessions are not
import subprocess, tempfile
_sql = os.environ.get("QA_TRAFFIC_SQL", r"(localdb)\MSSQLLocalDB")
_batches = os.path.join(tempfile.gettempdir(), "qa_traffic_client.sql")
with open(_batches, "w") as f:
    f.write("\nGO\n".join("SELECT COUNT(*) FROM sys.objects; WAITFOR DELAY '00:00:01';" for _ in range(120)) + "\nGO\n")
client = subprocess.Popen(["sqlcmd", "-S", _sql, "-E", "-C", "-i", _batches], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
deadline = time.time() + 90
data = None
while time.time() < deadline:
    body = api("GET", "/api/monitor/traffic?range=1h&fresh=true").json()
    data = body.get("report", body)
    if data["totals"]["req"] > 0 and any(c["program"].upper().startswith("SQLCMD") for c in data["topClients"]):
        break
    p.wait_for_timeout(5000)
qa.check(data and data["totals"]["req"] > 0, f"live traffic is counted ({data['totals']['req'] if data else 0} requests in the last hour)")
qa.check(data and all(not c["program"].startswith("VishAi") and not c["program"].startswith("EFCore") for c in data["topClients"]), "this app's own sessions are left out")
qa.check(data and any(c["program"].upper().startswith("SQLCMD") for c in data["topClients"]), "the outside client is listed")
qa.check(data and "security" in data and "threats" in data and data["security"]["level"] in ("clear", "review", "suspicious", "attack"), "security summary and findings are returned")
# One shared calculation per view: a second ask within the minute gets the same result (same generation time).
_g1 = api("GET", "/api/monitor/traffic?range=24h").json().get("generatedUtc")
_g2 = api("GET", "/api/monitor/traffic?range=24h").json().get("generatedUtc")
qa.check(_g1 and _g1 == _g2, "the 24 h view is calculated once and shared")
p.wait_for_timeout(5200)
_g3 = api("GET", "/api/monitor/traffic?range=24h&fresh=true").json().get("generatedUtc")
qa.check(_g3 != _g1, "Refresh asks for a new calculation")
qa.check(api("GET", "/api/monitor/traffic?range=24h&fresh=true").json().get("generatedUtc") == _g3, "a second refresh within 5 s reuses the figures (no refresh loop on the database)")
qa.check(api("GET", "/api/monitor/traffic?range=24h&database=" + "x" * 129).status == 400, "an over-long database name is refused")
client.kill()
before = api("GET", "/api/monitor/traffic/config?tz=Asia/Kolkata").json()
plan = api("POST", "/api/monitor/traffic/autoconfigure", {"tz": "Asia/Kolkata", "apply": False, "ids": None}).json()
after = api("GET", "/api/monitor/traffic/config?tz=Asia/Kolkata").json()
qa.check(plan.get("home", {}).get("iso") == "IN" and isinstance(plan.get("items"), list), f"auto-configure preview offers a plan ({len(plan.get('items') or [])} items)")
qa.check(before["networks"] == after["networks"] and before["defaultSite"] == after["defaultSite"], "the preview changes nothing")

# ---- the page
resp = p.goto(BASE + "/Monitor/Traffic")
csp = (resp.headers.get("content-security-policy") or "") if resp else ""
qa.check("gibs.earthdata.nasa.gov" in csp and "tile.openstreetmap.org" in csp and "blob:" in csp, "the traffic page allows the NASA and OpenStreetMap tile hosts")
qa.check(resp is not None and resp.headers.get("referrer-policy") == "strict-origin-when-cross-origin", "the traffic page sends a referrer to the tile hosts (OpenStreetMap requires one)")
other = p.request.get(BASE + "/Monitor/Alerts")
qa.check("gibs.earthdata.nasa.gov" not in (other.headers.get("content-security-policy") or ""), "other pages keep the strict policy")
p.wait_for_selector("#trf-map .maplibregl-canvas", timeout=30000)
p.wait_for_selector("#trf-map .trf-g-srv", timeout=30000)
p.wait_for_timeout(2500)
qa.check(p.locator("#trf-map .trf-g-srv").count() >= 1, "the placed server is on the globe")
_story = p.inner_text("#trf-story")
qa.check("client" in _story and "request" in _story and "database" in _story, f"a plain one-line summary is shown ({_story[:90]!r})")
qa.check(p.locator("#trf-flow [data-flow]").count() >= 1, f"live flows are listed beside the globe ({p.locator('#trf-flow [data-flow]').count()})")
p.locator("#trf-flow [data-flow]").first.click(); p.wait_for_timeout(2000)
qa.check("Databases on this route" in p.inner_text("#trf-flow"), "a flow shows its requests and responses per database")
p.locator("#trf-flow [data-act=flow-back]").click(); p.wait_for_timeout(400)
for base in ("night", "street", "day"):
    p.click(f"#trf-map-card [data-base='{base}']"); p.wait_for_timeout(400)
    qa.check(p.locator(f"#trf-map-card [data-base='{base}'].active").count() == 1, f"base map switches to {base}")
p.click("#trf-map-card [data-proj='flat']"); p.wait_for_timeout(800)
qa.check(p.locator("#trf-map-card [data-proj='flat'].active").count() == 1, "the globe flattens")
p.click("#trf-map-card [data-proj='globe']"); p.wait_for_timeout(800)
qa.check(p.locator("#trf-kpis .trf-kpi").count() == 7, "seven headline figures (with security findings)")
qa.check(p.locator("#trf-secbar").is_visible(), "the security verdict bar is shown")
qa.check(p.locator("#trf-security .trf-sec-table, #trf-security .trf-clear").count() == 1, "the security panel shows findings or the all-clear")
qa.check(p.locator("#trf-side-dbs .trf-dbrow").count() >= 1, "databases are listed beside the map")
qa.check(p.locator("#trf-side-dbs .trf-io .rq").count() >= 1, "each database shows its requests and responses")
# ---- Servers & databases checklist
qa.check(not p.locator("#trf-pick-panel").is_visible(), "the closed checklist draws nothing under its button")
p.click("#trf-pick-btn"); p.wait_for_timeout(300)
qa.check(p.locator("#trf-pick-panel").is_visible(), "the checklist opens")
_cov = p.evaluate("""() => { const l = document.querySelector('#trf-pick-list .trf-pick-row'); if (!l) return 'no row'; const r = l.getBoundingClientRect(); const t = document.elementFromPoint(r.left + 30, r.top + r.height / 2); return document.getElementById('trf-pick-panel').contains(t) ? 'ok' : (t ? t.tagName + '.' + t.className : 'nothing'); }""")
qa.check(_cov == "ok", f"the open checklist is drawn on top, not clipped or covered ({_cov})")
qa.check(p.locator("#trf-pick-panel .trf-pick-row.srv input[type=checkbox]").count() == len(cfg.get("servers", [])), "the checklist has a box per server")
_dbboxes = p.locator("#trf-pick-panel .trf-pick-row.db input[type=checkbox]")
qa.check(_dbboxes.count() >= 1, f"the checklist lists the databases ({_dbboxes.count()})")
_k = _dbboxes.first.get_attribute("data-hide-key")
with p.expect_response(lambda r: "/api/monitor/traffic?" in r.url and "hide=" in r.url, timeout=30000) as _resp:
    _dbboxes.first.uncheck()
_body = _resp.value.json()
_hidden = _body.get("report", {}).get("hidden", [])
qa.check(_k in _hidden, f"unticking a database asks for the traffic without it ({_hidden})")
qa.check(all(f"{x['targetId']}:{x['database']}".lower() != _k.lower() for x in _body["report"]["databases"]), "the unticked database is left out of the numbers")
qa.check(len(_body["report"].get("allDatabases", [])) >= 1, "the checklist still lists every database")
p.wait_for_timeout(800)
qa.check("Showing" in p.inner_text("#trf-pick-btn"), f"the filter button says what is shown ({p.inner_text('#trf-pick-btn')!r})")
p.click("#trf-pick-panel [data-pick=all]"); p.wait_for_timeout(1500)
qa.check(p.inner_text("#trf-pick-btn").strip() == "Servers & databases: All", "Show all ticks everything again")
# picking databases by hand: untick everything, then tick one database
p.click("#trf-pick-panel [data-pick=none]"); p.wait_for_timeout(1500)
_db1 = p.locator("#trf-pick-list .trf-pick-row.db input[type=checkbox]").first
qa.check(_db1.is_enabled() and not _db1.is_checked(), "after Untick all every database box can still be ticked")
_k1 = _db1.get_attribute("data-hide-key")
with p.expect_response(lambda r: "/api/monitor/traffic?" in r.url, timeout=30000) as _resp:
    _db1.check()
_r1 = _resp.value.json().get("report", {})
_keys = {f"{x['targetId']}:{x['database']}".lower() for x in _r1.get("databases", [])}
qa.check(_k1.lower() in _keys and len(_keys) == 1, f"ticking one database by hand shows exactly that database ({sorted(_keys)})")
p.wait_for_timeout(800)
_srvbox = p.locator("#trf-pick-list input[data-hide-key='" + _k1.split(':')[0] + "']")
_ndb = p.locator("#trf-pick-list .trf-pick-srv:has(input[data-hide-key='" + _k1.split(':')[0] + "']) .trf-pick-row.db input").count()
qa.check(_srvbox.evaluate("e => e.indeterminate") if _ndb > 1 else _srvbox.is_checked(), f"its server box is half ticked (or fully, with one database: {_ndb})")
# search and Only matching
_name = _k1.split(":", 1)[1]
p.click("#trf-pick-panel [data-pick=all]"); p.wait_for_timeout(1500)
p.fill("#trf-pick-find", _name); p.wait_for_timeout(200)
_vis = p.locator("#trf-pick-list .trf-pick-row.db:visible").count()
qa.check(_vis >= 1 and p.locator("#trf-pick-match").is_visible(), f"the search narrows the list ({_vis} shown) and offers Only matching")
with p.expect_response(lambda r: "/api/monitor/traffic?" in r.url, timeout=30000) as _resp:
    p.click("#trf-pick-match")
_names = {x["database"].lower() for x in _resp.value.json().get("report", {}).get("databases", [])}
qa.check(_names and all(_name.lower() in n for n in _names), f"Only matching keeps the found databases ({sorted(_names)})")
p.fill("#trf-pick-find", ""); p.click("#trf-pick-panel [data-pick=all]"); p.wait_for_timeout(1500)
p.keyboard.press("Escape"); p.mouse.click(5, 5); p.wait_for_timeout(300)
# ---- a busy application database (503) leaves the page usable and retries on its own
_busy = {"n": 0}
def _fail_once(route):
    if _busy["n"] == 0:
        _busy["n"] += 1
        route.fulfill(status=503, content_type="application/json", body=json.dumps({"error": "The application database is too busy (QA)."}))
    else:
        route.continue_()
p.route("**/api/monitor/traffic?*", _fail_once)
p.click("#trf-refresh"); p.wait_for_selector(".trf-load-error", timeout=15000)
_msg = p.inner_text(".trf-load-error")
qa.check("last load" in _msg and "20 seconds" in _msg, f"a busy database keeps the last figures and says it retries ({_msg[:80]!r})")
qa.check(p.locator("#trf-kpis .trf-kpi").count() >= 1, "the figures stay on the page")
p.click("#trf-pick-btn"); p.wait_for_timeout(300)
qa.check(p.locator("#trf-pick-panel").is_visible(), "the page stays interactive while the database is busy")
p.mouse.click(5, 5)
_t0 = time.time()
while p.locator(".trf-load-error").count() and time.time() - _t0 < 45:
    p.wait_for_timeout(1000)
qa.check(p.locator(".trf-load-error").count() == 0, f"the page recovers on its own after the retry ({time.time() - _t0:.0f} s)")
p.unroute("**/api/monitor/traffic?*")
qa.take_errors()   # the 503 above was injected on purpose
qa.check(p.locator("#trf-status tbody tr").count() >= 1, "collection status per server")
qa.check(p.locator("#trf-sankey svg, #trf-sankey .trf-empty").count() == 1, "source -> server -> database diagram (or its empty state)")
p.click("#trf-mpick-btn"); p.wait_for_timeout(200)
p.click("#trf-mpick-panel [data-mpick=all]"); p.wait_for_timeout(500)
qa.check(p.locator("#trf-mpick-list input[data-metric]:checked").count() == 7, "All measures ticks every measure")
qa.check(p.inner_text("#trf-mpick-btn").strip() == "Measures: All", f"the measure button says All ({p.inner_text('#trf-mpick-btn')!r})")
qa.check("All measures" in p.inner_text("#trf-map-sub"), "the map says it shows all measures")
_srvlbl = p.locator("#trf-map .trf-g-srv small").first.inner_text() if p.locator("#trf-map .trf-g-srv small").count() else ""
qa.check(("req" in _srvlbl and "CPU" in _srvlbl) or p.locator("#trf-map .trf-g-srv").count() == 0, f"server pins on the globe show every measure ({_srvlbl[:60]!r})")
p.click("#trf-mpick-list input[data-size=cpuMs]"); p.wait_for_timeout(300)
qa.check("sized by cpu" in p.inner_text("#trf-map-sub").lower(), "Size by changes what sizes the lines")
p.click("#trf-mpick-panel [data-mpick=req]"); p.wait_for_timeout(300)
qa.check(p.inner_text("#trf-mpick-btn").strip() == "Measure: Requests", "Requests only goes back to one measure")
p.mouse.click(5, 5)
p.click("#trf-range [data-range='6h']")
p.wait_for_timeout(1500)
qa.check(p.locator("#trf-range .active").inner_text() == "6h", "time range switches")
p.wait_for_selector("#trf-map .trf-g-srv", timeout=30000); p.wait_for_timeout(2000)
z0 = float(p.get_attribute("#trf-map", "data-zoom") or 0)
p.click("#trf-zoom-in"); p.wait_for_timeout(1200)
z1 = float(p.get_attribute("#trf-map", "data-zoom") or 0)
qa.check(z1 > z0, f"zoom changes the view ({z0:.1f} -> {z1:.1f})")
p.click("#trf-zoom-reset"); p.wait_for_timeout(1500)
p.click("#trf-help-btn")
qa.check(p.is_visible("#trf-help"), "the 'what is measured' note opens")
p.click("#trf-settings-btn")
p.wait_for_selector("#trf-settings.show", timeout=5000)
qa.check(p.locator("#trf-settings [data-site]").count() >= 2, "settings list the default and every server")
qa.check("QA web tier" in p.inner_text("#trf-settings-body"), "settings list the named network")
qa.check(p.locator("#trf-settings [data-set='geo-download'][data-kind='city']").count() == 1, "settings offer the city-level IP table")
p.keyboard.press("Escape"); p.wait_for_timeout(400)
# the flat fallback (no WebGL, or ?map=flat) still draws the whole world
p.goto(BASE + "/Monitor/Traffic?map=flat")
p.wait_for_selector("#trf-map svg .trf-country", timeout=30000)
qa.check(p.locator("#trf-map .trf-country").count() > 150, f"flat fallback map drawn ({p.locator('#trf-map .trf-country').count()} countries)")
qa.check(p.locator("#trf-map .trf-srv").count() >= 1, "the placed server is on the flat map")
qa.check(not p.locator("#trf-map-card .trf-g-only").first.is_visible(), "globe-only buttons are hidden on the flat map")
csv = p.request.get(BASE + "/api/monitor/traffic/clients.csv?range=1h")
qa.check(csv.ok and "text/csv" in csv.headers.get("content-type", "") and "Client address" in csv.text(), "clients CSV downloads")
errs = qa.take_errors()
qa.check(not errs, "no console or server errors" + ("" if not errs else ": " + "; ".join(errs[:3])))

# ---- who talks to the databases: client machine -> server -> database
qa.visit("/Monitor/Traffic?range=1h", settle=3500)
p.wait_for_selector("#trf-hosts svg, #trf-hosts .trf-empty", timeout=60000)
qa.check(p.locator("#trf-hosts .trf-h-node.server").count() >= 1 and p.locator("#trf-hosts .trf-h-node[class*='role-']").count() >= 1, "the client -> server -> database map is drawn")
qa.check(p.locator("#trf-hosts .trf-h-node.role-self").count() >= 1, "the sqlcmd client on the LocalDB machine is marked as on the database machine")
p.click("[data-hrole='app']"); p.wait_for_timeout(600)
qa.check(p.locator("#trf-hosts .trf-h-node.role-self").count() == 0, "the Applications filter leaves other clients out")
qa.check("VishAi" not in p.locator("#trf-hosts").inner_text(), "VishAi's own connections are not on the map")
p.click("[data-hrole='all']"); p.wait_for_timeout(400)
# a page that rebuilds a long table keeps one pager (they used to pile up on every refresh)
pagers = p.evaluate("""async () => {
  const host = document.createElement('div'); host.id = 'qa-pg'; document.querySelector('main').appendChild(host);
  for (let k = 0; k < 4; k++) {
    host.innerHTML = '<div class="table-responsive"><table class="table"><thead><tr><th>n</th></tr></thead><tbody>' + Array.from({length: 120}, (_, i) => '<tr><td>' + i + '</td></tr>').join('') + '</tbody></table></div>';
    await new Promise(r => setTimeout(r, 450));
  }
  const n = document.querySelectorAll('nav.va-pager').length; host.remove(); return n; }""")
qa.check(pagers == 1, f"a rebuilt table has one pager ({pagers})")

# ---- open connections now, audit report, no time-zone placement
qa.visit("/Monitor/Traffic", settle=3000)
live = api("GET", "/api/monitor/traffic/live")
qa.check(live.ok and "rows" in live.json(), "the open-connections API answers")
p.wait_for_timeout(1500)
qa.check(p.is_visible("#trf-live-card"), "the Open connections now card is shown")
lrows = p.locator("#trf-live tbody tr").count()
qa.check(lrows >= 1 or "No user connection" in p.inner_text("#trf-live-card"), f"open connections are listed ({lrows} rows)")
srcs = {s_["place"]["source"] for s_ in api("GET", "/api/monitor/traffic/config").json()["servers"] if s_.get("place")}
qa.check("auto" not in srcs, f"no server is placed by the browser time zone ({sorted(srcs)})")
with p.expect_download(timeout=15000) as dl:
    p.click("#trf-audit-btn")
path = dl.value.path(); html = open(path, encoding="utf-8").read()
qa.check("Open connections" in html and "How this was measured" in html, "the audit report downloads with connections and method")

shots = os.environ.get("QA_SHOTS")
if shots:
    os.makedirs(shots, exist_ok=True)
    p.screenshot(path=os.path.join(shots, "traffic-light.png"), full_page=True)

# ---- phone width: nothing scrolls sideways
p.set_viewport_size({"width": 390, "height": 850})
qa.visit("/Monitor/Traffic", settle=2500)
wide = p.evaluate("document.scrollingElement.scrollWidth - window.innerWidth")
qa.check(wide <= 1, f"no sideways scroll at 390 px ({wide} px)")
p.set_viewport_size({"width": 1500, "height": 950})

# ---- clean up what this script added
if net_id:
    qa.check(api("POST", "/api/monitor/traffic/networks/delete", {"id": net_id}).ok, "the QA network is removed")
api("POST", "/api/monitor/traffic/sites/clear", {"id": cfg["servers"][0]["id"]})
qa.finish()
