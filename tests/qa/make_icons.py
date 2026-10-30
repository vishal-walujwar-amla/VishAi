"""Renders the PNG app icons (192, 512 and a maskable 512) from the SVG logo, for the installable mobile app. Re-run only when the logo changes."""
import os
from playwright.sync_api import sync_playwright

root = os.path.join(os.path.dirname(__file__), "..", "..", "src", "ReportScheduler", "wwwroot", "img")
svg = open(os.path.join(root, "vishai-logo.svg"), encoding="utf-8").read()

def page(size, padding):
    inner = int(size * (1 - 2 * padding))
    return f"""<html><body style="margin:0;width:{size}px;height:{size}px;background:linear-gradient(135deg,#4f46e5,#6366f1 45%,#06b6d4);display:flex;align-items:center;justify-content:center">
    <div style="width:{inner}px;height:{inner}px">{svg.replace('<svg', f'<svg width="{inner}" height="{inner}"', 1)}</div></body></html>"""

with sync_playwright() as p:
    b = p.chromium.launch(channel="chrome");
    for name, size, pad in (("icon-192.png", 192, 0.12), ("icon-512.png", 512, 0.12), ("icon-maskable-512.png", 512, 0.22)):
        pg = b.new_page(viewport={"width": size, "height": size}); pg.set_content(page(size, pad)); pg.screenshot(path=os.path.join(root, name)); pg.close(); print("wrote", name)
    b.close()
