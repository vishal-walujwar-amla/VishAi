using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Users;

/// <summary>
/// One-time move of the legacy configuration administrator (<c>Admin:Username</c> / <c>Admin:Password</c>) into <c>rpt.AppUsers</c>.
/// After this the setting is never used for sign-in: the account is an ordinary row, managed on the Users page like any other.
/// An existing account is never overwritten or promoted.
/// </summary>
public static class AdminProvisioner
{
    public const string MigratedBy = "migrated from Admin:Password";

    public static async Task MigrateLegacyAsync(IServiceProvider services, IConfiguration config, bool development, ILogger logger, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserService>();
        var name = string.IsNullOrWhiteSpace(config["Admin:Username"]) ? "admin" : config["Admin:Username"]!.Trim();
        var password = config["Admin:Password"];

        if (!string.IsNullOrEmpty(password))
        {
            if (!development && password.Length < 12)
                logger.LogError("Admin:Password is shorter than 12 characters, so it was NOT copied into the database. Provision the administrator with: dotnet ReportScheduler.dll admin provision --user {User}", name);
            else
            {
                var (outcome, message) = await users.ProvisionAdminAsync(name, password, "Administrator", null, MigratedBy, enforcePolicy: false, ct);
                if (outcome == ProvisionOutcome.Created) logger.LogWarning("The configuration administrator '{User}' was moved into the database (rpt.AppUsers). Remove the Admin:Password setting now: it is no longer used to sign in.", name);
                else if (outcome == ProvisionOutcome.ExistsWithOtherRole) logger.LogWarning("Admin:Password is set but '{User}' already exists with another role, so nothing was changed: {Message}", name, message);
                else logger.LogWarning("Admin:Password is still set but is no longer used to sign in ('{User}' is a database account). Remove the setting.", name);
            }
        }

        if (await users.ActiveAdministratorCountAsync(ct) == 0)
            logger.LogCritical("There is no active administrator account. Create one with: dotnet ReportScheduler.dll admin provision --user admin   (or run sql/admin/Admin_Create_Or_Migrate.sql)");
    }
}

/// <summary>
/// <c>dotnet ReportScheduler.dll admin &lt;command&gt;</c>: provisions and maintains accounts through the same <see cref="UserService"/> rules the web
/// application uses (PBKDF2 hashing, password policy, security stamp). Passwords are read without echo, or from standard input with
/// <c>--password-stdin</c>, and are never printed or logged.
/// </summary>
public static class AdminCli
{
    private const string Usage = """
        VishAi account administration

          admin provision      [--user admin] [--display "Administrator"] [--email x@y] [--password-stdin]
                               Creates an administrator. Does nothing if the user exists (never overwrites a password, never promotes).
          admin reset-password [--user admin] [--password-stdin]
                               Sets a new password, unlocks the account and ends all of its sessions (new security stamp).
          admin verify         [--user admin]
                               Shows whether the account exists, is active, its role and lockout state. Never shows the hash.
          admin hash-password  [--password-stdin]
                               Prints a password hash compatible with the application, for sql/admin/Admin_Password_Reset.sql.

        A stored hash cannot be turned back into the password. If a password is lost, reset it.
        """;

    public static bool Handles(string[] args) => args.Length > 0 && string.Equals(args[0], "admin", StringComparison.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(string[] args, string? connectionString)
    {
        var cmd = args.Length > 1 ? args[1].ToLowerInvariant() : "help";
        string? Opt(string name) { var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var stdin = args.Any(a => string.Equals(a, "--password-stdin", StringComparison.OrdinalIgnoreCase));
        var user = Opt("--user") ?? "admin";

        if (cmd is "help" or "-h" or "--help") { Console.WriteLine(Usage); return 0; }
        if (cmd == "hash-password")
        {
            var pw = ReadPassword(stdin, confirm: !stdin);
            if (pw is null) return 2;
            if (UserService.CheckPassword(pw) is { } weak) { Console.Error.WriteLine(weak); return 2; }
            Console.WriteLine(new PasswordHasher<AppUser>().HashPassword(new AppUser(), pw));
            return 0;
        }
        if (cmd is not ("provision" or "reset-password" or "verify")) { Console.Error.WriteLine($"Unknown command '{cmd}'.\n"); Console.WriteLine(Usage); return 2; }
        if (string.IsNullOrWhiteSpace(connectionString)) { Console.Error.WriteLine("ConnectionStrings:SchedulerDb is not configured (user-secrets in Development, or ConnectionStrings__SchedulerDb)."); return 2; }

        await DbBootstrapper.EnsureSchemaAsync(connectionString, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var users = new UserService(db, cache);

        switch (cmd)
        {
            case "verify":
            {
                var u = await users.FindAsync(user);
                if (u is null) { Console.WriteLine($"No account named '{user}'."); return 1; }
                var locked = u.LockedUntilUtc is { } t && t > DateTime.UtcNow;
                Console.WriteLine($"User: {u.UserName}\nDisplay name: {u.DisplayName}\nRole: {u.Role}\nActive: {u.IsActive}\nLocked: {(locked ? "until " + u.LockedUntilUtc!.Value.ToString("u") : "no")}\nLast sign-in (UTC): {u.LastLoginUtc?.ToString("u") ?? "never"}\nActive administrators: {await users.ActiveAdministratorCountAsync()}");
                return u.IsActive && u.Role == Roles.Admin ? 0 : 1;
            }
            case "provision":
            {
                var existing = await users.FindAsync(user);
                if (existing is not null) { var (_, m) = await users.ProvisionAdminAsync(user, "unused", null, null, "cli"); Console.WriteLine(m); return existing.Role == Roles.Admin ? 0 : 1; }
                var pw = ReadPassword(stdin, confirm: !stdin);
                if (pw is null) return 2;
                var (outcome, message) = await users.ProvisionAdminAsync(user, pw, Opt("--display"), Opt("--email"), "cli: admin provision");
                Console.WriteLine(message);
                return outcome == ProvisionOutcome.Created ? 0 : 1;
            }
            default:
            {
                if (await users.FindAsync(user) is null) { Console.Error.WriteLine($"There is no account named '{user}'. Use 'admin provision' to create it."); return 1; }
                var pw = ReadPassword(stdin, confirm: !stdin);
                if (pw is null) return 2;
                var error = await users.ResetPasswordByNameAsync(user, pw);
                Console.WriteLine(error ?? $"Password for '{user}' changed. The account is unlocked and its existing sessions end within 30 seconds.");
                return error is null ? 0 : 1;
            }
        }
    }

    private static string? ReadPassword(bool fromStdin, bool confirm)
    {
        if (fromStdin || Console.IsInputRedirected) return Console.In.ReadLine();
        var first = ReadHidden("New password: ");
        if (confirm && ReadHidden("Repeat password: ") != first) { Console.Error.WriteLine("The two passwords do not match."); return null; }
        return first;
    }

    private static string ReadHidden(string prompt)
    {
        Console.Write(prompt);
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString();
    }
}
