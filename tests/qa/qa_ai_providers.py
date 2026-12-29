"""Gemini and ChatGPT as AI services (Monitor & AI settings), plus the drop-down panels on the traffic pages closing on a press outside.
Run the app on a SCRATCH application database with Ai__GeminiBaseUrl=http://127.0.0.1:5198 and Ai__OpenAiBaseUrl=http://127.0.0.1:5198,
and without Ai__ApiKey / Ai__GeminiApiKey / Ai__OpenAiApiKey / Ai__Provider (those would override the page). This script starts the fake server.
Keys used here are made up; nothing reaches Google or OpenAI."""
import json, sys
from qa_common import Qa, BASE, sql
from fake_ai_others import FakeOthers

fake = FakeOthers().start()
qa = Qa("ai-providers")
p = qa.page
qa.check(qa.login(), "signed in")

GKEY = "AIzaQA-gemini-key-0000000000001"
OKEY = "sk-qa-openai-key-00000000000001"


def settings():
    p.goto(BASE + "/Monitor/Settings"); p.wait_for_load_state("networkidle")


def visible_sections():
    return p.eval_on_selector_all("#ai-card .ai-sec", "els => els.filter(e => !e.hidden).map(e => e.dataset.aiProv)")


def api(method, path, body=None):
    return p.evaluate("""async ([m, u, b]) => { const r = await fetch(u, { method: m, headers: { 'Content-Type': 'application/json', 'X-VishAi-Request': '1' }, body: b ? JSON.stringify(b) : undefined });
        return { status: r.status, body: await r.text() }; }""", [method, path, body])


# ---------------------------------------------------------------- the page offers three services
settings()
labels = p.eval_on_selector_all("#ai-card .ai-prov b", "els => els.map(e => e.textContent)")
qa.check(labels == ["Claude (Anthropic)", "Gemini (Google)", "ChatGPT (OpenAI)"], f"three services offered: {labels}")
p.check("input[name='Input.Provider'][value='gemini']")
qa.check(visible_sections() == ["gemini"], f"ticking Gemini shows only its block: {visible_sections()}")
qa.check(p.is_visible("text=Turn on billing"), "Gemini block warns about the free tier")

# a bad key is refused with the block kept open
p.fill("#Input_GeminiKey", "short")
p.click("#ai-card button[type=submit]"); p.wait_for_load_state("networkidle")
qa.check(p.is_visible("text=does not look like a Gemini API key"), "a short Gemini key is refused")
qa.check("gemini" in visible_sections(), "the block with the error is open after the refusal")

# save Gemini
settings()
p.check("input[name='Input.Provider'][value='gemini']")
p.fill("#Input_GeminiKey", GKEY)
p.fill("#Input_GeminiModel", "gemini-3.8-flash")
p.click("#ai-card button[type=submit]"); p.wait_for_load_state("networkidle")
qa.check(p.is_visible("text=VishAi uses Gemini (Google)"), "saved: VishAi uses Gemini")
qa.check(p.is_checked("input[name='Input.Provider'][value='gemini']"), "Gemini stays ticked after saving")
qa.check(p.locator("#ai-card .ai-prov", has_text="Gemini").locator("text=key set").count() == 1, "Gemini shows 'key set'")
qa.check(GKEY not in p.content(), "the saved key is never sent back to the page")

# test connection
fake.calls.clear()
p.click("#ai-test"); p.wait_for_selector("#ai-test-out .alert", timeout=15000)
out = p.inner_text("#ai-test-out")
qa.check("Connected to Gemini (Google)" in out and "replied: OK" in out, f"Test connection reaches Gemini: {out[:120]}")
post = [c for c in fake.calls if c[0] == "POST"]
qa.check(post and post[-1][1] == "/v1beta/models/gemini-3.8-flash:generateContent", "request goes to the model's generateContent")
qa.check(post and post[-1][2].get("x-goog-api-key") == GKEY and "key=" not in post[-1][1], "key travels in the x-goog-api-key header, not the address")

# model list
p.click("[data-ai-models='gemini']")
p.locator("[data-ai-models-out='gemini']", has_text="models available").wait_for(timeout=15000)
opts = p.eval_on_selector_all("#models-gemini option", "els => els.map(e => e.value)")
qa.check(opts == ["gemini-3.8-flash", "gemini-qa-pro"], f"Load models lists only chat models: {opts}")

# VishAI chat answers through Gemini
st = json.loads(api("GET", "/api/vishai/status")["body"])
qa.check(st.get("configured") and "Gemini" in (st.get("ai") or ""), f"VishAI status names the service: {st.get('ai')}")
r = api("POST", "/api/vishai/chat", {"message": "Which server is busiest?"})
qa.check(r["status"] == 200 and "FAKE-GEMINI" in r["body"] and "system=yes" in r["body"], f"VishAI chat answered by Gemini with VishAI's instructions: {r['status']} {r['body'][:160]}")

# ---------------------------------------------------------------- ChatGPT
settings()
p.check("input[name='Input.Provider'][value='openai']")
qa.check(visible_sections() == ["openai"], "ticking ChatGPT shows only its block")
p.fill("#Input_OpenAiKey", OKEY)
p.fill("#Input_OpenAiModel", "gemini-3.8-flash")   # wrong company
p.click("#ai-card button[type=submit]"); p.wait_for_load_state("networkidle")
qa.check(p.is_visible("text=is not a OpenAI model"), "a Gemini model is refused for ChatGPT")
p.fill("#Input_OpenAiKey", OKEY)
p.fill("#Input_OpenAiModel", "gpt-6.2-sol")
p.click("#ai-card button[type=submit]"); p.wait_for_load_state("networkidle")
qa.check(p.is_visible("text=VishAi uses ChatGPT (OpenAI)"), "saved: VishAi uses ChatGPT")
fake.calls.clear()
p.click("#ai-test"); p.wait_for_selector("#ai-test-out .alert", timeout=15000)
out = p.inner_text("#ai-test-out")
qa.check("Connected to ChatGPT (OpenAI)" in out, f"Test connection reaches OpenAI: {out[:120]}")
post = [c for c in fake.calls if c[0] == "POST"]
qa.check(post and post[-1][2].get("Authorization") == "Bearer " + OKEY, "OpenAI key sent as a Bearer token")
qa.check(post and post[-1][3].get("store") is False and post[-1][3]["messages"][0]["role"] == "developer" and "max_completion_tokens" in post[-1][3],
         "OpenAI request: developer role, max_completion_tokens, store=false")
r = api("POST", "/api/vishai/chat", {"message": "Summarise the alerts"})
qa.check(r["status"] == 200 and "FAKE-CHATGPT" in r["body"], f"VishAI chat answered by ChatGPT: {r['body'][:140]}")

# testing the other (still saved) service without switching
r = json.loads(api("POST", "/api/monitor/ai/test", {"provider": "gemini"})["body"])
qa.check(r.get("ok") and "Gemini" in r.get("message", ""), "Gemini can be tested while ChatGPT is chosen")
r = json.loads(api("POST", "/api/monitor/ai/test", {"provider": "anthropic"})["body"])
qa.check(not r.get("ok") and "No Anthropic API key" in r.get("message", ""), f"Claude without a key says so: {r.get('message')}")

# audit trail
rows = sql("SELECT TOP 5 Detail FROM rpt.MonitorAudit WHERE Action = 'AiSettingsChanged' ORDER BY Id DESC")
txt = json.dumps(rows)
qa.check("service gemini -> openai" in txt and "OpenAI key replaced" in txt, f"changes are audited: {txt[:200]}")
qa.check(GKEY not in txt and OKEY not in txt, "the audit never holds a key")

# ---------------------------------------------------------------- drop-down panels close on a press outside
p.goto(BASE + "/Monitor/WebTraffic"); p.wait_for_load_state("networkidle")
if p.locator("#wt-pick summary").count():
    p.click("#wt-pick summary")
    qa.check(p.evaluate("document.getElementById('wt-pick').open"), "webstore list opens")
    p.mouse.click(700, 800)   # over the globe / page body
    qa.check(not p.evaluate("document.getElementById('wt-pick').open"), "a press outside closes the webstore list")
    p.click("#wt-pick summary")
    p.keyboard.press("Escape")
    qa.check(not p.evaluate("document.getElementById('wt-pick').open"), "Escape closes the webstore list")
p.goto(BASE + "/Monitor/Traffic"); p.wait_for_load_state("networkidle")
p.click("#trf-pick summary")
qa.check(p.evaluate("document.getElementById('trf-pick').open"), "servers & databases list opens")
p.click("#trf-mpick summary")
qa.check(p.evaluate("!document.getElementById('trf-pick').open && document.getElementById('trf-mpick').open"), "opening Measures closes the other list")
box = p.locator("#trf-globe, #trf-map, .trf-map").first.bounding_box()
if box: p.mouse.click(box["x"] + box["width"] / 2, box["y"] + box["height"] / 2)
else: p.mouse.click(20, 900)
qa.check(not p.evaluate("document.getElementById('trf-mpick').open"), "a press on the map closes the Measures list")

# ---------------------------------------------------------------- back to Claude, keys removed (scratch database stays clean)
settings()
for prov, c in (("gemini", "#Input_ClearGeminiKey"), ("openai", "#Input_ClearOpenAiKey")):
    p.check(f"input[name='Input.Provider'][value='{prov}']")
    if p.locator(c).count(): p.check(c)
p.check("input[name='Input.Provider'][value='anthropic']")
p.click("#ai-card button[type=submit]"); p.wait_for_load_state("networkidle")
qa.check(p.is_visible("text=VishAi uses Claude (Anthropic)"), "switched back to Claude")
qa.check(p.locator("#ai-card .ai-prov", has_text="Gemini").locator("text=no key yet").count() == 1, "Gemini key removed")

fake.stop()
sys.exit(qa.finish())
