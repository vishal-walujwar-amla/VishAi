"""Scratch databases for qa_migration.py on LocalDB: `up` creates them, `down` removes them. Never touches a real server."""
import subprocess, sys
LDB = r"(localdb)\MSSQLLocalDB"
def run(sql, db="master"):
    r = subprocess.run(["sqlcmd", "-S", LDB, "-d", db, "-b", "-Q", sql], capture_output=True, text=True)
    if r.returncode != 0: raise SystemExit("sqlcmd failed: " + (r.stdout + r.stderr)[:400])
SCHEMA = [
 "CREATE TABLE dbo.ZnodePortal (PortalId int IDENTITY PRIMARY KEY, StoreName nvarchar(100) NOT NULL)",
 "CREATE TABLE dbo.ZnodeUser (UserId int IDENTITY PRIMARY KEY, UserName nvarchar(100) NOT NULL, Email nvarchar(200) NULL, PortalId int NULL REFERENCES dbo.ZnodePortal(PortalId), ModifiedDate datetime NOT NULL DEFAULT GETDATE())",
 "CREATE TABLE dbo.ZnodeUserAddress (AddressId int IDENTITY PRIMARY KEY, UserId int NOT NULL REFERENCES dbo.ZnodeUser(UserId), City nvarchar(100) NULL, Line nvarchar(200) NULL)",
 "CREATE TABLE dbo.ZnodeUserPortal (UserPortalId int IDENTITY PRIMARY KEY, UserId int NOT NULL REFERENCES dbo.ZnodeUser(UserId), PortalId int NOT NULL)",
 "CREATE TABLE dbo.ZnodeUser_Bak (Id int, UserName nvarchar(100))",
 "CREATE TABLE dbo.ZnodePimProduct (PimProductId int IDENTITY PRIMARY KEY, Sku nvarchar(50))",
 "CREATE TABLE dbo.ZnodePimAttribute (PimAttributeId int IDENTITY PRIMARY KEY, Code nvarchar(50))",
 "CREATE TABLE dbo.ZnodePimAttributeValue (PimAttributeValueId int IDENTITY PRIMARY KEY, PimProductId int REFERENCES dbo.ZnodePimProduct(PimProductId), PimAttributeId int REFERENCES dbo.ZnodePimAttribute(PimAttributeId), Val nvarchar(100))",
 "CREATE TABLE dbo.ZnodePimCategory (PimCategoryId int IDENTITY PRIMARY KEY, CategoryCode nvarchar(50))",
 "CREATE TABLE dbo.ZnodeOmsOrder (OmsOrderId int IDENTITY PRIMARY KEY, OrderNumber nvarchar(50), UserId int REFERENCES dbo.ZnodeUser(UserId))",
 "CREATE TABLE dbo.ZnodeOmsOrderDetails (OmsOrderDetailsId int IDENTITY PRIMARY KEY, OmsOrderId int REFERENCES dbo.ZnodeOmsOrder(OmsOrderId), PimProductId int REFERENCES dbo.ZnodePimProduct(PimProductId))",
 "CREATE TABLE dbo.ZnodeOmsOrderNote (OmsOrderNoteId int IDENTITY PRIMARY KEY, OmsOrderId int REFERENCES dbo.ZnodeOmsOrder(OmsOrderId), Note nvarchar(200))",
]
def up():
    for db in ("MigQaApp", "MigQaSrc", "MigQaDst", "MigQaOut"):
        run(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE {db} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {db}; END; CREATE DATABASE {db};")
    for db in ("MigQaSrc", "MigQaDst", "MigQaOut"):
        for s in SCHEMA: run(s, db)
    run("INSERT dbo.ZnodePortal (StoreName) VALUES (N'Spare'), (N'Main'); INSERT dbo.ZnodeUser (UserName) VALUES (N'filler1'), (N'filler2'), (N'filler3');", "MigQaDst")
    run("INSERT dbo.ZnodePortal (StoreName) VALUES (N'Main');", "MigQaSrc")
    run("DECLARE @p int=(SELECT PortalId FROM dbo.ZnodePortal WHERE StoreName=N'Main'); INSERT dbo.ZnodeUser (UserName, Email, PortalId) VALUES (N'alice', N'alice@x.com', @p), (N'bob', N'bob@x.com', @p), (N'carol', N'O''Brien@x.com', @p), (N'dave', NULL, @p); "
        "INSERT dbo.ZnodeUserAddress (UserId, City, Line) SELECT UserId, N'Pune', N'1 Road' FROM dbo.ZnodeUser WHERE UserName=N'alice'; INSERT dbo.ZnodeUserAddress (UserId, City, Line) SELECT UserId, N'Delhi', N'2 Road' FROM dbo.ZnodeUser WHERE UserName=N'carol'; INSERT dbo.ZnodeUserAddress (UserId, City, Line) SELECT UserId, N'Agra', N'3 Road' FROM dbo.ZnodeUser WHERE UserName=N'carol';", "MigQaSrc")
    run("DECLARE @p int=(SELECT PortalId FROM dbo.ZnodePortal WHERE StoreName=N'Main'); INSERT dbo.ZnodeUser (UserName, Email, PortalId) VALUES (N'ALICE', N'alice@x.com', @p), (N'bob', N'bob@other.com', @p), (N'zed', N'zed@x.com', @p); "
        "INSERT dbo.ZnodeUserAddress (UserId, City, Line) SELECT UserId, N'Pune', N'1 Road' FROM dbo.ZnodeUser WHERE UserName=N'alice'; INSERT dbo.ZnodeUser_Bak VALUES (1, N'x');", "MigQaDst")
    run("ALTER TABLE dbo.ZnodeUser ADD Extra int NULL", "MigQaDst"); run("CREATE PROCEDURE dbo.GetUser AS SELECT 1", "MigQaDst")
    print("scratch databases ready")
def down():
    for db in ("MigQaApp", "MigQaSrc", "MigQaDst", "MigQaOut"):
        run(f"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE {db} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {db}; END")
    print("scratch databases removed")
if __name__ == "__main__": {"up": up, "down": down}[sys.argv[1]]()
