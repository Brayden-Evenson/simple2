using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.EntityFrameworkCore;
using Simple2.Contracts;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Auth;

public sealed record CurrentAccess(Guid UserId, string Email, string NormalizedEmail, bool EmailConfirmed, Role? Role)
{
    public SessionUserDto ToDto() => new(UserId, Email, EmailConfirmed, Role,
        !EmailConfirmed ? AccessState.VerificationRequired : Role is null ? AccessState.ApprovalRequired : AccessState.Active);
}

public sealed class AccessControl(AppDbContext db)
{
    public async Task<CurrentAccess?> ReadAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (principal.Identity?.IsAuthenticated != true || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return null;
        return await (from user in db.Users.AsNoTracking()
                      where user.Id == id
                      join grant in db.AccessGrants.AsNoTracking() on user.NormalizedEmail equals grant.NormalizedEmail into grants
                      from grant in grants.DefaultIfEmpty()
                      select new CurrentAccess(user.Id, user.Email!, user.NormalizedEmail!, user.EmailConfirmed, grant == null ? null : (Role?)grant.Role))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<CurrentAccess> RequireAsync(ClaimsPrincipal principal, bool admin, CancellationToken cancellationToken)
    {
        var access = await ReadAsync(principal, cancellationToken);
        if (access is null) throw new ApiFault(401, "unauthenticated", "Sign in to continue.");
        if (!access.EmailConfirmed) throw new ApiFault(403, "email_unverified", "Confirm your email before using this feature.");
        if (access.Role is null) throw new ApiFault(403, "not_whitelisted", "An administrator must approve your email for access.");
        if (admin && access.Role != Contracts.Role.Admin) throw new ApiFault(403, "admin_required", "Administrator access is required.");
        return access;
    }
}

public sealed record AccessRequirement(bool Admin) : IAuthorizationRequirement;

public sealed class AccessHandler(AccessControl access) : AuthorizationHandler<AccessRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AccessRequirement requirement)
    {
        if (context.Resource is not HttpContext http) return;
        try
        {
            await access.RequireAsync(context.User, requirement.Admin, http.RequestAborted);
            context.Succeed(requirement);
        }
        catch (ApiFault fault)
        {
            http.Items[typeof(ApiFault)] = fault;
            context.Fail();
        }
    }
}

public sealed class JsonAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Succeeded) { await next(context); return; }
        var fault = context.Items[typeof(ApiFault)] as ApiFault ?? new ApiFault(401, "unauthenticated", "Sign in to continue.");
        context.Response.StatusCode = fault.Status;
        await context.Response.WriteAsJsonAsync(fault.Error, JsonDefaults.Options, context.RequestAborted);
    }
}
