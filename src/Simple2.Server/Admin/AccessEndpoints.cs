using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Simple2.Contracts;
using Simple2.Server.Auth;
using Simple2.Server.Configuration;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Admin;

public static class AccessEndpoints
{
    public static void MapAccessGrants(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/admin/access").RequireAuthorization("AdminAccess");
        group.MapGet("", async (int? offset, int? limit, AppDbContext db, CancellationToken ct) =>
        {
            var (start, count) = Pagination.Validate(offset, limit);
            var total = await db.AccessGrants.CountAsync(ct);
            var items = await (from grant in db.AccessGrants.AsNoTracking().OrderBy(x => x.NormalizedEmail).ThenBy(x => x.Id).Skip(start).Take(count)
                               join user in db.Users.AsNoTracking() on grant.NormalizedEmail equals user.NormalizedEmail into users
                               from user in users.DefaultIfEmpty()
                               orderby grant.NormalizedEmail, grant.Id
                               select new AccessGrantDto(grant.Id, grant.Email, grant.Role, user != null, user != null && user.EmailConfirmed)).ToListAsync(ct);
            return Results.Ok(new Page<AccessGrantDto>(items, total, start, count));
        });
        group.MapPut("", async (PutAccessGrantRequest request, HttpContext context, AppDbContext db,
            ILookupNormalizer normalizer, AccessControl access, DatabaseWriteGate writes, TimeProvider time) =>
        {
            var email = EmailAddress.Validate(request.Email);
            if (!Enum.IsDefined(request.Role)) throw ApiFault.Validation("role", "Choose Regular or Admin.");
            var normalized = normalizer.NormalizeEmail(email);
            using var write = await writes.EnterAsync(context.RequestAborted);
            await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
            var caller = await access.RequireAsync(context.User, true, context.RequestAborted);
            var grant = await db.AccessGrants.SingleOrDefaultAsync(x => x.NormalizedEmail == normalized, context.RequestAborted);
            if (grant is not null && grant.Role == Role.Admin && request.Role != Role.Admin)
                await GuardChangeAsync(grant, caller, db, context.RequestAborted);
            var now = time.GetUtcNow();
            if (grant is null)
            {
                grant = new AccessGrant { Email = email, NormalizedEmail = normalized, Role = request.Role, CreatedAt = now, UpdatedAt = now };
                db.AccessGrants.Add(grant);
            }
            else { grant.Email = email; grant.Role = request.Role; grant.UpdatedAt = now; }
            await db.SaveChangesAsync(context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
            var state = await db.Users.AsNoTracking().Where(x => x.NormalizedEmail == normalized)
                .Select(x => new { x.EmailConfirmed }).SingleOrDefaultAsync(context.RequestAborted);
            return Results.Ok(new AccessGrantDto(grant.Id, grant.Email, grant.Role, state is not null, state?.EmailConfirmed ?? false));
        });
        group.MapDelete("/{id:guid}", async (Guid id, HttpContext context, AppDbContext db,
            AccessControl access, DatabaseWriteGate writes) =>
        {
            using var write = await writes.EnterAsync(context.RequestAborted);
            await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
            var caller = await access.RequireAsync(context.User, true, context.RequestAborted);
            var grant = await db.AccessGrants.SingleOrDefaultAsync(x => x.Id == id, context.RequestAborted) ?? throw ApiFault.NotFound();
            if (grant.Role == Role.Admin) await GuardChangeAsync(grant, caller, db, context.RequestAborted);
            else if (grant.NormalizedEmail == caller.NormalizedEmail) throw ApiFault.AdminSafety();
            db.AccessGrants.Remove(grant);
            await db.SaveChangesAsync(context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        });
    }

    internal static async Task GuardChangeAsync(AccessGrant target, CurrentAccess caller, AppDbContext db, CancellationToken ct)
    {
        if (target.NormalizedEmail == caller.NormalizedEmail) throw ApiFault.AdminSafety();
        var usable = from grant in db.AccessGrants
                     join user in db.Users on grant.NormalizedEmail equals user.NormalizedEmail
                     where grant.Role == Role.Admin && user.EmailConfirmed
                     select grant.NormalizedEmail;
        if (await usable.ContainsAsync(target.NormalizedEmail, ct) && await usable.CountAsync(ct) <= 1) throw ApiFault.AdminSafety();
    }

}
