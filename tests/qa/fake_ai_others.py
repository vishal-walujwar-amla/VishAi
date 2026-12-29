"""Stand-ins for the Gemini and OpenAI APIs, so QA never calls Google or OpenAI. One port serves both:
  POST /v1beta/models/<model>:generateContent  (Gemini, key in x-goog-api-key)
  GET  /v1beta/models                           (Gemini model list)
  POST /v1/chat/completions                     (OpenAI, Authorization: Bearer)
  GET  /v1/models                               (OpenAI model list)
Start with FakeOthers().start(); run the app with Ai__GeminiBaseUrl=http://127.0.0.1:5198 and Ai__OpenAiBaseUrl=http://127.0.0.1:5198."""
import json, threading
from http.server import BaseHTTPRequestHandler, HTTPServer

PORT = 5198


class _H(BaseHTTPRequestHandler):
    calls = []   # (method, path, headers dict, body)

    def log_message(self, *a):
        pass

    def _send(self, code, obj):
        self.send_response(code); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(json.dumps(obj).encode())

    def do_GET(self):
        _H.calls.append(("GET", self.path, dict(self.headers), None))
        if self.path.startswith("/v1beta/models"):
            if not self.headers.get("x-goog-api-key"): return self._send(400, {"error": {"code": 400, "message": "API key not valid. Please pass a valid API key.", "status": "INVALID_ARGUMENT"}})
            return self._send(200, {"models": [
                {"name": "models/gemini-3.8-flash", "baseModelId": "gemini-3.8-flash", "supportedGenerationMethods": ["generateContent"]},
                {"name": "models/gemini-qa-pro", "baseModelId": "gemini-qa-pro", "supportedGenerationMethods": ["generateContent", "countTokens"]},
                {"name": "models/qa-embedding", "supportedGenerationMethods": ["embedContent"]}]})
        if self.path.startswith("/v1/models"):
            return self._send(200, {"data": [{"id": "gpt-6.2-sol"}, {"id": "gpt-qa-mini"}, {"id": "gpt-6-realtime"}, {"id": "text-embedding-4"}]})
        self._send(404, {"error": {"message": "not found"}})

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        _H.calls.append(("POST", self.path, dict(self.headers), body))
        if ":generateContent" in self.path:
            key = self.headers.get("x-goog-api-key", "")
            if "BAD" in key: return self._send(400, {"error": {"code": 400, "message": "API key not valid. Please pass a valid API key.", "status": "INVALID_ARGUMENT"}})
            last = body["contents"][-1]["parts"][0]["text"] if body.get("contents") else ""
            sys_text = body.get("systemInstruction", {}).get("parts", [{}])[0].get("text", "")
            text = "OK" if last == "ping" else f"FAKE-GEMINI turns={len(body.get('contents', []))} system={'yes' if sys_text else 'no'}"
            return self._send(200, {"candidates": [{"content": {"role": "model", "parts": [{"text": text}]}, "finishReason": "STOP"}]})
        if self.path == "/v1/chat/completions":
            auth = self.headers.get("Authorization", "")
            if "BAD" in auth: return self._send(401, {"error": {"message": "Incorrect API key provided"}})
            msgs = body.get("messages", [])
            last = msgs[-1]["content"] if msgs else ""
            text = "OK" if last == "ping" else f"FAKE-CHATGPT turns={len(msgs)} first={msgs[0]['role'] if msgs else '?'} store={body.get('store')}"
            return self._send(200, {"choices": [{"message": {"role": "assistant", "content": text, "refusal": None}, "finish_reason": "stop"}]})
        self._send(404, {"error": {"message": "not found"}})


class FakeOthers:
    def __init__(self, port=PORT):
        self.server = HTTPServer(("127.0.0.1", port), _H)
        self.calls = _H.calls

    def start(self):
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        return self

    def stop(self):
        self.server.shutdown()


if __name__ == "__main__":
    FakeOthers().start()
    print(f"fake Gemini/OpenAI on http://127.0.0.1:{PORT} (Ctrl+C to stop)")
    threading.Event().wait()
