"""A tiny stand-in for the Anthropic Messages API, so QA never calls the real service. The reply echoes what the model was given, which lets the tests
prove that VishAI sent the knowledge, memory, persona and page context. Start it with FakeAnthropic().start(); the app must run with
Ai__BaseUrl=http://127.0.0.1:5199 and Ai__ApiKey=<anything> (restart.ps1 sets both)."""
import json, re, threading
from http.server import BaseHTTPRequestHandler, HTTPServer

PORT = 5199


class _H(BaseHTTPRequestHandler):
    calls = []

    def log_message(self, *a):
        pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        _H.calls.append(body)
        system = body.get("system", "")
        last = body["messages"][-1]["content"] if body.get("messages") else ""
        k = len(re.findall(r"^\[K\d+\]", system, re.M))
        name = re.search(r"You are (.+?), the private AI assistant", system)
        page = re.search(r"Page: ([^\n(]+)", system)
        text = f"FAKE-CLAUDE name={name.group(1) if name else '?'} knowledge={k} memory={'YES' if 'QA-MARKER-4242' in system else 'no'} page={page.group(1).strip() if page else 'none'} web={'tools' in body}"
        if k: text += " see [K1]"
        if "FORCE-ERROR" in last:
            self.send_response(401); self.send_header("Content-Type", "application/json"); self.end_headers()
            self.wfile.write(json.dumps({"error": {"message": "invalid x-api-key"}}).encode()); return
        out = {"content": [{"type": "text", "text": text}], "stop_reason": "end_turn"}
        self.send_response(200); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(json.dumps(out).encode())


class FakeAnthropic:
    calls = _H.calls

    def start(self):
        self.srv = HTTPServer(("127.0.0.1", PORT), _H)
        threading.Thread(target=self.srv.serve_forever, daemon=True).start()
        return self

    def stop(self):
        self.srv.shutdown()
