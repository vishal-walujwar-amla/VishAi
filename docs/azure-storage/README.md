# Azure Storage Command Center

Menu **Azure Storage** (`/Storage`). It connects several Azure Storage accounts and covers:
- browsing and managing containers and files;
- understanding backup files and enforcing retention safely;
- scheduling inventory scans and cleanups through the existing Hangfire scheduler;
- auditing every operation.

| Page | Path | What it does |
|---|---|---|
| Storage overview | `/Storage` | Account health, consumption, containers, file types, tiers, largest, oldest and recent files, growth per inventory scan, and recent runs. |
| Storage accounts | `/Storage/Accounts` | Guided connection wizard (test before save), edit, rotate the secret, switch an account on or off, remove the connection, import Backups › Settings destinations. |
| Containers & files | `/Storage/Explorer` | Account › container › folder › file. Paged listing, search, upload (drag and drop, progress), download, zip, preview, copy, rename/move, delete (🗑 on a row, or tick files and use the selection bar; storage administrators and `azstorage.delete`), tier, metadata, tags, temporary links, create and delete containers. |
| Backup center | `/Storage/Backups` | Backup inventory, recovery view per backup set, retention policies, classification rules, cleanup dry run. |
| Bulk cleanup | `/Storage/Cleanup` | Many containers in every account at once: tick containers (filter, a whole account, or Select all), one set of rules (age or retention policies), one dry run for all of them with a table per container, then one confirmation (type the number of files) deletes exactly what the dry runs listed. Recent bulk cleanups reopen from the list or `?batch=`. |
| Storage jobs | `/Storage/Jobs` | Scheduled inventory scans and cleanups, approval, run now, pause/resume, history. Each run shows its per-file decisions and results and a CSV report. |
| Storage audit | `/Storage/Audit` | Every operation, including refused and failed ones. Filters and CSV export. |

The **Developer / DBA** switch in the page header hides advanced columns and sections for people who only browse, upload and download. The choice is remembered in the browser.

## Who may do what

Administrators may do everything. The built-in Viewer and Operator roles cannot open the module. Under Administration › Roles & permissions, give a custom role one of these:

| Permission | Suggested role | Allows |
|---|---|---|
| `view.azstorage` | Read only | Dashboards; account list (never secrets); container and file lists; backup inventory; policies, jobs, runs and audit. |
| `azstorage.files` | Developer | The above, plus: download, preview and zip files; upload new files; copy to a new name. Nothing can be overwritten or deleted. |
| `azstorage.manage` | Storage administrator | The above, plus: delete, move and rename files; replace files on upload; change tiers, metadata and tags; create links and containers; edit retention policies, classification rules and storage jobs; start dry runs and inventory scans; run approved jobs. |
| `azstorage.delete` | DBA (backup cleanup) | Read access, plus: start a dry run and delete exactly the backups it listed (step 3 of the Backup center). Also delete chosen files in Containers & files (🗑 on a row, or tick files and **Delete selected**; several files need the container name typed). Cannot change retention policies, move, rename or download. Give it together with `azstorage.manage` to DBAs who also set retention. |
| administrators only | Super administrator | Connect, edit and remove accounts and their secrets; approve deleting jobs; delete containers. |

An account can be limited to some custom roles (**Which custom roles may use it** in the wizard). Every handler checks this, not only the menu.

## Connecting an account

Choose one of five sign-in methods:
- **Connection string:** the easiest.
- **Account name + key.**
- **SAS token:** least privilege, but VishAi cannot create download links with it.
- **Microsoft Entra app** (service principal): tenant id, client id and secret.
- **Managed identity:** VishAi running in Azure. No secret is stored.

The secret is encrypted with ASP.NET Core Data Protection (the same keys as every other stored secret). It is never returned to the browser, logged or written to the audit; the list shows only its last 4 characters. To rotate it, edit the account and paste the new secret.

The test reads the SKU (performance tier and redundancy), the account kind, the hierarchical namespace and the blob soft-delete setting.

Subscription, resource group, region and environment are labels you enter. Discovering accounts through Azure Resource Manager is a later phase.

### Azure permissions per operation

| Operation | Azure RBAC (Entra ID / managed identity) | SAS permissions |
|---|---|---|
| Test, list containers | Storage Blob Data Reader | `ss=b`, `srt=sco`, `sp=l` |
| Account details (SKU, soft delete) | Reader on the account plus Storage Blob Data Reader; soft delete needs Storage Account Contributor or a key | not available: shown as "not readable" |
| Browse, search, inventory, backup inventory, dry run | Storage Blob Data Reader | `rl` |
| Download, preview, zip | Storage Blob Data Reader | `r` |
| Upload, copy, metadata, tags, tier | Storage Blob Data Contributor (tags: Storage Blob Data Owner) | `cw` (+ `t` for tags) |
| Delete, move, rename, cleanup | Storage Blob Data Contributor | `d` |
| Temporary links | Storage Blob Delegator plus Data Reader (user delegation SAS), or a key | not possible with a SAS sign-in |
| Create or delete containers | Storage Blob Data Contributor | `ss=b`, `srt=c`, `sp=cd` |

Keys and connection strings carry full access to the account. Prefer Microsoft Entra ID, or a SAS with only the rights you need. Storage firewalls must allow the VishAi host.

## Backups and retention

**Recognition.** Classification rules run first, in order, and can also mark files as "not a backup". After them, the built-in rules apply:
- `.bak` is a full backup, or differential / log when the name says DIFF / LOG (Ola Hallengren and similar layouts);
- `.dif` is a differential; `.trn` is a transaction log; `.bacpac` is a database export;
- `.zip`, `.7z`, `.gz`, `.tar`, `.rar` and `.sql` are application backups; `x.bak.gz` counts as a `.bak`.

**Backup sets.** A backup set groups the copies of one backup over time. Its key is the folder (without FULL/DIFF/LOG folders) plus the file name with dates and type words removed.

**Retention policies** are grandfather-father-son per backup set. A policy:
- keeps everything for N days, one copy per week for N weeks, per month for N months and per year for N years;
- always keeps the newest N copies (never fewer than 1);
- or protects its files completely.

Precedence is by priority. When policies disagree, protection wins, then keeping; the conflict is listed.

**Restore chains.** Differential and log backups newer than the oldest full backup kept by a policy are kept, because a restore of that full backup needs them.

**Files no policy covers are never deleted** by a policy cleanup. An "age only" cleanup still keeps the newest full backup of every set.

**Recovery view.** For each set it shows the age of the newest full, differential and log backup, flagging a full backup older than 8 days and a log backup older than a day. It is based on names and dates only, so chains are marked **unverified**: VishAi does not read backup headers and never restores anything.

## Cleanups: the safety rules

0. **Backup center in three steps** (top of `/Storage/Backups`, for the chosen container): **1 Retention policy** (keep every backup N days, then one per week / month, always the newest N per database; saved as the policy `Retention: <container>`; storage administrators), **2 Dry run** (runs in the background and shows the result, the file list and the CSV on the same page), **3 Delete** (exactly the dry run's files, after typing the container name). Coming back to the page shows the latest dry run and delete of that container.
1. **Dry run is the default.** A dry run (Backup center step 2, or a job in dry-run mode) lists every selected file with its decision and the reason. It deletes nothing.
2. **Deleting a dry run's files** (Backup center step 3, or Run › Delete these N files) needs administrators or the permission `azstorage.delete`:
   - The container name must be typed.
   - The dry run must have finished, be complete (not stopped at the scan limit) and be less than `AzureStorage:PreviewValidHours` old (default 24 h).
   - It can be done only once.
   - Only the files the dry run marked "Delete" are touched.
3. **Deleting jobs** run only while the job equals what an administrator approved. The approval covers the account, container, folder, selection, mode, delete limit, grace period, schedule and recipients, and the administrator types the job name. Any change withdraws the approval and removes the schedule until the job is approved again.
4. **Delete limit.** If more files are eligible than the job's limit, the run deletes nothing and fails with the count.
5. **Grace period.** A file is deleted only after it has been eligible, unchanged, for the grace hours. A changed file starts a new grace period.
6. **Every delete is checked by ETag.** A file that changed since it was checked is skipped.
7. **Azure protections are never bypassed.** Leased, legal-hold and immutable files are skipped and reported. Snapshots are deleted together with their blob.
8. **Everything is audited**: every delete, skip and failure, who started it, and which dry run or job it came from.
9. **One deleting run per container at a time** (database-enforced). A run interrupted by a restart is marked failed and never re-run on its own.
10. Blob soft delete status is shown in every delete dialog. Turn it on in Azure for a safety net.

### Bulk cleanup

- Up to 200 containers per bulk cleanup. Each container gets its own dry run (same rules), so the results, CSV and per-file decisions are the normal ones.
- Delete appears only when every dry run has finished, and needs the total number of files typed. The server re-checks each dry run (finished, complete, at most `PreviewValidHours` old, not executed before) and starts one delete run per container: same per-container lock, ETag check per file, protected files skipped, every delete audited. A container that cannot start is reported; the others go on.
- Starting the dry runs needs manage or `azstorage.delete`; deleting needs `azstorage.delete`. Accounts limited to roles are left out of the lists for everyone else.
- Retention timing uses when Azure created each blob. "Age only" (default 30 days) works in every container; "Retention policies" only deletes where a policy covers the container.

## Scheduler

Jobs use Hangfire (recurring id `storage-job-{id}`), the same as reports, backups and script jobs. Cron is read in the job's time zone. Runs are not retried automatically. Azure SDK calls retry with exponential backoff (`AzureStorage:Retries`, default 5), which also covers throttling. Notification e-mails use the configured SMTP / SendGrid settings.

## Settings (`AzureStorage:*`)

| Setting | Default | Meaning |
|---|---|---|
| `MaxScanBlobs` | 500000 | A scan stops here. A stopped cleanup scan deletes nothing. |
| `MaxStoredKeptItems` | 2000 | Kept files stored per run. Deleted, failed, protected and eligible files are always stored. |
| `MaxUploadMb` | 5120 | Largest upload and zip download. Under IIS also raise `maxAllowedContentLength`. |
| `SasMaxHours` | 168 | Longest temporary link. |
| `SearchScanLimit` | 200000 | Files a search may list. |
| `PreviewValidHours` | 24 | How long a dry run may be executed. |
| `Retries` | 5 | Azure SDK retries (exponential). |
| `AllowHttpEndpoints` | false | Allow `http://` endpoints other than this machine (storage emulator on another host only). |

## Testing

- **Unit tests:** `AzureStorageLogicTests` and `AzureStorageRightsTests` cover classification, retention, cleanup selection, the approval hash, validation and rights. `AzureStorageZipTests` covers zip entry names.
- **Pipeline tests** (`AzureStorageLocalDbTests`): LocalDB plus an in-memory storage account (`FakeStore`).
  - preview, then execute with ETag checks;
  - approval, limit and grace period;
  - inventory scan;
  - one deleting run per container, and the crash sweep;
  - per-role account scope;
  - secrets never returned.
- **Real SDK** (`AzureStorageSdkTests`) against Azurite, opt-in: `npx azurite-blob --loose --skipApiVersionCheck`, then `VISHAI_AZURITE=1 dotnet test --filter AzureStorageSdkTests`.
- **Browser:** `tests/qa/qa_azure_storage.py`, with the app on a LocalDB application database and Azurite running.
- Never point automated tests at a production storage account.

## Not built yet (next phases)

The remaining items of the requested product:
- Azure Resource Manager discovery of accounts and subscriptions.
- Azure-native lifecycle management policies, which need Resource Manager.
- Cost estimates by region, tier and redundancy.
- Duplicate and stale-data analytics.
- Restore tests against a verification SQL Server, with RPO/RTO tracking.
- Storage alerts in the alert engine.
- The AI "Azure Storage DBA Copilot".
