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

/// <summary>The single ZnodeMultifront record returned by <see cref="ZupVersion.Query"/>.</summary>
public sealed record ZupVersionInfo(string? VersionName, string? Descriptions);

/// <summary>
/// Reads the database version with exactly the query the Znode team uses (ORDER BY 1 = VersionName, as text, highest first).
/// The query is never replaced by another one; when it cannot run the reason is reported, never a guess.
/// </summary>
public static class ZupVersion
{
    public const string Query = "SELECT TOP 1 VersionName, Descriptions\nFROM ZnodeMultifront\nORDER BY 1 DESC;";

    public static async Task<ZupVersionInfo> ReadAsync(SqlConnection c, CancellationToken ct)
    {
        try
        {
            await using var cmd = new SqlCommand(Query, c) { CommandTimeout = 60 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ZupException("ZnodeMultifront has no record, so the version cannot be read.");
            return new ZupVersionInfo(Text(r.GetValue(0)), Text(r.GetValue(1)));
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new ZupException("Table ZnodeMultifront was not found in this database (is it a Znode database?)."); }
        catch (SqlException ex) when (ex.Number == 207) { throw new ZupException("ZnodeMultifront does not have the columns VersionName and Descriptions: " + ZupText.Sanitize(ex.Message, 300)); }
        catch (SqlException ex) when (ex.Number == 229 || ex.Number == 297) { throw new ZupException("The login may not read ZnodeMultifront: " + ZupText.Sanitize(ex.Message, 300)); }
    }

    private static string? Text(object v) => v is DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();

    /// <summary>Two VersionName values name the same version (trimmed, case-insensitive). An empty value never matches.</summary>
    public static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    public static string Show(string? v) => string.IsNullOrWhiteSpace(v) ? "(empty)" : v.Trim();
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
        if (p.Contains("/api/znode-upgrade/dbops/restore", StringComparison.OrdinalIgnoreCase)) return Manage;
        if (p.Contains("/api/znode-upgrade/dbops/backup", StringComparison.OrdinalIgnoreCase)) return Run;
        if (p.Contains("/api/znode-upgrade/scripts", StringComparison.OrdinalIgnoreCase)) return Manage;
        if (p.Contains("/api/znode-upgrade/runs", StringComparison.OrdinalIgnoreCase)) return Run;
        return Manage;
    }
}
