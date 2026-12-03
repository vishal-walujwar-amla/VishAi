using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Claims;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.ZnodeUpgrade;

/// <summary>Names and small text helpers of the ZnodeUpgrade module.</summary>
public static class ZupText
{
    public const string Table = "ZnodeMultifront";
    public const string AppName = "VishAi ZnodeUpgrade";
    public const string LockResource = "VishAi_ZnodeUpgrade";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    public static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private static readonly Regex Secrets = new(@"(?i)\b(password|pwd|user id|uid|accountkey|sharedaccesskey|access token)\s*=\s*[^;'""\s]+", RegexOptions.Compiled);

    /// <summary>SQL errors and messages as stored and shown: no connection-string secrets, bounded length.</summary>
    public static string Sanitize(string? text, int max = 1800)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = Secrets.Replace(text, m => m.Groups[1].Value + "=***");
        return s.Length > max ? s[..max] + "…" : s;
    }

    public static string Clip(string? text, int max) => string.IsNullOrEmpty(text) ? "" : text.Length > max ? text[..max] + "…" : text;
}

public sealed class ZupException : Exception { public ZupException(string message) : base(message) { } }

/// <summary>The latest ZnodeMultifront record, the column that decided "latest" and the exact query that read it.</summary>
public sealed record ZupVersionInfo(string? VersionName, string? Descriptions, string? OrderedBy = null, string? Query = null);

/// <summary>
/// Reads the database version with exactly the query the Znode team uses (ORDER BY 1 = VersionName, as text, highest first).
/// The query is never replaced by another one; when it cannot run the reason is reported, never a guess.
/// </summary>
public static class ZupVersion
{
    /// <summary>The query for the latest record: ordered by the table's own row order (its identity / ZnodeMultifrontId), never by VersionName text.</summary>
    public static string QueryFor(string orderColumn) => $"SELECT TOP (1) VersionName, Descriptions\nFROM ZnodeMultifront\nORDER BY {ZupText.Quote(orderColumn)} DESC;";

    /// <summary>
    /// Which column says "inserted last": ZnodeMultifrontId, else the identity column, else CreatedDate / ModifiedDate. VersionName text order is
    /// not used (as text "Znode_9_9" sorts after "Znode_9_10", so ORDER BY VersionName returned an old record).
    /// </summary>
    public static string? PickOrderColumn(IReadOnlyCollection<(string Name, bool Identity)> columns)
    {
        string? Find(Func<(string Name, bool Identity), bool> f) => columns.Where(f).Select(c => c.Name).FirstOrDefault();
        return Find(c => c.Name.Equals("ZnodeMultifrontId", StringComparison.OrdinalIgnoreCase)) ?? Find(c => c.Identity)
            ?? Find(c => c.Name.Equals("CreatedDate", StringComparison.OrdinalIgnoreCase)) ?? Find(c => c.Name.Equals("ModifiedDate", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<ZupVersionInfo> ReadAsync(SqlConnection c, CancellationToken ct)
    {
        try
        {
            var cols = new List<(string, bool)>();
            await using (var meta = new SqlCommand("SELECT c.name, c.is_identity FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'ZnodeMultifront')", c) { CommandTimeout = 30 })
            await using (var mr = await meta.ExecuteReaderAsync(ct))
                while (await mr.ReadAsync(ct)) cols.Add((mr.GetString(0), mr.GetBoolean(1)));
            if (cols.Count == 0) throw new ZupException("Table ZnodeMultifront was not found in this database (is it a Znode database?).");
            var order = PickOrderColumn(cols) ?? throw new ZupException("ZnodeMultifront has no ZnodeMultifrontId, identity or CreatedDate column, so the latest record cannot be told apart.");
            var query = QueryFor(order);
            await using var cmd = new SqlCommand(query, c) { CommandTimeout = 60 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ZupException("ZnodeMultifront has no record, so the version cannot be read.");
            return new ZupVersionInfo(Text(r.GetValue(0)), Text(r.GetValue(1)), order, query);
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new ZupException("Table ZnodeMultifront was not found in this database (is it a Znode database?)."); }
        catch (SqlException ex) when (ex.Number == 207) { throw new ZupException("ZnodeMultifront does not have the columns VersionName and Descriptions: " + ZupText.Sanitize(ex.Message, 300)); }
        catch (SqlException ex) when (ex.Number == 229 || ex.Number == 297) { throw new ZupException("The login may not read ZnodeMultifront: " + ZupText.Sanitize(ex.Message, 300)); }
    }

    private static string? Text(object v) => v is DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();

    /// <summary>Two VersionName values name the same version (trimmed, case-insensitive). An empty value never matches.</summary>
    /// <summary>A version a script records, or null when there is none: an empty or blank value never becomes a checkpoint.</summary>
    public static string? Known(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    public static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    public static string Show(string? v) => string.IsNullOrWhiteSpace(v) ? "(empty)" : v.Trim();

    /// <summary>The numbers in a VersionName ("Znode_Multifront_9_6_3_GA" = 9.6.3); empty when it has none.</summary>
    public static int[] Numbers(string? v) => string.IsNullOrWhiteSpace(v) ? Array.Empty<int>()
        : Regex.Matches(v, @"\d+").Select(m => int.TryParse(m.Value, out var n) ? n : int.MaxValue).ToArray();

    /// <summary>Compares two versions by their numbers (9.6.10 after 9.6.2, 9.0.5.1 after 9.0.5); null when either has no numbers.</summary>
    public static int? CompareNumbers(string? a, string? b)
    {
        var x = Numbers(a); var y = Numbers(b);
        if (x.Length == 0 || y.Length == 0) return null;
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++) if (x[i] != y[i]) return x[i].CompareTo(y[i]);
        return x.Length.CompareTo(y.Length);
    }
}

/// <summary>
/// Who may do what in ZnodeUpgrade. Administrators do everything, including the one-time library setup (upload, edit, order, enable, remove).
/// A custom role with <see cref="Run"/> checks versions, chooses the scripts and runs upgrades; <see cref="View"/> only looks.
/// Built-in Viewers and Operators are refused by ViewerAccess before any of this runs.
/// </summary>
public static class ZupRights
{
    public const string View = "view.znode";
    public const string Run = "znode.run";
    public const string Manage = "znode.manage";   // administrators only, never grantable

    public static bool Has(ClaimsPrincipal? user, string permission)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(Roles.Admin)) return true;
        if (permission == Manage || user.FindFirst("kind")?.Value != "custom") return false;
        var perms = Permissions.Split(user.FindFirst("perm")?.Value);
        if (perms.Contains(permission, StringComparer.OrdinalIgnoreCase)) return true;
        return permission == View && perms.Contains(Run, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The permission an API request needs: library writes are administrators only, run decisions need Run, every read needs View.</summary>
    public static string Required(string method, string path)
    {
        var p = path.TrimEnd('/');
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) return View;
        // restoring replaces or creates a database (and reading a backup creates a server credential): administrators only; a backup copies data out
        // client projects (stages, plan, post-migration scripts, cleanup scripts) belong to the people who run upgrades; the readiness scan only reads
        if (p.Contains("/api/znode-upgrade/projects", StringComparison.OrdinalIgnoreCase)) return Run;
        if (p.Contains("/api/znode-upgrade/azure", StringComparison.OrdinalIgnoreCase)) return View;
        if (p.Contains("/api/znode-upgrade/dbops/restore", StringComparison.OrdinalIgnoreCase)) return Manage;
        if (p.Contains("/api/znode-upgrade/dbops/backup", StringComparison.OrdinalIgnoreCase)) return Run;
        if (p.Contains("/api/znode-upgrade/scripts", StringComparison.OrdinalIgnoreCase)) return Manage;
        // deleting finished runs and their logs destroys the record of what was done to a database: administrators only
        if (p.Contains("/api/znode-upgrade/history", StringComparison.OrdinalIgnoreCase)) return Manage;
        if (p.Contains("/api/znode-upgrade/runs", StringComparison.OrdinalIgnoreCase)) return Run;
        return Manage;
    }
}
