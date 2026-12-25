"""Browser QA for Monitoring > Website traffic (/Monitor/WebTraffic).

Adds a webstore by hand, uploads an IIS (W3C) log with ordinary shoppers plus planted attacks from documentation addresses, switches the
tracking script on and sends page views like a store page would (and one from a copied site), then checks the API, the page, the globe,
the findings, the visitor window and a dark theme.
Run the app on a SCRATCH application database and set QA_SQL_SERVER / QA_SQL_DB to it (the script refuses to run without them):
    QA_SQL_SERVER="(localdb)\\MSSQLLocalDB" QA_SQL_DB=VishAiTrafficQa py tests/qa/qa_web_traffic.py
"""
import os, sys, json, time
from datetime import datetime, timedelta, timezone
from qa_common import Qa, BASE, sql

if not os.environ.get("QA_SQL_SERVER") or not os.environ.get("QA_SQL_DB"):
    sys.exit("Set QA_SQL_SERVER and QA_SQL_DB to the scratch application database the app runs on (this script writes website traffic rows).")

DOMAIN = "www.qa-webstore.example"
H = {"X-VishAi-Request": "1"}
qa = Qa("Website traffic")
p = qa.page
qa.check(qa.login(), "sign in")

# ---- clean slate for the QA webstore
sql("DELETE FROM rpt.WebHits WHERE SiteId IN (SELECT Id FROM rpt.WebSites WHERE Domain = N'" + DOMAIN + "');"
    "DELETE FROM rpt.WebVisits WHERE SiteId IN (SELECT Id FROM rpt.WebSites WHERE Domain = N'" + DOMAIN + "');"
    "DELETE FROM rpt.WebEvents WHERE Host LIKE N'%qa-webstore%' OR SiteId IN (SELECT Id FROM rpt.WebSites WHERE Domain = N'" + DOMAIN + "');"
    "DELETE FROM rpt.WebSites WHERE Domain = N'" + DOMAIN + "';"
    "DELETE FROM rpt.WebSources WHERE Name LIKE N'QA %';")

# ---- refused without the request header, then add the webstore
r = p.request.post(BASE + "/api/monitor/web/sites", data=json.dumps({"domain": DOMAIN, "client": "qa"}), headers={"Content-Type": "application/json"})
qa.check(r.status in (400, 403), f"a write without the request header is refused ({r.status})")
r = p.request.post(BASE + "/api/monitor/web/sites", data=json.dumps({"domain": "https://" + DOMAIN.upper() + "/x", "client": "qa"}), headers={**H, "Content-Type": "application/json"})
qa.check(r.ok, f"a webstore can be added by hand ({r.status})")
bad = p.request.post(BASE + "/api/monitor/web/sites", data=json.dumps({"domain": "localhost", "client": "qa"}), headers={**H, "Content-Type": "application/json"})
qa.check(bad.status == 400, "localhost is refused as a webstore")
cfg = p.request.get(BASE + "/api/monitor/web/config").json()
site = [s for s in cfg["sites"] if s["domain"] == DOMAIN]
qa.check(len(site) == 1, "the address is stored normalised")
site = site[0]

# ---- a W3C log of the last 40 minutes
now = datetime.now(timezone.utc).replace(microsecond=0)
lines = ["#Software: Microsoft Internet Information Services 10.0",
         "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) cs-host sc-status sc-substatus sc-win32-status sc-bytes time-taken"]
def line(t, method, path, query, ip, ua, status, size, ref="-"):
    return f"{t:%Y-%m-%d %H:%M:%S} 10.0.0.5 {method} {path} {query or '-'} 443 - {ip} {ua.replace(' ', '+')} {ref} {DOMAIN} {status} 0 0 {size} 20"
chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36"
for i in range(40):
    lines.append(line(now - timedelta(minutes=40 - i), "GET", f"/product/{i % 7}", "color=red", "203.0.113.10", chrome, 200, 15000))
for i in range(15):
    lines.append(line(now - timedelta(minutes=20 - i), "GET", "/category/shoes", "", "198.51.100.20", chrome, 200, 9000))
for i in range(12):   # SQL injection with an attack tool
    lines.append(line(now - timedelta(minutes=12 - i), "GET", "/product/details", f"id={i}'+OR+'1'='1", "198.51.100.66", "sqlmap/1.7.2#stable", 500, 300))
for f in ["/.env", "/.git/config", "/wp-login.php", "/backup.zip", "/web.config"]:
    lines.append(line(now - timedelta(minutes=5), "GET", f, "", "198.51.100.77", "Mozilla/5.0", 404, 100))
for i in range(60):   # password guessing
    lines.append(line(now - timedelta(minutes=9, seconds=-i * 5), "POST", "/user/login", "", "198.51.100.88", chrome, 401, 200))
log = ("\n".join(lines) + "\n").encode()
r = p.request.post(BASE + f"/api/monitor/web/logs/upload?name=qa.log&siteId={site['id']}", data=log, headers={**H, "Content-Type": "application/octet-stream"}, timeout=120000)
qa.check(r.ok, f"the log uploads ({r.status})")
up = r.json() if r.ok else {}
qa.check(up.get("stored", 0) == len(lines) - 2, f"every request line is stored ({up.get('stored')} of {len(lines) - 2})")

# ---- the tracking script: switched on, a page view from the store, one from a copied site, junk refused quietly
r = p.request.post(BASE + "/api/monitor/web/sources", data=json.dumps({"kind": "beacon", "name": "QA tracking", "enabled": True, "config": {}}), headers={**H, "Content-Type": "application/json"})
qa.check(r.ok, f"the tracking script can be switched on ({r.status})")
js = p.request.get(BASE + "/collect/vishai.js")
qa.check(js.ok and "sendBeacon" in js.text(), "the tracking script is served")
cfg = p.request.get(BASE + "/api/monitor/web/config").json()
snippet = [s for s in cfg["sites"] if s["domain"] == DOMAIN][0].get("snippet") or ""
import re
m = re.search(r'data-site="([0-9a-f]+)"', snippet)
key = m.group(1) if m else ""
qa.check(len(key) == 16 and "/collect/vishai.js" in snippet, "the webstore has a tracking snippet with its key")
qa.check(all("beaconKey" not in json.dumps(s) for s in cfg["sites"]), "the bare key is not part of the settings answer")
anon = qa.browser.new_context(ignore_https_errors=True)
def beacon(origin, body):
    return anon.request.post(BASE + "/collect/hit", data=body, headers={"Origin": origin, "Content-Type": "text/plain"})
ok = beacon("https://" + DOMAIN, json.dumps({"k": key, "p": "/cart", "r": ""}))
qa.check(ok.status == 204, f"a page view is accepted without signing in ({ok.status})")
beacon("https://qa-webstore-sale.example", json.dumps({"k": key, "p": "/checkout", "r": ""}))
junk = beacon("https://" + DOMAIN, "x" * 9000)
qa.check(junk.status in (204, 413), f"an oversized message is refused ({junk.status})")
qa.check(beacon("https://" + DOMAIN, "{not json").status == 204, "junk gets the same empty answer (nothing to learn)")
anon.close()
time.sleep(35)   # beacons are written every 30 s

# ---- the report
rep = p.request.get(BASE + f"/api/monitor/web?range=1h&fresh=true", timeout=120000).json()["report"]
qa.check(rep["hasData"] and rep["totals"]["req"] >= len(lines) - 2, f"the report adds the requests up ({rep['totals']['req']})")
kinds = {f["kind"] for f in rep["findings"]}
ips = {f["ip"] for f in rep["findings"]}
qa.check("sqli" in kinds and "198.51.100.66" in ips, f"SQL injection is a finding ({sorted(kinds)})")
qa.check("probe" in kinds and "198.51.100.77" in ips, "probing for files is a finding")
qa.check("bruteforce" in kinds and "198.51.100.88" in ips, "password guessing is a finding")
qa.check("clone" in kinds, "the tracking script on a copied site is a phishing finding")
qa.check("203.0.113.10" not in ips and "198.51.100.20" not in ips, "ordinary shoppers are not findings")
qa.check(any(v["ip"] == "203.0.113.10" for v in rep["visitors"]), "visitors are listed")
qa.check(any(pg["path"].startswith("/product/") for pg in rep["pages"]), "pages are listed")
qa.check(any(s["name"] == "beacon" for s in rep["sources"]) and any(s["name"] == "logs" for s in rep["sources"]), "both sources counted")
for c in ("findings", "visitors", "pages"):
    r = p.request.get(BASE + f"/api/monitor/web/{c}.csv?range=1h")
    qa.check(r.ok and "text/csv" in r.headers.get("content-type", ""), f"{c}.csv downloads")

# ---- the page
qa.visit("/Monitor/WebTraffic", settle=2000)
p.evaluate("localStorage.removeItem('vishai-web-traffic')")
qa.visit("/Monitor/WebTraffic", settle=2500)
p.click("#wt-range [data-range='1h']")
p.wait_for_function("document.querySelectorAll('#wt-kpis .trf-kpi').length >= 6", timeout=60000)
qa.check(DOMAIN in p.locator("#wt-side").inner_text(), "the webstore is in the side list")
qa.check(len(p.locator("#wt-story").inner_text()) > 20, "the one-line summary is written")
p.wait_for_selector("#wt-map .trf-globe, #wt-map .trf-g-wait", timeout=30000)
qa.check(p.locator("#wt-map .trf-globe canvas").count() >= 1 or p.locator("#wt-map .trf-g-wait").count() == 1, "the globe (or its fallback note) is drawn")
qa.check(p.locator("#wt-findings .wt-finding").count() >= 4, "findings are shown on the page")
p.click("#wt-tabs [data-tab='visitors']")
p.wait_for_selector("#wt-visitors .wt-ip", timeout=10000)
p.locator("#wt-visitors .wt-ip[data-ip='198.51.100.66']").first.click()
p.wait_for_selector("#wt-visitor.show", timeout=10000)
p.wait_for_function("document.querySelector('#wt-visitor-body') && document.querySelector('#wt-visitor-body').innerText.includes('Pages opened')", timeout=30000)
qa.check("/product/details" in p.locator("#wt-visitor-body").inner_text(), "the visitor window lists the pages the address opened")
p.click("#wt-visitor .btn-close"); p.wait_for_selector(".modal-backdrop", state="detached", timeout=10000)

# filter: untick the webstore, the page says so; tick it again
p.click("#wt-pick-btn")
p.locator(f"#wt-pick-list input[data-wsite='{site['id']}']").uncheck()
p.wait_for_timeout(1500)
qa.check("No webstore is ticked" in p.locator("#wt-story").inner_text() or DOMAIN not in p.locator("#wt-side").inner_text(), "unticking a webstore takes it out")
p.click("[data-wpick='all']"); p.wait_for_timeout(2000)
p.click("#wt-pick-btn")

# management dialog
p.click("#wt-manage-btn")
p.wait_for_selector("#wt-manage.show", timeout=10000)
body = p.locator("#wt-manage-body").inner_text()
qa.check("QA tracking" in body and "Upload a log file" in body and DOMAIN in body, "the management window lists sources, upload and webstores")
p.click("#wt-manage .btn-close"); p.wait_for_selector(".modal-backdrop", state="detached", timeout=10000)

# webstore x country, hosting place, audit report
p.click("#wt-tabs [data-tab='mix']"); p.wait_for_timeout(500)
mix = p.inner_text("#wt-mix")
qa.check("Webstore × country" in mix and DOMAIN in mix, "the webstore × country table lists the QA webstore")
p.click("#wt-tabs [data-tab='sites']"); p.wait_for_timeout(500)
qa.check("hosted at" in p.inner_text("#wt-sites").lower() and "top countries" in p.inner_text("#wt-sites").lower(), "the webstores table shows hosting place and top countries")
with p.expect_download(timeout=15000) as dl:
    p.click("#wt-audit-btn")
html = open(dl.value.path(), encoding="utf-8").read()
qa.check("Countries per webstore" in html and DOMAIN in html and "Security findings" in html, "the website audit report downloads")
qa.check("India" not in p.inner_text("#wt-map-sub"), "webstores are not placed at the viewer's location")

# dark theme: findings readable
p.evaluate("window.VATheme && VATheme.apply('dark')"); p.wait_for_timeout(800)
p.click("#wt-tabs [data-tab='findings']")
contrast = p.evaluate("""() => {
  function rgb(s){const m=s.match(/[\\d.]+/g);return m?m.slice(0,3).map(Number):[0,0,0];}
  function lum(c){return c.map(v=>{v/=255;return v<=0.03928?v/12.92:Math.pow((v+0.055)/1.055,2.4)}).reduce((a,v,i)=>a+v*[0.2126,0.7152,0.0722][i],0);}
  function bg(el){while(el){const b=getComputedStyle(el).backgroundColor;const m=b.match(/[\\d.]+/g);if(m&&(m.length<4||+m[3]>0.5))return rgb(b);el=el.parentElement;}return [255,255,255];}
  let worst=99;document.querySelectorAll('#wt-findings .wt-finding, #wt-kpis .trf-kpi, #wt-side .wt-site').forEach(el=>{const a=lum(rgb(getComputedStyle(el).color)),b=lum(bg(el));const r=(Math.max(a,b)+0.05)/(Math.min(a,b)+0.05);worst=Math.min(worst,r);});return worst;}""")
qa.check(contrast >= 4.5, f"text is readable in the dark theme (worst contrast {contrast:.1f})")
p.evaluate("window.VATheme && VATheme.apply('light')")
errs = [e for e in qa.take_errors() if "tile" not in e and "nasa" not in e.lower() and "openstreetmap" not in e.lower()]
qa.check(not errs, "no script or server errors: " + "; ".join(errs[:3]))

# audit
audit = sql("SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action IN (N'WebSiteSaved', N'WebSourceSaved', N'WebLogsUploaded')")
qa.check(int([x for x in audit.split() if x.isdigit()][0]) >= 3, "every change is audited")
qa.finish()
