"""Helper buttons QA: Nexus, Toolkit (and VishAI when on) have a name and a purpose, move when dragged, remember where they were put and can be reset."""
from qa_common import *

q = Qa("dock"); p = q.page
q.check(q.login(), "admin can sign in")
p.set_viewport_size({"width": 1366, "height": 768})
p.evaluate("fetch('/api/prefs/helper-positions',{method:'DELETE',credentials:'same-origin',headers:{'X-VishAi-Request':'1'}})")   # start from the corners, whatever an earlier run left behind
q.visit("/Dashboard", 1000); p.evaluate("localStorage.removeItem('va-fab-pos')"); q.visit("/Dashboard", 2500)
fabs = {"nexus": ".sg-fab", "toolkit": ".tkf-fab"}
for k, sel in fabs.items(): q.check(p.locator(sel).count() == 1, f"the {k} helper is on the page")
q.check("Nexus" in p.inner_text(".sg-fab") and "Find any page" in p.inner_text(".sg-fab"), "Nexus is labelled with its use: 'Find any page'")
q.check("Toolkit" in p.inner_text(".tkf-fab") and "Queries" in p.inner_text(".tkf-fab"), "the Toolkit is labelled 'Queries & servers'")
if p.locator(".vh-fab:not(.d-none)").count(): q.check("VishAI" in p.inner_text(".vh-fab") and "Ask the AI" in p.inner_text(".vh-fab"), "VishAI is labelled 'Ask the AI'")
anim = lambda sel: p.evaluate("s => getComputedStyle(document.querySelector(s)).animationName", sel)
q.check(anim(".sg-fab-ico") != "none" and anim(".tkf-fab-ico") != "none", "the icons are animated")

def centre(sel):
    b = p.locator(sel).bounding_box(); return b["x"] + b["width"] / 2, b["y"] + b["height"] / 2
def drag(sel, to):
    x, y = centre(sel); p.mouse.move(x, y); p.mouse.down(); p.mouse.move((x + to[0]) / 2, (y + to[1]) / 2, steps=5); p.mouse.move(to[0], to[1], steps=8); p.mouse.up(); p.wait_for_timeout(300)

drag(".sg-fab", (700, 300))
cx, cy = centre(".sg-fab"); q.check(abs(cx - 700) < 6 and abs(cy - 300) < 6, f"Nexus follows the mouse (now at {int(cx)},{int(cy)})")
q.check(p.locator("#sg-panel:not(.d-none)").count() == 0, "dropping it does not open the chat")
drag(".tkf-fab", (200, 150)); cx, cy = centre(".tkf-fab"); q.check(abs(cx - 200) < 6 and abs(cy - 150) < 6, "the Toolkit moves on its own")
drag(".sg-fab", (900, 5000)); b = p.locator(".sg-fab").bounding_box(); q.check(b["x"] + b["width"] <= 1366 and b["y"] + b["height"] <= 768, "it can not be dragged off the screen")
drag(".sg-fab", (700, 300))

p.click(".sg-fab"); p.wait_for_selector("#sg-panel:not(.d-none)", timeout=4000); p.wait_for_timeout(900)   # let the opening animation finish
pb = p.locator("#sg-panel").bounding_box(); fb = p.locator(".sg-fab").bounding_box()
q.check(pb["x"] >= 0 and pb["y"] >= 0 and pb["x"] + pb["width"] <= 1366 and pb["y"] + pb["height"] <= 768, "the chat panel opens fully on screen")
q.check(pb["x"] + pb["width"] <= fb["x"] + 2 or pb["x"] >= fb["x"] + fb["width"] - 2 or pb["y"] + pb["height"] <= fb["y"] + 2 or pb["y"] >= fb["y"] + fb["height"] - 2, "...beside or above/below the button, never on top of it")
p.click("#sg-panel [data-close]"); p.wait_for_timeout(300)

p.reload(wait_until="load"); p.wait_for_timeout(2500)
cx, cy = centre(".sg-fab"); q.check(abs(cx - 700) < 8 and abs(cy - 300) < 8, f"the position is remembered after a reload (at {int(cx)},{int(cy)})")
p.set_viewport_size({"width": 900, "height": 600}); p.wait_for_timeout(400)
b = p.locator(".sg-fab").bounding_box(); q.check(b["x"] + b["width"] <= 900 and b["y"] + b["height"] <= 600, "a smaller window pulls it back into view")
p.set_viewport_size({"width": 1366, "height": 768}); p.wait_for_timeout(300)
saved = p.evaluate("fetch('/api/prefs/helper-positions',{credentials:'same-origin'}).then(r=>r.json())")
q.check(saved["value"] and "nexus" in saved["value"] and "toolkit" in saved["value"], "positions are also saved for the signed-in user")

p.locator(".sg-fab").click(button="right"); p.wait_for_timeout(500)
side = p.evaluate("() => { const s = document.querySelector('.va-side'); return s ? s.getBoundingClientRect().right : 0; }")
b = p.locator(".sg-fab").bounding_box(); q.check(b["x"] < side + 40 and b["y"] > 768 - 120, f"right-click puts them back in their corners (beside the side menu, x={int(b['x'])})")
q.check(p.evaluate("fetch('/api/prefs/helper-positions',{credentials:'same-origin'}).then(r=>r.json())")["value"] is None, "...and clears the saved positions")
# phone width: text collapses, still usable
p.set_viewport_size({"width": 390, "height": 844}); q.visit("/Dashboard", 2000)
q.check(not p.locator(".sg-fab-txt").is_visible() and p.locator(".sg-fab").is_visible() and not p.locator(".tkf-fab").is_visible(), "on a phone the buttons shrink to their icons (the Toolkit button is left out there by design)")
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
