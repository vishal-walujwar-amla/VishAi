"""A stand-in for Zoho accounts + the Site24x7 API (one server, port 5198), so QA never touches real credentials.
The app runs with Site24x7__AccountsRoot / Site24x7__ApiRoot pointing here (restart.ps1 sets both)."""
import json, re, threading
from urllib.parse import parse_qs
from http.server import BaseHTTPRequestHandler, HTTPServer

PORT = 5198
CLIENT_ID = "1000.QAFAKECLIENTID1234567890"
CLIENT_SECRET = "abcdef0123456789abcdef0123456789abcdef01"
GOOD_CODE = "1000.goodcode00000000.goodcode00000000"
GOOD_REFRESH = "1000.goodrefresh000.goodrefresh000"
NO_SCOPE_CODE = "1000.noscopecode000.noscopecode000"


class _H(BaseHTTPRequestHandler):
    calls = []

    def log_message(self, *a): pass

    def _send(self, code, obj):
        self.send_response(code); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(json.dumps(obj).encode())

    def do_POST(self):
        form = {k: v[0] for k, v in parse_qs(self.rfile.read(int(self.headers.get("Content-Length", 0))).decode()).items()}
        _H.calls.append(("POST", self.path, form))
        if form.get("client_id") != CLIENT_ID or form.get("client_secret") != CLIENT_SECRET:
            return self._send(200, {"error": "invalid_client"})
        if form.get("grant_type") == "refresh_token":
            return self._send(200, {"access_token": "AT-REFRESH", "expires_in": 3600}) if form.get("refresh_token") == GOOD_REFRESH else self._send(200, {"error": "invalid_code"})
        if form.get("grant_type") == "authorization_code":
            if form.get("code") == GOOD_CODE: return self._send(200, {"access_token": "AT-GOOD", "refresh_token": GOOD_REFRESH, "expires_in": 3600})
            if form.get("code") == NO_SCOPE_CODE: return self._send(200, {"access_token": "AT-NOSCOPE", "refresh_token": "1000.noscoperefresh", "expires_in": 3600})
        return self._send(200, {"error": "invalid_code"})

    def do_GET(self):
        _H.calls.append(("GET", self.path, {}))
        auth = self.headers.get("Authorization", "")
        if "AT-NOSCOPE" in auth: return self._send(403, {"code": 1100, "message": "You are not authorized to perform this operation"})
        if not auth.startswith("Zoho-oauthtoken AT-"): return self._send(401, {"message": "bad token"})
        # live detail reports (one monitor and the whole account)
        if re.match(r"/api/monitors/\d+", self.path):
            return self._send(200, {"data": {"monitor_id": "101", "display_name": "Shop home page", "type": "URL", "website": "https://shop.example.test", "check_frequency": "5", "timeout": 30}})
        if re.match(r"/api/current_status/\d+", self.path):
            return self._send(200, {"data": {"monitor_id": "101", "status": 1, "locations": [{"location_name": "London - UK", "status": 1, "attribute_value": 310, "last_polled_time": "2026-10-30T09:58:00+0000"}, {"location_name": "Mumbai - IN", "status": 2, "attribute_value": 1920, "last_polled_time": "2026-10-30T09:57:00+0000"}]}})
        if re.match(r"/api/reports/performance/\d+", self.path):
            return self._send(200, {"data": {"chart_data": [["2026-10-30T08:00:00+0000", 300], ["2026-10-30T08:30:00+0000", 420], ["2026-10-30T09:00:00+0000", 380], ["2026-10-30T09:30:00+0000", 1900]]}})
        if re.match(r"/api/reports/outage/\d+", self.path):
            return self._send(200, {"data": {"outage_details": [{"start_time": "2026-10-29T10:00:00+0000", "end_time": "2026-10-29T10:12:00+0000", "duration": "12 mins", "reason": "Connection timed out"}]}})
        if re.match(r"/api/reports/log_reports/\d+", self.path):
            return self._send(403, {"code": 1100, "message": "Log reports are not in this plan"})
        if self.path.startswith("/api/monitor_groups"):
            return self._send(200, {"data": [{"group_id": "7", "display_name": "Production", "monitors": ["102"]}]})
        if self.path.startswith("/api/reports/outage"):
            return self._send(200, {"data": {"outage_details": [{"monitor_id": "102", "display_name": "Checkout flow", "duration": "40 mins", "reason": "HTTP 500"}]}})
        if self.path.startswith(("/api/maintenance", "/api/alert_logs", "/api/threshold_profiles", "/api/location_profiles", "/api/notification_profiles", "/api/reports/availability_summary")):
            return self._send(200, {"data": []})
        if self.path.startswith("/api/monitors"):
            return self._send(200, {"message": "success", "data": [{"monitor_id": "101", "display_name": "Shop home page", "type": "URL"}, {"monitor_id": "102", "display_name": "Checkout flow", "type": "REALBROWSER"}]})
        if self.path.startswith("/api/current_status"):
            return self._send(200, {"data": {"monitors": [{"monitor_id": "101", "status": 1}], "monitor_groups": [{"group_name": "Production", "monitors": [{"monitor_id": "102", "status": 0}]}]}})
        m = re.match(r"/api/reports/summary/(\d+)", self.path)
        if m: return self._send(200, {"data": {"availability_percentage": 99.9 if m.group(1) == "101" else 97.2, "outage_count": 0 if m.group(1) == "101" else 3, "response_time": {"average": 380}}})
        return self._send(404, {"message": "nope"})


class FakeZoho:
    def start(self):
        self.srv = HTTPServer(("127.0.0.1", PORT), _H); threading.Thread(target=self.srv.serve_forever, daemon=True).start(); return self
    def stop(self): self.srv.shutdown()
