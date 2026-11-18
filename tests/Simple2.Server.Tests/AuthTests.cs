using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Simple2.Contracts;
using Simple2.Server.Auth;
using Simple2.Server.Data;

namespace Simple2.Server.Tests;

public sealed class AuthTests
{
    [Fact]
    public async Task Registration_verification_limited_login_approval_and_logout_follow_contract()
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        Assert.Null((await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"))).User);
        var registered = await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("  Someone@Example.test  ", TestApp.Password));
        Assert.Equal(HttpStatusCode.Accepted, registered.StatusCode);
        Assert.Null((await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"))).User);
        var pending = await browser.LoginAsync("someone@example.test");
        Assert.Equal(AccessState.VerificationRequired, pending.User!.Access);
        Assert.Null(pending.User.Role);
        await Browser.ErrorAsync(await browser.Http.GetAsync("/api/conversations"), HttpStatusCode.Forbidden, "email_unverified");
        var link = await app.ConfirmationAsync("someone@example.test");
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Http.PostAsJsonAsync("/api/auth/confirm-email", link)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Http.PostAsJsonAsync("/api/auth/confirm-email", link)).StatusCode);
        var approval = await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"));
        Assert.Equal(AccessState.ApprovalRequired, approval.User!.Access);
        await Browser.ErrorAsync(await browser.Http.GetAsync("/api/conversations"), HttpStatusCode.Forbidden, "not_whitelisted");
        await app.SetGrantAsync("SOMEONE@example.test", Role.Regular);
        Assert.Equal(AccessState.Active, (await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"))).User!.Access);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/api/conversations")).StatusCode);
        await Browser.ErrorAsync(await browser.Http.GetAsync("/api/admin/access"), HttpStatusCode.Forbidden, "admin_required");
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Http.PostAsync("/api/auth/logout", null)).StatusCode);
        await browser.RefreshCsrfAsync();
        Assert.Null((await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"))).User);
        await Browser.ErrorAsync(await browser.Http.PostAsync("/api/auth/logout", null), HttpStatusCode.Unauthorized, "unauthenticated");
        var persisted = await app.InDbAsync(db => db.Users.SingleAsync());
        Assert.Equal("SOMEONE@EXAMPLE.TEST", persisted.NormalizedEmail);
        Assert.NotEqual(TestApp.Password, persisted.PasswordHash);
    }

    [Fact]
    public async Task Duplicate_registration_is_generic_and_does_not_change_password_or_grants()
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        var first = await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("person@example.test", TestApp.Password));
        var second = await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("PERSON@example.test", "Different-password-234!"));
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(1, await app.InDbAsync(db => db.Users.CountAsync()));
        Assert.Null((await browser.LoginAsync("Person@example.test")).User!.Role);
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("person@example.test", "Different-password-234!")), HttpStatusCode.Unauthorized, "invalid_credentials");
    }

    [Theory]
    [InlineData("invalid", "A-strong-password-194!", "email")]
    [InlineData("person@example.test", "short", "password")]
    [InlineData("person@example.test", "alllowercasepassword", "password")]
    public async Task Registration_validation_is_safe(string email, string password, string field)
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        var response = await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest(email, password));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiError>();
        Assert.True(error!.FieldErrors!.ContainsKey(field));
        Assert.Equal(0, await app.InDbAsync(db => db.Users.CountAsync()));
    }

    [Fact]
    public async Task Confirmation_does_not_sign_in_or_switch_accounts_and_uses_trusted_origin()
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        browser.Http.DefaultRequestHeaders.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.Accepted, (await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("new@example.test", TestApp.Password))).StatusCode);
        var link = await app.ConfirmationAsync("new@example.test");
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Http.PostAsJsonAsync("/api/auth/confirm-email", link)).StatusCode);
        Assert.Null((await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"))).User);
        var other = await app.SeedUserAsync("other@example.test");
        Assert.Equal(other.Id, (await browser.LoginAsync("other@example.test")).User!.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Http.PostAsJsonAsync("/api/auth/confirm-email", link)).StatusCode);
        Assert.Equal(other.Id, (await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"))).User!.Id);
    }

    [Fact]
    public async Task Invalid_expired_and_missing_confirmation_tokens_fail_safely()
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("new@example.test", TestApp.Password));
        var link = await app.ConfirmationAsync("new@example.test");
        foreach (var invalid in new[] { new ConfirmEmailRequest("bad", "bad"), link with { Code = "!bad!" }, link with { UserId = Guid.NewGuid().ToString() }, link with { Code = "" } })
            await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync("/api/auth/confirm-email", invalid), HttpStatusCode.BadRequest, "invalid_confirmation");
        // Same provider, controlled expiration policy; no fake verification bypass.
        app.Services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value.TokenLifespan = TimeSpan.FromSeconds(-1);
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync("/api/auth/confirm-email", link), HttpStatusCode.BadRequest, "invalid_confirmation");
        Assert.False((await app.InDbAsync(db => db.Users.SingleAsync())).EmailConfirmed);
    }

    [Fact]
    public async Task Resend_is_generic_and_throttled_by_normalized_email()
    {
        await using var app = new TestApp(settings: new()
        {
            ["RATE_LIMIT_VERIFICATION_EMAIL_PERMITS"] = "1", ["RATE_LIMIT_VERIFICATION_EMAIL_WINDOW_SECONDS"] = "180"
        });
        using var browser = await app.BrowserAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await browser.Http.PostAsJsonAsync("/api/auth/resend-verification", new ResendVerificationRequest("NOBODY@example.test"))).StatusCode);
        var response = await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest(" nobody@EXAMPLE.test ", TestApp.Password));
        Assert.Equal(TimeSpan.FromSeconds(180), response.Headers.RetryAfter?.Delta);
        await Browser.ErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limited");
    }

    [Fact]
    public async Task Invalid_credentials_and_configured_lockout_are_non_enumerating()
    {
        await using var app = new TestApp(settings: new()
        {
            ["RATE_LIMIT_LOGIN_LOCKOUT_ATTEMPTS"] = "2", ["RATE_LIMIT_LOGIN_LOCKOUT_SECONDS"] = "120",
            ["RATE_LIMIT_LOGIN_EMAIL_PERMITS"] = "3", ["RATE_LIMIT_LOGIN_EMAIL_WINDOW_SECONDS"] = "180"
        });
        await app.SeedUserAsync("person@example.test");
        using var browser = await app.BrowserAsync();
        var unknown = await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("unknown@example.test", "wrong"));
        var generic = await unknown.Content.ReadAsStringAsync();
        var beforeFailures = DateTimeOffset.UtcNow;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var invalid = await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("person@example.test", "wrong"));
            Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
            Assert.Equal(generic, await invalid.Content.ReadAsStringAsync());
        }
        var locked = await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("person@example.test", TestApp.Password));
        Assert.Equal(generic, await locked.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        var lockoutEnd = (await app.InDbAsync(db => db.Users.SingleAsync())).LockoutEnd;
        Assert.NotNull(lockoutEnd);
        Assert.InRange(lockoutEnd.Value, beforeFailures.AddSeconds(120), DateTimeOffset.UtcNow.AddSeconds(120));
        var throttled = await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("PERSON@example.test", TestApp.Password));
        Assert.Equal(TimeSpan.FromSeconds(180), throttled.Headers.RetryAfter?.Delta);
        await Browser.ErrorAsync(throttled, HttpStatusCode.TooManyRequests, "rate_limited");
    }

    [Fact]
    public async Task Cookie_expires_after_fixed_eight_hours_and_a_tampered_cookie_never_authenticates()
    {
        var clock = new SessionClock();
        await using var app = new TestApp(configure: services =>
            services.Configure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options => options.TimeProvider = clock));
        await app.SeedUserAsync("user@example.test");
        using var browser = await app.BrowserAsync();
        await browser.LoginAsync("user@example.test");
        clock.Advance(TimeSpan.FromHours(7));
        Assert.NotNull((await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"))).User);
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        Assert.Null((await Browser.ReadAsync<SessionDto>(await browser.Http.GetAsync("/api/auth/me"))).User);
        await Browser.ErrorAsync(await browser.Http.GetAsync("/api/conversations"), HttpStatusCode.Unauthorized, "unauthenticated");
        using var attacker = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });
        attacker.DefaultRequestHeaders.Add("Cookie", "Simple2.Development.Session=forged-admin-cookie");
        attacker.DefaultRequestHeaders.Add("X-User-Id", Guid.NewGuid().ToString());
        attacker.DefaultRequestHeaders.Add("X-Role", "Admin");
        await Browser.ErrorAsync(await attacker.GetAsync("/api/admin/documents"), HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task Email_failure_keeps_new_account_and_resend_recovers()
    {
        var delivery = new FailingDelivery();
        await using var app = new TestApp(configure: services => { services.RemoveAll<IConfirmationEmail>(); services.AddSingleton<IConfirmationEmail>(delivery); });
        using var browser = await app.BrowserAsync();
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("person@example.test", TestApp.Password)), HttpStatusCode.ServiceUnavailable, "email_unavailable");
        Assert.Equal(1, await app.InDbAsync(db => db.Users.CountAsync()));
        delivery.Fail = false;
        Assert.Equal(HttpStatusCode.Accepted, (await browser.Http.PostAsJsonAsync("/api/auth/resend-verification", new ResendVerificationRequest("person@example.test"))).StatusCode);
        Assert.Equal(1, delivery.Delivered);
    }

    private sealed class SessionClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan interval) => now += interval;
    }

    private sealed class FailingDelivery : IConfirmationEmail
    {
        public bool Fail = true;
        public int Delivered;
        public Task SendAsync(AppUser user, string encodedToken, CancellationToken cancellationToken)
        {
            if (Fail) throw new Simple2.Server.Infrastructure.ApiFault(503, "email_unavailable", "Email delivery is temporarily unavailable. Try resending confirmation later.");
            Delivered++;
            return Task.CompletedTask;
        }
    }
}
