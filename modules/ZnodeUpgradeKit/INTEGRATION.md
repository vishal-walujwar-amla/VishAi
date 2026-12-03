# Adding Znode UpgradeKit to another application

This guide is for developers who want to add the ZnodeUpgrade pages and jobs to an existing ASP.NET Core application (.NET 8 or .NET 10). A working example is in [samples/EmbedInMyApp](samples/EmbedInMyApp).

## What the host must already have

- ASP.NET Core 8.0 or 10.0 with **Razor Pages** available. An MVC-only application can call `AddRazorPages()` / `MapRazorPages()` next to its controllers.
- **Authentication** of any kind (cookies, OpenID Connect, Identity...). The kit reads only the signed-in user's name, roles and permission claims.
- A **SQL Server** database the kit may create a schema in. It can be the host's own database.

## Step 1: reference the kit

Pick one:

- **Project reference.** Copy the `src/Znode.UpgradeKit` folder into the solution and add:
  ```xml
  <ProjectReference Include="..\Znode.UpgradeKit\Znode.UpgradeKit.csproj" />
  ```
- **NuGet package.** Build the package with `dotnet pack src/Znode.UpgradeKit -c Release -o ./nupkg`. Put it on your feed, then `dotnet add package Znode.UpgradeKit`.

The kit brings its own packages: Hangfire, EF Core SQL Server (8.x or 10.x to match the host), Microsoft.Data.SqlClient, Cronos and MailKit.

> **EF Core version.** If the host already uses EF Core, its major version must match the target framework: EF Core 8 on net8.0, EF Core 10 on net10.0.

## Step 2: register it

```csharp
using Znode.UpgradeKit.Integration;

builder.Services.AddZnodeUpgradeKit(builder.Configuration, o =>
{
    o.AdminRole = "Administrator";                 // the host's admin role name
    o.Layout = "/Pages/Shared/_Layout.cshtml";     // show the pages inside the host's layout (optional)
});
// ...
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapRazorPages();          // the kit's pages: area "ZnodeUpgrade", all under /ZnodeUpgrade
app.MapZnodeUpgradeKit();     // the kit's APIs: /api/znode-upgrade, /api/post-migration, /api/script-jobs, /api/zuk
```

Configuration (values from user-secrets, environment variables or a key vault):

```json
"ConnectionStrings": { "ZnodeUpgradeKit": "Server=...;Database=...;Encrypt=True;..." },
"ZnodeUpgradeKit": { "Schema": "zup", "Hangfire": "Own" }
```

When the application starts, the kit:

1. creates its schema and tables (`ApplyMigrationsOnStart`);
2. registers the approved scheduled script jobs with Hangfire.

All options are listed in [README.md](README.md#settings-znodeupgradekit-section).

## Step 3: give people access

Every kit page needs a signed-in user. What a person may do is decided by `ZukAccess`:

| Who | May |
|---|---|
| The role in `AdminRole` | Everything, including the administrator-only actions: script library and post-migration menus, approving script jobs, restore |
| A claim of type `perm` (`PermissionClaim`) | `view.znode`, `znode.run`, `view.postmig`, `postmig.run`, `view.scriptjobs`, `scriptjobs.edit`, `scriptjobs.run` (run and edit also give view) |

To add permissions from the host's own rights model, issue those claims at sign-in (an `IClaimsTransformation` works too). You can also decide in code instead:

```csharp
ZukAccess.Resolver = (user, permission) => permission switch
{
    "znode.run" => user.IsInRole("ReleaseManager"),
    _ => null    // null: use the default rules
};
```

## Step 4 (optional): plug in the host's services

Register your own implementation before or after `AddZnodeUpgradeKit`. The kit keeps yours.

| Interface | Default | Replace it to... |
|---|---|---|
| `IZukConnectionSource` | `ZukConnectionStore`: Connections page plus `ZnodeUpgradeKit:Connections` | list the databases the host already knows, for example one per tenant or store. References must be at most 20 characters, such as `t:42` |
| `IZukMailer` | SMTP through `ZnodeUpgradeKit:Smtp`. Without a host it does nothing | send through the host's mail service |
| `IZukUserDirectory` | a user name that is an e-mail address | look up the e-mail of the user who started an upgrade |
| `OperationTracker` (virtual methods) | writes to the log | feed the host's own progress or notification UI |

Example connection source:

```csharp
public sealed class TenantDatabases : IZukConnectionSource
{
    public Task<IReadOnlyList<ZukInstance>> ListAsync(ClaimsPrincipal user, CancellationToken ct) => ...;   // new ZukInstance("t:42", "Store 42 UAT", "Tenants", "sql01")
    public Task<ResolvedEndpoint?> ResolveAsync(string reference, CancellationToken ct) => ...;            // new ResolvedEndpoint(name, new SqlConnectionStringBuilder(cs))
    public Task<string?> WriteGateAsync(string reference, CancellationToken ct) => ...;                   // null = script jobs may write
}
builder.Services.AddScoped<IZukConnectionSource, TenantDatabases>();
```

## Layout and menu

The kit's pages always show the kit's own menu at the top. Every link in that menu stays inside the kit.

- **Without `Layout`**, the pages use the kit's own frame: Bootstrap 5.3 from jsDelivr, a light/dark switch, and the user name.
- **With `Layout`**, they use the host's layout. That layout must:
  - load Bootstrap **5.3** CSS and `bootstrap.bundle` JS;
  - render the `Scripts` section with `@await RenderSectionAsync("Scripts", required: false)`.

Add a link to `/ZnodeUpgrade` in the host's own menu. `ExtraNav` adds the host's links to the kit's menu.

Static files are served from `/_content/Znode.UpgradeKit/...`, so the host needs `app.UseStaticFiles()` (or `MapStaticAssets()`).

A Content-Security-Policy must allow:

- inline scripts and styles;
- `https://cdn.jsdelivr.net`, only when the kit's own layout is used.

### "Znode is upgrading" pop-up

While an upgrade is queued, running or waiting for a decision, every kit page shows a pop-up at the top right. It has the client project, the database, the step, a progress bar and the time so far. When the run ends, it says how it ended for a few seconds. Only users who may open ZnodeUpgrade (`view.znode`) see it.

To show it on **all pages of the host**, not only the kit's, add these two tags to the host's layout for those users. Change the paths if the application runs under a path base.

```html
<link rel="stylesheet" href="~/_content/Znode.UpgradeKit/css/upgrade-notifier.css" />
<script src="~/_content/Znode.UpgradeKit/js/upgrade-notifier.js" data-api="/api/znode-upgrade" data-open="/ZnodeUpgrade/Upgrade?run={id}"></script>
```

The script loads only once per page, so the kit pages don't show it twice.

## Hangfire

- **`Hangfire: Own`** (default): the kit configures Hangfire storage in `HangfireSchema` and starts a server. Use this only if the host does **not** use Hangfire, because Hangfire's configuration is global per process.
- **`Hangfire: Host`**: the host already calls `AddHangfire(...)` and `AddHangfireServer(...)`. The kit's jobs go to the `default` queue of the host's servers.

Every server that can pick up the kit's jobs must have the kit registered (`AddZnodeUpgradeKit`), because the jobs are resolved from DI.

The kit never maps the Hangfire dashboard. The host decides who may see it.

## Path base, proxies, several instances

- **Virtual directory.** Hosting under a sub-path (`app.UsePathBase("/admin")`, or an IIS application) works: pages and scripts build every URL from the request's path base.
- **Several instances.** They can share the kit's database. Hangfire SQL locks and the run tables' unique indexes keep one run per database. Every instance must share the Data Protection keys, either through the host's key storage or `PersistDataProtectionKeys: true`. Otherwise saved connections cannot be decrypted on the other instances.

## Using an existing VishAi database

Set `Schema` to `rpt` and point `ConnectionString` at the VishAi application database. The kit sees the existing script library, runs, menus and jobs, because it uses the same tables and migration ids.

The upgrade lock on target databases has the same name in both, so the two applications can never upgrade one database at the same time.

The kit does not read VishAi's registered servers or Server Vault. Add the same instances on the kit's Connections page, or provide them through `IZukConnectionSource`. Old runs keep their `m:`/`v:` references as history.

## Checklist

- [ ] `ConnectionStrings:ZnodeUpgradeKit` set outside source control
- [ ] `AddZnodeUpgradeKit`, `MapRazorPages`, `MapZnodeUpgradeKit` in `Program.cs`, after authentication and authorization
- [ ] Administrators carry `AdminRole`; other people carry `perm` claims (or `ZukAccess.Resolver`)
- [ ] `Hangfire` set to `Own` or `Host` to match the host
- [ ] Data Protection keys persisted and shared between instances
- [ ] Host layout (if used) loads Bootstrap 5.3 and renders `Scripts`
- [ ] Connections added (or `IZukConnectionSource` registered), with **Allow changes** only where script jobs may write
