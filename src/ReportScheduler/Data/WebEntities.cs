namespace ReportScheduler.Data;

// Website traffic (Monitoring › Website traffic): who browses the production webstores, from where, which pages, and whether anything
// looks like an attack or phishing. Tables are created by the versioned migration "web-001-web-traffic" (DbaMigrations), not by EF.

/// <summary>
/// One production webstore address, found in a client's Znode database (wbst_&lt;client&gt;_pr, table ZnodeDomain, ApplicationType = WebStore)
/// or added by hand. Stored here so the page never has to query the client databases.
/// </summary>
public class WebSite
{
    public int Id { get; set; }
    /// <summary>Lower-case host name without scheme, path or port (www.example.com).</summary>
    public string Domain { get; set; } = "";
    /// <summary>The client part of the database name (wbst_&lt;client&gt;_pr), or what an administrator typed.</summary>
    public string Client { get; set; } = "";
    /// <summary>Monitored server the domain was read from (null for a site added by hand).</summary>
    public int? TargetId { get; set; }
    public string? DatabaseName { get; set; }
    /// <summary>False once the domain is no longer active in ZnodeDomain (kept for its history).</summary>
    public bool IsActive { get; set; } = true;
    public bool Manual { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    /// <summary>Public id of the site in the tracking script (not a secret: it is in every page of the webstore).</summary>
    public string BeaconKey { get; set; } = "";
    /// <summary>Where the webstore is drawn; null = at its database server's place.</summary>
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public string? PlaceLabel { get; set; }
}

/// <summary>Where browsing hits come from: Cloudflare, web server logs, the tracking script or Google Analytics.</summary>
public class WebFeed
{
    public int Id { get; set; }
    /// <summary>cf | logs | beacon | ga</summary>
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Settings without secrets (zones, container address, prefix, property ids).</summary>
    public string? ConfigJson { get; set; }
    /// <summary>API token, SAS or service-account key, encrypted with Data Protection. Never returned by the API.</summary>
    public string? SecretProtected { get; set; }
    public string? SecretHint { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? LastPollUtc { get; set; }
    public DateTime? LastOkUtc { get; set; }
    public string? LastError { get; set; }
    /// <summary>Everything before this time has been read (Cloudflare, logs).</summary>
    public DateTime? WatermarkUtc { get; set; }
    public long Ingested { get; set; }
}

/// <summary>
/// Requests from one visitor address (or, for Google Analytics, one place) to one webstore in one 5-minute bucket.
/// Insert-only: readers always SUM (Google Analytics rows of an hour are replaced when that hour is read again).
/// </summary>
public class WebHit
{
    public long Id { get; set; }
    public DateTime BucketUtc { get; set; }
    public int SiteId { get; set; }
    /// <summary>cf | logs | beacon | ga</summary>
    public string Source { get; set; } = "";
    /// <summary>Visitor address; empty when the source does not give one (Google Analytics).</summary>
    public string Ip { get; set; } = "";
    public string PlaceKey { get; set; } = "";
    public string PlaceLabel { get; set; } = "";
    public string Country { get; set; } = "";
    public string City { get; set; } = "";
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    /// <summary>Browser or bot family (Chrome, Googlebot, curl, sqlmap...).</summary>
    public string Agent { get; set; } = "";
    public bool IsBot { get; set; }
    public long Requests { get; set; }
    /// <summary>Visitors the source counted itself (Google Analytics users); 0 for address rows, which count as one each.</summary>
    public long Visitors { get; set; }
    public long Bytes { get; set; }
    public long Errors4xx { get; set; }
    public long Errors5xx { get; set; }
    /// <summary>Requests a firewall blocked or challenged (Cloudflare).</summary>
    public long Blocked { get; set; }
    public long Posts { get; set; }
    /// <summary>POSTs to a sign-in page.</summary>
    public long Logins { get; set; }
    /// <summary>POSTs to a checkout or payment page.</summary>
    public long Checkouts { get; set; }
    /// <summary>Requests carrying an attack payload or probing for files that do not belong to a Znode webstore.</summary>
    public long Attacks { get; set; }
}

/// <summary>Pages one visitor opened on one webstore in one hour (path without query values). Feeds the top pages and a visitor's journey.</summary>
public class WebVisit
{
    public long Id { get; set; }
    public DateTime HourUtc { get; set; }
    public int SiteId { get; set; }
    public string Source { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Path { get; set; } = "";
    public long Requests { get; set; }
    public long Errors { get; set; }
    public long Bytes { get; set; }
    public long Attacks { get; set; }
}

/// <summary>
/// One suspicious request (attack payload, probe, firewall block, phishing sign such as a copied site or an open redirect),
/// grouped per address, kind and 5 minutes (<see cref="Count"/>).
/// </summary>
public class WebEvent
{
    public long Id { get; set; }
    public DateTime Utc { get; set; }
    public DateTime LastUtc { get; set; }
    public int? SiteId { get; set; }
    public string Source { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Country { get; set; } = "";
    /// <summary>sqli | xss | traversal | rce | probe | scanner | redirect | clone | host | lookalike | waf</summary>
    public string Kind { get; set; } = "";
    /// <summary>1 low, 2 medium, 3 high, 4 critical.</summary>
    public int Severity { get; set; }
    public string Method { get; set; } = "";
    public string Host { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>The query string, cut to 400 characters. Shown to administrators only.</summary>
    public string Query { get; set; } = "";
    public int Status { get; set; }
    public string Agent { get; set; } = "";
    public string Detail { get; set; } = "";
    public int Count { get; set; }
}

/// <summary>How far each log file has been read (append blobs grow while the web server writes).</summary>
public class WebLogCursor
{
    public long Id { get; set; }
    public int SourceId { get; set; }
    public string Name { get; set; } = "";
    public long Offset { get; set; }
    public string? ETag { get; set; }
    /// <summary>The W3C "#Fields:" line of the file, so reading can resume in the middle of it.</summary>
    public string? Fields { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
