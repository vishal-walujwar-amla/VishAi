# Database traffic (Monitoring › Database traffic)

`/Monitor/Traffic` shows where the connections to every monitored server come from and how much they ask for. It has a 3D globe with source → server routes and moving packets, the countries and regions, a timeline, a source → server → database diagram, ranked bars, top clients and the collection status per server.

## What the database can see (read this first)

SQL Server knows the network address of whoever opens the connection (`sys.dm_exec_connections.client_net_address`). For a web application, that is the application server, not the shopper in another country. The map therefore shows where the **database connections** come from: app servers, ETL hosts, reporting tools, DBA workstations, VPN exits and partners. Name your own networks (see below) so they appear by name and place. End-user geography is in the web tier's logs (Application Insights, Site24x7, CDN), not in the database.

## Measures

| Measure | Source | Meaning |
|---|---|---|
| Requests | `num_reads` of the connection | TDS packets received from the client. Almost every request fits in one packet, so this is close to the number of requests. |
| Responses | `num_writes` | TDS packets sent back. |
| Data in / out ≈ | packets × `net_packet_size` | Upper bound: the last packet of a message is rarely full. |
| CPU time, logical reads, writes | `sys.dm_exec_sessions` | Growth of each session's own counters between two samples. |
| Connections opened | new `session_id` + `login_time` | Sessions that appeared since the previous sample. |
| Peak sessions | count per sample | Most sessions a client held at once. |

The collector (`TrafficCollector`, a hosted service) reads the connection list of every monitored server every `Traffic:PollSeconds` (30 s by default). `TrafficAccumulator` turns the cumulative counters into differences: the first read of a server is only a baseline, a new session counts in full, and a failed read starts a new baseline. The results go into 5-minute buckets in `rpt.TrafficBuckets`, which are kept for `Traffic:KeepDays` (30) and deleted in batches once an hour. The dashboard also shows the bucket that is still open in memory, so the last minutes are visible at once. Sessions of this app (application name `VishAi ...`) are left out. A session shorter than the sampling interval is seen only if it is open at a sample.

Only one app instance collects. It holds the application lock `vishai-traffic-collector` on a dedicated connection to the application database, so several instances never count the same traffic twice. The dashboard's live (open-bucket) minutes come from that instance.

Azure SQL Database shows connections per database. A server registered with `master` as its database is read database by database, up to `Traffic:MaxAzureDatabases` (10) per sample.

Permissions on the targets: `VIEW SERVER STATE` (SQL Server, Managed Instance), `VIEW DATABASE STATE` (Azure SQL Database). The monitoring login scripts in `sql/` already grant them. Without them, the status table says "cannot read" and why.

## Places

- **Countries**: an offline IP-to-country table (`rpt.TrafficGeoDb`, one row, gzip). An administrator loads it under *Places & networks*, either with **Download latest DB-IP Lite** (`Traffic:GeoIpUrl`, this month's file, else last month's, about 5 MB) or by uploading a CSV / `.csv.gz` (`first,last,country` per line: DB-IP Lite, IP2Location LITE DB1). No client address is ever sent to an outside service. DB-IP Lite is CC BY 4.0, and the page shows the attribution.
- **Named networks** (`rpt.TrafficNetworks`): CIDR → name, kind (app / office / vpn / cloud / partner / other), optional country, city, latitude and longitude. The most specific network wins over the IP table. It is the only way private addresses (10.x, 172.16-31.x, 192.168.x, 100.64/10, fc00::/7) get a name and a place. The settings panel suggests the busiest unnamed private addresses.
- **Server places** (`rpt.TrafficSites`): the destination of each route. Pick an Azure region (`TrafficPlaces.AzureRegions`, approximate metro coordinates) or give a latitude and longitude. Row `TargetId = -1` is the default for servers without their own place.
- **Where a server is drawn**, first match wins: its own place → a named network that covers its resolved address → the country of its public or cloud address → the default place → **your time zone** (the browser's time zone, e.g. Asia/Kolkata → Mumbai; servers on localhost or a private address land there) → not drawn.
- **Auto-configure** (button in the header): previews and then saves (1) the default place from your time zone and (2) a named network `x.y.0.0/16` for each public range that servers share with their clients. That fixes office LANs that use a public range (for example 190.190.0.0/16, which the IP table puts in Argentina). The page warns when a non-cloud server is drawn by its address in a country other than your time zone's.
- Same machine, private and unplaced named networks are drawn as a ring (halo) around the server they talk to. Unknown public addresses are counted but not drawn.

## Security findings

Shown in the verdict bar, the **Security** panel (severity filter, *What to do*, MITRE ATT&CK link, 🚫 Block), the map (red dashed routes, pulsing addresses, rings round attacked servers, *Threats only* mode) and per database. Export: `GET /api/monitor/traffic/threats.csv`.

| Finding | Technique | Severity |
|---|---|---|
| Attack tool by application name (sqlmap, Havij, …) / port scanner (nmap, masscan, …) / vulnerability scanner | T1190 / T1046 / T1595.002 | critical / high / medium |
| Failed sign-ins: guessing one login; spraying (5+ logins) | T1110.001 / T1110.003 | low → high (count, internet, privileged login) |
| Guessing followed by a working connection as one of the guessed logins (names unknown: from an address that is one client, never the server's own machine) | T1078 | critical |
| Traffic or sign-ins from a network marked **blocked** | Policy | critical |
| `sa`/admin-type login from the internet; application login from an interactive tool | T1078.001 / T1078 | high / low-medium |
| Hands-on tool from the internet; first traffic from a new country or address (after a day of history) | T1133 | medium / low |
| Many connections with almost no requests (flood or scan) | T1046 | low-medium |
| Large transfer to an internet address; interactive tool pulling ≥ 1 GB | T1048 / T1213 | medium-high |
| Anonymous internet client; many host names from one address | T1036 | low |

**Failed sign-ins** are read every `Traffic:LoginFailureMinutes` from the SQL Server error log (`xp_readerrorlog`: login names and reasons; needs securityadmin) or, when that is denied, from the connectivity ring buffer (address and reason only; VIEW SERVER STATE). *Collection status* says which. Azure SQL Database exposes neither.

## Speed

The page reads hourly sums (`rpt.TrafficHourly`) for the 24 h, 7 day and 30 day views, and 5-minute rows only for the 1 h / 6 h views and the latest hour. The collector keeps the sums current: each settled hour once (the last two hours are summed again for buckets saved late), and older history six hours per poll, newest first, so after an upgrade the 24 h view gets fast first. A view is calculated once a minute and shared by everyone who opens it; ↻ asks for a new calculation. Every query runs single-threaded (`MAXDOP 1`) so it cannot take all the workers of a busy application database. If the application database still does not answer in time, the page says so (HTTP 503) instead of failing.

## Access

- Everyone who may open Monitoring can read the dashboard and the clients CSV (built-in Viewer and Operator included).
- Changing places, networks or the IP table needs Admin or the custom-role permission `monitor.settings` ("Alert and AI settings"). This is checked by the role middleware (prefix `/api/monitor/traffic`) and again in `TrafficApi`. Writes need the `X-VishAi-Request` header, and every change is written to `MonitorAudit` (`TrafficSiteSet`, `TrafficNetworkSaved`, `TrafficGeoIpLoaded`, ...).

## Settings (`Traffic` section)

| Key | Default | |
|---|---|---|
| `Traffic:Enabled` | true | Also needs `Monitor:Enabled`. |
| `Traffic:PollSeconds` | 30 | Minimum 10. |
| `Traffic:BucketMinutes` | 5 | 1 to 60. |
| `Traffic:KeepDays` | 30 | |
| `Traffic:MaxAzureDatabases` | 10 | Azure SQL connected to master. |
| `Traffic:GeoIpUrl` | DB-IP Lite country URL, `{0}` = yyyy-MM | https only. |
| `Traffic:LoginFailureMinutes` | 5 | How often failed sign-ins are read (1 to 60). |
| `Traffic:GeoIpCityUrl` | DB-IP Lite city URL, `{0}` = yyyy-MM | https only. |
| `Traffic:MaxGeoIpMb` | 160 | Upload / download limit (the city file is about 85 MB). On IIS, upload the `.csv.gz` and raise the request limit for the city file. |
| `Traffic:MapDayTiles` | NASA GIBS Blue Marble (`{z}/{y}/{x}`) | Tile URL template: https, `{z}`, `{x}`, `{y}`. Its host is added to the page's CSP. |
| `Traffic:MapNightTiles` | NASA GIBS VIIRS Black Marble | Same rules. |
| `Traffic:MapStreetTiles` | `https://tile.openstreetmap.org/{z}/{x}/{y}.png` | Same rules. For heavy use, point it at your own or a paid tile server (OSM's tile usage policy). |
| `Traffic:MapStreetMaxZoom` | 19 | |

## Code and tests

- `Services/Monitoring/Traffic/`: `IpGeo.cs` (address maths, `GeoIpTable`, `PlaceResolver`), `TrafficAccumulator.cs`, `TrafficCollector.cs`, `TrafficGeo.cs` (options, Azure regions, cached tables), `TrafficReport.cs` (pure `Build` + SQL read), `TrafficLoginWatch.cs` (failed sign-ins), `TrafficThreats.cs` (pure detection), `TrafficApi.cs`.
- Schema: migrations `traf-001-database-traffic`, `traf-002-login-failures` in `Data/DbaMigrations.cs`; entities in `Data/TrafficEntities.cs`.
- Globe: `wwwroot/js/traffic-globe.js` (ES module, `window.VAGlobe`) over MapLibre GL 6.23.1 (`wwwroot/lib/maplibre-gl-6.23.1/`, BSD-3, verified against the npm sha512). Sources: NASA GIBS (public domain, no key), OpenStreetMap (© contributors, ODbL; the page sends a referrer as OSM requires), built-in offline NASA tiles z0–3 in `wwwroot/data/globe/` made by `scripts/build-globe-tiles.mjs`. `Services/Monitoring/Traffic/TrafficMap.cs` validates the tile templates and widens the CSP for `/Monitor/Traffic` only.
- City table: `GeoIpTable` keeps sorted start arrays per address family (IPv6 per /64) with a shared place list (city, region, lat/lon); stored as gzip binary (`VAGEO2`). Measured on the real DB-IP files: country 711k ranges, 11 MB held, loads in 25 ms; city 7.5 M ranges and 564k places, about 160 MB held, 30 MB stored, loads in about 0.4 s, first parse about 30 s. `VISHAI_GEO_DIR=<folder with the two .csv.gz>` runs that measurement as a test.
- Page `Pages/Monitor/Traffic.cshtml`, `wwwroot/js/traffic.js`, `wwwroot/css/traffic.css`. The flat fallback map data `wwwroot/data/world-countries.json` is built from Natural Earth (public domain) by `scripts/build-world-map.mjs` (shapes 1:110m, names and label points 1:50m so small countries still get a point). The projection is Equal Earth, computed in the page.
- Tests: `tests/ReportScheduler.Tests/TrafficTests.cs` (pure tests plus `TrafficLocalDbTests`: the real DMV query, the collector, real failed sign-ins and the stored-bucket report on LocalDB), `TrafficSecurityTests.cs` (every finding rule, sign-in parsing, placement). Browser: `tests/qa/qa_traffic.py` (app on a scratch application database; `QA_GEOIP_FILE` uploads a table first).

## Not verified

- No live Azure SQL Database or Managed Instance was available. The DMV query uses only columns those platforms document, and the Azure `master` loop is untested against a real logical server.
- Routes, the country shading and the Sankey were checked by eye with synthetic rows in a scratch database. On LocalDB, real traffic is all "same machine".

## Choosing servers and databases

The **Servers & databases** button in the filter bar opens a checklist: every monitored server, and under it every database that had traffic in the period with its requests (↑, to the server) and responses (↓, back to the clients). Untick what you do not want to see; every panel, the map, the security findings and the CSV downloads follow after a moment. **Only** keeps one server or one database, **Show all** ticks everything again. The choice is remembered in this browser. Failed sign-ins belong to a server, so they disappear only when the whole server is unticked.
