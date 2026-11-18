using System.Net;
using System.Net.Http.Json;
using System.Text;
using Simple2.Contracts;

namespace Simple2.Server.Tests;

public sealed class AccessMatrixTests
{
    [Fact]
    public async Task All_protected_endpoints_enforce_the_access_matrix_using_existing_cookies()
    {
        await using var app = new TestApp();
        var states = new[]
        {
            new State(null, false, null, "unauthenticated"),
            new State("unverified@example.test", false, Role.Admin, "email_unverified"),
            new State("unapproved@example.test", true, null, "not_whitelisted"),
            new State("regular@example.test", true, Role.Regular, null),
            new State("active-admin@example.test", true, Role.Admin, null)
        };
        foreach (var state in states)
        {
            using var browser = await app.BrowserAsync();
            if (state.Email is not null)
            {
                await app.SeedUserAsync(state.Email, state.Confirmed, state.Role);
                var session = await browser.LoginAsync(state.Email);
                Assert.Equal(state.Role, session.User!.Role);
            }
            var missing = Guid.NewGuid();
            var endpoints = new[]
            {
                new Endpoint(HttpMethod.Get, "/api/conversations", null, false, HttpStatusCode.OK),
                new Endpoint(HttpMethod.Post, "/api/conversations", null, false, HttpStatusCode.Created),
                new Endpoint(HttpMethod.Get, $"/api/conversations/{missing}/messages", null, false, HttpStatusCode.NotFound),
                new Endpoint(HttpMethod.Post, $"/api/conversations/{missing}/messages", new SendMessageRequest("question", Guid.NewGuid(), 0), false, HttpStatusCode.NotFound),
                new Endpoint(HttpMethod.Delete, $"/api/conversations/{missing}", null, false, HttpStatusCode.NotFound),
                new Endpoint(HttpMethod.Get, "/api/admin/documents", null, true, HttpStatusCode.OK),
                new Endpoint(HttpMethod.Get, "/api/admin/documents/upload-options", null, true, HttpStatusCode.OK),
                new Endpoint(HttpMethod.Get, $"/api/admin/documents/{missing}", null, true, HttpStatusCode.NotFound),
                new Endpoint(HttpMethod.Post, "/api/admin/documents", new CreateDocumentRequest("Fixture", "Structural matrix test text."), true, HttpStatusCode.Created),
                new Endpoint(HttpMethod.Post, "/api/admin/documents/file", null, true, HttpStatusCode.BadRequest),
                new Endpoint(HttpMethod.Delete, $"/api/admin/documents/{missing}", null, true, HttpStatusCode.NotFound),
                new Endpoint(HttpMethod.Get, "/api/admin/access", null, true, HttpStatusCode.OK),
                new Endpoint(HttpMethod.Put, "/api/admin/access", new PutAccessGrantRequest("future@example.test", Role.Regular), true, HttpStatusCode.OK),
                new Endpoint(HttpMethod.Delete, $"/api/admin/access/{missing}", null, true, HttpStatusCode.NotFound)
            };
            foreach (var endpoint in endpoints)
            {
                using var request = new HttpRequestMessage(endpoint.Method, endpoint.Path)
                {
                    Content = endpoint.Body is null ? null : JsonContent.Create(endpoint.Body, options: Simple2.Server.Infrastructure.JsonDefaults.Options)
                };
                var response = await browser.Http.SendAsync(request);
                var denial = state.Denial ?? (endpoint.Admin && state.Role != Role.Admin ? "admin_required" : null);
                if (denial is not null)
                    await Browser.ErrorAsync(response, state.Email is null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden, denial);
                else Assert.True(response.StatusCode == endpoint.Success, $"{state.Email} {endpoint.Method} {endpoint.Path}: {(int)response.StatusCode}, {await response.Content.ReadAsStringAsync()}");
                Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            }
        }
    }

    [Fact]
    public async Task Live_grants_change_access_without_renewing_the_cookie_and_revocation_retains_history()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("user@example.test");
        using var browser = await app.BrowserAsync();
        await browser.LoginAsync("user@example.test");
        var conversation = await browser.CreateConversationAsync();
        await browser.SendAsync(conversation.Id, "Saved question");
        await app.SetGrantAsync("user@example.test", Role.Admin);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/api/admin/documents")).StatusCode);
        await app.SetGrantAsync("user@example.test", Role.Regular);
        await Browser.ErrorAsync(await browser.Http.GetAsync("/api/admin/documents"), HttpStatusCode.Forbidden, "admin_required");
        await app.SetGrantAsync("user@example.test", null);
        await Browser.ErrorAsync(await browser.Http.GetAsync($"/api/conversations/{conversation.Id}/messages"), HttpStatusCode.Forbidden, "not_whitelisted");
        await app.SetGrantAsync("user@example.test", Role.Regular);
        var messages = await Browser.ReadAsync<MessagePageDto>(await browser.Http.GetAsync($"/api/conversations/{conversation.Id}/messages"));
        Assert.Equal(2, messages.Items.Count);
    }

    [Fact]
    public async Task Forged_registration_roles_and_chat_authority_are_rejected()
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync("/api/auth/register", new { email = "evil@example.test", password = TestApp.Password, role = "Admin" }), HttpStatusCode.BadRequest, "validation_failed");
        await app.SeedUserAsync("user@example.test");
        await browser.LoginAsync("user@example.test");
        var conversation = await browser.CreateConversationAsync();
        foreach (var extra in new[] { "userId", "role", "sources", "history" })
        {
            var json = $"{{\"message\":\"question\",\"clientRequestId\":\"{Guid.NewGuid()}\",\"expectedVersion\":0,\"{extra}\":[]}}";
            await Browser.ErrorAsync(await browser.Http.PostAsync($"/api/conversations/{conversation.Id}/messages", new StringContent(json, Encoding.UTF8, "application/json")), HttpStatusCode.BadRequest, "validation_failed");
        }
        Assert.Equal(0, app.Model.EmbedCalls);
        await Browser.ErrorAsync(await browser.Http.PostAsJsonAsync("/api/chat", new { message = "legacy route" }), HttpStatusCode.NotFound, "not_found");
    }

    private sealed record State(string? Email, bool Confirmed, Role? Role, string? Denial);
    private sealed record Endpoint(HttpMethod Method, string Path, object? Body, bool Admin, HttpStatusCode Success);
}
