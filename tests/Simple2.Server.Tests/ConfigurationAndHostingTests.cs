using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Simple2.Contracts;
using Simple2.Server.Configuration;

namespace Simple2.Server.Tests;

public sealed class ConfigurationAndHostingTests
{
    [Fact]
    public async Task Production_cookies_are_host_only_http_only_secure_fixed_eight_hours_and_not_persistent()
    {
        await using var app = new TestApp(settings: new() { ["EMAIL_TRANSPORT"] = "Smtp", ["SMTP_HOST"] = "smtp.example.test" }, environment: "Production");
        await app.SeedUserAsync("user@example.test");
        using var browser = await app.BrowserAsync();
        var csrf = await browser.Http.GetAsync("/api/auth/csrf");
        var response = await browser.Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("user@example.test", TestApp.Password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = SetCookieHeaderValue.ParseList(response.Headers.GetValues("Set-Cookie").ToList()).Single(x => x.Name == "__Host-Simple2.Session");
        Assert.True(cookie.HttpOnly);
        Assert.True(cookie.Secure);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Lax, cookie.SameSite);
        Assert.Equal("/", cookie.Path.Value);
        Assert.False(cookie.Domain.HasValue);
        Assert.Null(cookie.Expires);
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        Assert.False(options.SlidingExpiration);
        var ticket = options.TicketDataFormat.Unprotect(cookie.Value.Value!);
        Assert.NotNull(ticket);
        Assert.False(ticket.Properties.IsPersistent);
        Assert.Equal(TimeSpan.FromHours(8), ticket.Properties.ExpiresUtc - ticket.Properties.IssuedUtc);
        var protectorCookie = SetCookieHeaderValue.ParseList((await browser.Http.GetAsync("/api/auth/csrf")).Headers.TryGetValues("Set-Cookie", out var headers) ? headers.ToList() : new List<string>());
        Assert.DoesNotContain(protectorCookie, x => x.Domain.HasValue);
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(app.PrivateDirectory, "keys"), "*.xml"));
    }

    [Fact]
    public async Task Development_http_uses_a_differently_named_session_cookie_and_no_cors()
    {
        await using var app = new TestApp(environment: "Development", settings: new() { ["PUBLIC_BASE_URL"] = "http://localhost:5000" });
        await app.SeedUserAsync("user@example.test");
        using var client = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
        var csrf = await Browser.ReadAsync<CsrfDto>(await client.GetAsync("/api/auth/csrf"));
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.RequestToken);
        client.DefaultRequestHeaders.Add("Origin", "https://attacker.example");
        var response = await client.PostAsJsonAsync("/api/auth/login", new CredentialsRequest("user@example.test", TestApp.Password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = SetCookieHeaderValue.ParseList(response.Headers.GetValues("Set-Cookie").ToList()).Single(x => x.Name == "Simple2.Development.Session");
        Assert.False(cookie.Secure);
        Assert.True(cookie.HttpOnly);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("PUBLIC_BASE_URL", "http://example.test")]
    [InlineData("PUBLIC_BASE_URL", "https://example.test/path")]
    [InlineData("PUBLIC_BASE_URL", "https://user:password@example.test")]
    [InlineData("PUBLIC_BASE_URL", "https://example.test/?query=value")]
    [InlineData("EMAIL_TRANSPORT", "Pickup")]
    [InlineData("SMTP_SECURITY", "None")]
    [InlineData("SMTP_FROM", "invalid")]
    [InlineData("RAG_SOURCE_COUNT", "0")]
    [InlineData("RAG_SOURCE_COUNT", "101")]
    [InlineData("DOCUMENT_UPLOAD_FILE_LIMIT", "0")]
    [InlineData("DOCUMENT_UPLOAD_FILE_LIMIT", "-1")]
    [InlineData("DOCUMENT_UPLOAD_FILE_LIMIT", "invalid")]
    [InlineData("RATE_LIMIT_CHAT_SEND_PERMITS", "0")]
    [InlineData("RATE_LIMIT_UPLOAD_WINDOW_SECONDS", "86401")]
    [InlineData("RATE_LIMIT_VERIFICATION_EMAIL_WINDOW_SECONDS", "invalid")]
    [InlineData("RATE_LIMIT_LOGIN_LOCKOUT_ATTEMPTS", "-1")]
    public void Unsafe_production_settings_fail_startup(string key, string value)
    {
        var settings = ProductionSettings();
        settings[key] = value;
        Assert.Throws<InvalidOperationException>(() => new ServerSettings(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new EnvironmentStub { EnvironmentName = "Production" }));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("100", 100)]
    public async Task Admin_upload_options_expose_the_configured_file_limit(string? setting, int? expected)
    {
        await using var app = new TestApp(settings: new() { ["DOCUMENT_UPLOAD_FILE_LIMIT"] = setting });
        await app.SeedUserAsync("admin@example.test", role: Role.Admin);
        using var browser = await app.BrowserAsync();
        await browser.LoginAsync("admin@example.test");
        var options = await Browser.ReadAsync<DocumentUploadOptionsDto>(await browser.Http.GetAsync("/api/admin/documents/upload-options"));
        Assert.Equal(expected, options.MaximumFiles);
    }

    [Fact]
    public void Pickup_and_data_and_key_directories_cannot_be_under_webroot()
    {
        foreach (var setting in new[] { "DATA_DIRECTORY", "DATA_PROTECTION_DIRECTORY", "EMAIL_PICKUP_DIRECTORY" })
        foreach (var publicRoot in new[] { Path.Combine(TestApp.RepositoryRoot, "wwwroot"), Path.Combine(TestApp.RepositoryRoot, "src", "Simple2.Client", "wwwroot") })
        {
            var values = new Dictionary<string, string?> { [setting] = Path.Combine(publicRoot, "private") };
            Assert.Throws<InvalidOperationException>(() => new ServerSettings(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), new EnvironmentStub()));
        }
    }

    [Theory]
    [InlineData("/api/no-such-route")]
    [InlineData("/api/no-such-route.html")]
    [InlineData("/api")]
    [InlineData("/api/chat")]
    [InlineData("/api/admin/documents/00000000-0000-0000-0000-000000000001/raw")]
    public async Task Unknown_api_routes_are_json_404_never_spa_html(string path)
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        await Browser.ErrorAsync(await browser.Http.GetAsync(path), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Session_responses_are_not_cached_and_verification_pages_do_not_leak_referrers()
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        foreach (var path in new[] { "/api/auth/me", "/api/auth/csrf", "/verify-email?userId=placeholder&code=must-not-be-logged" })
        {
            var response = await browser.Http.GetAsync(path);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        }
    }

    [Fact]
    public async Task Configured_public_IP_limit_applies_even_to_invalid_bodies_and_supplies_retry_after()
    {
        await using var app = new TestApp(settings: new()
        {
            ["RATE_LIMIT_PUBLIC_AUTH_PERMITS"] = "2", ["RATE_LIMIT_PUBLIC_AUTH_WINDOW_SECONDS"] = "180"
        });
        using var browser = await app.BrowserAsync();
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.Http.PostAsJsonAsync("/api/auth/register", new { })).StatusCode);
        var response = await browser.Http.PostAsJsonAsync("/api/auth/register", new { });
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 120, 180);
        await Browser.ErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limited");
    }

    [Fact]
    public async Task Concurrent_duplicate_registration_remains_generic_and_unique()
    {
        await using var app = new TestApp();
        using var a = await app.BrowserAsync();
        using var b = await app.BrowserAsync();
        var results = await Task.WhenAll(a.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("concurrent@example.test", TestApp.Password)),
            b.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest("CONCURRENT@example.test", TestApp.Password)));
        Assert.All(results, x => Assert.Equal(HttpStatusCode.Accepted, x.StatusCode));
        Assert.Equal(1, await app.InDbAsync(db => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(db.Users)));
    }

    private static Dictionary<string, string?> ProductionSettings() => new()
    {
        ["PUBLIC_BASE_URL"] = "https://trusted.example.test", ["EMAIL_TRANSPORT"] = "Smtp",
        ["SMTP_HOST"] = "smtp.example.test", ["SMTP_FROM"] = "noreply@example.test"
    };
}
