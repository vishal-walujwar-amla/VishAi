"""Claude Desktop connector end to end: the page creates a personal token, the downloaded bridge is started with Node exactly as Claude Desktop
starts it (stdin/stdout, --use-system-ca), and MCP messages go through it to /mcp. Run the app on a SCRATCH application database
(QA_SQL_SERVER / QA_SQL_DB) with the QA administrator. No Claude, no network beyond this PC."""
import json, os, subprocess, sys, tempfile, threading, queue, time, urllib.request, ssl
from qa_common import Qa, BASE, sql, wait_local

qa = Qa("claude-desktop")
p = qa.page
qa.check(qa.login(), "signed in")
local = wait_local(p)
TID = local["id"]

# ---------------------------------------------------------------- the page
qa.visit("/Monitor/ClaudeDesktop")
qa.check(p.is_visible("text=Create a personal token"), "page opens")
p.fill("#cd-name", "QA Claude Desktop")
p.select_option("#cd-days", "30")
p.click("#cd-new button[type=submit]")
p.locator("#cd-once").wait_for(state="visible", timeout=10000)
token = p.input_value("#cd-token")
qa.check(token.startswith("vsh_") and len(token) == 47, "token shown once on creation")
cfg = json.loads(p.inner_text("#cd-config"))
srv = cfg["mcpServers"]["vishai"]
qa.check(srv["command"] == "node" and srv["args"][0] == "--use-system-ca" and srv["env"]["VISHAI_TOKEN"] == token and srv["env"]["VISHAI_URL"] == BASE,
         "Claude Desktop settings block carries the token and this address")
p.locator("#cd-list tr", has_text="QA Claude Desktop").wait_for(timeout=10000)
row = p.inner_text("#cd-list")
qa.check("QA Claude Desktop" in row and "active" in row and token[4:-4] not in row, "token listed by name and last characters only")
rows = sql("SELECT TokenHash, Hint FROM rpt.McpTokens WHERE Name = 'QA Claude Desktop'")
qa.check(token not in rows and token[-4:] in rows, "the database holds a hash, not the token")

# the bridge file, downloaded like the page link does
r = p.request.get(BASE + "/api/mcp/bridge.cjs")
bridge = os.path.join(tempfile.mkdtemp(prefix="vishai-bridge-"), "vishai-claude-bridge.cjs")
open(bridge, "wb").write(r.body())
qa.check(r.ok and b"VISHAI_TOKEN" in r.body() and token.encode() not in r.body(), "bridge downloads and holds no secret")


# ---------------------------------------------------------------- Claude Desktop's side: start the bridge with Node over stdio
class Bridge:
    def __init__(self, tok):
        env = dict(os.environ, VISHAI_URL=BASE, VISHAI_TOKEN=tok)
        self.p = subprocess.Popen(["node", "--use-system-ca", bridge], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env, text=True, encoding="utf-8")
        self.q = queue.Queue(); self.err = []
        threading.Thread(target=lambda: [self.q.put(l) for l in self.p.stdout], daemon=True).start()
        threading.Thread(target=lambda: [self.err.append(l) for l in self.p.stderr], daemon=True).start()
        self.n = 0

    def ask(self, method, params=None, timeout=90):
        self.n += 1
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": self.n, "method": method, "params": params or {}}) + "\n"); self.p.stdin.flush()
        end = time.time() + timeout
        while time.time() < end:
            try: m = json.loads(self.q.get(timeout=1))
            except queue.Empty: continue
            if m.get("id") == self.n: return m
        raise RuntimeError("no answer to " + method + "; bridge said: " + "".join(self.err)[-400:])

    def note(self, method):
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "method": method}) + "\n"); self.p.stdin.flush()

    def call(self, tool, args=None):
        r = self.ask("tools/call", {"name": tool, "arguments": args or {}})
        res = r.get("result") or {}
        return res.get("isError"), (res.get("content") or [{}])[0].get("text", ""), r

    def close(self):
        self.p.stdin.close(); self.p.wait(timeout=10)


b = Bridge(token)
init = b.ask("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "qa-claude-desktop", "version": "1"}})
res = init.get("result", {})
qa.check(res.get("serverInfo", {}).get("name") == "vishai" and res.get("protocolVersion") == "2025-06-18" and "tools" in res.get("capabilities", {}),
         f"initialize through the bridge (TLS trusted with --use-system-ca): {json.dumps(res)[:160]}")
b.note("notifications/initialized")
tools = b.ask("tools/list")["result"]["tools"]
names = [t["name"] for t in tools]
qa.check(len(tools) == 13 and all(t["annotations"]["readOnlyHint"] for t in tools), f"13 read-only tools listed: {names}")

err, text, _ = b.call("list_servers")
qa.check(not err and str(TID) in text and '"items"' in text, f"list_servers answers with live servers ({len(text)} chars)")
err, text, _ = b.call("vishai_overview")
qa.check(not err and len(text) > 20, "vishai_overview answers")
err, text, _ = b.call("server_databases", {"server_id": TID})
qa.check(not err and "master" in text, "server_databases lists the server's databases")
err, text, _ = b.call("run_read_only_query", {"server_id": TID, "database": "master", "sql": "SELECT TOP (3) name FROM sys.databases ORDER BY database_id"})
qa.check(not err and "master" in text, f"run_read_only_query returns rows: {text[:160]}")
err, text, _ = b.call("run_read_only_query", {"server_id": TID, "database": "master", "sql": "CREATE TABLE dbo.QaMcpShouldNotExist (id int)"})
exists = sql("SELECT COUNT(*) FROM master.sys.tables WHERE name = 'QaMcpShouldNotExist'") if os.environ.get("QA_SQL_SERVER") else "0"
qa.check("QaMcpShouldNotExist" not in exists.split("------")[-1] and (err or "read-only" in text.lower() or "refus" in text.lower() or "not allowed" in text.lower()),
         f"a write is refused or rolled back: {text[:160]}")
err, text, _ = b.call("database_cpu", {"server_id": "3; DROP TABLE x", "database": "master"})
qa.check(err and "whole number" in text, "bad arguments are refused before VishAi runs anything")
err, text, _ = b.call("alert_fix", {"alert_id": 999999999})
qa.check(isinstance(text, str), f"alert_fix for an unknown alert answers without failing: {text[:120]}")
err, text, _ = b.call("server_panels", {"server_id": TID})
qa.check(not err and '"panels"' in text, "server_panels lists diagnostic panels")
try: first = json.loads(text)["panels"][0]
except Exception: first = None
if first:
    err, text, _ = b.call("server_panel", {"server_id": TID, "panel": first["key"], "database": "master"})
    qa.check(not err, f"server_panel reads '{first['key']}': {text[:100]}")
for tool, args in (("list_alerts", {"state": "open", "take": 5}), ("database_cpu", {"server_id": TID, "database": "master"}), ("maintenance_findings", {}),
                   ("traffic_pain_points", {}), ("traffic_pain_points", {"scope": "webstores"}), ("traffic_security_findings", {}), ("webstore_health", {})):
    err, text, _ = b.call(tool, args)
    qa.check(not err and len(text) > 2, f"{tool} {args or ''} answers: {text[:90]}")
r = b.ask("tools/call", {"name": "drop_everything", "arguments": {}})
qa.check("error" in r and r["error"]["code"] == -32602, "an unknown tool is refused")
r = b.ask("resources/list")
qa.check("error" in r and r["error"]["code"] == -32601, "unsupported methods are refused")

aud = sql("SELECT COUNT(*) FROM rpt.MonitorAudit WHERE Action = 'ClaudeDesktopTool' AND Detail LIKE '%QA Claude Desktop%'")
n = int([x for x in aud.split() if x.isdigit()][-1])
qa.check(n >= 14, f"every tool call that reached VishAi is audited ({n} rows)")
used = sql("SELECT Calls FROM rpt.McpTokens WHERE Name = 'QA Claude Desktop'")
qa.check(int([x for x in used.split() if x.isdigit()][-1]) >= 14, "token use is counted")

# ---------------------------------------------------------------- the endpoint itself
ctx = ssl.create_default_context(); ctx.check_hostname = False; ctx.verify_mode = ssl.CERT_NONE


def post(headers, body=b'{"jsonrpc":"2.0","id":1,"method":"ping"}', method="POST"):
    req = urllib.request.Request(BASE + "/mcp", data=body if method == "POST" else None, method=method, headers=dict({"Content-Type": "application/json"}, **headers))
    try:
        with urllib.request.urlopen(req, context=ctx, timeout=20) as r: return r.status
    except urllib.error.HTTPError as e: return e.code


qa.check(post({}) == 401, "no token: 401")
qa.check(post({"Authorization": "Bearer vsh_" + "A" * 43}) == 401, "wrong token: 401")
qa.check(post({"Authorization": "Bearer " + token, "Origin": "https://evil.example.com"}) == 403, "another site's Origin: 403")
qa.check(post({"Authorization": "Bearer " + token}) == 200, "right token: 200")
qa.check(post({}, method="GET") == 405, "GET /mcp: 405")

# ---------------------------------------------------------------- revoke
qa.visit("/Monitor/ClaudeDesktop")
p.on("dialog", lambda d: d.accept())
p.locator("#cd-list tr", has_text="QA Claude Desktop").locator("[data-revoke]").click()
p.locator("#cd-list tr", has_text="QA Claude Desktop").locator("text=revoked").wait_for(timeout=10000)
r = b.ask("tools/call", {"name": "list_servers", "arguments": {}})
qa.check("error" in r and "401" in r["error"]["message"], f"after revoking, Claude Desktop is refused at once: {r.get('error', {}).get('message', '')[:120]}")
b.close()

bad = subprocess.run(["node", "--use-system-ca", bridge], input="", capture_output=True, text=True, env=dict(os.environ, VISHAI_URL=BASE, VISHAI_TOKEN="nope"), timeout=20)
qa.check(bad.returncode != 0 and "VISHAI_TOKEN" in bad.stderr, "the bridge refuses to start without a valid token")
bad = subprocess.run(["node", "--use-system-ca", bridge], input="", capture_output=True, text=True, env=dict(os.environ, VISHAI_URL="http://evil.example.com", VISHAI_TOKEN=token), timeout=20)
qa.check(bad.returncode != 0 and "https" in bad.stderr, "the bridge refuses plain http to another machine")

for t in ("Claude Desktop connector",):
    pass
qa.visit("/Monitor/Settings")
qa.check(p.locator("a[href='/Monitor/ClaudeDesktop']").count() >= 1, "Monitor & AI settings links to the connector")

sql("DELETE FROM rpt.McpTokens WHERE Name = 'QA Claude Desktop'")
qa.finish()
