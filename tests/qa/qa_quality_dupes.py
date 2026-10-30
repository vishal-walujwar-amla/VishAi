"""Data Quality duplicate QA in the browser: a SKU repeated per price list is explained, a real duplicate is reported with the reasoning, and the DBA's decisions are respected."""
import atexit, re, time
from qa_common import *

TABLES = ["QA_DQ_PriceList", "QA_DQ_Item", "QA_DQ_ItemBad"]
def cleanup():
    try: sql("; ".join(f"IF OBJECT_ID('dbo.{t}') IS NOT NULL DROP TABLE dbo.{t}" for t in reversed(TABLES)) + ";")
    except Exception as e: print("cleanup problem:", e)
cleanup(); atexit.register(cleanup)
sql("""
CREATE TABLE dbo.QA_DQ_PriceList (PriceListId int IDENTITY PRIMARY KEY, ListName nvarchar(50) NOT NULL);
INSERT dbo.QA_DQ_PriceList (ListName) VALUES (N'Retail'), (N'Wholesale');
CREATE TABLE dbo.QA_DQ_Item (ItemId int IDENTITY PRIMARY KEY, Sku nvarchar(50) NOT NULL, PriceListId int NOT NULL REFERENCES dbo.QA_DQ_PriceList (PriceListId), Price decimal(10,2) NOT NULL);
INSERT dbo.QA_DQ_Item (Sku, PriceListId, Price) VALUES (N'A-1', 1, 10), (N'A-1', 2, 8), (N'B-2', 1, 20), (N'B-2', 2, 18);
CREATE TABLE dbo.QA_DQ_ItemBad (ItemId int IDENTITY PRIMARY KEY, Sku nvarchar(50) NOT NULL, PriceListId int NOT NULL REFERENCES dbo.QA_DQ_PriceList (PriceListId), Price decimal(10,2) NOT NULL);
INSERT dbo.QA_DQ_ItemBad (Sku, PriceListId, Price) VALUES (N'A-1', 1, 10), (N'A-1', 1, 12.5), (N'A-1', 2, 8);
""")

q = Qa("quality-dupes", bypass_csp=True); p = q.page
q.check(q.login(), "admin can sign in")
H = "{'X-VishAi-Request':'1','Content-Type':'application/json'}"
call = lambda method, path, body=None: p.evaluate("([m,u,b]) => fetch(u,{method:m,credentials:'same-origin',headers:" + H + ",body:b?JSON.stringify(b):undefined}).then(async r=>({status:r.status,json:await r.json().catch(()=>null)}))", [method, path, body])
for h in call("GET", "/api/insights/rules/hints?targetId=0")["json"]:
    if h["tableName"].startswith("dbo.QA_DQ"): call("POST", "/api/insights/rules/hints/delete", {"id": h["id"]})

def scan():
    q.visit("/Insights/Quality", 2500)
    p.wait_for_function("document.querySelector('#ins-db') && document.querySelector('#ins-db').value", timeout=30000)
    p.select_option("#ins-target", "0"); p.wait_for_timeout(2500)
    p.click("#r-run"); p.wait_for_selector("#r-out .finding", timeout=240000); p.wait_for_timeout(600)
    return p.locator("#r-out .finding")

cards = scan(); texts = [cards.nth(i).text_content() for i in range(cards.count())]
good = [t for t in texts if "dbo.QA_DQ_Item.Sku repeats" in t and "unique per PriceListId" in t]
print("  (uniqueness cards seen: %d)" % len([t for t in texts if "QA_DQ" in t]))
q.check(len(good) == 1, "a SKU repeated per price list is reported as 'unique per PriceListId: not a duplicate' (information)")
q.check(any("not a duplicate" in t and "CREATE UNIQUE INDEX" in t for t in good), "...with the index that would enforce it")
bad = [t for t in texts if "QA_DQ_ItemBad" in t and "duplicate row" in t]
q.check(len(bad) == 1 and "conflicting" in bad[0] and "PriceListId" in bad[0] and "Price" in bad[0], "the same SKU twice in one price list is a real duplicate and says which column disagrees")
q.check("still repeats" in bad[0] or "How it was checked" in bad[0], "the reasoning (what was tried) is in the finding")
q.check(p.locator("#r-out [data-hint='ignore']").count() >= 1 and p.locator("#r-out [data-hint='key']").count() >= 1, "the finding offers 'This repeat is fine' and 'Declare the real key'")

# declare the real key: the repeat in ItemBad becomes a violation of that key, the good table stays quiet
p.once("dialog", lambda d: d.accept("Sku, PriceListId"))
p.locator("#r-out .finding", has_text="QA_DQ_ItemBad").locator("[data-hint='key']").first.click(); p.wait_for_selector("#r-out :text('Saved. The next scan')", timeout=8000)
hints = [h for h in call("GET", "/api/insights/rules/hints?targetId=0")["json"] if h["tableName"] == "dbo.QA_DQ_ItemBad"]
print("  (hints seen: %s)" % [(h["tableName"], h["mode"], h["keyColumns"]) for h in hints])
q.check(len(hints) == 1 and hints[0]["mode"] == "key" and hints[0]["keyColumns"] == "Sku,PriceListId", "the declared key is saved")
cards = scan(); texts = [cards.nth(i).text_content() for i in range(cards.count())]
viol = [t for t in texts if "QA_DQ_ItemBad" in t]
q.check(any("break the key you declared" in t for t in viol), "the next scan reports rows that break the declared key")

# 'this repeat is fine' silences a column; removing the decision brings it back
call("POST", "/api/insights/rules/hints/delete", {"id": hints[0]["id"]})
p.once("dialog", lambda d: d.accept())
cards = scan()
p.locator("#r-out .finding", has_text="QA_DQ_ItemBad").locator("[data-hint='ignore']").first.click(); p.wait_for_selector("#r-out :text('Saved. The next scan')", timeout=8000)
cards = scan(); texts = [cards.nth(i).text_content() for i in range(cards.count())]
q.check(not [t for t in texts if "QA_DQ_ItemBad" in t and "duplicate row" in t], "after 'this repeat is fine' the column is no longer reported")
p.click("button[data-bs-target='#tab-rules']"); p.wait_for_timeout(500)
q.check("QA_DQ_ItemBad" in p.inner_text("#q-hints") and "may repeat" in p.inner_text("#q-hints"), "the decision is listed on the Your rules tab")
p.locator("#q-hints [data-del-hint]").first.click(); p.wait_for_timeout(700)
q.check("QA_DQ_ItemBad" not in p.inner_text("#q-hints"), "...and can be removed")

# the decision API is for administrators only and validates its input
bad_in = call("POST", "/api/insights/rules/hints", {"targetId": 0, "table": "dbo.X'; DROP TABLE y;--", "mode": "ignore"}); q.check(bad_in["status"] == 400, "a table name with SQL in it is refused")
bad_key = call("POST", "/api/insights/rules/hints", {"targetId": 0, "table": "dbo.X", "mode": "key", "keyColumns": []}); q.check(bad_key["status"] == 400, "a declared key with no columns is refused")
for h in call("GET", "/api/insights/rules/hints?targetId=0")["json"]:
    if h["tableName"].startswith("dbo.QA_DQ"): call("POST", "/api/insights/rules/hints/delete", {"id": h["id"]})
cleanup()
q.check(not [e for e in q.take_errors() if "http 5" in e or "pageerror" in e], "no server or script errors")
q.finish()
