using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>Settings of the Database traffic module (section "Traffic").</summary>
public sealed class TrafficOptions
{
    /// <summary>Collect traffic at all (it also needs Monitor:Enabled).</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Seconds between reads of the connections of every monitored server.</summary>
    public int PollSeconds { get; set; } = 30;
    /// <summary>Size of a stored time bucket, in minutes.</summary>
    public int BucketMinutes { get; set; } = 5;
    /// <summary>Days of traffic kept; older buckets are deleted once an hour.</summary>
    public int KeepDays { get; set; } = 30;
    /// <summary>Azure SQL connected to master: user databases read per poll (each needs its own connection).</summary>
    public int MaxAzureDatabases { get; set; } = 10;
    /// <summary>Where "Download latest" fetches the free DB-IP country table ({0} = yyyy-MM). Licence CC BY 4.0, attribution shown on the page.</summary>
    public string GeoIpUrl { get; set; } = "https://download.db-ip.com/free/dbip-country-lite-{0}.csv.gz";
    /// <summary>Where "Download city table" fetches the free DB-IP city table ({0} = yyyy-MM), about 85 MB: places addresses in cities with coordinates.</summary>
    public string GeoIpCityUrl { get; set; } = "https://download.db-ip.com/free/dbip-city-lite-{0}.csv.gz";
    /// <summary>Largest IP-to-place file accepted (upload or download), in MB. The city table is about 85 MB compressed.</summary>
    public int MaxGeoIpMb { get; set; } = 160;
    /// <summary>
    /// Map tiles the browser loads for the globe ({z}/{x}/{y}). The day and night layers are NASA GIBS imagery (public domain, no key),
    /// the street layer is OpenStreetMap. Point them at your own tile server to keep the browser off the internet; empty = only the
    /// built-in NASA globe (to city level, no streets). Only these hosts are added to the page's Content-Security-Policy.
    /// </summary>
    public string MapDayTiles { get; set; } = "https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/BlueMarble_ShadedRelief_Bathymetry/default/2004-08-01/GoogleMapsCompatible_Level8/{z}/{y}/{x}.jpeg";
    public string MapNightTiles { get; set; } = "https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/VIIRS_Black_Marble/default/2016-01-01/GoogleMapsCompatible_Level8/{z}/{y}/{x}.png";
    public string MapStreetTiles { get; set; } = "https://tile.openstreetmap.org/{z}/{x}/{y}.png";
    /// <summary>Deepest zoom of the street tiles (OpenStreetMap: 19).</summary>
    public int MapStreetMaxZoom { get; set; } = 19;
    /// <summary>Minutes between reads of each server's failed sign-ins (error log or connectivity ring buffer).</summary>
    public int LoginFailureMinutes { get; set; } = 5;
}

/// <summary>An Azure region with an approximate location (the data centre's metro area), for placing Azure SQL servers on the map.</summary>
public sealed record AzureRegion(string Name, string Display, string Iso2, double Lat, double Lon);

public static class TrafficPlaces
{
    /// <summary>Approximate coordinates of the Azure regions that host Azure SQL (as published by "az account list-locations").</summary>
    public static readonly AzureRegion[] AzureRegions =
    {
        new("eastus", "East US (Virginia)", "US", 37.37, -79.82), new("eastus2", "East US 2 (Virginia)", "US", 36.67, -78.39),
        new("centralus", "Central US (Iowa)", "US", 41.59, -93.62), new("northcentralus", "North Central US (Illinois)", "US", 41.88, -87.63),
        new("southcentralus", "South Central US (Texas)", "US", 29.42, -98.50), new("westcentralus", "West Central US (Wyoming)", "US", 40.89, -110.23),
        new("westus", "West US (California)", "US", 37.78, -122.42), new("westus2", "West US 2 (Washington)", "US", 47.23, -119.85),
        new("westus3", "West US 3 (Arizona)", "US", 33.45, -112.07), new("canadacentral", "Canada Central (Toronto)", "CA", 43.65, -79.38),
        new("canadaeast", "Canada East (Quebec)", "CA", 46.82, -71.22), new("mexicocentral", "Mexico Central (Querétaro)", "MX", 20.59, -100.39),
        new("brazilsouth", "Brazil South (São Paulo)", "BR", -23.55, -46.63), new("northeurope", "North Europe (Ireland)", "IE", 53.35, -6.26),
        new("westeurope", "West Europe (Netherlands)", "NL", 52.37, 4.90), new("uksouth", "UK South (London)", "GB", 50.94, -0.80),
        new("ukwest", "UK West (Cardiff)", "GB", 53.43, -3.08), new("francecentral", "France Central (Paris)", "FR", 46.38, 2.37),
        new("germanywestcentral", "Germany West Central (Frankfurt)", "DE", 50.11, 8.68), new("switzerlandnorth", "Switzerland North (Zürich)", "CH", 47.45, 8.56),
        new("norwayeast", "Norway East (Oslo)", "NO", 59.91, 10.75), new("swedencentral", "Sweden Central (Gävle)", "SE", 60.67, 17.14),
        new("polandcentral", "Poland Central (Warsaw)", "PL", 52.23, 21.02), new("italynorth", "Italy North (Milan)", "IT", 45.47, 9.18),
        new("spaincentral", "Spain Central (Madrid)", "ES", 40.43, -3.76), new("uaenorth", "UAE North (Dubai)", "AE", 25.27, 55.32),
        new("qatarcentral", "Qatar Central (Doha)", "QA", 25.55, 51.44), new("israelcentral", "Israel Central", "IL", 31.27, 33.45),
        new("southafricanorth", "South Africa North (Johannesburg)", "ZA", -25.73, 28.22), new("centralindia", "Central India (Pune)", "IN", 18.58, 73.92),
        new("southindia", "South India (Chennai)", "IN", 12.98, 80.16), new("westindia", "West India (Mumbai)", "IN", 19.09, 72.87),
        new("eastasia", "East Asia (Hong Kong)", "HK", 22.27, 114.19), new("southeastasia", "Southeast Asia (Singapore)", "SG", 1.28, 103.83),
        new("japaneast", "Japan East (Tokyo)", "JP", 35.68, 139.77), new("japanwest", "Japan West (Osaka)", "JP", 34.69, 135.50),
        new("koreacentral", "Korea Central (Seoul)", "KR", 37.57, 126.98), new("koreasouth", "Korea South (Busan)", "KR", 35.18, 129.08),
        new("australiaeast", "Australia East (New South Wales)", "AU", -33.86, 151.21), new("australiasoutheast", "Australia Southeast (Victoria)", "AU", -37.81, 144.96),
        new("australiacentral", "Australia Central (Canberra)", "AU", -35.31, 149.12), new("newzealandnorth", "New Zealand North (Auckland)", "NZ", -36.84, 174.76),
    };

    public static AzureRegion? FindRegion(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : AzureRegions.FirstOrDefault(r => r.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Kinds of named network. "blocked" marks addresses that must never connect: any traffic or sign-in from one is a critical finding.</summary>
    public static readonly string[] NetworkKinds = { "app", "office", "vpn", "cloud", "partner", "other", "blocked" };
    public const string BlockedKind = "blocked";

    /// <summary>A place derived from a browser time zone: where "here" is when nobody placed the servers yet.</summary>
    public sealed record Home(string TimeZone, string City, string Iso2, double Lat, double Lon);

    /// <summary>
    /// IANA time zones (as browsers report them) with the zone's main city. Used to place servers on the person's own network
    /// automatically (private addresses, LAN names, localhost), which GeoIP can never place. Approximate by design.
    /// </summary>
    private static readonly Dictionary<string, (string City, string Iso, double Lat, double Lon)> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Asia/Kolkata"] = ("Kolkata", "IN", 22.57, 88.36), ["Asia/Calcutta"] = ("India", "IN", 20.59, 78.96),
        ["Asia/Karachi"] = ("Karachi", "PK", 24.86, 67.01), ["Asia/Dhaka"] = ("Dhaka", "BD", 23.81, 90.41),
        ["Asia/Kathmandu"] = ("Kathmandu", "NP", 27.72, 85.32), ["Asia/Colombo"] = ("Colombo", "LK", 6.93, 79.85),
        ["Asia/Dubai"] = ("Dubai", "AE", 25.27, 55.30), ["Asia/Riyadh"] = ("Riyadh", "SA", 24.71, 46.68),
        ["Asia/Qatar"] = ("Doha", "QA", 25.29, 51.53), ["Asia/Kuwait"] = ("Kuwait City", "KW", 29.38, 47.99),
        ["Asia/Bahrain"] = ("Manama", "BH", 26.23, 50.59), ["Asia/Muscat"] = ("Muscat", "OM", 23.59, 58.41),
        ["Asia/Tehran"] = ("Tehran", "IR", 35.69, 51.39), ["Asia/Baghdad"] = ("Baghdad", "IQ", 33.31, 44.36),
        ["Asia/Jerusalem"] = ("Jerusalem", "IL", 31.77, 35.21), ["Asia/Tel_Aviv"] = ("Tel Aviv", "IL", 32.09, 34.78),
        ["Asia/Amman"] = ("Amman", "JO", 31.95, 35.93), ["Asia/Beirut"] = ("Beirut", "LB", 33.89, 35.50),
        ["Asia/Tashkent"] = ("Tashkent", "UZ", 41.30, 69.24), ["Asia/Almaty"] = ("Almaty", "KZ", 43.24, 76.89),
        ["Asia/Bangkok"] = ("Bangkok", "TH", 13.76, 100.50), ["Asia/Ho_Chi_Minh"] = ("Ho Chi Minh City", "VN", 10.82, 106.63),
        ["Asia/Saigon"] = ("Ho Chi Minh City", "VN", 10.82, 106.63), ["Asia/Jakarta"] = ("Jakarta", "ID", -6.21, 106.85),
        ["Asia/Kuala_Lumpur"] = ("Kuala Lumpur", "MY", 3.14, 101.69), ["Asia/Singapore"] = ("Singapore", "SG", 1.29, 103.85),
        ["Asia/Manila"] = ("Manila", "PH", 14.60, 120.98), ["Asia/Hong_Kong"] = ("Hong Kong", "HK", 22.32, 114.17),
        ["Asia/Shanghai"] = ("Shanghai", "CN", 31.23, 121.47), ["Asia/Taipei"] = ("Taipei", "TW", 25.03, 121.57),
        ["Asia/Seoul"] = ("Seoul", "KR", 37.57, 126.98), ["Asia/Tokyo"] = ("Tokyo", "JP", 35.68, 139.69),
        ["Asia/Yangon"] = ("Yangon", "MM", 16.84, 96.17), ["Asia/Kabul"] = ("Kabul", "AF", 34.56, 69.21),
        ["Europe/London"] = ("London", "GB", 51.51, -0.13), ["Europe/Dublin"] = ("Dublin", "IE", 53.35, -6.26),
        ["Europe/Lisbon"] = ("Lisbon", "PT", 38.72, -9.14), ["Europe/Madrid"] = ("Madrid", "ES", 40.42, -3.70),
        ["Europe/Paris"] = ("Paris", "FR", 48.86, 2.35), ["Europe/Brussels"] = ("Brussels", "BE", 50.85, 4.35),
        ["Europe/Amsterdam"] = ("Amsterdam", "NL", 52.37, 4.90), ["Europe/Berlin"] = ("Berlin", "DE", 52.52, 13.40),
        ["Europe/Zurich"] = ("Zürich", "CH", 47.38, 8.54), ["Europe/Vienna"] = ("Vienna", "AT", 48.21, 16.37),
        ["Europe/Rome"] = ("Rome", "IT", 41.90, 12.50), ["Europe/Prague"] = ("Prague", "CZ", 50.08, 14.44),
        ["Europe/Warsaw"] = ("Warsaw", "PL", 52.23, 21.01), ["Europe/Copenhagen"] = ("Copenhagen", "DK", 55.68, 12.57),
        ["Europe/Oslo"] = ("Oslo", "NO", 59.91, 10.75), ["Europe/Stockholm"] = ("Stockholm", "SE", 59.33, 18.07),
        ["Europe/Helsinki"] = ("Helsinki", "FI", 60.17, 24.94), ["Europe/Tallinn"] = ("Tallinn", "EE", 59.44, 24.75),
        ["Europe/Riga"] = ("Riga", "LV", 56.95, 24.11), ["Europe/Vilnius"] = ("Vilnius", "LT", 54.69, 25.28),
        ["Europe/Budapest"] = ("Budapest", "HU", 47.50, 19.04), ["Europe/Bucharest"] = ("Bucharest", "RO", 44.43, 26.10),
        ["Europe/Sofia"] = ("Sofia", "BG", 42.70, 23.32), ["Europe/Athens"] = ("Athens", "GR", 37.98, 23.73),
        ["Europe/Istanbul"] = ("Istanbul", "TR", 41.01, 28.98), ["Europe/Kiev"] = ("Kyiv", "UA", 50.45, 30.52),
        ["Europe/Kyiv"] = ("Kyiv", "UA", 50.45, 30.52), ["Europe/Moscow"] = ("Moscow", "RU", 55.76, 37.62),
        ["Europe/Belgrade"] = ("Belgrade", "RS", 44.79, 20.45), ["Europe/Zagreb"] = ("Zagreb", "HR", 45.81, 15.98),
        ["Europe/Luxembourg"] = ("Luxembourg", "LU", 49.61, 6.13), ["Atlantic/Reykjavik"] = ("Reykjavík", "IS", 64.15, -21.94),
        ["Africa/Cairo"] = ("Cairo", "EG", 30.04, 31.24), ["Africa/Lagos"] = ("Lagos", "NG", 6.52, 3.38),
        ["Africa/Nairobi"] = ("Nairobi", "KE", -1.29, 36.82), ["Africa/Johannesburg"] = ("Johannesburg", "ZA", -26.20, 28.05),
        ["Africa/Casablanca"] = ("Casablanca", "MA", 33.57, -7.59), ["Africa/Accra"] = ("Accra", "GH", 5.60, -0.19),
        ["Africa/Algiers"] = ("Algiers", "DZ", 36.75, 3.06), ["Africa/Tunis"] = ("Tunis", "TN", 36.81, 10.18),
        ["Africa/Addis_Ababa"] = ("Addis Ababa", "ET", 9.03, 38.74),
        ["America/New_York"] = ("New York", "US", 40.71, -74.01), ["America/Detroit"] = ("Detroit", "US", 42.33, -83.05),
        ["America/Chicago"] = ("Chicago", "US", 41.88, -87.63), ["America/Denver"] = ("Denver", "US", 39.74, -104.99),
        ["America/Phoenix"] = ("Phoenix", "US", 33.45, -112.07), ["America/Los_Angeles"] = ("Los Angeles", "US", 34.05, -118.24),
        ["America/Anchorage"] = ("Anchorage", "US", 61.22, -149.90), ["Pacific/Honolulu"] = ("Honolulu", "US", 21.31, -157.86),
        ["America/Indiana/Indianapolis"] = ("Indianapolis", "US", 39.77, -86.16), ["America/Kentucky/Louisville"] = ("Louisville", "US", 38.25, -85.76),
        ["America/Boise"] = ("Boise", "US", 43.62, -116.20), ["America/Toronto"] = ("Toronto", "CA", 43.65, -79.38),
        ["America/Vancouver"] = ("Vancouver", "CA", 49.28, -123.12), ["America/Edmonton"] = ("Edmonton", "CA", 53.55, -113.49),
        ["America/Winnipeg"] = ("Winnipeg", "CA", 49.90, -97.14), ["America/Halifax"] = ("Halifax", "CA", 44.65, -63.58),
        ["America/Montreal"] = ("Montréal", "CA", 45.50, -73.57), ["America/Regina"] = ("Regina", "CA", 50.45, -104.62),
        ["America/St_Johns"] = ("St. John's", "CA", 47.56, -52.71), ["America/Mexico_City"] = ("Mexico City", "MX", 19.43, -99.13),
        ["America/Monterrey"] = ("Monterrey", "MX", 25.69, -100.32), ["America/Tijuana"] = ("Tijuana", "MX", 32.51, -117.04),
        ["America/Bogota"] = ("Bogotá", "CO", 4.71, -74.07), ["America/Lima"] = ("Lima", "PE", -12.05, -77.04),
        ["America/Caracas"] = ("Caracas", "VE", 10.48, -66.90), ["America/Santiago"] = ("Santiago", "CL", -33.45, -70.67),
        ["America/Argentina/Buenos_Aires"] = ("Buenos Aires", "AR", -34.60, -58.38), ["America/Buenos_Aires"] = ("Buenos Aires", "AR", -34.60, -58.38),
        ["America/Sao_Paulo"] = ("São Paulo", "BR", -23.55, -46.63), ["America/Montevideo"] = ("Montevideo", "UY", -34.90, -56.16),
        ["America/Panama"] = ("Panama City", "PA", 8.98, -79.52), ["America/Costa_Rica"] = ("San José", "CR", 9.93, -84.08),
        ["America/Guatemala"] = ("Guatemala City", "GT", 14.63, -90.51), ["America/Puerto_Rico"] = ("San Juan", "PR", 18.47, -66.11),
        ["America/Santo_Domingo"] = ("Santo Domingo", "DO", 18.49, -69.93), ["America/Havana"] = ("Havana", "CU", 23.11, -82.37),
        ["America/Jamaica"] = ("Kingston", "JM", 18.02, -76.80), ["America/La_Paz"] = ("La Paz", "BO", -16.49, -68.12),
        ["America/Guayaquil"] = ("Guayaquil", "EC", -2.17, -79.92), ["America/Asuncion"] = ("Asunción", "PY", -25.26, -57.58),
        ["Australia/Sydney"] = ("Sydney", "AU", -33.87, 151.21), ["Australia/Melbourne"] = ("Melbourne", "AU", -37.81, 144.96),
        ["Australia/Brisbane"] = ("Brisbane", "AU", -27.47, 153.03), ["Australia/Perth"] = ("Perth", "AU", -31.95, 115.86),
        ["Australia/Adelaide"] = ("Adelaide", "AU", -34.93, 138.60), ["Australia/Darwin"] = ("Darwin", "AU", -12.46, 130.84),
        ["Australia/Hobart"] = ("Hobart", "AU", -42.88, 147.33), ["Pacific/Auckland"] = ("Auckland", "NZ", -36.85, 174.76),
        ["Pacific/Fiji"] = ("Suva", "FJ", -18.14, 178.44), ["Asia/Yekaterinburg"] = ("Yekaterinburg", "RU", 56.84, 60.61),
        ["Asia/Novosibirsk"] = ("Novosibirsk", "RU", 55.01, 82.93), ["Asia/Vladivostok"] = ("Vladivostok", "RU", 43.12, 131.89),
        ["Asia/Baku"] = ("Baku", "AZ", 40.41, 49.87), ["Asia/Tbilisi"] = ("Tbilisi", "GE", 41.72, 44.79),
        ["Asia/Yerevan"] = ("Yerevan", "AM", 40.18, 44.51), ["Asia/Ulaanbaatar"] = ("Ulaanbaatar", "MN", 47.89, 106.91),
    };

    /// <summary>Where a browser time zone is (null for UTC, Etc/* and unknown zones: they say nothing about a place).</summary>
    public static Home? HomeOf(string? timeZone)
    {
        var tz = (timeZone ?? "").Trim();
        if (tz.Length is 0 or > 64 || !Zones.TryGetValue(tz, out var z)) return null;
        return new Home(tz, z.City, z.Iso, z.Lat, z.Lon);
    }

    /// <summary>Cloud database endpoints: their address is a public gateway, so the country of the address is the right place for them.</summary>
    public static bool IsCloudHost(string host) =>
        host.EndsWith(".database.windows.net", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".database.azure.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".database.usgovcloudapi.net", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".database.chinacloudapi.cn", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".rds.amazonaws.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".cloudsql.google.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>The host names that always mean "this machine".</summary>
    public static bool IsLocalHost(string host) =>
        host.Length == 0 || host == "." || host.Equals("(local)", StringComparison.OrdinalIgnoreCase) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase) || host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gives a connection string an Application Name when it has none, so the app's own sessions can be recognised (and left out).</summary>
    public static string WithAppName(string connectionString, string name)
    {
        try
        {
            var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
            if (!string.IsNullOrWhiteSpace(b.ApplicationName) && !b.ApplicationName.Equals("Core Microsoft SqlClient Data Provider", StringComparison.Ordinal)) return connectionString;
            b.ApplicationName = name;
            return b.ConnectionString;
        }
        catch (ArgumentException) { return connectionString; }   // left as it is: the normal start-up reports a bad string
    }

    public static bool IsIso2(string? s) => s is { Length: 2 } && char.IsAsciiLetter(s[0]) && char.IsAsciiLetter(s[1]);

    public static bool ValidLatLon(double? lat, double? lon) =>
        lat is null && lon is null || lat is >= -90 and <= 90 && lon is >= -180 and <= 180;

    /// <summary>The host part of a SQL Server data source: "tcp:srv.database.windows.net,1433" → srv.database.windows.net; "box\SQL01" → box.</summary>
    public static string HostOf(string dataSource)
    {
        var s = (dataSource ?? "").Trim();
        foreach (var p in new[] { "tcp:", "np:", "lpc:", "admin:" })
            if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase)) s = s[p.Length..];
        if (s.StartsWith('[') && s.IndexOf(']') is var close and > 0) return s[1..close];   // [2001:db8::1],1433
        var cut = s.IndexOfAny(new[] { ',', '\\' });
        if (cut >= 0) s = s[..cut];
        return s.Trim();
    }
}

/// <summary>
/// Holds what turns an address into a place: the named networks and the IP-to-country table (both from the application database,
/// cached in memory and reloaded after a change). The table is never sent anywhere, and no address is looked up online.
/// </summary>
public sealed class TrafficGeo
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<TrafficGeo> _log;
    private readonly SemaphoreSlim _load = new(1, 1);
    private volatile GeoIpTable? _table;
    private volatile List<NamedNetwork>? _networks;
    private GeoMeta? _meta;
    private readonly ConcurrentDictionary<string, GeoPlace> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string? Iso, DateTime At)> _serverIso = new(StringComparer.OrdinalIgnoreCase);

    public sealed record GeoMeta(string FileName, string Source, int Ranges, DateTime UpdatedUtc, string? UpdatedBy, bool Cities = false, int Places = 0);

    public TrafficGeo(IServiceScopeFactory scopes, ILogger<TrafficGeo> log) { _scopes = scopes; _log = log; }

    public async Task<(GeoIpTable Table, List<NamedNetwork> Networks, GeoMeta? Meta)> GetAsync(CancellationToken ct)
    {
        if (_table is { } t && _networks is { } n) return (t, n, _meta);
        await _load.WaitAsync(ct);
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (_networks is null) _networks = PlaceResolver.Parse(await db.TrafficNetworks.AsNoTracking().ToListAsync(ct));
            if (_table is null)
            {
                var row = await db.TrafficGeoDbs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
                if (row is null) { _table = GeoIpTable.Empty; _meta = null; }
                else
                {
                    try
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        _table = GeoIpTable.Load(row.Content);
                        _meta = new GeoMeta(row.FileName, row.Source, _table.Count, row.UpdatedUtc, row.UpdatedBy, _table.HasCities, _table.Places);
                        _log.LogInformation("Loaded the IP-to-place table {File}: {Ranges} ranges, {Places} places, cities {Cities}, in {Ms} ms.", row.FileName, _table.Count, _table.Places, _table.HasCities, sw.ElapsedMilliseconds);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _log.LogWarning(ex, "The stored IP-to-country table could not be read.");
                        _table = GeoIpTable.Empty; _meta = null;
                    }
                }
            }
            _cache.Clear();
            return (_table!, _networks!, _meta);
        }
        finally { _load.Release(); }
    }

    public void InvalidateNetworks() { _networks = null; _cache.Clear(); }
    public void InvalidateTable() { _table = null; _cache.Clear(); }

    public async Task<GeoPlace> ResolveAsync(string? addr, CancellationToken ct)
    {
        var key = addr ?? "";
        if (_cache.TryGetValue(key, out var p)) return p;
        var (table, nets, _) = await GetAsync(ct);
        p = PlaceResolver.Resolve(addr, nets, table);
        if (_cache.Count > 100_000) _cache.Clear();
        _cache[key] = p;
        return p;
    }

    /// <summary>
    /// The country of a server, from the address its name resolves to (a hint for servers nobody placed yet). Cached for an hour;
    /// a private address or a failed lookup gives null.
    /// </summary>
    public async Task<string?> ServerCountryAsync(string dataSource, CancellationToken ct)
    {
        var host = TrafficPlaces.HostOf(dataSource);
        if (host.Length == 0 || host == "." || host.Equals("(local)", StringComparison.OrdinalIgnoreCase) || host.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase)) return null;
        if (_serverIso.TryGetValue(host, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromHours(1)) return hit.Iso;
        string? iso = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var addrs = IPAddress.TryParse(host, out var literal) ? new[] { literal } : await Dns.GetHostAddressesAsync(host, cts.Token);
            foreach (var a in addrs)
            {
                var place = await ResolveAsync(a.ToString(), ct);
                if (place.Iso2 is { } cc) { iso = cc; break; }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { /* unknown is fine: a person can place it */ }
        _serverIso[host] = (iso, DateTime.UtcNow);
        return iso;
    }

    /// <summary>What the host of a monitored server is: this machine, an address on a private network, a cloud endpoint, or a public address.</summary>
    public sealed record ServerAddress(string Host, string? Ip, bool Local, bool Private, bool Cloud, string? Iso);

    private readonly ConcurrentDictionary<string, (ServerAddress Value, DateTime At)> _serverAddr = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a server's host once an hour: local names and private addresses can never be placed by GeoIP (they are on the
    /// person's own network); a public address gets its country. Unresolvable names count as private (a LAN name the container cannot see).
    /// </summary>
    public async Task<ServerAddress> ServerLookupAsync(string dataSource, CancellationToken ct)
    {
        var host = TrafficPlaces.HostOf(dataSource);
        if (TrafficPlaces.IsLocalHost(host)) return new ServerAddress(host, null, true, false, false, null);
        if (_serverAddr.TryGetValue(host, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromHours(1)) return hit.Value;
        ServerAddress result = new(host, null, false, true, TrafficPlaces.IsCloudHost(host), null);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var addrs = IPAddress.TryParse(host, out var literal) ? new[] { literal } : await Dns.GetHostAddressesAsync(host, cts.Token);
            // IPv4 first: the IP table and the named networks are mostly IPv4.
            foreach (var a in addrs.OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1))
            {
                if (!IpMath.TryParse(a.ToString(), out var v)) continue;
                if (IpMath.IsLoopback(v)) { result = result with { Ip = a.ToString(), Local = true, Private = false }; break; }
                if (IpMath.IsPrivate(v)) { result = result with { Ip = a.ToString(), Private = true }; break; }
                var place = await ResolveAsync(a.ToString(), ct);
                result = result with { Ip = a.ToString(), Private = false, Iso = place.Iso2 };
                break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { /* unresolvable here: treated as a LAN name */ }
        _serverAddr[host] = (result, DateTime.UtcNow);
        return result;
    }

    /// <summary>
    /// Stores a new IP-to-place table after checking it parses and holds ranges. The parsed, compact form is stored (gzip), not the
    /// raw file: the city file is 85 MB compressed but only a fraction of that once ranges are merged.
    /// </summary>
    public async Task<GeoMeta> SaveTableAsync(byte[] content, string fileName, string source, string? user, CancellationToken ct)
    {
        var table = GeoIpTable.Load(content);
        if (table.Count < 1000) throw new InvalidOperationException($"The file holds {table.Count} usable ranges. Expected an IP-to-country or IP-to-city CSV (first address, last address, country code; or the DB-IP city Lite layout), such as the DB-IP Lite files.");
        var gz = table.ToBinary();
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.TrafficGeoDbs.FirstOrDefaultAsync(x => x.Id == 1, ct);
            if (row is null) db.TrafficGeoDbs.Add(row = new TrafficGeoDb { Id = 1 });
            row.Content = gz; row.FileName = Clip(fileName, 260); row.Source = Clip(source, 400); row.Ranges = table.Count;
            row.UpdatedBy = user; row.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            _meta = new GeoMeta(row.FileName, row.Source, table.Count, row.UpdatedUtc, user, table.HasCities, table.Places);
        }
        _table = table;
        _cache.Clear();
        _serverIso.Clear();
        _serverAddr.Clear();
        return _meta;
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n];

}
