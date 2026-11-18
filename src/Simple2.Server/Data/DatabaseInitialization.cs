using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Simple2.Contracts;
using Simple2.Server.Configuration;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Data;

public static class DatabaseInitialization
{
    public const string DefaultAccessSeeded = "DefaultAccessSeeded";

    public static async Task InitializeAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ServerSettings>();
        var normalizer = scope.ServiceProvider.GetRequiredService<ILookupNormalizer>();
        // Validate even on an existing database, without reapplying the values.
        var defaults = ParseDefaults(settings.DefaultUserEmails, settings.DefaultAdminEmails, normalizer);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var write = await services.GetRequiredService<DatabaseWriteGate>().EnterAsync(cancellationToken);
        await db.Database.MigrateAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.InitializationStates.AnyAsync(x => x.Name == DefaultAccessSeeded, cancellationToken))
        {
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            foreach (var entry in defaults.Values)
            {
                var existing = await db.AccessGrants.SingleOrDefaultAsync(x => x.NormalizedEmail == entry.NormalizedEmail, cancellationToken);
                if (existing is null)
                    db.AccessGrants.Add(new AccessGrant { Email = entry.Email, NormalizedEmail = entry.NormalizedEmail, Role = entry.Role, CreatedAt = now, UpdatedAt = now });
                else if (entry.Role == Role.Admin && existing.Role != Role.Admin)
                {
                    existing.Role = Role.Admin;
                    existing.UpdatedAt = now;
                }
            }
            db.InitializationStates.Add(new InitializationState { Name = DefaultAccessSeeded });
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (!await db.AccessGrants.AnyAsync(x => x.Role == Role.Admin, cancellationToken))
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Simple2.Setup").LogWarning(
                "No Admin email grant exists. Configure DEFAULT_WHITELISTED_ADMIN_EMAILS before first initialization, or run --bootstrap-admin with the host stopped. No default users or passwords are created.");
    }

    internal static Dictionary<string, DefaultGrant> ParseDefaults(string users, string admins, ILookupNormalizer normalizer)
    {
        var grants = new Dictionary<string, DefaultGrant>(StringComparer.OrdinalIgnoreCase);
        Add(users, Role.Regular, "DEFAULT_WHITELISTED_USER_EMAILS");
        Add(admins, Role.Admin, "DEFAULT_WHITELISTED_ADMIN_EMAILS");
        return grants;

        void Add(string raw, Role role, string setting)
        {
            foreach (var item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (item.Length == 0) continue;
                if (!EmailAddress.IsValid(item)) throw new InvalidOperationException($"{setting} contains an invalid email address.");
                var normalized = normalizer.NormalizeEmail(item);
                grants[normalized] = new(item, normalized, role);
            }
        }
    }

    public static async Task BootstrapAdminAsync(IServiceProvider services, string email, CancellationToken cancellationToken = default)
    {
        if (!EmailAddress.IsValid(email.Trim())) throw new InvalidOperationException("--bootstrap-admin requires a valid email address.");
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var write = await services.GetRequiredService<DatabaseWriteGate>().EnterAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.AccessGrants.AnyAsync(x => x.Role == Role.Admin, cancellationToken))
            throw new InvalidOperationException("Bootstrap refused: an Admin grant already exists. Use the Admin API.");
        var display = email.Trim();
        var normalized = scope.ServiceProvider.GetRequiredService<ILookupNormalizer>().NormalizeEmail(display);
        var grant = await db.AccessGrants.SingleOrDefaultAsync(x => x.NormalizedEmail == normalized, cancellationToken);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        if (grant is null)
            db.AccessGrants.Add(new AccessGrant { Email = display, NormalizedEmail = normalized, Role = Role.Admin, CreatedAt = now, UpdatedAt = now });
        else { grant.Role = Role.Admin; grant.UpdatedAt = now; }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal sealed record DefaultGrant(string Email, string NormalizedEmail, Role Role);
}
