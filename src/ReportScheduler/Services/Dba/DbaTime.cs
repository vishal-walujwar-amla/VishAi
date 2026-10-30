namespace ReportScheduler.Services.Dba;

/// <summary>
/// Time handling for backup compliance. msdb stores server-local datetimes; the schedule is expressed in a configured zone; storage is UTC.
/// Conversions are DST-aware. An ambiguous local time (clocks going back) resolves to the earlier instant; a non-existent one (clocks going forward) moves forward.
/// </summary>
public static class DbaTime
{
    /// <summary>Finds a zone by Windows or IANA id. Returns null if unknown or blank.</summary>
    public static TimeZoneInfo? FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id.Trim(), out var iana)) { try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch { } }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id.Trim(), out var win)) { try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch { } }
        return null;
    }

    /// <summary>Converts a wall-clock time in <paramref name="zone"/> to UTC. With no zone, <paramref name="fallbackOffsetMinutes"/> is a fixed offset (SQL Server's current offset).</summary>
    public static DateTime LocalToUtc(DateTime local, TimeZoneInfo? zone, int fallbackOffsetMinutes = 0)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone is null) return DateTime.SpecifyKind(local.AddMinutes(-fallbackOffsetMinutes), DateTimeKind.Utc);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        if (zone.IsAmbiguousTime(local)) return DateTime.SpecifyKind(local - zone.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local, zone), DateTimeKind.Utc);
    }

    public static DateTime UtcToLocal(DateTime utc, TimeZoneInfo? zone, int fallbackOffsetMinutes = 0)
    {
        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return zone is null ? DateTime.SpecifyKind(utc.AddMinutes(fallbackOffsetMinutes), DateTimeKind.Unspecified) : TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
    }

    /// <summary>"2026-10-22 14:05 (India Standard Time, UTC+05:30)".</summary>
    public static string Describe(DateTime utc, TimeZoneInfo? zone, int fallbackOffsetMinutes = 0)
    {
        var local = UtcToLocal(utc, zone, fallbackOffsetMinutes);
        var off = zone?.GetUtcOffset(utc) ?? TimeSpan.FromMinutes(fallbackOffsetMinutes);
        var sign = off < TimeSpan.Zero ? "-" : "+"; var abs = off.Duration();
        var name = zone is null ? "server time" : zone.Id;
        return $"{local:yyyy-MM-dd HH:mm} ({name}, UTC{sign}{abs.Hours:00}:{abs.Minutes:00})";
    }
}
