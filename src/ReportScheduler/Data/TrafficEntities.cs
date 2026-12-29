namespace ReportScheduler.Data;

// Database traffic (Monitoring › Database traffic): who connects to every monitored server, from where, and how much they ask for.
// Tables are created by the versioned migration "traf-001-database-traffic" (DbaMigrations), not by EF.

/// <summary>
/// Traffic of one client (address + host + application + login + database) to one monitored server during one time bucket (5 minutes by default).
/// The collector inserts a row when a bucket closes; a host restart can leave two rows for the same key and bucket, so readers always SUM.
/// </summary>
public class TrafficBucket
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    /// <summary>Start of the bucket (UTC).</summary>
    public DateTime BucketUtc { get; set; }
    /// <summary>client_net_address as SQL Server reports it: an IP address, or &lt;local machine&gt; / &lt;named pipe&gt;.</summary>
    public string ClientAddr { get; set; } = "";
    public string HostName { get; set; } = "";
    public string ProgramName { get; set; } = "";
    public string LoginName { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    /// <summary>TDS packets received from the client: one per request for almost every request (requests larger than a packet take more).</summary>
    public long PacketsIn { get; set; }
    /// <summary>TDS packets sent to the client (responses).</summary>
    public long PacketsOut { get; set; }
    /// <summary>Packets x negotiated packet size: an upper bound of the bytes (the last packet of a message is usually not full).</summary>
    public long BytesIn { get; set; }
    public long BytesOut { get; set; }
    public long CpuMs { get; set; }
    public long LogicalReads { get; set; }
    public long Writes { get; set; }
    /// <summary>New sessions (connections opened) seen in the bucket.</summary>
    public int Connects { get; set; }
    /// <summary>Most sessions this client held at one poll.</summary>
    public int Sessions { get; set; }
    /// <summary>Most requests this client was running at one poll.</summary>
    public int Active { get; set; }
    /// <summary>Polls in which the client was connected.</summary>
    public int Samples { get; set; }
}

/// <summary>
/// A network an administrator named: a CIDR range (an app server subnet, an office, a VPN, a cloud region) with a label and an optional place.
/// It wins over the GeoIP table, and it is the only way private addresses (10.x, 192.168.x...) get a name and a place.
/// </summary>
public class TrafficNetwork
{
    public int Id { get; set; }
    /// <summary>For example 10.20.0.0/16 or 2001:db8::/32. A single address is stored as /32 (or /128).</summary>
    public string Cidr { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>app | office | vpn | cloud | partner | other</summary>
    public string Kind { get; set; } = "other";
    public string? CountryIso2 { get; set; }
    public string? City { get; set; }
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>Where a monitored server is (the destination end of every arc on the map). TargetId -1 is the default for servers without their own row.</summary>
public class TrafficSite
{
    public int TargetId { get; set; }
    public string Label { get; set; } = "";
    /// <summary>An Azure region name (eastus, westeurope...) when the place was picked from the Azure list.</summary>
    public string? AzureRegion { get; set; }
    public string? CountryIso2 { get; set; }
    public double Lat { get; set; }
    public double Lon { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// Failed sign-ins to one monitored server from one address during one time bucket, read from the server's error log
/// (with the login name) or, when the monitoring login cannot read the error log, from the connectivity ring buffer
/// (address and reason only). Insert-only like the traffic buckets: readers always SUM. Migration "traf-002-login-failures".
/// </summary>
public class TrafficLoginFailure
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public DateTime BucketUtc { get; set; }
    public string ClientAddr { get; set; } = "";
    /// <summary>The login that was tried; empty when the source (ring buffer) does not name it.</summary>
    public string LoginName { get; set; } = "";
    /// <summary>Why it failed (wrong password, login does not exist, locked out...).</summary>
    public string Reason { get; set; } = "";
    /// <summary>"errorlog" or "ringbuffer".</summary>
    public string Source { get; set; } = "";
    public int Failures { get; set; }
    public DateTime FirstUtc { get; set; }
    public DateTime LastUtc { get; set; }
}

/// <summary>The IP-to-country table in use (one row, Id 1): the CSV as uploaded or downloaded, gzip-compressed.</summary>
public class TrafficGeoDb
{
    public int Id { get; set; } = 1;
    public string FileName { get; set; } = "";
    public string Source { get; set; } = "";
    public int Ranges { get; set; }
    public byte[] Content { get; set; } = Array.Empty<byte>();
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// An address or range a DBA vouched for ("this is our backup server, not an attacker"): its security findings are left out of Database traffic
/// and Website traffic. Traffic itself is still counted and shown. Created by migration "traf-004-trusted-addresses"; every change is audited.
/// </summary>
/// <summary>A personal access token for the Claude Desktop connector (MCP). Only the SHA-256 hash is stored; the token is shown once.</summary>
public class McpToken
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string UserName { get; set; } = "";
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    /// <summary>The last 4 characters, to tell tokens apart.</summary>
    public string Hint { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public DateTime? LastUsedUtc { get; set; }
    public int Calls { get; set; }
    public DateTime? RevokedUtc { get; set; }
    public string? RevokedBy { get; set; }
}

public class TrafficTrusted
{
    public int Id { get; set; }
    /// <summary>Normalised CIDR; a single address is stored as /32 (or /128).</summary>
    public string Cidr { get; set; } = "";
    /// <summary>Why it is trusted, in the DBA's words (required).</summary>
    public string Note { get; set; } = "";
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; }
}
