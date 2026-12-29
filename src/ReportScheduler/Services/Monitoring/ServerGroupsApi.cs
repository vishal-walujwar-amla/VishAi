using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;

namespace ReportScheduler.Services.Monitoring;

public sealed record ServerMoveBody(int[]? Ids, string? Group, string? Zone, bool SetZone = false);
public sealed record GroupRenameBody(string? From, string? To);

/// <summary>
/// Regrouping from the Command center: move servers to another Monitor group (Development to Production) or network zone, and rename a group.
/// Administrators, or a custom role with "monitor.settings". Audited. The fleet tiles change at once; the next poll keeps them.
/// </summary>
public static class ServerGroupsApi
{
    public const int MaxGroupLength = 50;
    private static readonly Regex ZoneText = new(@"^[A-Za-z0-9 ()+:._-]{1,40}$", RegexOptions.CultureInvariant);

    /// <summary>The group name to store: trimmed, inner spaces collapsed; "Other" or blank = no group. Null result with an error when invalid.</summary>
    public static (string? Value, string? Error) CleanGroup(string? g)
    {
        var s = Regex.Replace(g ?? "", @"\s+", " ").Trim();
        if (s.Length == 0 || s.Equals("Other", StringComparison.OrdinalIgnoreCase)) return (null, null);
        if (s.Length > MaxGroupLength) return (null, $"A group name has at most {MaxGroupLength} characters.");
        if (s.Any(char.IsControl) || s.IndexOfAny(new[] { '<', '>' }) >= 0) return (null, "A group name cannot contain < > or control characters.");
        return (s, null);
    }

    public static (string? Value, string? Error) CleanZone(string? z)
    {
        var s = (z ?? "").Trim();
        if (s.Length == 0) return (null, null);
        return ZoneText.IsMatch(s) ? (s, null) : (null, "A network name uses letters, digits, spaces and ( ) + : . _ - only (at most 40).");
    }

    public static void MapServerGroups(this RouteGroupBuilder api)
    {
        api.MapPost("/servers/move", async (ServerMoveBody b, ClaimsPrincipal user, AppDbContext db, FleetState fleet, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!TrafficRights.CanEdit(user)) return Results.Json(new { error = "Moving servers needs an administrator or the 'Alert and AI settings' permission." }, statusCode: 403);
            var ids = (b.Ids ?? Array.Empty<int>()).Where(i => i > 0).Distinct().Take(500).ToList();
            if (ids.Count == 0) return Results.BadRequest(new { error = "Choose at least one server (the built-in application database cannot be moved)." });
            var (group, gErr) = CleanGroup(b.Group);
            var (zone, zErr) = CleanZone(b.Zone);
            if (!b.SetZone && gErr is not null) return Results.BadRequest(new { error = gErr });
            if (b.SetZone && zErr is not null) return Results.BadRequest(new { error = zErr });

            var rows = await db.TargetDatabases.Where(t => ids.Contains(t.Id)).ToListAsync(ct);
            if (rows.Count == 0) return Results.NotFound(new { error = "Server not found." });
            var changed = new List<string>();
            foreach (var r in rows)
            {
                if (b.SetZone)
                {
                    // A network chosen here is kept (detection never replaces it); blank = detect it again from the server's time zone.
                    if (r.NetworkZone == zone && r.NetworkZoneAuto == (zone is null)) continue;
                    r.NetworkZone = zone; r.NetworkZoneAuto = zone is null;
                }
                else
                {
                    if (string.Equals(r.MonitorGroup, group, StringComparison.Ordinal)) continue;
                    r.MonitorGroup = group;
                }
                changed.Add(r.Name);
            }
            if (changed.Count == 0) return Results.Ok(new { changed = 0 });
            var what = b.SetZone ? $"network {(zone ?? "(detect)")}" : $"group {(group ?? "Other")}";
            await audit.WriteRequiredAsync(user.Identity?.Name, null, null, "ServerGroupChanged", null, true, 0,
                $"Moved {changed.Count} server(s) to {what}: {string.Join(", ", changed.Take(20))}{(changed.Count > 20 ? ", …" : "")}");
            await db.SaveChangesAsync(ct);
            foreach (var r in rows)
                if (fleet.Get(r.Id) is { } s)
                {
                    if (b.SetZone) s.Zone = r.NetworkZone;
                    else s.Group = string.IsNullOrWhiteSpace(r.MonitorGroup) ? "Other" : r.MonitorGroup!;
                }
            return Results.Ok(new { changed = changed.Count });
        });

        api.MapPost("/groups/rename", async (GroupRenameBody b, ClaimsPrincipal user, AppDbContext db, FleetState fleet, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!TrafficRights.CanEdit(user)) return Results.Json(new { error = "Renaming a group needs an administrator or the 'Alert and AI settings' permission." }, statusCode: 403);
            var from = Regex.Replace(b.From ?? "", @"\s+", " ").Trim();
            var (to, err) = CleanGroup(b.To);
            if (from.Length == 0) return Results.BadRequest(new { error = "Which group?" });
            if (err is not null) return Results.BadRequest(new { error = err });
            var fromOther = from.Equals("Other", StringComparison.OrdinalIgnoreCase);
            var rows = await db.TargetDatabases.Where(t => fromOther ? (t.MonitorGroup == null || t.MonitorGroup == "") : t.MonitorGroup == from).ToListAsync(ct);
            if (rows.Count == 0) return Results.NotFound(new { error = $"No server is in the group \"{from}\"." });
            foreach (var r in rows) r.MonitorGroup = to;
            await audit.WriteRequiredAsync(user.Identity?.Name, null, null, "ServerGroupRenamed", null, true, 0, $"Group \"{from}\" renamed to \"{to ?? "Other"}\" ({rows.Count} server(s))");
            await db.SaveChangesAsync(ct);
            foreach (var r in rows) if (fleet.Get(r.Id) is { } s) s.Group = to ?? "Other";
            return Results.Ok(new { changed = rows.Count, group = to ?? "Other" });
        });
    }
}
