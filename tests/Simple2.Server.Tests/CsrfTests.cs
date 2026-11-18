using System.Net;
using System.Net.Http.Json;
using System.Text;
using Simple2.Contracts;

namespace Simple2.Server.Tests;

public sealed class CsrfTests
{
    [Theory]
    [InlineData("register")]
    [InlineData("login")]
    [InlineData("resend-verification")]
    [InlineData("confirm-email")]
    public async Task Every_public_mutation_requires_valid_header_not_legacy_header(string endpoint)
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        browser.Http.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        browser.Http.DefaultRequestHeaders.Add("X-SimpleChat-Request", "true");
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync($"/api/auth/{endpoint}", new { }), HttpStatusCode.BadRequest, "csrf_invalid");
        browser.Http.DefaultRequestHeaders.Add("X-CSRF-TOKEN", "invalid");
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync($"/api/auth/{endpoint}", new { }), HttpStatusCode.BadRequest, "csrf_invalid");
    }

    [Fact]
    public async Task Tokens_are_principal_bound_and_must_be_refreshed_after_login_and_logout()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("user@example.test");
        using var browser = await app.BrowserAsync();
        var anonymousToken = browser.Csrf;
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("user@example.test", TestApp.Password))).StatusCode);
        await Browser.ErrorAsync(await browser.Http.PostAsync("/api/conversations", null), HttpStatusCode.BadRequest, "csrf_invalid");
        await browser.RefreshCsrfAsync();
        Assert.NotEqual(anonymousToken, browser.Csrf);
        Assert.Equal(HttpStatusCode.Created, (await browser.Http.PostAsync("/api/conversations", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Http.PostAsync("/api/auth/logout", null)).StatusCode);
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("user@example.test", TestApp.Password)), HttpStatusCode.BadRequest, "csrf_invalid");
        await browser.RefreshCsrfAsync();
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("user@example.test", TestApp.Password))).StatusCode);
    }

    [Fact]
    public async Task Multipart_is_not_parsed_and_provider_is_not_called_before_csrf_or_authorization()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("admin@example.test");
        using var admin = await app.BrowserAsync();
        await admin.LoginAsync("admin@example.test");
        admin.Http.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        using var badMultipart = new StringContent("not-even-multipart", Encoding.UTF8, "multipart/form-data");
        await Browser.ErrorAsync(await admin.Http.PostAsync("/api/admin/documents/file", badMultipart), HttpStatusCode.BadRequest, "csrf_invalid");
        await admin.RefreshCsrfAsync();
        await app.SetGrantAsync("admin@example.test", Role.Regular);
        using var anotherBadMultipart = new StringContent("not-even-multipart", Encoding.UTF8, "multipart/form-data");
        await Browser.ErrorAsync(await admin.Http.PostAsync("/api/admin/documents/file", anotherBadMultipart), HttpStatusCode.Forbidden, "admin_required");
        Assert.Equal(0, app.Model.EmbedCalls);
    }

    [Fact]
    public async Task Csrf_and_session_discovery_share_the_configured_limit()
    {
        await using var app = new TestApp(settings: new()
        {
            ["RATE_LIMIT_SESSION_READ_PERMITS"] = "2", ["RATE_LIMIT_SESSION_READ_WINDOW_SECONDS"] = "180"
        });
        using var browser = await app.BrowserAsync(); // consumes the first session read
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/api/auth/me")).StatusCode);
        var response = await browser.Http.GetAsync("/api/auth/csrf");
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 120, 180);
        await Browser.ErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limited");
    }

    [Fact]
    public async Task Csrf_cannot_be_transplanted_between_cookie_containers()
    {
        await using var app = new TestApp();
        using var a = await app.BrowserAsync();
        using var b = await app.BrowserAsync();
        b.Http.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        b.Http.DefaultRequestHeaders.Add("X-CSRF-TOKEN", a.Csrf);
        await Browser.ErrorAsync(await b.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("person@example.test", TestApp.Password)), HttpStatusCode.BadRequest, "csrf_invalid");
    }
}
