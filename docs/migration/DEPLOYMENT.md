# Deploying the migration engine

The engine is part of the VishAi console. It needs two outbound network paths, one to the source and one to the destination SQL endpoint, and enough disk for script packages when modes A or C are used.
It does not need, and does not use, a path between the two SQL servers. It never tries to bypass a firewall or an organisation's security policy.

## Where it can run
| Place | Notes |
|---|---|
| Windows workstation | Run `scripts\Start-VishAi.ps1`. Windows authentication uses the signed-in account; Microsoft Entra default uses the Azure CLI / Visual Studio sign-in. |
| On-premises application server (IIS or Kestrel) | See `deploy/IIS.md`. The pool identity is the Windows login. Allow its public IP in the Azure SQL firewall. |
| Docker container | See `docker-compose.example.yml`. Mount a volume for `Migration__ScriptPath`. Set `Hosting__BehindProxy=true` behind a proxy. |
| VPN-connected server | Works as long as both endpoints resolve and are reachable from it. |
| Environment with approved access to both endpoints | The only requirement. |

## Network and security checklist
1. **TLS**: keep *Encrypt* on. Azure SQL always requires TLS. For a SQL Server with a self-signed certificate, prefer installing the CA certificate; "trust the server certificate" is for servers you control.
2. **Azure SQL firewall**: add this machine's public IP (the connection test prints it when the firewall blocks it, error 40615), or use a **private endpoint**/VPN. Do not open the firewall to every address.
3. **Private endpoint**: make sure DNS resolves the server name to the private address from this machine (private DNS zone). The connection test shows the resolved address and whether it is private.
4. **Microsoft Entra**: choose *Microsoft Entra default* (managed identity, Azure CLI, environment credentials), *Managed identity of this host*, or *Microsoft Entra password*. Add the identity as a user of the database (`CREATE USER [name] FROM EXTERNAL PROVIDER`).
5. **Permissions**: source `db_datareader` plus `VIEW DATABASE STATE` (optional, for resource awareness and tracking metadata); destination `db_datawriter`, `ALTER` on tables when identity values are preserved, `VIEW DATABASE STATE` (optional).
6. **Ports**: outbound TCP 1433 (Azure SQL redirect mode may use 11000-11999 from inside Azure; from outside Azure the gateway on 1433 is used).

## Configuration
Settings live under `Migration` (environment variables use a double underscore). Nothing secret belongs in these files: connection passwords are entered in the console and stored encrypted.

| Setting | Meaning | Default |
|---|---|---|
| `Migration:ScriptPath` | Folder for script packages (modes A and C). Needs roughly the size of the data as text (about 120 MB per million small rows). | system temp `vishai-migration` |
| `Migration:KeepScriptDays` | Days to keep finished packages (0 = keep) | 30 |

Throughput settings are part of each plan (wizard step 6): batch size, smallest/largest batch, adaptive on/off, tables in parallel, command timeout, retries, pause on destination pressure, watermarks.

Example `appsettings.migration.example.json` and `docker-compose.example.yml` are in this folder.

## Operations
* Runs execute as Hangfire jobs inside the application; closing the browser does nothing. Keep the host always on (see `deploy/README.md`).
* If the host restarts mid-run the job is re-queued and continues from the last checkpoint; finished tables are skipped.
* Cancel a run from the Runs page; finished batches stay and the run can be resumed.
* The application database holds plans, runs, checkpoints, logs and watermarks (`[rpt].Migration*`). Back it up: it also holds the key that decrypts saved connections.
* Script packages contain **data** (as INSERT statements). Treat the folder like the database itself and delete it when no longer needed.

## Acceptance test
`dotnet test tests/ReportScheduler.Tests --filter "FullyQualifiedName~MigrationAcceptance"` runs the scenario at a small size (needs SQL Server LocalDB).
`$env:VISHAI_ACCEPTANCE='full'` before the command runs it at full size: more than one million rows across ten related tables.
