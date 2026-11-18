using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Simple2.Contracts;
using Simple2.Server.Configuration;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Auth;

public static class AuthEndpoints
{
    private static readonly StatusDto Instructions = new("If this address can receive confirmation, check your email for instructions. Email confirmation and administrator approval are required before chat.");
    private static readonly AppUser DummyUser = new() { Id = Guid.Empty, UserName = "timing-placeholder" };
    private static readonly string DummyHash = new PasswordHasher<AppUser>().HashPassword(DummyUser, Guid.NewGuid().ToString("N"));

    public static void MapAuth(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/auth");
        group.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Ok(new CsrfDto(antiforgery.GetAndStoreTokens(context).RequestToken!))).RequireRateLimiting("session-read");
        group.MapGet("/me", async (HttpContext context, AccessControl access) =>
            Results.Ok(new SessionDto((await access.ReadAsync(context.User, context.RequestAborted))?.ToDto()))).RequireRateLimiting("session-read");

        group.MapPost("/register", async (CredentialsRequest request, HttpContext context, UserManager<AppUser> users,
            IConfirmationEmail emailSender, EmailThrottle throttle, DatabaseWriteGate writes) =>
        {
            var email = EmailAddress.Validate(request.Email);
            ValidatePasswordLength(request.Password);
            var candidate = new AppUser { Id = Guid.NewGuid(), UserName = email, Email = email };
            var errors = new List<string>();
            foreach (var validator in users.PasswordValidators)
            {
                var result = await validator.ValidateAsync(users, candidate, request.Password);
                errors.AddRange(result.Errors.Select(x => x.Description));
            }
            if (errors.Count != 0) throw new ApiFault(400, "validation_failed", "Check the supplied values.", new() { ["password"] = errors.ToArray() });
            throttle.Check("verification", users.NormalizeEmail(email)!, 3, context);
            AppUser? user;
            using (await writes.EnterAsync(context.RequestAborted))
            {
                // Serialize normalized-email creates; duplicate registrations remain generic even under races.
                user = await users.FindByEmailAsync(email);
                if (user is null)
                {
                    var result = await users.CreateAsync(candidate, request.Password);
                    if (result.Succeeded) user = candidate;
                    else if (result.Errors.All(x => x.Code is "DuplicateEmail" or "DuplicateUserName"))
                        user = await users.FindByEmailAsync(email);
                    else throw new ApiFault(400, "validation_failed", "Check the email and password policy.");
                }
            }
            if (user is { EmailConfirmed: false })
                await emailSender.SendAsync(user, await ConfirmationEmail.TokenAsync(users, user), context.RequestAborted);
            return Results.Accepted(value: Instructions);
        }).RequireRateLimiting("public-auth");

        group.MapPost("/resend-verification", async (ResendVerificationRequest request, HttpContext context,
            UserManager<AppUser> users, IConfirmationEmail emailSender, EmailThrottle throttle) =>
        {
            var email = EmailAddress.Validate(request.Email);
            throttle.Check("verification", users.NormalizeEmail(email)!, 3, context);
            var user = await users.FindByEmailAsync(email);
            if (user is { EmailConfirmed: false })
                await emailSender.SendAsync(user, await ConfirmationEmail.TokenAsync(users, user), context.RequestAborted);
            return Results.Accepted(value: Instructions);
        }).RequireRateLimiting("public-auth");

        group.MapPost("/confirm-email", async (ConfirmEmailRequest request, UserManager<AppUser> users) =>
        {
            var invalid = new ApiFault(400, "invalid_confirmation", "This confirmation link is invalid or expired. Request a new email.");
            if (!Guid.TryParse(request.UserId, out var id) || string.IsNullOrWhiteSpace(request.Code) || request.Code.Length > 4096) throw invalid;
            string token;
            try { token = new UTF8Encoding(false, true).GetString(WebEncoders.Base64UrlDecode(request.Code)); }
            catch (Exception e) when (e is FormatException or DecoderFallbackException) { throw invalid; }
            var user = await users.FindByIdAsync(id.ToString());
            if (user is null || !await users.VerifyUserTokenAsync(user, users.Options.Tokens.EmailConfirmationTokenProvider,
                    UserManager<AppUser>.ConfirmEmailTokenPurpose, token)) throw invalid;
            if (!user.EmailConfirmed && !(await users.ConfirmEmailAsync(user, token)).Succeeded) throw invalid;
            return Results.NoContent();
        }).RequireRateLimiting("public-auth");

        group.MapPost("/login", async (CredentialsRequest request, HttpContext context, UserManager<AppUser> users,
            SignInManager<AppUser> signIn, AccessControl access, EmailThrottle throttle) =>
        {
            var email = request.Email?.Trim() ?? "";
            if (email.Length > PublicLimits.MaximumEmailLength || request.Password is null || request.Password.Length > PublicLimits.MaximumPasswordLength)
                throw InvalidCredentials();
            throttle.Check("login", users.NormalizeEmail(email)!, 10, context);
            var user = await users.FindByEmailAsync(email);
            if (user is null)
            {
                _ = users.PasswordHasher.VerifyHashedPassword(DummyUser, DummyHash, request.Password);
                throw InvalidCredentials();
            }
            var result = await signIn.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
            if (!result.Succeeded) throw InvalidCredentials();
            // Deliberately allow a limited session for unverified/unapproved accounts.
            await signIn.SignInAsync(user, isPersistent: false);
            var principal = await signIn.CreateUserPrincipalAsync(user);
            return Results.Ok(new SessionDto((await access.ReadAsync(principal, context.RequestAborted))!.ToDto()));
        }).RequireRateLimiting("public-auth");

        group.MapPost("/logout", async (HttpContext context, SignInManager<AppUser> signIn) =>
        {
            if (context.User.Identity?.IsAuthenticated != true) throw new ApiFault(401, "unauthenticated", "Sign in to continue.");
            await signIn.SignOutAsync();
            return Results.NoContent();
        });
    }

    private static ApiFault InvalidCredentials() => new(401, "invalid_credentials", "The email or password is incorrect, or sign-in is temporarily unavailable.");
    private static void ValidatePasswordLength(string? password)
    {
        if (password is null || password.Length < PublicLimits.MinimumPasswordLength || password.Length > PublicLimits.MaximumPasswordLength)
            throw ApiFault.Validation("password", $"Use {PublicLimits.MinimumPasswordLength}–{PublicLimits.MaximumPasswordLength} characters, including uppercase, lowercase, a number, and a symbol.");
    }
}
