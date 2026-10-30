using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Insights;

/// <summary>A unique index, unique constraint or primary key, as read from the catalog.</summary>
public sealed record UniqueKeyInfo(string Schema, string Table, string Name, List<string> Columns, bool IsPrimary, bool Filtered, bool Disabled)
{
    public string TableFullName => $"{Schema}.{Table}";
    /// <summary>The server really prevents duplicates only for an enabled key without a filter.</summary>
    public bool Enforced => !Disabled && !Filtered;
}

/// <summary>A decision a person made about repeats: this column may repeat, this table is not checked, or this is the real key.</summary>
public sealed record KeyHint(string Table, string? Column, string Mode, List<string> KeyColumns);

public enum DupKind { Unique, EnforcedByKey, ScopedBy, InactiveOnly, TrueDuplicate, DeclaredKeyViolated, DisabledKeyViolated }

/// <summary>The answer for one repeating column, and the steps that led to it (shown to the DBA so the reasoning can be checked).</summary>
public sealed record DupVerdict(DupKind Kind, long Groups, long ExtraRows, IReadOnlyList<string> KeyColumns, string? StateFilter, IReadOnlyList<string> Tried, string? KeyName = null);

/// <summary>
/// The rules that decide whether a repeated value is a problem. A value repeating in one column is only a duplicate when nothing else in the table makes the rows different:
/// a SKU repeated across price lists is a different row for each price list, so (Sku, PriceListId) is the real key and nothing is wrong.
/// Pure and unit-tested; the SQL that counts repeats is supplied by the caller.
/// </summary>
public static class DuplicatePlanner
{
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    private static readonly Regex StrongKey = new(@"(sku|email|emailaddress|username|loginname|userlogin|externalid|externalkey|barcode|upc|ean|isbn|guid|uuid|slug|partnumber|partno|mpn|serialno|serialnumber|apikey|token|ssn|vin|ordernumber|invoicenumber|referencenumber|referenceno|accountnumber|(order|invoice|account|reference|ticket|case|document|customer|member|employee|po)(number|no|num))$", O, Limit);
    private static readonly Regex NumberKey = new(@"^(number|no|num)$", O, Limit);
    private static readonly Regex CodeKey = new(@"code$", O, Limit);
    private static readonly Regex LookupTable = new(@"(type|status|category|brand|role|group|tag|attribute|family|catalog|portal|store|currency|country|state|unit|tax|method|provider|setting|template|profile)s?$", O, Limit);
    private static readonly Regex NumericKeyName = new(@"(sku|number|barcode|upc|ean|isbn|externalid|partno|serialno)", O, Limit);
    private static readonly Regex ScopeName = new(@"(locale|culture|language|portal|store|site|catalog|pricelist|currency|tenant|company|organization|org|account|warehouse|region|country|channel|brand|tier|segment|profile|version|revision|environment|domain|customer|vendor|supplier|category|parent|group|scope|context|season|period|type)(id|code|key)?$", O, Limit);
    private static readonly Regex Temporal = new(@"^((start|begin|from|effective|valid)(date|time|on|from)?|effectivefrom|validfrom|startdate|fromdate|activedate|versionid|revisionid)$", O, Limit);
    private static readonly Regex Audit = new(@"^(created|modified|updated|inserted|changed|deleted)(by|date|on|at|utc|time|datetime)?$|rowversion|timestamp$|^(lastmodified|lastupdated|row_?guid|rowversion)", O, Limit);
    private static readonly Regex GenericPk = new(@"^(id|name|code|key|type|value|status|version|sequence|description)$", O, Limit);

    private static string Base(string type) { var i = type.IndexOf('('); return (i < 0 ? type : type[..i]).Trim().ToLowerInvariant(); }
    private static int Length(string type) { var m = Regex.Match(type, @"\((\w+)"); if (!m.Success) return 0; return m.Groups[1].Value == "max" ? -1 : int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); }
    private static readonly string[] Strings = { "varchar", "nvarchar", "char", "nchar" };
    private static readonly string[] Nums = { "int", "bigint", "smallint", "tinyint", "decimal", "numeric", "money", "smallmoney", "bit", "float", "real", "date", "datetime", "datetime2", "smalldatetime", "datetimeoffset", "time", "uniqueidentifier" };

    /// <summary>A column SQL Server can GROUP BY cheaply: not a LOB, not (max), not xml/image/text.</summary>
    public static bool Groupable(ColumnInfo c)
    {
        var b = Base(c.Type);
        if (Strings.Contains(b)) { var len = Length(c.Type); return len != -1 && len <= 900; }
        return Nums.Contains(b);
    }

    public static bool IsAudit(string column) => Audit.IsMatch(column);

    /// <summary>Whether a column looks like a business key, and how strongly. Weak keys (a bare "Name") are only reported as information.</summary>
    public static (bool Candidate, bool Strong) KeyLike(TableInfo t, ColumnInfo c)
    {
        if (c.IsPrimaryKey || c.IsIdentity || !Groupable(c)) return (false, false);
        var b = Base(c.Type); var isString = Strings.Contains(b) || b == "uniqueidentifier";
        var name = c.Name;
        if (!isString && !(NumericKeyName.IsMatch(name) && (b is "int" or "bigint" or "decimal" or "numeric"))) return (false, false);
        if (StrongKey.IsMatch(name) || (NumberKey.IsMatch(name) && isString)) return (true, true);
        if (string.Equals(name, "Code", StringComparison.OrdinalIgnoreCase)) return (true, true);
        if (CodeKey.IsMatch(name) && name.Length > 4)
        {
            // CatalogCode in ZnodePimCatalog is that table's own code; CountryCode in an address table is a classification that is meant to repeat
            var prefix = name[..^4].TrimEnd('_');
            if (prefix.Length >= 3 && t.Name.Contains(prefix, StringComparison.OrdinalIgnoreCase)) return (true, true);
            return (false, false);
        }
        if (string.Equals(name, "Name", StringComparison.OrdinalIgnoreCase) && LookupTable.IsMatch(t.Name)) return (true, false);
        return (false, false);
    }

    /// <summary>
    /// The other columns that can make rows with the same value different: declared foreign keys first, then columns named like another table's key, then well-known scope names
    /// (store, catalog, price list, locale, version) and effective-date columns.
    /// </summary>
    public static List<string> ScopeColumns(TableInfo t, ColumnInfo candidate, IEnumerable<ForeignKeyInfo> foreignKeys, IEnumerable<TableInfo> allTables, int max = 8)
    {
        var result = new List<string>();
        bool Ok(ColumnInfo c) => !string.Equals(c.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) && !c.IsPrimaryKey && !c.IsIdentity && Groupable(c) && !Audit.IsMatch(c.Name);
        void Add(ColumnInfo c) { if (Ok(c) && !result.Contains(c.Name, StringComparer.OrdinalIgnoreCase)) result.Add(c.Name); }

        foreach (var fk in foreignKeys.Where(f => string.Equals(f.ChildSchema, t.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(f.ChildTable, t.Name, StringComparison.OrdinalIgnoreCase)))
            foreach (var col in fk.ChildColumns) { var c = t.Columns.FirstOrDefault(x => string.Equals(x.Name, col, StringComparison.OrdinalIgnoreCase)); if (c is not null) Add(c); }

        var otherPks = allTables.Where(o => !ReferenceEquals(o, t)).Select(o => o.Columns.Where(x => x.IsPrimaryKey).ToList()).Where(p => p.Count == 1 && p[0].Name.Length >= 5 && !GenericPk.IsMatch(p[0].Name))
                                .Select(p => p[0].Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in t.Columns.Where(c => otherPks.Contains(c.Name))) Add(c);
        foreach (var c in t.Columns.Where(c => ScopeName.IsMatch(c.Name) && !c.Name.EndsWith("By", StringComparison.OrdinalIgnoreCase))) Add(c);
        foreach (var c in t.Columns.Where(c => Temporal.IsMatch(c.Name))) Add(c);
        return result.Take(max).ToList();
    }

    /// <summary>Predicates that keep only live rows (not deleted, not inactive, not archived), for tables that soft-delete.</summary>
    public static List<(string Column, string Predicate)> StateFilters(TableInfo t)
    {
        var list = new List<(string, string)>();
        foreach (var c in t.Columns)
        {
            var q = SqlIdent.Quote(c.Name); var b = Base(c.Type);
            if (b is "bit" or "tinyint" or "int" or "smallint")
            {
                if (Regex.IsMatch(c.Name, @"^(is)?(deleted|archived|obsolete|removed|retired|hidden)$", O, Limit)) list.Add((c.Name, $"ISNULL({q}, 0) = 0"));
                else if (Regex.IsMatch(c.Name, @"^(is)?(active|enabled|current|latest|live|published)$", O, Limit)) list.Add((c.Name, $"ISNULL({q}, 1) = 1"));
            }
            else if (b.StartsWith("date") && Regex.IsMatch(c.Name, @"^(deleted|removed|archived|retired|disabled)(date|on|at|utc|time|datetime)?$", O, Limit)) list.Add((c.Name, $"{q} IS NULL"));
        }
        return list;
    }

    /// <summary>A table that only links other tables: two or more foreign-key columns and little else.</summary>
    public static List<string>? AssociationColumns(TableInfo t, IEnumerable<ForeignKeyInfo> foreignKeys)
    {
        var fkCols = foreignKeys.Where(f => string.Equals(f.ChildSchema, t.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(f.ChildTable, t.Name, StringComparison.OrdinalIgnoreCase))
                                .SelectMany(f => f.ChildColumns).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (fkCols.Count < 2 || fkCols.Count > 6) return null;
        var payload = t.Columns.Where(c => !c.IsPrimaryKey && !c.IsIdentity && !fkCols.Contains(c.Name, StringComparer.OrdinalIgnoreCase) && !Audit.IsMatch(c.Name)).ToList();
        if (payload.Count > 2) return null;
        var cols = t.Columns.Where(c => fkCols.Contains(c.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        return cols.All(Groupable) ? cols.Select(c => c.Name).ToList() : null;
    }

    /// <summary>Every column except the identity key, row-version stamps and LOBs, for the exact-copy check.</summary>
    public static List<string> CompareColumns(TableInfo t) =>
        t.Columns.Where(c => !c.IsIdentity && Groupable(c) && !Regex.IsMatch(c.Name, @"rowversion|^timestamp$", O, Limit) && !(c.IsPrimaryKey && !t.Columns.Any(x => x.IsIdentity))).Select(c => c.Name).ToList();

    /// <summary>
    /// Decides one repeating column. <paramref name="count"/> returns (groups that repeat, extra rows) for a set of key columns and an optional row filter.
    /// Order: is it unique? covered by a key that includes other columns? unique once a related column is added? only repeated among deleted/inactive rows? else a real duplicate.
    /// </summary>
    public static async Task<DupVerdict> DecideAsync(string column, IReadOnlyList<string> scope, IReadOnlyList<(string Column, string Predicate)> states, IReadOnlyList<UniqueKeyInfo> keys,
        Func<IReadOnlyList<string>, string?, Task<(long Groups, long Extra)>> count)
    {
        var tried = new List<string>();
        var (g0, e0) = await count(new[] { column }, null);
        if (g0 == 0) return new DupVerdict(DupKind.Unique, 0, 0, new[] { column }, null, tried);
        tried.Add($"{column} alone repeats in {g0:N0} place(s)");

        // a unique key that includes this column and others: the repeat is by design (and the server guarantees the combination)
        var enforced = keys.Where(k => k.Enforced && k.Columns.Contains(column, StringComparer.OrdinalIgnoreCase) && k.Columns.Count > 1).OrderBy(k => k.Columns.Count).FirstOrDefault();
        if (enforced is not null) return new DupVerdict(DupKind.EnforcedByKey, g0, e0, enforced.Columns, null, tried, enforced.Name);

        // a key on this column alone that the server is not enforcing (disabled, or limited by a filter) while the data breaks it
        var weakKey = keys.FirstOrDefault(k => !k.Enforced && k.Columns.Count == 1 && string.Equals(k.Columns[0], column, StringComparison.OrdinalIgnoreCase));
        if (weakKey is not null && !weakKey.Filtered) return new DupVerdict(DupKind.DisabledKeyViolated, g0, e0, new[] { column }, null, tried, weakKey.Name);

        // does adding one related column make every row different?
        var singles = new List<(string Col, long Groups)>();
        foreach (var s in scope)
        {
            var (g, _) = await count(new[] { column, s }, null);
            tried.Add($"{column} + {s}: {(g == 0 ? "no repeats" : $"still repeats in {g:N0} place(s)")}");
            if (g == 0) return new DupVerdict(DupKind.ScopedBy, g0, e0, new[] { column, s }, null, tried);
            singles.Add((s, g));
        }
        // two related columns together
        var top = singles.OrderBy(x => x.Groups).Take(5).Select(x => x.Col).ToList();
        for (var i = 0; i < top.Count; i++)
            for (var j = i + 1; j < top.Count; j++)
            {
                var (g, _) = await count(new[] { column, top[i], top[j] }, null);
                tried.Add($"{column} + {top[i]} + {top[j]}: {(g == 0 ? "no repeats" : $"still repeats in {g:N0} place(s)")}");
                if (g == 0) return new DupVerdict(DupKind.ScopedBy, g0, e0, new[] { column, top[i], top[j] }, null, tried);
            }
        // every related column together
        var all = new[] { column }.Concat(scope).ToArray();
        long gAll = g0, eAll = e0;
        if (scope.Count > 0)
        {
            (gAll, eAll) = await count(all, null);
            if (scope.Count > 2)
            {
                tried.Add($"{column} + all {scope.Count} related columns: {(gAll == 0 ? "no repeats" : $"still repeats in {gAll:N0} place(s)")}");
                if (gAll == 0) return new DupVerdict(DupKind.ScopedBy, g0, e0, all, null, tried);
            }
        }

        // repeated only among rows that are marked deleted / inactive: history, not a defect
        foreach (var (col, predicate) in states)
        {
            var (g, _) = await count(all, predicate);
            tried.Add($"only rows where {col} marks them live: {(g == 0 ? "no repeats" : $"still repeats in {g:N0} place(s)")}");
            if (g == 0) return new DupVerdict(DupKind.InactiveOnly, g0, e0, all, predicate, tried);
        }
        return new DupVerdict(DupKind.TrueDuplicate, gAll, eAll, all, null, tried);
    }
}

/// <summary>Runs the duplicate checks of one database through the planner above and turns the verdicts into findings.</summary>
public sealed class DuplicateAnalyzer
{
    private readonly Func<string, CancellationToken, Task<List<ResultSetDto>>> _query;
    private readonly long _capRows;
    private const int MaxInfoFindings = 40;
    public DuplicateAnalyzer(Func<string, CancellationToken, Task<List<ResultSetDto>>> query, long capRows) { _query = query; _capRows = Math.Max(10_000, capRows); }

    private static string Cols(IEnumerable<string> c) => string.Join(", ", c.Select(SqlIdent.Quote));
    private static string Joined(IEnumerable<string> c) => string.Join(" + ", c);

    private static string Source2(TableInfo t, long cap) => t.Rows > cap ? $"(SELECT TOP ({cap}) * FROM {t.Quoted} WITH (NOLOCK)) AS src" : $"{t.Quoted} AS src WITH (NOLOCK)";

    private static string NonEmpty(ColumnInfo? c)
    {
        if (c is null) return "1 = 1";
        var q = SqlIdent.Quote(c.Name);
        return Strings.Contains(Base(c.Type)) ? $"{q} IS NOT NULL AND {q} <> N''" : $"{q} IS NOT NULL";
    }
    private static readonly string[] Strings = { "varchar", "nvarchar", "char", "nchar" };
    private static string Base(string type) { var i = type.IndexOf('('); return (i < 0 ? type : type[..i]).Trim().ToLowerInvariant(); }

    private async Task<(long Groups, long Extra)> CountAsync(TableInfo t, ColumnInfo? keyColumn, IReadOnlyList<string> cols, string? filter, CancellationToken ct)
    {
        var where = NonEmpty(keyColumn) + (filter is null ? "" : " AND " + filter);
        var sets = await _query($"SELECT COUNT_BIG(*), ISNULL(SUM(g.c - 1), 0) FROM (SELECT COUNT_BIG(*) AS c FROM {Source2(t, _capRows)} WHERE {where} GROUP BY {Cols(cols)} HAVING COUNT_BIG(*) > 1) g;", ct);
        var r = sets[0].Rows[0];
        return (Convert.ToInt64(r[0] ?? 0L, CultureInfo.InvariantCulture), Convert.ToInt64(r[1] ?? 0L, CultureInfo.InvariantCulture));
    }

    private static string InspectSql(TableInfo t, ColumnInfo? keyColumn, IReadOnlyList<string> cols, string? filter) =>
        $"SELECT TOP (100) {Cols(cols)}, COUNT_BIG(*) AS copies FROM {t.Quoted} WITH (NOLOCK) WHERE {NonEmpty(keyColumn)}{(filter is null ? "" : " AND " + filter)} GROUP BY {Cols(cols)} HAVING COUNT_BIG(*) > 1 ORDER BY COUNT_BIG(*) DESC;";

    public async Task AnalyzeAsync(SchemaSnapshot schema, IReadOnlyList<UniqueKeyInfo> uniqueKeys, IReadOnlyList<KeyHint> hints, IEnumerable<TableInfo> tables,
        Action<QualityFinding> add, QualityReport report, Action<TableInfo>? onTable, CancellationToken ct)
    {
        var byTable = uniqueKeys.GroupBy(k => k.TableFullName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var explained = new List<string>(); var info = 0; var skipped = 0;
        void AddInfo(QualityFinding f) { if (++info <= MaxInfoFindings) add(f); else skipped++; }

        foreach (var t in tables)
        {
            ct.ThrowIfCancellationRequested();
            if (t.Rows < 2) continue;
            onTable?.Invoke(t);
            var keys = byTable.GetValueOrDefault(t.FullName) ?? new List<UniqueKeyInfo>();
            var tableHints = hints.Where(h => string.Equals(h.Table, t.FullName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (tableHints.Any(h => h.Mode == "ignore" && h.Column is null)) continue;
            var states = DuplicatePlanner.StateFilters(t);
            var sampleNote = t.Rows > _capRows ? $" (first {_capRows:N0} of ~{t.Rows:N0} rows)" : "";
            var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                // 1. a key the DBA declared: the data must obey it
                foreach (var h in tableHints.Where(h => h.Mode == "key" && h.KeyColumns.Count > 0))
                {
                    var cols = h.KeyColumns.Where(c => t.Columns.Any(x => string.Equals(x.Name, c, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (cols.Count != h.KeyColumns.Count) { report.Notes.Add($"The key you declared on {t.FullName} ({string.Join(", ", h.KeyColumns)}) names a column that no longer exists."); continue; }
                    foreach (var c in cols) handled.Add(c);
                    var (g, extra) = await CountAsync(t, null, cols, null, ct);
                    if (g > 0)
                        add(new QualityFinding
                        {
                            Category = "uniqueness", Severity = "crit", Table = t.FullName, Column = cols[0], Count = extra, Total = t.Rows,
                            Title = $"{extra:N0} row(s) of {t.FullName} break the key you declared ({string.Join(", ", cols)})",
                            Detail = $"You told the engine that ({string.Join(", ", cols)}) identifies a row. {g:N0} combination(s) appear more than once{sampleNote}.",
                            Sql = InspectSql(t, null, cols, null), Suggestion = "Merge or remove the extra rows, then add a UNIQUE index on these columns so it cannot happen again."
                        });
                }

                // 2. columns that look like business keys
                foreach (var c in t.Columns)
                {
                    ct.ThrowIfCancellationRequested();
                    if (handled.Contains(c.Name)) continue;
                    var (cand, strong) = DuplicatePlanner.KeyLike(t, c); if (!cand) continue;
                    if (tableHints.Any(h => h.Mode == "ignore" && string.Equals(h.Column, c.Name, StringComparison.OrdinalIgnoreCase))) continue;
                    if (keys.Any(k => k.Enforced && k.Columns.Count == 1 && string.Equals(k.Columns[0], c.Name, StringComparison.OrdinalIgnoreCase))) continue;   // the server already guarantees it

                    var scope = DuplicatePlanner.ScopeColumns(t, c, schema.ForeignKeys, schema.Tables);
                    var v = await DuplicatePlanner.DecideAsync(c.Name, scope, states, keys, (cols, filter) => CountAsync(t, c, cols, filter, ct));
                    var reasoning = v.Tried.Count > 0 ? " How it was checked: " + string.Join("; ", v.Tried.Take(8)) + (v.Tried.Count > 8 ? "; …" : "") + "." : "";

                    switch (v.Kind)
                    {
                        case DupKind.Unique: break;
                        case DupKind.EnforcedByKey:
                            explained.Add($"{t.FullName}.{c.Name} repeats by design: key {v.KeyName} makes ({string.Join(", ", v.KeyColumns)}) unique");
                            break;
                        case DupKind.ScopedBy:
                            AddInfo(new QualityFinding
                            {
                                Category = "uniqueness", Severity = "info", Table = t.FullName, Column = c.Name, Count = v.Groups, Total = t.Rows,
                                Title = $"{t.FullName}.{c.Name} repeats, but is unique per {Joined(v.KeyColumns.Skip(1))}: not a duplicate",
                                Detail = $"The same {c.Name} appears in {v.Groups:N0} place(s){sampleNote}, yet no two rows share ({string.Join(", ", v.KeyColumns)}). So {c.Name} is not the key on its own; {string.Join(" + ", v.KeyColumns)} is." + reasoning,
                                Sql = InspectSql(t, c, new[] { c.Name }, null),
                                Suggestion = $"Nothing to fix in the data. To make the database enforce it: CREATE UNIQUE INDEX UX_{t.Name}_{string.Join("_", v.KeyColumns)} ON {t.Quoted} ({Cols(v.KeyColumns)});"
                            });
                            break;
                        case DupKind.InactiveOnly:
                            AddInfo(new QualityFinding
                            {
                                Category = "uniqueness", Severity = "info", Table = t.FullName, Column = c.Name, Count = v.Groups, Total = t.Rows,
                                Title = $"{t.FullName}.{c.Name} repeats only among deleted or inactive rows",
                                Detail = $"Among live rows ({string.Join(" + ", v.KeyColumns)}) never repeats; the repeats are old or removed rows{sampleNote}. That is normal history." + reasoning,
                                Sql = InspectSql(t, c, new[] { c.Name }, null),
                                Suggestion = $"If it must stay unique among live rows, use a filtered unique index: CREATE UNIQUE INDEX UX_{t.Name}_{c.Name}_live ON {t.Quoted} ({Cols(v.KeyColumns)}) WHERE {v.StateFilter};"
                            });
                            break;
                        case DupKind.DisabledKeyViolated:
                            add(new QualityFinding
                            {
                                Category = "uniqueness", Severity = "crit", Table = t.FullName, Column = c.Name, Count = v.ExtraRows, Total = t.Rows,
                                Title = $"{v.ExtraRows:N0} duplicate value(s) in {t.FullName}.{c.Name}, which has a unique key that is switched off",
                                Detail = $"{v.KeyName} is declared UNIQUE on {c.Name} but is disabled, so the server no longer prevents repeats and {v.Groups:N0} value(s) now appear more than once{sampleNote}.",
                                Sql = InspectSql(t, c, new[] { c.Name }, null), Suggestion = "Merge or remove the duplicates, then rebuild the index (ALTER INDEX ... REBUILD) to enforce it again."
                            });
                            break;
                        default:
                            await AddTrueDuplicateAsync(t, c, strong, v, scope, sampleNote, reasoning, add, report, ct);
                            break;
                    }
                }

                // 3. link tables: the same pair linked twice
                var linkReported = false;
                var assoc = DuplicatePlanner.AssociationColumns(t, schema.ForeignKeys);
                if (assoc is not null && !keys.Any(k => k.Enforced && assoc.All(a => k.Columns.Contains(a, StringComparer.OrdinalIgnoreCase)))
                    && !tableHints.Any(h => h.Mode == "ignore"))
                {
                    var (g, extra) = await CountAsync(t, null, assoc, null, ct);
                    if (g > 0)
                    {
                        linkReported = true;
                        add(new QualityFinding
                        {
                            Category = "uniqueness", Severity = "warn", Table = t.FullName, Count = extra, Total = t.Rows,
                            Title = $"{extra:N0} repeated link(s) in {t.FullName}: the same ({string.Join(", ", assoc)}) is linked more than once",
                            Detail = $"{t.Name} only links other tables, and {g:N0} combination(s) of ({string.Join(", ", assoc)}) appear more than once{sampleNote}. A link should exist once.",
                            Sql = InspectSql(t, null, assoc, null), Suggestion = $"Remove the extra links, then CREATE UNIQUE INDEX UX_{t.Name}_Link ON {t.Quoted} ({Cols(assoc)});"
                        });
                    }
                }

                // 4. rows that are copies of each other in every column that matters (only when nothing can stop it)
                var compare = DuplicatePlanner.CompareColumns(t);
                var hasUniqueBusinessKey = keys.Any(k => k.Enforced && !k.Columns.All(col => t.Columns.Any(x => x.IsIdentity && string.Equals(x.Name, col, StringComparison.OrdinalIgnoreCase))));
                if (!linkReported && !hasUniqueBusinessKey && compare.Count >= 3 && compare.Count <= 40 && !tableHints.Any(h => h.Mode == "ignore") && t.Rows <= _capRows)
                {
                    var (g, extra) = await CountAsync(t, null, compare, null, ct);
                    if (g > 0)
                        add(new QualityFinding
                        {
                            Category = "uniqueness", Severity = extra >= 25 && extra * 20 >= t.Rows ? "crit" : "warn", Table = t.FullName, Count = extra, Total = t.Rows,
                            Title = $"{extra:N0} row(s) of {t.FullName} are exact copies of another row",
                            Detail = $"{g:N0} group(s) of rows hold identical values in all {compare.Count} data columns (only the identity key is ignored){sampleNote}. Nothing in the table can tell a copy from the original.",
                            Sql = InspectSql(t, null, compare, null), Suggestion = "Keep one row of each group and delete the rest (review first), then add a unique constraint on the columns that identify a row."
                        });
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw; }
            catch (SqlException ex) { report.Notes.Add($"Duplicate check of {t.FullName} skipped: {MonitorService.FriendlyError(ex)}"); }
        }

        if (explained.Count > 0)
            AddInfo(new QualityFinding
            {
                Category = "uniqueness", Severity = "info", Count = explained.Count,
                Title = $"{explained.Count} column(s) repeat by design (a unique key covers them together with other columns)",
                Detail = string.Join("; ", explained.Take(25)) + (explained.Count > 25 ? "; …" : "") + ". The server guarantees these combinations, so the repeats are not duplicates.",
                Suggestion = "Nothing to fix."
            });
        if (skipped > 0) report.Notes.Add($"{skipped} more 'repeats by design' notes were left out to keep the report short.");
    }

    private async Task AddTrueDuplicateAsync(TableInfo t, ColumnInfo c, bool strong, DupVerdict v, List<string> scope, string sampleNote, string reasoning, Action<QualityFinding> add, QualityReport report, CancellationToken ct)
    {
        // which other columns differ inside the repeating groups: same price list and SKU but a different price is a conflict, not just a copy
        var differing = new List<string>();
        try
        {
            var others = t.Columns.Where(x => !v.KeyColumns.Contains(x.Name, StringComparer.OrdinalIgnoreCase) && !x.IsIdentity && !x.IsPrimaryKey && DuplicatePlanner.Groupable(x) && !DuplicatePlanner.IsAudit(x.Name)).Take(25).ToList();
            if (others.Count > 0)
            {
                var join = string.Join(" AND ", v.KeyColumns.Select(k => { var q = SqlIdent.Quote(k); return $"(t.{q} = g.{q} OR (t.{q} IS NULL AND g.{q} IS NULL))"; }));
                var sql = $"WITH g AS (SELECT TOP (5) {Cols(v.KeyColumns)} FROM {Source2(t, _capRows)} WHERE {NonEmpty(c)} GROUP BY {Cols(v.KeyColumns)} HAVING COUNT_BIG(*) > 1 ORDER BY COUNT_BIG(*) DESC) " +
                          $"SELECT {string.Join(", ", others.Select((o, i) => $"MAX(d{i}) AS m{i}"))} FROM (SELECT {string.Join(", ", others.Select((o, i) => $"COUNT(DISTINCT t.{SqlIdent.Quote(o.Name)}) AS d{i}"))} FROM {t.Quoted} AS t WITH (NOLOCK) JOIN g ON {join} GROUP BY {string.Join(", ", v.KeyColumns.Select(k => "t." + SqlIdent.Quote(k)))}) x;";
                var sets = await _query(sql, ct);
                var row = sets[0].Rows.FirstOrDefault();
                if (row is not null) for (var i = 0; i < others.Count; i++) if (Convert.ToInt64(row[i] ?? 0L, CultureInfo.InvariantCulture) > 1) differing.Add(others[i].Name);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw; }
        catch (SqlException) { /* the explanation is a bonus; the duplicate itself is already proven */ }

        var keyText = v.KeyColumns.Count > 1 ? $"({string.Join(", ", v.KeyColumns)})" : c.Name;
        var checkedScope = scope.Count > 0 ? $" It was also checked together with the related columns {string.Join(", ", scope)}: the repeats do not go away." : " The table has no other column that could make the rows different.";
        var kind = differing.Count > 0 ? $"Rows with the same {keyText} disagree on {string.Join(", ", differing.Take(6))}, so one of them is wrong." : $"Rows with the same {keyText} are identical in every other column: plain copies.";
        var ratio = t.Rows > 0 ? v.ExtraRows * 100.0 / t.Rows : 0;
        add(new QualityFinding
        {
            Category = "uniqueness", Severity = !strong ? "info" : v.ExtraRows >= 25 && ratio >= 10 ? "crit" : "warn", Table = t.FullName, Column = c.Name, Count = v.ExtraRows, Total = t.Rows,
            Title = $"{v.ExtraRows:N0} duplicate row(s) in {t.FullName}: {keyText} repeats" + (differing.Count > 0 ? " with conflicting values" : ""),
            Detail = $"{c.Name} repeats in {v.Groups:N0} place(s){sampleNote}.{checkedScope} {kind}" + reasoning,
            Sql = InspectSql(t, c, v.KeyColumns, null),
            Suggestion = $"Decide which row is right, remove the others, then CREATE UNIQUE INDEX UX_{t.Name}_{string.Join("_", v.KeyColumns)} ON {t.Quoted} ({Cols(v.KeyColumns)}). If this repeat is legitimate, declare the real key or ignore the column so the next scan stops reporting it."
        });
    }
}
