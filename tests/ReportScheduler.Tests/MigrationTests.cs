using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

public class MigrationPureTests
{
    private static ColumnInfo C(string name, string type = "int", bool nullable = false, bool identity = false) =>
        new(name, type, type.Contains("char") ? 100 : 4, 10, 0, nullable, identity, false, 1);

    private static TableInfo Add(SchemaSnapshot s, string name, long rows, string[] pk, params ColumnInfo[] cols)
    {
        var t = new TableInfo { Schema = "dbo", Name = name, Rows = rows, PrimaryKey = pk };
        t.Columns.AddRange(cols); s.Tables[t.Full] = t; return t;
    }

    [Fact]
    public void Schema_compare_reports_missing_tables_columns_types_and_ignores_spacing_and_comments_in_code()
    {
        var a = new SchemaSnapshot(); var b = new SchemaSnapshot();
        Add(a, "ZnodeUser", 10, new[] { "UserId" }, C("UserId", identity: true), C("UserName", "nvarchar"), C("Phone", "nvarchar", true));
        Add(b, "ZnodeUser", 9, new[] { "UserId" }, C("UserId", identity: true), C("UserName", "varchar"), C("Extra"));
        Add(a, "OnlySrc", 1, Array.Empty<string>(), C("A"));
        Add(b, "OnlyDst", 1, Array.Empty<string>(), C("A"));
        a.Routines["dbo.p1"] = new RoutineInfo("dbo", "p1", "Stored procedure", "CREATE PROC p1 AS\n  SELECT 1 -- note");
        b.Routines["dbo.p1"] = new RoutineInfo("dbo", "p1", "Stored procedure", "create proc p1 as select 1 /* other note */");
        a.Routines["dbo.p2"] = new RoutineInfo("dbo", "p2", "Stored procedure", "CREATE PROC p2 AS SELECT 1");
        b.Routines["dbo.p2"] = new RoutineInfo("dbo", "p2", "Stored procedure", "CREATE PROC p2 AS SELECT 2");

        var d = SchemaComparer.Compare(a, b);
        Assert.Contains(d, x => x.Area == "Table" && x.Object == "dbo.OnlySrc" && x.Kind == "Missing in destination");
        Assert.Contains(d, x => x.Area == "Table" && x.Object == "dbo.OnlyDst" && x.Kind == "Only in destination");
        Assert.Contains(d, x => x.Area == "Column" && x.Object == "dbo.ZnodeUser.Phone" && x.Kind == "Missing in destination");
        Assert.Contains(d, x => x.Area == "Column" && x.Object == "dbo.ZnodeUser.Extra" && x.Kind == "Only in destination");
        Assert.Contains(d, x => x.Area == "Column" && x.Object == "dbo.ZnodeUser.UserName" && x.Kind == "Different" && x.Detail.Contains("nvarchar"));
        Assert.DoesNotContain(d, x => x.Object == "dbo.p1");                                   // same code, only spacing, comments and case differ
        Assert.Contains(d, x => x.Object == "dbo.p2" && x.Kind == "Different");
    }

    [Theory]
    [InlineData("ZnodeUser_Bak", true)]
    [InlineData("Orders_20240131", true)]
    [InlineData("tmpOrders", true)]
    [InlineData("Temp_Import", true)]
    [InlineData("ZnodeUser_old", true)]
    [InlineData("Orders_2", true)]
    [InlineData("ZnodeUser", false)]
    [InlineData("Template", false)]
    [InlineData("ZnodePimProduct", false)]
    [InlineData("Contemporary", false)]
    public void Leftover_tables_are_recognised_by_their_names(string name, bool suspect) =>
        Assert.Equal(suspect, RowCountComparer.SuspectReason("dbo." + name) is not null);

    [Fact]
    public void Cleanup_script_is_text_only_refuses_referenced_tables_and_never_commits_by_itself()
    {
        var s = new SchemaSnapshot();
        Add(s, "Parent_bak", 5, new[] { "Id" }, C("Id"));
        Add(s, "Child", 5, new[] { "Id" }, C("Id"), C("ParentId"));
        Add(s, "Tmp_Import", 7, Array.Empty<string>(), C("A"));
        s.ForeignKeys.Add(new ForeignKeyInfo("FK1", "dbo.Child", new[] { "ParentId" }, "dbo.Parent_bak", new[] { "Id" }));

        var r = CleanupScriptBuilder.Build(s, new[] { "dbo.Parent_bak", "dbo.Tmp_Import", "dbo.Nope" }, "drop", "Dest]DB");
        Assert.Contains("DROP TABLE [dbo].[Tmp_Import];", r.Script);
        Assert.DoesNotContain("DROP TABLE [dbo].[Parent_bak]", r.Script);
        Assert.Contains(r.Skipped, x => x.Contains("other tables point to it"));
        Assert.Contains(r.Skipped, x => x.Contains("not found"));
        Assert.Contains("BEGIN TRANSACTION;", r.Script);
        Assert.Contains("-- COMMIT TRANSACTION;", r.Script);                                 // commented out: a person decides
        Assert.DoesNotMatch(@"(?m)^COMMIT", r.Script);
        Assert.Contains("[Dest]]DB]", r.Script);                                               // the database name is escaped
        Assert.Contains("DELETE FROM [dbo].[Tmp_Import];", CleanupScriptBuilder.Build(s, new[] { "dbo.Tmp_Import" }, "delete", "d").Script);
    }

    private static SideData Side(bool hashKeyed, params (string[] Key, string Hash)[] rows)
    {
        var s = new SideData(); foreach (var (k, h) in rows) s.Add(k, h, hashKeyed); return s;
    }

    [Fact]
    public void Records_are_matched_by_business_key_ignoring_case_and_padding_never_by_id()
    {
        var src = Side(false, (new[] { "Alice" }, "h1"), (new[] { "Bob" }, "h2"), (new[] { "Carol" }, "h3"));
        var dst = Side(false, (new[] { "alice " }, "h1"), (new[] { "BOB" }, "CHANGED"), (new[] { "Dave" }, "h9"));
        var m = RecordMerge.Compare(src, dst, 10);
        Assert.Equal(1, m.Same); Assert.Equal(1, m.Changed); Assert.Equal(1, m.OnlyInSource); Assert.Equal(1, m.OnlyInDestination);
        Assert.Equal("Carol", Assert.Single(m.NewInSource).Parts[0]);
        Assert.Equal("Dave", Assert.Single(m.NewInDestination).Parts[0]);
        Assert.Equal("Bob", Assert.Single(m.ChangedKeys).Parts[0]);
    }

    [Fact]
    public void Children_without_a_key_of_their_own_are_told_apart_by_content_and_counted_as_a_multiset()
    {
        var src = Side(true, (new[] { "alice" }, "a"), (new[] { "alice" }, "a"), (new[] { "alice" }, "b"));
        var dst = Side(true, (new[] { "alice" }, "a"), (new[] { "alice" }, "c"));
        var m = RecordMerge.Compare(src, dst, 10);
        Assert.Equal(1, m.Same);                    // one "a" on both sides
        Assert.Equal(2, m.OnlyInSource);            // the second "a" and "b"
        Assert.Equal(1, m.OnlyInDestination);       // "c"
        Assert.Equal(0, m.Changed);                 // a content-keyed row can be new or missing, never "changed"
    }

    [Fact]
    public void Repeated_business_keys_are_counted_so_the_screen_can_warn()
    {
        var s = Side(false, (new[] { "x" }, "1"), (new[] { "X" }, "2"), (new[] { "y" }, "3"));
        Assert.Equal(1, s.DuplicateKeys); Assert.Equal(3, s.Total);
    }

    private static (SchemaSnapshot Src, SchemaSnapshot Dst) Znode()
    {
        SchemaSnapshot Make(int extra)
        {
            var s = new SchemaSnapshot();
            Add(s, "ZnodeUser", 3, new[] { "UserId" }, C("UserId", identity: true), C("UserName", "nvarchar"), C("Email", "nvarchar", true), C("PortalId", nullable: true), C("ModifiedDate", "datetime"), C("Notes", "text", true));
            Add(s, "ZnodePortal", 2, new[] { "PortalId" }, C("PortalId", identity: true), C("StoreName", "nvarchar"));
            Add(s, "ZnodeUserAddress", 3, new[] { "AddressId" }, C("AddressId", identity: true), C("UserId"), C("City", "nvarchar", true), C("Line", "nvarchar", true));
            s.ForeignKeys.Add(new ForeignKeyInfo("FK_U_P", "dbo.ZnodeUser", new[] { "PortalId" }, "dbo.ZnodePortal", new[] { "PortalId" }));
            s.ForeignKeys.Add(new ForeignKeyInfo("FK_A_U", "dbo.ZnodeUserAddress", new[] { "UserId" }, "dbo.ZnodeUser", new[] { "UserId" }));
            return s;
        }
        return (Make(0), Make(1));
    }

    [Fact]
    public void A_plan_skips_ids_identity_audit_and_unsupported_columns_and_says_why()
    {
        var (a, b) = Znode();
        var p = EntityPlanner.Plan(new EntityDef { Name = "Users", Table = "ZnodeUser", Key = new[] { "username" } }, a, b).Plan!;
        Assert.Equal(new[] { "UserName" }, p.OwnKey);                                        // the real spelling of the column is used
        Assert.Equal(new[] { "Email" }, p.Data.Select(c => c.Name).ToArray());
        Assert.Contains(p.Ignored, i => i.StartsWith("UserId") && i.Contains("identity"));
        Assert.Contains(p.Ignored, i => i.StartsWith("PortalId") && i.Contains("id of another table"));
        Assert.Contains(p.Ignored, i => i.StartsWith("ModifiedDate") && i.Contains("audit"));
        Assert.Contains(p.Ignored, i => i.StartsWith("Notes") && i.Contains("cannot be compared"));

        var all = EntityPlanner.Plan(new EntityDef { Name = "Users", Table = "ZnodeUser", Key = new[] { "UserName" }, CompareIdColumns = true, CompareAuditColumns = true }, a, b).Plan!;
        Assert.Contains(all.Data, c => c.Name == "PortalId"); Assert.Contains(all.Data, c => c.Name == "ModifiedDate");
        var ign = EntityPlanner.Plan(new EntityDef { Name = "Users", Table = "ZnodeUser", Key = new[] { "UserName" }, Ignore = new[] { "email" } }, a, b).Plan!;
        Assert.DoesNotContain(ign.Data, c => c.Name == "Email");
    }

    [Fact]
    public void A_child_is_matched_through_its_parents_business_key_and_a_wrong_name_gets_a_helpful_message()
    {
        var (a, b) = Znode();
        var def = new EntityDef { Name = "Addresses", Table = "ZnodeUserAddress", Parent = new ParentDef { Table = "ZnodeUser", Column = "UserId", Key = new[] { "UserName" } } };
        var p = EntityPlanner.Plan(def, a, b).Plan!;
        Assert.True(p.KeyIsHash); Assert.Equal("UserId", p.ParentPk); Assert.Equal("UserId", p.Fk);
        Assert.DoesNotContain(p.Data, c => c.Name == "UserId");                              // the parent's Id is never compared, the parent's UserName stands in for it
        var sql = EntitySql.Hashes(p, false, 100);
        Assert.Contains("JOIN [dbo].[ZnodeUser] p ON c.[UserId] = p.[UserId]", sql); Assert.Contains("p.[UserName]", sql); Assert.Contains("HASHBYTES('SHA2_256'", sql);

        var one = EntityPlanner.Plan(new EntityDef { Name = "Users", Table = "ZnodeUser", Key = new[] { "UserName" } }, a, b).Plan!;
        Assert.Single(one.Data);                                                             // one compared column: CONCAT must still get two arguments
        Assert.Contains("N'|')", EntitySql.HashExpr(one, one.Src));

        var wrong = EntityPlanner.Plan(new EntityDef { Name = "Users", Table = "ZnodeUser", Key = new[] { "LoginName" } }, a, b);
        Assert.Null(wrong.Plan); Assert.Contains("no column LoginName", wrong.Error); Assert.Contains("UserName", wrong.Error);
        Assert.Contains("does not exist in the destination", EntityPlanner.Plan(new EntityDef { Name = "x", Table = "ZnodeUser", Key = new[] { "UserName" } }, a, new SchemaSnapshot()).Error);
        Assert.Contains("identifies a row", EntityPlanner.Plan(new EntityDef { Name = "Users", Table = "ZnodeUser" }, a, b).Error);
        Assert.Contains("identifies the parent", EntityPlanner.Plan(new EntityDef { Name = "Addr", Table = "ZnodeUserAddress", Parent = new ParentDef { Table = "ZnodeUser", Column = "UserId" } }, a, b).Error);
    }

    [Fact]
    public void Generated_sql_uses_catalog_names_and_parameters_only()
    {
        var (a, b) = Znode();
        var p = EntityPlanner.Plan(new EntityDef { Name = "Users", Table = "ZnodeUser", Key = new[] { "UserName" } }, a, b).Plan!;
        var keys = new List<(string[], string)> { (new[] { "o'brien'; DROP TABLE x;--" }, ""), (new[] { "b" }, "") };
        var (where, ps) = EntitySql.Filter(p, false, keys);
        Assert.DoesNotContain("DROP", where); Assert.Equal(2, ps.Count); Assert.Equal("o'brien'; DROP TABLE x;--", ps[0].Value);
        Assert.Contains(" OR ", where);
    }

    [Fact]
    public void Literals_in_scripts_are_escaped_and_typed()
    {
        Assert.Equal("N'O''Brien'", SqlLiteral.Format("O'Brien", "nvarchar"));
        Assert.Equal("NULL", SqlLiteral.Format(null, "int")); Assert.Equal("1", SqlLiteral.Format(true, "bit"));
        Assert.Equal("0x0AFF", SqlLiteral.Format(new byte[] { 10, 255 }, "varbinary"));
        Assert.Equal("'2026-01-02T03:04:05.0000000'", SqlLiteral.Format(new DateTime(2026, 1, 2, 3, 4, 5), "datetime2"));
        Assert.Equal("'2026-01-02'", SqlLiteral.Format(new DateTime(2026, 1, 2), "date"));
        Assert.Equal("'2026-01-02T03:04:05.000'", SqlLiteral.Format(new DateTime(2026, 1, 2, 3, 4, 5), "datetime"));
        Assert.Equal("12.50", SqlLiteral.Format(12.50m, "decimal"));
        Assert.Equal("'" + Guid.Empty.ToString("D") + "'", SqlLiteral.Format(Guid.Empty, "uniqueidentifier"));
    }

    [Fact]
    public void The_diagram_groups_tables_into_modules_by_name_and_describes_how_they_connect()
    {
        var s = new SchemaSnapshot();
        foreach (var n in new[] { "ZnodePimProduct", "ZnodePimCategory", "ZnodePimAttribute", "ZnodePimProductAttributeValue", "ZnodeOmsOrder", "ZnodeOmsOrderLine", "ZnodeOmsOrderNote", "ZnodeUser", "ZnodeUserAddress", "ZnodeUserPortal", "ZnodeLonely" })
            Add(s, n, 1, new[] { "Id" }, C("Id"), C("Other", nullable: true));
        void Fk(string t, string r) => s.ForeignKeys.Add(new ForeignKeyInfo($"FK_{t}_{r}", "dbo." + t, new[] { "Other" }, "dbo." + r, new[] { "Id" }));
        Fk("ZnodePimProductAttributeValue", "ZnodePimProduct"); Fk("ZnodePimProductAttributeValue", "ZnodePimAttribute"); Fk("ZnodeOmsOrderLine", "ZnodeOmsOrder"); Fk("ZnodeOmsOrderNote", "ZnodeOmsOrder");
        Fk("ZnodeOmsOrderLine", "ZnodePimProduct"); Fk("ZnodeUserAddress", "ZnodeUser"); Fk("ZnodeUserPortal", "ZnodeUser"); Fk("ZnodeLonely", "ZnodeUser");

        Assert.Equal("Znode", DiagramBuilder.CommonPrefix(s.Tables.Values.Select(t => t.Name)));
        var m = DiagramBuilder.Build(s);
        Assert.Equal(11, m.Groups.Sum(g => g.Tables.Count));
        var pim = m.Groups.Single(g => g.Name == "Pim"); Assert.Equal(4, pim.Tables.Count);
        Assert.Equal("dbo.ZnodePimProduct", pim.Tables[0].Name == "dbo.ZnodePimAttribute" ? "dbo.ZnodePimProduct" : pim.Tables[0].Name);
        Assert.Contains("Core tables", pim.Description);
        var oms = m.Groups.Single(g => g.Name == "Oms"); Assert.Contains(oms.LinksTo, l => l.StartsWith("Pim"));
        Assert.Contains("Pim", oms.Description);
        Assert.Contains(m.Groups.Single(g => g.Name == "User").Tables, t => t.Name == "dbo.ZnodeLonely");   // a single table joins the module it is linked to
        Assert.Contains(m.GroupLinks, l => l.From == "Oms" && l.To == "Pim");
        Assert.Contains(pim.Tables.Single(t => t.Name == "dbo.ZnodePimProductAttributeValue").Columns, c => c.Fk);
    }

    [Fact]
    public void Module_definitions_must_name_a_business_key()
    {
        Assert.NotNull(MigrationStore.Validate(new ModuleDef { Name = "m", Entities = { new EntityDef { Table = "T" } } }));
        Assert.Null(MigrationStore.Validate(new ModuleDef { Name = "m", Entities = { new EntityDef { Table = "T", Key = new[] { "UserName" } } } }));
        Assert.Null(MigrationStore.Validate(new ModuleDef { Name = "m", Entities = { new EntityDef { Table = "C", Parent = new ParentDef { Table = "P", Column = "PId", Key = new[] { "UserName" } } } } }));
        Assert.NotNull(MigrationStore.Validate(new ModuleDef { Name = "", Entities = { new EntityDef { Table = "T", Key = new[] { "k" } } } }));
        Assert.NotNull(MigrationStore.Validate(new ModuleDef { Name = "m" }));
        Assert.All(ModulePresets.Znode(), m => Assert.Null(MigrationStore.Validate(m)));
    }

    [Fact]
    public void Only_administrators_can_reach_the_migration_pages_and_api()
    {
        foreach (var path in new[] { "/Migration", "/api/migration/compare", "/api/migration/servers" })
        {
            Assert.False(ViewerAccess.IsAllowed("GET", path), path); Assert.False(ViewerAccess.IsAllowedForOperator("POST", path), path);
            Assert.False(RoleAccess.IsAllowed(new[] { "view.monitor" }, "GET", path), path);
        }
    }
}

public sealed class MigrationDbFixture : IAsyncLifetime
{
    public string Src { get; } = "VishAiMigSrc_" + Guid.NewGuid().ToString("N")[..8];
    public string Dst { get; } = "VishAiMigDst_" + Guid.NewGuid().ToString("N")[..8];
    public string CsFor(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;

    public static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 }; await cmd.ExecuteNonQueryAsync();
    }

    private const string Schema = """
        CREATE TABLE dbo.ZnodePortal (PortalId int IDENTITY PRIMARY KEY, StoreName nvarchar(100) NOT NULL);
        CREATE TABLE dbo.ZnodeUser (UserId int IDENTITY PRIMARY KEY, UserName nvarchar(100) NOT NULL, Email nvarchar(200) NULL, PortalId int NULL REFERENCES dbo.ZnodePortal(PortalId), Credit decimal(10,2) NULL, ModifiedDate datetime NOT NULL DEFAULT GETDATE());
        CREATE TABLE dbo.ZnodeUserAddress (AddressId int IDENTITY PRIMARY KEY, UserId int NOT NULL REFERENCES dbo.ZnodeUser(UserId), City nvarchar(100) NULL, Line nvarchar(200) NULL);
        CREATE TABLE dbo.ZnodeUser_Bak (Id int, UserName nvarchar(100));
        """;

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        foreach (var db in new[] { Src, Dst }) { await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}];"); await Exec(CsFor(db), Schema); }
        await Seed();
        await Exec(CsFor(Dst), "ALTER TABLE dbo.ZnodeUser ADD Extra int NULL;");
        await Exec(CsFor(Dst), "CREATE PROCEDURE dbo.GetUser AS SELECT 1;");
    }


    /// <summary>Puts both databases back to the same known data, so every test starts from the same place whatever ran before it.</summary>
    public async Task Seed()
    {
        foreach (var db in new[] { Src, Dst })
            await Exec(CsFor(db), "DELETE dbo.ZnodeUserAddress; DELETE dbo.ZnodeUser; DELETE dbo.ZnodePortal; DELETE dbo.ZnodeUser_Bak; DBCC CHECKIDENT ('dbo.ZnodeUserAddress', RESEED, 0); DBCC CHECKIDENT ('dbo.ZnodeUser', RESEED, 0); DBCC CHECKIDENT ('dbo.ZnodePortal', RESEED, 0);");
        // the destination already has some ids taken, so the same person has a different UserId on each side
        await Exec(CsFor(Dst), "INSERT dbo.ZnodePortal (StoreName) VALUES (N'Spare'), (N'Main'); INSERT dbo.ZnodeUser (UserName, Email) VALUES (N'filler1', NULL), (N'filler2', NULL), (N'filler3', NULL);");
        await Exec(CsFor(Src), "INSERT dbo.ZnodePortal (StoreName) VALUES (N'Main');");
        await Exec(CsFor(Src), """
            DECLARE @p int = (SELECT PortalId FROM dbo.ZnodePortal WHERE StoreName = N'Main');
            INSERT dbo.ZnodeUser (UserName, Email, PortalId, Credit) VALUES (N'alice', N'alice@x.com', @p, 10.50), (N'bob', N'bob@x.com', @p, 0), (N'carol', N'O''Brien@x.com', @p, 5), (N'dave', NULL, @p, NULL);
            INSERT dbo.ZnodeUserAddress (UserId, City, Line) SELECT UserId, N'Pune', N'1 Road' FROM dbo.ZnodeUser WHERE UserName = N'alice';
            INSERT dbo.ZnodeUserAddress (UserId, City, Line) SELECT UserId, N'Delhi', N'2 Road' FROM dbo.ZnodeUser WHERE UserName = N'carol';
            INSERT dbo.ZnodeUserAddress (UserId, City, Line) SELECT UserId, N'Agra', N'3 Road' FROM dbo.ZnodeUser WHERE UserName = N'carol';
            """);
        await Exec(CsFor(Dst), """
            DECLARE @p int = (SELECT PortalId FROM dbo.ZnodePortal WHERE StoreName = N'Main');
            INSERT dbo.ZnodeUser (UserName, Email, PortalId, Credit) VALUES (N'ALICE', N'alice@x.com', @p, 10.50), (N'bob', N'bob@other.com', @p, 0), (N'zed', N'zed@x.com', @p, 1);
            INSERT dbo.ZnodeUserAddress (UserId, City, Line) SELECT UserId, N'Pune', N'1 Road' FROM dbo.ZnodeUser WHERE UserName = N'alice';
            INSERT dbo.ZnodeUser_Bak VALUES (1, N'x');
            """);
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        foreach (var db in new[] { Src, Dst }) try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];"); } catch { /* best effort */ }
    }
}

[Collection("LocalDb")]
public class MigrationLocalDbTests : IClassFixture<MigrationDbFixture>
{
    private readonly MigrationDbFixture _f;
    public MigrationLocalDbTests(MigrationDbFixture f) { _f = f; }

    private static readonly EntityDef Users = new() { Name = "Users", Table = "ZnodeUser", Key = new[] { "UserName" } };
    private static readonly EntityDef Addresses = new() { Name = "Addresses", Table = "ZnodeUserAddress", Parent = new ParentDef { Table = "ZnodeUser", Column = "UserId", Key = new[] { "UserName" } } };

    private async Task<(SqlConnection S, SqlConnection D, SchemaSnapshot SS, SchemaSnapshot DS)> Open()
    {
        await _f.Seed();
        var s = new SqlConnection(_f.CsFor(_f.Src)); await s.OpenAsync(); var d = new SqlConnection(_f.CsFor(_f.Dst)); await d.OpenAsync();
        return (s, d, await SchemaSnapshot.ReadAsync(s, true, default), await SchemaSnapshot.ReadAsync(d, true, default));
    }

    [LocalDbFact]
    public async Task Users_are_matched_by_user_name_even_though_every_user_id_differs()
    {
        var (s, d, ss, ds) = await Open(); await using var _s = s; await using var _d = d;
        var r = await MigrationRunner.CompareAsync(Users, ss, ds, s, d, default);
        Assert.Equal("ok", r.Status); Assert.True(r.Message is null, r.Message);
        Assert.Equal(4, r.SourceRows); Assert.Equal(6, r.DestinationRows);
        Assert.Equal(1, r.Same);                                                             // alice = ALICE (case-insensitive), the PortalId differs but is an id of another table so it is not compared
        Assert.Equal(1, r.Changed); Assert.Equal(2, r.OnlyInSource); Assert.Equal(4, r.OnlyInDestination);
        Assert.Equal(new[] { "bob" }, r.ChangedRecords.Select(c => c.Key[0]).ToArray());
        var diff = Assert.Single(r.ChangedRecords[0].Columns); Assert.Equal("Email", diff.Column); Assert.Equal("bob@x.com", diff.Source); Assert.Equal("bob@other.com", diff.Destination);
        Assert.Contains(r.NewInSource, k => k[0] == "carol"); Assert.Contains(r.NewInSource, k => k[0] == "dave");
        Assert.Contains(r.NewInDestination, k => k[0] == "zed");
        Assert.Contains(r.Ignored, i => i.StartsWith("ModifiedDate")); Assert.Contains(r.Ignored, i => i.StartsWith("PortalId"));
    }

    [LocalDbFact]
    public async Task Addresses_follow_their_user_by_name_so_new_ones_are_found_under_the_right_person()
    {
        var (s, d, ss, ds) = await Open(); await using var _s = s; await using var _d = d;
        var r = await MigrationRunner.CompareAsync(Addresses, ss, ds, s, d, default);
        Assert.Equal("ok", r.Status); Assert.True(r.Message is null, r.Message);
        Assert.True(r.ContentKeyed);
        Assert.Equal(1, r.Same);                                    // alice's Pune address, although AddressId and UserId differ
        Assert.Equal(2, r.OnlyInSource);                            // carol's two addresses
        Assert.All(r.NewInSource, k => Assert.Equal("carol", k[0]));
        Assert.Equal(0, r.OnlyInDestination);
    }

    [LocalDbFact]
    public async Task The_generated_insert_script_really_migrates_the_new_users_and_a_second_comparison_finds_nothing_new()
    {
        var (s, d, ss, ds) = await Open(); await using var _s = s; await using var _d = d;
        var (script, error, rows) = await MigrationRunner.ScriptAsync(Users, "insert", ss, ds, s, d, _f.Dst, default);
        Assert.Null(error); Assert.Equal(2, rows);
        Assert.Contains("O''Brien@x.com", script); Assert.DoesNotContain("UserId", script.Split("INSERT INTO")[1].Split("VALUES")[0]);   // the identity column is left to the destination
        Assert.Contains("-- COMMIT TRANSACTION;", script);
        await MigrationDbFixture.Exec(_f.CsFor(_f.Dst), script.Replace("-- COMMIT TRANSACTION;", "COMMIT TRANSACTION;"));

        var (script2, _, rows2) = await MigrationRunner.ScriptAsync(Addresses, "insert", ss, await SchemaSnapshot.ReadAsync(d, true, default), s, d, _f.Dst, default);
        Assert.Equal(2, rows2); Assert.Contains("SELECT TOP (1) pp.[UserId] FROM [dbo].[ZnodeUser] pp WHERE pp.[UserName] = N'carol'", script2);
        await MigrationDbFixture.Exec(_f.CsFor(_f.Dst), script2.Replace("-- COMMIT TRANSACTION;", "COMMIT TRANSACTION;"));

        var ds2 = await SchemaSnapshot.ReadAsync(d, true, default);
        var users = await MigrationRunner.CompareAsync(Users, ss, ds2, s, d, default);
        var addr = await MigrationRunner.CompareAsync(Addresses, ss, ds2, s, d, default);
        Assert.Equal(0, users.OnlyInSource); Assert.Equal(0, addr.OnlyInSource); Assert.Equal(3, users.Same); Assert.Equal(3, addr.Same);
        Assert.Equal(1, users.Changed);                                                      // bob's e-mail is a change, not a new row, and is untouched until someone runs the update script

        var (upd, uerr, urows) = await MigrationRunner.ScriptAsync(Users, "update", ss, ds2, s, d, _f.Dst, default);
        Assert.Null(uerr); Assert.Equal(1, urows); Assert.Contains("UPDATE c SET", upd); Assert.Contains("c.[Email] = N'bob@x.com'", upd); Assert.Contains("c.[UserName] = N'bob'", upd);
        await MigrationDbFixture.Exec(_f.CsFor(_f.Dst), upd.Replace("-- COMMIT TRANSACTION;", "COMMIT TRANSACTION;"));
        Assert.Equal(0, (await MigrationRunner.CompareAsync(Users, ss, await SchemaSnapshot.ReadAsync(d, true, default), s, d, default)).Changed);
    }

    [LocalDbFact]
    public async Task Schema_row_counts_and_leftover_tables_are_found_on_real_databases()
    {
        var (s, d, ss, ds) = await Open(); await using var _s = s; await using var _d = d;
        var diffs = SchemaComparer.Compare(ss, ds);
        Assert.Contains(diffs, x => x.Object == "dbo.ZnodeUser.Extra" && x.Kind == "Only in destination");
        Assert.Contains(diffs, x => x.Area == "Stored procedure" && x.Object == "dbo.GetUser" && x.Kind == "Only in destination");
        var rows = RowCountComparer.Compare(ss, ds, true);
        Assert.Contains(rows, r => r.Table == "dbo.ZnodeUser_Bak" && r.Suspect is not null && r.Destination == 1);
        Assert.DoesNotContain(rows, r => r.Table == "dbo.ZnodeUserAddress" && r.Suspect is not null);
        var clean = CleanupScriptBuilder.Build(ds, new[] { "dbo.ZnodeUser_Bak" }, "drop", _f.Dst);
        Assert.Contains("DROP TABLE [dbo].[ZnodeUser_Bak];", clean.Script);

        var model = DiagramBuilder.Build(ds);
        Assert.Contains(model.Groups.SelectMany(g => g.Tables), t => t.Name == "dbo.ZnodeUserAddress" && t.Columns.Any(c => c.Fk));
        Assert.Contains(model.Groups.SelectMany(g => g.Relations), r => r.From == "dbo.ZnodeUserAddress" && r.To == "dbo.ZnodeUser");
    }

    [LocalDbFact]
    public async Task A_wrong_column_in_a_module_skips_that_table_and_lists_the_real_columns()
    {
        var (s, d, ss, ds) = await Open(); await using var _s = s; await using var _d = d;
        var r = await MigrationRunner.CompareAsync(new EntityDef { Name = "Users", Table = "ZnodeUser", Key = new[] { "LoginName" } }, ss, ds, s, d, default);
        Assert.Equal("skipped", r.Status); Assert.Contains("UserName", r.Message);
    }
}
