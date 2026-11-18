using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simple2.Contracts;
using Simple2.Server.Admin;
using Simple2.Server.Auth;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Tests;

public sealed class AccessGrantTests
{
    [Fact]
    public async Task Grants_precede_accounts_and_upsert_normalized_email_without_exposing_user_ids()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("admin@example.test");
        using var admin = await app.BrowserAsync();
        await admin.LoginAsync("admin@example.test");
        var grant = await Browser.ReadAsync<AccessGrantDto>(await admin.Http.PutAsJsonAsync("/api/admin/access", new PutAccessGrantRequest(" Future@Example.test ", Role.Regular)));
        Assert.False(grant.Registered);
        Assert.False(grant.EmailConfirmed);
        var promoted = await Browser.ReadAsync<AccessGrantDto>(await admin.Http.PutAsJsonAsync("/api/admin/access", new PutAccessGrantRequest("future@example.test", Role.Admin)));
        Assert.Equal(grant.Id, promoted.Id);
        Assert.Equal(Role.Admin, promoted.Role);
        using var future = await app.BrowserAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await future.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("future@example.test", TestApp.Password))).StatusCode);
        var pending = await future.LoginAsync("future@example.test");
        Assert.Equal(Role.Admin, pending.User!.Role);
        Assert.Equal(AccessState.VerificationRequired, pending.User.Access);
        await future.Http.PostAsJsonAsync("/api/auth/confirm-email", await app.ConfirmationAsync("future@example.test"));
        Assert.Equal(HttpStatusCode.OK, (await future.Http.GetAsync("/api/admin/access")).StatusCode);
        var confirmed = await Browser.ReadAsync<AccessGrantDto>(await admin.Http.PutAsJsonAsync("/api/admin/access", new PutAccessGrantRequest("FUTURE@example.test", Role.Regular)));
        Assert.True(confirmed.Registered);
        Assert.True(confirmed.EmailConfirmed);
        await Browser.ErrorAsync(await future.Http.GetAsync("/api/admin/access"), HttpStatusCode.Forbidden, "admin_required");
        Assert.Equal(HttpStatusCode.OK, (await future.Http.GetAsync("/api/conversations")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Http.DeleteAsync($"/api/admin/access/{grant.Id}")).StatusCode);
        await Browser.ErrorAsync(await future.Http.GetAsync("/api/conversations"), HttpStatusCode.Forbidden, "not_whitelisted");
        var json = await (await admin.Http.GetAsync("/api/admin/access")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("userId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("history", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, await app.InDbAsync(db => db.Users.CountAsync()));
    }

    [Fact]
    public async Task Self_demotion_and_removal_are_conflicts_and_last_usable_admin_guard_is_transactional()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("admin@example.test");
        using var admin = await app.BrowserAsync();
        await admin.LoginAsync("admin@example.test");
        var own = await app.InDbAsync(db => db.AccessGrants.SingleAsync(x => x.Role == Role.Admin));
        await Browser.ErrorAsync(await admin.Http.PutAsJsonAsync("/api/admin/access", new PutAccessGrantRequest("ADMIN@example.test", Role.Regular)), HttpStatusCode.Conflict, "admin_safety");
        await Browser.ErrorAsync(await admin.Http.DeleteAsync($"/api/admin/access/{own.Id}"), HttpStatusCode.Conflict, "admin_safety");
        // A pending/unregistered Admin grant must NOT count as a usable replacement.
        await app.SetGrantAsync("unregistered@example.test", Role.Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var fault = await Assert.ThrowsAsync<ApiFault>(() => AccessEndpoints.GuardChangeAsync(own,
            new CurrentAccess(Guid.NewGuid(), "unregistered@example.test", "UNREGISTERED@EXAMPLE.TEST", false, Role.Admin), db, CancellationToken.None));
        Assert.Equal("admin_safety", fault.Error.Code);
    }

    [Fact]
    public async Task Concurrent_cross_removals_leave_one_confirmed_admin_and_recheck_a_revoked_caller()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("admin@example.test");
        await app.SeedUserAsync("second@example.test", role: Role.Admin);
        using var a = await app.BrowserAsync();
        using var b = await app.BrowserAsync();
        await a.LoginAsync("admin@example.test");
        await b.LoginAsync("second@example.test");
        var grants = await app.InDbAsync(db => db.AccessGrants.Where(x => x.Role == Role.Admin).ToListAsync());
        var idA = grants.Single(x => x.NormalizedEmail == "ADMIN@EXAMPLE.TEST").Id;
        var idB = grants.Single(x => x.NormalizedEmail == "SECOND@EXAMPLE.TEST").Id;
        var results = await Task.WhenAll(a.Http.DeleteAsync($"/api/admin/access/{idB}"), b.Http.DeleteAsync($"/api/admin/access/{idA}"));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.NoContent);
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Forbidden || x.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(1, await app.InDbAsync(db => (from g in db.AccessGrants join u in db.Users on g.NormalizedEmail equals u.NormalizedEmail where g.Role == Role.Admin && u.EmailConfirmed select g).CountAsync()));
    }

    [Theory]
    [InlineData("?offset=-1")]
    [InlineData("?limit=0")]
    [InlineData("?limit=101")]
    [InlineData("?limit=not-an-int")]
    public async Task Invalid_grant_pagination_returns_json_validation(string query)
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("admin@example.test");
        using var admin = await app.BrowserAsync();
        await admin.LoginAsync("admin@example.test");
        await Browser.ErrorAsync(await admin.Http.GetAsync("/api/admin/access" + query), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task Grant_roles_must_be_exact_string_enum_values_not_numbers_or_unknown_roles()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("admin@example.test");
        using var admin = await app.BrowserAsync();
        await admin.LoginAsync("admin@example.test");
        foreach (var role in new object[] { 0, 1, "Owner", "Administrator", "admin", "regular" })
            await Browser.ErrorAsync(await admin.Http.PutAsJsonAsync("/api/admin/access", new { email = "other@example.test", role }), HttpStatusCode.BadRequest, "validation_failed");
        await Browser.ErrorAsync(await admin.Http.PutAsJsonAsync("/api/admin/access", new { email = "other@example.test" }), HttpStatusCode.BadRequest, "validation_failed");
    }
}
