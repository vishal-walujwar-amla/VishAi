'use strict';
// VishAi connector for Claude Desktop.
// Claude Desktop starts this file and talks MCP (JSON-RPC, one message per line) on stdin/stdout; it forwards each message to
// VishAi's /mcp endpoint over HTTPS with your personal token and writes VishAi's answer back. No dependencies, nothing stored.
// Start: node --use-system-ca vishai-claude-bridge.cjs   with VISHAI_URL and VISHAI_TOKEN set (Claude Desktop's config does this).
// --use-system-ca lets Node trust the certificate this PC already trusts (VishAi's local HTTPS certificate).

const readline = require('readline');

const BASE = String(process.env.VISHAI_URL || 'https://localhost:8443').replace(/\/+$/, '');
const TOKEN = String(process.env.VISHAI_TOKEN || '').trim();

function fail(msg) { process.stderr.write('[vishai] ' + msg + '\n'); process.exit(1); }

let url;
try { url = new URL(BASE); } catch (e) { fail('VISHAI_URL is not a valid address: ' + BASE); }
const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
// The token travels in a header: never over plain http to another machine.
if (url.protocol !== 'https:' && !(url.protocol === 'http:' && loopback)) fail('VISHAI_URL must start with https:// (http only to this PC).');
if (!/^vsh_[A-Za-z0-9_-]{36,76}$/.test(TOKEN)) fail('VISHAI_TOKEN is missing or is not a VishAi token (it starts with vsh_). Create one in VishAi: Settings > Claude Desktop connector.');

const ENDPOINT = BASE + '/mcp';
let session = null;
let version = null;

function out(obj) { process.stdout.write(JSON.stringify(obj) + '\n'); }

async function forward(line) {
  let msg;
  try { msg = JSON.parse(line); } catch (e) { out({ jsonrpc: '2.0', id: null, error: { code: -32700, message: 'Parse error' } }); return; }
  const id = Array.isArray(msg) ? null : (msg && msg.id !== undefined ? msg.id : null);
  const headers = { 'Content-Type': 'application/json', 'Accept': 'application/json, text/event-stream', 'Authorization': 'Bearer ' + TOKEN };
  if (session) headers['Mcp-Session-Id'] = session;
  if (version) headers['MCP-Protocol-Version'] = version;
  try {
    const r = await fetch(ENDPOINT, { method: 'POST', headers: headers, body: line, signal: AbortSignal.timeout(180000) });
    const sid = r.headers.get('mcp-session-id');
    if (sid) session = sid;
    if (r.status === 202) return;
    const text = await r.text();
    if (r.ok && text) {
      if ((r.headers.get('content-type') || '').indexOf('text/event-stream') >= 0) {
        text.split(/\r?\n/).forEach(function (l) { if (l.indexOf('data:') === 0 && l.length > 5) out(JSON.parse(l.slice(5))); });
        return;
      }
      const body = JSON.parse(text);
      if (!Array.isArray(body) && body && body.result && body.result.protocolVersion) version = body.result.protocolVersion;
      out(body);
      return;
    }
    let why = 'HTTP ' + r.status;
    try { const j = JSON.parse(text); if (j && j.error) why += ': ' + (typeof j.error === 'string' ? j.error : j.error.message); } catch (e) { if (text) why += ': ' + text.slice(0, 200); }
    process.stderr.write('[vishai] ' + why + '\n');
    if (id !== null) out({ jsonrpc: '2.0', id: id, error: { code: -32603, message: 'VishAi answered ' + why } });
  } catch (e) {
    const code = (e && e.cause && e.cause.code) || (e && e.name) || 'error';
    const why = code === 'SELF_SIGNED_CERT_IN_CHAIN' || code === 'UNABLE_TO_VERIFY_LEAF_SIGNATURE' || code === 'DEPTH_ZERO_SELF_SIGNED_CERT'
      ? 'the VishAi certificate is not trusted (start node with --use-system-ca)'
      : (e && e.message) || String(e);
    process.stderr.write('[vishai] cannot reach ' + ENDPOINT + ': ' + code + ' ' + why + '\n');
    if (id !== null) out({ jsonrpc: '2.0', id: id, error: { code: -32603, message: 'Cannot reach VishAi at ' + BASE + ': ' + why } });
  }
}

const rl = readline.createInterface({ input: process.stdin, terminal: false });
rl.on('line', function (l) { if (l.trim()) forward(l); });
rl.on('close', function () { setTimeout(function () { process.exit(0); }, 200); });
process.stderr.write('[vishai] connector ready for ' + ENDPOINT + '\n');
