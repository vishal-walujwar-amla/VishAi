# Post 10x Migration

> Kit edition of the VishAi guide. Pages live under `/ZnodeUpgrade/...`, instances come from **Connections** (`/ZnodeUpgrade/Connections`), and code paths are relative to `src/Znode.UpgradeKit/`. See [../README.md](../README.md) and [../INTEGRATION.md](../INTEGRATION.md).

Work that follows the 9x → 10x upgrade (ZnodeUpgrade), organised as **menus you name yourself**: *User migration*, *Order migration*, ...
Each menu has its own scripts. You run them, in the order you set, on a target database you choose, with an optional source database.
Copying data between servers (the data migration activity) is the next phase and is not part of this module yet.

## Where it is

Left menu → **Post 10x Migration** (just below *ZnodeUpgrade from 9x to 10x*):

- **All menus** (`/ZnodeUpgrade/PostMigration`): add, rename, re-order (drag ⠿ or ▲▼) and remove menus.
- **Post-migration run history** (`/ZnodeUpgrade/PostMigration/History`): every run of every menu.
- One entry per menu you added (`/ZnodeUpgrade/PostMigration/{id}`): its databases, scripts and runs.

## Using a menu

1. **Databases.** Choose the **target** (instance + database: the 10x database). Optionally tick *Also connect a source database* and choose
   the source (for example the old 9x database). **Test connections** shows what each connection reaches and whether scripts can name one
   database from the other. The menu remembers the databases for next time.
2. **Scripts.** Administrators upload `.sql` files (several at once; a file with the same name replaces the old one after confirmation, as a
   new revision). Set the order, whether each script **runs on** the *Target* or the *Source*, and disable scripts you do not want offered.
   Tick the scripts to run.
3. **Run.** *Check before running* validates everything; then type the target database name and press **Run selected scripts**. The run
   continues on the server when you leave the page.

## How scripts run

- One at a time, in order, each in the database it is meant for. The first error stops the run (**Stopped on error**).
- Each script is **all-or-nothing**: it runs in one transaction and is rolled back when any batch fails. A script containing a statement SQL
  Server refuses inside a transaction (ALTER DATABASE, full-text, BACKUP/RESTORE, ...) runs batch by batch; continuing then starts at the
  failed batch.
- `$(TargetDb)` and `$(SourceDb)` are replaced with the chosen database names, for example
  `INSERT INTO dbo.ZnodeUser (...) SELECT ... FROM [$(SourceDb)].dbo.ZNodeUser`. This needs both databases on the **same SQL Server**
  (not Azure SQL Database, which has no cross-database names); the check refuses it otherwise and says why.
- `GO`, `GO n` and `:setvar` work as in SSMS/SQLCMD. `USE` of another database, `:r`, `:connect`, `!!` are refused.
- `PRINT` output and every step are written to the run's log.

## When something goes wrong

- **Continue** runs the failed (or stopped) script again and carries on; completed scripts are never run again. Fix the data, or replace the
  script in the menu (the run uses its own copy, so for a changed script start a new run).
- **Skip** leaves the failed script out, with a reason that stays on the run.
- **Stop** cancels a running script on the server (rolled back when it ran in a transaction). A stopped run can be continued.
- A run is refused when another run is queued or running on the same database, and an old run cannot continue once a newer run of the same
  menu was started on that database. Continuing also checks that the connections still reach the same databases.

## Rights

- Administrators: everything, including menus and scripts.
- Custom roles: `view.postmig` (see menus, scripts and history) and `postmig.run` (run, stop, continue, skip). Adding menus and uploading
  scripts is never grantable. Built-in Viewer and Operator roles cannot open the module.

## Not verified

- No live Azure SQL Database / Managed Instance was available; cross-database names are refused on Azure SQL Database by rule.
- Not yet used with real Znode post-migration scripts.
