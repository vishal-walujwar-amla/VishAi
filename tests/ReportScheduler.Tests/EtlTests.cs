using System.Text;
using ReportScheduler.Data;
using ReportScheduler.Services.Etl;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

public class EtlPureTests
{
    private static ColumnInfo C(string n, string t = "int", bool nullable = false, bool identity = false, int len = 4) => new(n, t, t.Contains("char") ? len : 4, 10, 0, nullable, identity, false, 1);
    private static TableInfo T(SchemaSnapshot s, string name, string[] pk, params ColumnInfo[] cols) { var t = new TableInfo { Schema = "dbo", Name = name, PrimaryKey = pk }; t.Columns.AddRange(cols); s.Tables[t.Full] = t; return t; }

    [Fact]
    public void Business_keys_prefer_configured_and_declared_unique_keys_over_an_identity_id()
    {
        var s = new SchemaSnapshot(); var cat = new CatalogInfo { Snap = s };
        var user = T(s, "ZnodeUser", new[] { "UserId" }, C("UserId", identity: true), C("UserName", "nvarchar", len: 200), C("Email", "nvarchar", true, len: 200), C("FirstName", "nvarchar", true, len: 100));
        cat.Uniques.Add(new UniqueInfo("dbo.ZnodeUser", "UQ_UserName", false, true, false, new[] { "UserName" }));
        var k = KeyDiscovery.Discover(user, cat, null);
        Assert.True(k.Single(x => x.Source == "primary key").Surrogate);
        var rec = Assert.Single(k, x => x.Recommended); Assert.Equal(new[] { "UserName" }, rec.Columns);
        Assert.Contains(k, x => x.Source == "candidate" && x.Columns[0] == "Email" && x.Nullable);
        Assert.Equal(new[] { "Email" }, KeyDiscovery.Discover(user, cat, new[] { "email" }).Single(x => x.Recommended).Columns);   // an approved key wins

        var prod = T(s, "Product", new[] { "ProductId" }, C("ProductId", identity: true), C("Sku", "nvarchar", len: 50));
        var pk = KeyDiscovery.Discover(prod, cat, null);
        Assert.DoesNotContain(pk, x => x.Recommended);                                           // a name-only candidate is never recommended without validation
        Assert.Contains(pk, x => x.Source == "candidate" && x.Columns[0] == "Sku");
        var code = T(s, "Country", new[] { "CountryCode" }, C("CountryCode", "char", len: 2), C("Name", "nvarchar", len: 100));
        Assert.Equal(new[] { "CountryCode" }, KeyDiscovery.Discover(code, cat, null).Single(x => x.Recommended).Columns);   // a natural primary key is a business key
    }

    [Fact]
    public void Relationships_are_classified_and_only_declared_or_approved_ones_can_be_followed()
    {
        var s = new SchemaSnapshot();
        T(s, "ZnodeUser", new[] { "UserId" }, C("UserId", identity: true), C("CreatedBy", nullable: true));
        T(s, "ZnodeUserAddress", new[] { "UserAddressId" }, C("UserAddressId", identity: true), C("UserId"));
        T(s, "ZnodeOmsOrder", new[] { "OmsOrderId" }, C("OmsOrderId", identity: true), C("UserId"), C("PortalId"), C("ModifiedBy", nullable: true));
        T(s, "ZnodePortal", new[] { "PortalId" }, C("PortalId", identity: true));
        T(s, "ProductCategory", new[] { "ProductId", "CategoryId" }, C("ProductId"), C("CategoryId"));
        T(s, "Product", new[] { "ProductId" }, C("ProductId", identity: true));
        s.ForeignKeys.Add(new("FK_Addr_User", "dbo.ZnodeUserAddress", new[] { "UserId" }, "dbo.ZnodeUser", new[] { "UserId" }));
        s.ForeignKeys.Add(new("FK_Order_User", "dbo.ZnodeOmsOrder", new[] { "UserId" }, "dbo.ZnodeUser", new[] { "UserId" }));
        s.ForeignKeys.Add(new("FK_Order_Mod", "dbo.ZnodeOmsOrder", new[] { "ModifiedBy" }, "dbo.ZnodeUser", new[] { "UserId" }));
        s.ForeignKeys.Add(new("FK_PC_P", "dbo.ProductCategory", new[] { "ProductId" }, "dbo.Product", new[] { "ProductId" }));
        var rels = RelationshipDiscovery.Discover(s, new List<EtlRelationship>());
        RelationInfo R(string child, string col) => rels.Single(r => r.ChildTable == child && r.ChildColumns[0] == col);
        Assert.Equal(RelationKinds.Ownership, R("dbo.ZnodeUserAddress", "UserId").Kind);         // the child's name continues the parent's
        Assert.Equal(RelationKinds.Reference, R("dbo.ZnodeOmsOrder", "UserId").Kind);           // an order is not owned by its user
        Assert.Equal(RelationKinds.Audit, R("dbo.ZnodeOmsOrder", "ModifiedBy").Kind);
        Assert.Equal(RelationKinds.Ownership, R("dbo.ProductCategory", "ProductId").Kind);       // part of a junction table's key
        var inferred = R("dbo.ZnodeOmsOrder", "PortalId"); Assert.Equal("inferred", inferred.Classification); Assert.Equal("dbo.ZnodePortal", inferred.ParentTable);
        Assert.DoesNotContain(rels, r => r.ChildColumns[0] == "CreatedBy" && r.Classification == "inferred");                         // no table has a primary key named CreatedBy

        var decisions = new List<EtlRelationship>
        {
            new() { Scope = "x", ChildTable = "dbo.ZnodeOmsOrder", ChildColumns = "PortalId", ParentTable = "dbo.ZnodePortal", ParentColumns = "PortalId", Status = "approved", Kind = "reference", DecidedBy = "dba" },
            new() { Scope = "x", ChildTable = "dbo.ZnodeOmsOrder", ChildColumns = "UserId", ParentTable = "dbo.ZnodeUser", ParentColumns = "UserId", Status = "approved", Kind = "ownership", DecidedBy = "dba" }
        };
        var rels2 = RelationshipDiscovery.Discover(s, decisions);
        Assert.Equal("configured", rels2.Single(r => r.ChildColumns[0] == "PortalId" && r.ChildTable == "dbo.ZnodeOmsOrder").Classification);
        var overridden = rels2.Single(r => r.ChildTable == "dbo.ZnodeOmsOrder" && r.ChildColumns[0] == "UserId"); Assert.Equal("verified-fk", overridden.Classification); Assert.Equal(RelationKinds.Ownership, overridden.Kind);
        var rejected = RelationshipDiscovery.Discover(s, new List<EtlRelationship> { new() { ChildTable = "dbo.ZnodeOmsOrder", ChildColumns = "PortalId", ParentTable = "dbo.ZnodePortal", ParentColumns = "PortalId", Status = "rejected", Kind = "reference", DecidedBy = "dba" } });
        Assert.Equal("rejected", rejected.Single(r => r.ChildColumns[0] == "PortalId" && r.ChildTable == "dbo.ZnodeOmsOrder").Classification);
        Assert.Equal(RelationKinds.Ownership, RelationshipDiscovery.KindOf("dbo.Child", new[] { "ParentId" }, "dbo.Other", null, cascade: true));
    }

    [Fact]
    public void The_schema_mapper_finds_renamed_tables_and_columns_new_required_columns_and_dropped_ones()
    {
        var s = new SchemaSnapshot(); var d = new SchemaSnapshot();
        T(s, "ZnodeUser", new[] { "UserId" }, C("UserId", identity: true), C("UserName", "nvarchar", len: 100), C("EmailId", "nvarchar", true, len: 200), C("LegacyFlag", "bit"));
        T(d, "ZnodeUser", new[] { "UserId" }, C("UserId", identity: true), C("UserName", "nvarchar", len: 256), C("EmailAddress", "nvarchar", true, len: 256), C("TenantId"), C("Note", "nvarchar", true, len: 50));
        T(s, "ZnodeOmsOrderLineItem", new[] { "Id" }, C("Id", identity: true), C("Sku", "nvarchar", len: 50), C("Qty"));
        T(d, "ZnodeOmsOrderLineItems", new[] { "Id" }, C("Id", identity: true), C("Sku", "nvarchar", len: 50), C("Qty"));
        T(s, "ZnodeOldOnly", new[] { "Id" }, C("Id"));
        T(d, "ZnodeBrandNew", new[] { "Id" }, C("Id"));
        var dc = new CatalogInfo { Snap = d }; dc.Defaults.Add(new DefaultInfo("dbo.ZnodeUser", "Note", "('')"));
        var p = SchemaMapper.Recommend(new CatalogInfo { Snap = s }, dc);
        var u = p.For("dbo.ZnodeUser")!;
        Assert.Equal("renamed", u.Columns.Single(c => c.Source == "EmailId").Status); Assert.Equal("EmailAddress", u.Columns.Single(c => c.Source == "EmailId").Dest);
        Assert.Equal("dropped", u.Columns.Single(c => c.Source == "LegacyFlag").Status);
        Assert.Equal("new-required", u.Columns.Single(c => c.Dest == "TenantId").Status); Assert.Contains(u.Warnings, w => w.Contains("TenantId"));
        Assert.Equal("new-optional", u.Columns.Single(c => c.Dest == "Note").Status);              // has a default
        var li = p.For("dbo.ZnodeOmsOrderLineItem")!; Assert.Equal("renamed", li.Status); Assert.Equal("dbo.ZnodeOmsOrderLineItems", li.Dest);
        Assert.True(p.For("dbo.ZnodeOldOnly")!.Skip); Assert.Contains(p.Tables, t => t.Dest == "dbo.ZnodeBrandNew" && t.Status == "new-in-destination");

        u.Columns.Single(c => c.Dest == "TenantId").Transform = "constant:1";
        var tp = new TablePlan { Table = "dbo.ZnodeUser" }; p.ApplyTo(tp);
        Assert.Contains(tp.Columns, c => c.Source == "EmailId" && c.Dest == "EmailAddress");
        Assert.Contains(tp.Columns, c => c.Dest == "TenantId" && c.Transform == "constant:1");
        Assert.DoesNotContain(tp.Columns, c => c.Source == "LegacyFlag");
        Assert.True(SchemaMapper.NameSimilarity("ZnodeOmsOrderLineItem", "ZnodeOmsOrderLineItems") > 0.85);
    }

    private static List<List<string>> Parse(string text, char d = ',')
    {
        var r = new CsvRecordReader(new StringReader(text), d); var list = new List<List<string>>();
        while (r.Next(out var err) is { } rec) { Assert.Null(err); list.Add(rec); }
        return list;
    }

    [Fact]
    public void The_csv_reader_handles_quotes_doubled_quotes_and_line_breaks_inside_quotes()
    {
        var rows = Parse("a,b,c\r\n1,\"x, y\",\"he said \"\"hi\"\"\"\n2,\"line1\nline2\",\n");
        Assert.Equal(3, rows.Count); Assert.Equal("x, y", rows[1][1]); Assert.Equal("he said \"hi\"", rows[1][2]); Assert.Equal("line1\nline2", rows[2][1]); Assert.Equal("", rows[2][2]);
        var bad = new CsvRecordReader(new StringReader("a,\"unclosed\n"), ','); bad.Next(out var e); Assert.Contains("never closed", e);
        var after = new CsvRecordReader(new StringReader("\"x\"y,z\n"), ','); after.Next(out var e2); Assert.Contains("after a closing quote", e2);
        Assert.Equal(';', CsvAnalyzer.DetectDelimiter(new[] { "a;b;c", "1;2;3", "4;5;6" }));
        Assert.Equal('\t', CsvAnalyzer.DetectDelimiter(new[] { "a\tb", "1\t2" }));
    }

    private static CsvAnalysis Analyze(string content, string name = "CustomerData.csv", CsvPolicy? p = null, Encoding? enc = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "vishai-csvtest-" + Guid.NewGuid().ToString("N") + ".csv");
        File.WriteAllText(path, content, enc ?? new UTF8Encoding(false));
        try { return CsvAnalyzer.Analyze(path, name, p ?? new CsvPolicy()); } finally { File.Delete(path); }
    }

    [Fact]
    public void A_csv_is_validated_scanned_and_typed_before_anything_touches_a_database()
    {
        var a = Analyze("Id,Customer Name,Amount,Joined,Active,Ref\n1,Alice,10.50,2024-01-02,1,3f2504e0-4f89-11d3-9a0c-0305e82c3301\n2,\"Bob; DROP TABLE Users;--\",7,2024-02-03,0,3f2504e0-4f89-11d3-9a0c-0305e82c3302\n3,=HYPERLINK(\"http://x\"),1.25,2024-03-04,1,3f2504e0-4f89-11d3-9a0c-0305e82c3303\n4,<script>alert(1)</script>,2,2024-04-05,0,3f2504e0-4f89-11d3-9a0c-0305e82c3304\n");
        Assert.True(a.Ok, a.Summary); Assert.Equal(4, a.ValidRows); Assert.Equal(0, a.RejectedRows);
        Assert.Equal("CustomerData", a.SuggestedTable); Assert.Equal("Customer_Name", a.Columns[1].Name);
        Assert.Equal(new[] { "int", "nvarchar(50)", "decimal(6,2)", "date", "bit", "uniqueidentifier" }, a.Columns.Select(c => c.SqlType).ToArray());
        Assert.True(a.FindingCounts["sql-injection-like"] >= 1); Assert.Equal(1, a.FindingCounts["formula"]); Assert.Equal(1, a.FindingCounts["html-script"]);      // flagged, not blocked
        Assert.Contains("CREATE TABLE [dbo].[CustomerData]", a.Ddl); Assert.Contains("[Customer_Name] nvarchar(50) NOT NULL", a.Ddl);
        Assert.DoesNotContain("DROP TABLE Users", a.Ddl);

        var reject = Analyze("Id,Name\n1,ok\n2,\"x'; DROP TABLE t;--\"\n", p: new CsvPolicy { SqlLike = "reject" });
        Assert.Equal(1, reject.ValidRows); Assert.Equal(1, reject.RejectedRows);
        Assert.Equal(1, Analyze("Id,Name\n1,ok\n2,bad\u0001value\n").RejectedRows);                                       // control characters are always rejected
        Assert.Contains(Analyze("Id,Id\n1,2\n").Blocked, b => b.Contains("duplicate column"));
        Assert.Contains(Analyze("Id,\n1,2\n").Blocked, b => b.Contains("no header name"));
        Assert.Contains(Analyze("").Blocked, b => b.Contains("empty"));
        Assert.Contains(Analyze("PK\u0003\u0004binarystuff", "sheet.csv").Blocked, b => b.Contains("ZIP"));
        Assert.Contains(Analyze("MZ\u0090\0\0\0", "evil.csv").Blocked, b => b.Contains("executable"));
        var malformed = Analyze("a,b\n1,2\n3\n4\n5\n6,7\n");
        Assert.Contains(malformed.Blocked, b => b.Contains("malformed"));
        Assert.Contains(Analyze("a,b\n1,2\n", p: new CsvPolicy { MaxBytes = 3 }).Blocked, b => b.Contains("larger"));
        Assert.Equal("utf-16 LE", Analyze("a,b\n1,2\n", enc: Encoding.Unicode).Encoding);
        Assert.StartsWith("latin-1", Analyze("a,b\n1,café\n", enc: Encoding.Latin1).Encoding);
        Assert.False(Analyze("1,2\n3,4\n").HasHeader);                                                                       // a numeric first row is data
    }

    [Fact]
    public void Names_and_types_going_into_sql_are_validated_and_exports_are_safe_from_formulas()
    {
        Assert.Null(CsvDdl.ValidateName("CustomerData")); Assert.NotNull(CsvDdl.ValidateName("x]; DROP TABLE y;--")); Assert.NotNull(CsvDdl.ValidateName("1abc"));
        Assert.Null(CsvDdl.ValidateType("nvarchar(255)")); Assert.Null(CsvDdl.ValidateType("decimal(18,2)")); Assert.NotNull(CsvDdl.ValidateType("int; DROP TABLE x"));
        Assert.Equal("Cust_Data_2024", CsvAnalyzer.TableNameFrom("Cust Data-2024.csv")); Assert.Equal("C_2024", CsvAnalyzer.TableNameFrom("2024.csv"));
        Assert.Equal("\"'=SUM(A1)\"", SafeCsv.Cell("=SUM(A1)")); Assert.Equal("\"'@cmd\"", SafeCsv.Cell("@cmd")); Assert.Equal("\"plain \"\"text\"\"\"", SafeCsv.Cell("plain \"text\""));
        Assert.NotEmpty(SafeCsv.Excel("x", new[] { "a" }, new[] { new object?[] { "=1+1" } }));
        Assert.Null(new EtlSettings().Validate()); Assert.NotNull(new EtlSettings { BatchSize = 0 }.Validate()); Assert.NotNull(new EtlSettings { Csv = new CsvPolicy { SqlLike = "explode" } }.Validate());
        Assert.Null(EtlScheduleService.ValidateCron("0 2 * * *")); Assert.NotNull(EtlScheduleService.ValidateCron("every night"));
    }

    [Fact]
    public void Only_administrators_reach_the_etl_studio()
    {
        foreach (var path in new[] { "/Etl", "/api/etl/csv/upload", "/api/etl/entity/resolve" })
        {
            Assert.False(ViewerAccess.IsAllowed("POST", path), path); Assert.False(ViewerAccess.IsAllowed("GET", path), path);
            Assert.False(ViewerAccess.IsAllowedForOperator("POST", path), path);
            Assert.False(RoleAccess.IsAllowed(new[] { "view.monitor", "view.insights" }, "POST", path), path);
        }
    }

    [Fact]
    public void Selected_keys_become_chunked_parameterised_sql_and_validation_rejects_bad_key_lists()
    {
        var s = new SchemaSnapshot(); var d = new SchemaSnapshot();
        foreach (var x in new[] { s, d }) T(x, "Orders", new[] { "OrderId", "Line" }, C("OrderId"), C("Line"), C("Note", "nvarchar", true, len: 50));
        var tp = new TablePlan { Table = "dbo.Orders", Mode = Incremental.Keys, Keys = Enumerable.Range(1, 2500).Select(i => new[] { i.ToString(), "1" }).ToList() };
        var j = JobBuilder.Build(tp, s, d, new Dictionary<string, TablePlan> { ["dbo.Orders"] = tp }).Job!;
        var chunks = SourceSql.KeyChunks(j, 5000).ToList();
        Assert.Equal(3, chunks.Count); Assert.True(chunks.All(c => c.Length * 2 <= 2000));                                   // never more than 2,000 parameters per statement
        var (sql, ps) = SourceSql.KeysBatch(j, chunks[0]);
        Assert.Contains("FROM (VALUES (@q0, @q1), (@q2, @q3)", sql); Assert.Equal(2000, ps.Count); Assert.Contains("ORDER BY t.[OrderId], t.[Line]", sql);
        var plan = new MigrationPlan { Name = "p", Source = new() { Ref = "m:1", Database = "a" }, Destination = new() { Ref = "m:1", Database = "b" }, Tables = { new TablePlan { Table = "dbo.Orders", Mode = Incremental.Keys } } };
        Assert.Contains(PlanValidation.Validate(plan), e => e.Contains("no rows were selected"));
        plan.Tables[0].Keys = new() { new[] { "1", "1" }, new[] { "2" } };
        Assert.Contains(PlanValidation.Validate(plan), e => e.Contains("same number of parts"));
    }
}

/// <summary>CSV Import Studio against a real database: hostile-looking content is stored as plain text and never runs.</summary>
[Collection("LocalDb")]
public class EtlCsvSecurityLocalDbTests
{
    [LocalDbFact]
    public async Task Injection_like_values_are_imported_as_text_and_nothing_they_say_is_executed()
    {
        var db = "VishAiCsv_" + Guid.NewGuid().ToString("N")[..8];
        var cs = LocalDbAudit.Master + ";Initial Catalog=" + db;
        var path = Path.Combine(Path.GetTempPath(), "vishai-csvsec-" + Guid.NewGuid().ToString("N") + ".csv");
        await AcceptanceFixture.Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}];");
        try
        {
            await AcceptanceFixture.Exec(cs, "CREATE TABLE dbo.Canary (Id int NOT NULL); INSERT dbo.Canary VALUES (1);");
            const string hostile = "x'); DROP TABLE dbo.Canary;--";
            File.WriteAllText(path, $"Id,Note\n1,\"{hostile.Replace("\"", "\"\"")}\"\n2,=cmd|' /C calc'!A0\n3,<script>alert(1)</script>\n4,\"'; EXEC xp_cmdshell 'dir';--\"\n", new UTF8Encoding(false));
            var pol = new CsvPolicy();
            var a = CsvAnalyzer.Analyze(path, "Notes.csv", pol);
            Assert.True(a.Ok, a.Summary); Assert.Equal(4, a.ValidRows);
            var req = new CsvImportRequest { Schema = "dbo", Table = "Notes", Mode = "create", Approved = true };
            var r = await CsvImporter.ImportAsync(path, a, req, new ResolvedEndpoint("local", new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(cs)), pol, null, default);
            Assert.Equal(4, r.Inserted); Assert.Equal(0, r.Failed);
            Assert.Equal(1, await AcceptanceFixture.Scalar(cs, "SELECT COUNT_BIG(*) FROM dbo.Canary"));                                       // the DROP in the data did not run
            Assert.Equal(1, await AcceptanceFixture.Scalar(cs, "SELECT COUNT_BIG(*) FROM dbo.Notes WHERE Note = N'" + hostile.Replace("'", "''") + "'"));   // stored exactly, as text
            Assert.Equal(1, await AcceptanceFixture.Scalar(cs, "SELECT COUNT_BIG(*) FROM dbo.Notes WHERE Note LIKE N'<script>%'"));

            var malformed = Path.ChangeExtension(path, ".bad.csv");
            File.WriteAllText(malformed, "a,b\n1,2\n3\n4\n5\n6,7\n");
            try { Assert.False(CsvAnalyzer.Analyze(malformed, "bad.csv", pol).Ok); } finally { File.Delete(malformed); }
        }
        finally
        {
            File.Delete(path);
            try { await AcceptanceFixture.Exec(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];", 60); } catch { }
        }
    }
}
