using System.Net;
using System.Net.Http.Headers;
using Simple2.Client.Api;
using Simple2.Contracts;

namespace Simple2.Client.Tests;

public sealed class ApiAndSessionTests
{
    [Fact]
    public async Task Discovery_is_me_then_csrf_and_anonymous_is_a_normal_session()
    {
        using var ui = new UiTestContext();
        await ui.Session.InitializeAsync();
        Assert.True(ui.Session.Initialized);
        Assert.Null(ui.Session.User);
        Assert.False(ui.Session.CanChat);
        Assert.Equal(new[] { "/api/auth/me", "/api/auth/csrf" }, ui.Http.Calls.Select(x => x.Path));
    }

    [Fact]
    public async Task Every_mutation_including_empty_bodies_and_multipart_has_csrf_and_no_manual_cookie_or_bearer()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync(Role.Admin);
        var conversation = Fixtures.Conversation();
        var document = new DocumentDto(Guid.NewGuid(), "notes.txt", DateTimeOffset.UtcNow, 3, 1);
        ui.Http.Route = request => request.Method == "GET" ? null : request.Path switch
        {
            "/api/auth/login" => StubHttpHandler.Json(ui.Http.CurrentSession),
            "/api/auth/register" or "/api/auth/resend-verification" => StubHttpHandler.Json(new StatusDto("Generic"), HttpStatusCode.Accepted),
            "/api/auth/confirm-email" or "/api/auth/logout" => StubHttpHandler.Empty(),
            "/api/conversations" => StubHttpHandler.Json(conversation, HttpStatusCode.Created),
            _ when request.Method == "DELETE" => StubHttpHandler.Empty(),
            _ when request.Path.EndsWith("/messages", StringComparison.Ordinal) => StubHttpHandler.Json(Fixtures.Exchange(conversation.Id, request.Read<SendMessageRequest>(), 1)),
            "/api/admin/documents" or "/api/admin/documents/file" => StubHttpHandler.Json(document, HttpStatusCode.Created),
            "/api/admin/access" => StubHttpHandler.Json(new AccessGrantDto(Guid.NewGuid(), "someone@example.test", Role.Regular, false, false)),
            _ => null
        };
        await ui.Api.LoginAsync(new("reader@example.test", "Test-password123!"));
        await ui.Api.RegisterAsync(new("reader@example.test", "Test-password123!"));
        await ui.Api.ResendAsync("reader@example.test");
        await ui.Api.ConfirmEmailAsync(new(Guid.NewGuid().ToString(), "test-code"));
        await ui.Api.LogoutAsync();
        await ui.Api.CreateConversationAsync();
        await ui.Api.SendMessageAsync(conversation.Id, new("Question", Guid.NewGuid(), 0));
        await ui.Api.DeleteConversationAsync(conversation.Id);
        await ui.Api.CreateDocumentAsync(new("Notes", "Text"));
        await ui.Api.UploadAsync(new TestBrowserFile("notes.txt", "abc"));
        await ui.Api.DeleteDocumentAsync(document.Id);
        await ui.Api.PutAccessAsync(new("someone@example.test", Role.Regular));
        await ui.Api.DeleteAccessAsync(Guid.NewGuid());
        var mutations = ui.Http.Calls.Where(x => x.Method != "GET").ToArray();
        Assert.Equal(13, mutations.Length);
        Assert.All(mutations, x =>
        {
            Assert.Equal("test-token-1", x.Headers["X-CSRF-TOKEN"]);
            Assert.False(x.Headers.ContainsKey("Cookie"));
            Assert.False(x.Headers.ContainsKey("Authorization"));
            Assert.Equal("localhost", x.Uri.Host);
        });
        var upload = Assert.Single(mutations, x => x.Path.EndsWith("/file", StringComparison.Ordinal));
        Assert.Equal("multipart/form-data", upload.ContentType);
        Assert.Contains("name=file", upload.Body.Replace("\"", "", StringComparison.Ordinal));
        Assert.DoesNotContain("userId", Assert.Single(mutations, x => x.Path.EndsWith("/messages", StringComparison.Ordinal)).Body);
    }

    [Fact]
    public async Task Login_and_logout_refresh_principal_bound_security_tokens()
    {
        using var ui = new UiTestContext();
        await ui.Session.InitializeAsync();
        ui.Http.LoginResult = new(Fixtures.User());
        await ui.Session.SignInAsync("reader@example.test", "Test-password123!");
        Assert.True(ui.Session.CanChat);
        await ui.Api.CreateConversationAsync();
        Assert.Equal("test-token-2", ui.Http.Calls.Last(x => x.Method == "POST").Headers["X-CSRF-TOKEN"]);
        Assert.True(await ui.Session.SignOutAsync());
        Assert.Null(ui.Session.User);
        await ui.Api.ResendAsync("reader@example.test");
        Assert.Equal("test-token-3", ui.Http.Calls.Last().Headers["X-CSRF-TOKEN"]);
    }

    [Fact]
    public async Task Field_errors_204_and_non_json_errors_are_handled_without_rendering_html()
    {
        using var ui = new UiTestContext();
        await ui.Session.InitializeAsync();
        await ui.Api.ConfirmEmailAsync(new("test", "test"));
        ui.Http.Route = _ => StubHttpHandler.Error(400, "validation_failed", "Check input", new() { ["email"] = ["Enter an email."] });
        var error = await Assert.ThrowsAsync<ApiException>(() => ui.Api.ResendAsync("bad"));
        Assert.Equal("Enter an email.", Assert.Single(error.FieldErrors["email"]));
        ui.Http.Route = _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<script>not safe</script>") };
        error = await Assert.ThrowsAsync<ApiException>(() => ui.Api.MeAsync());
        Assert.DoesNotContain("script", error.Message);
    }

    [Fact]
    public async Task Transport_timeout_is_an_ambiguous_send_with_a_preserved_request_and_draft()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation();
        ui.Http.Conversations.Add(conversation);
        await ui.Chat.OpenAsync(conversation.Id);
        ui.Chat.Draft = "Keep my timed-out question";
        ui.Http.Route = request => request.Method == "POST" && request.Path.EndsWith("/messages", StringComparison.Ordinal)
            ? throw new TaskCanceledException("Simulated transport timeout") : null;
        await ui.Chat.SendAsync();
        Assert.Equal("request_timeout", ui.Chat.SendError!.Code);
        Assert.True(ui.Chat.SendError.MayHaveCommitted);
        Assert.True(ui.Chat.Pending!.Uncertain);
        Assert.Equal("Keep my timed-out question", ui.Chat.Draft);
        Assert.Empty(ui.Chat.Messages);
    }

    [Fact]
    public async Task Throttling_respects_retry_after_and_csrf_failure_does_not_replay_a_mutation()
    {
        using var ui = new UiTestContext();
        await ui.Session.InitializeAsync();
        ui.Http.Route = r => r.Method != "GET" ? StubHttpHandler.Error(400, "csrf_invalid") : null;
        await Assert.ThrowsAsync<ApiException>(() => ui.Api.ResendAsync("reader@example.test"));
        Assert.Equal(1, ui.Http.Count("POST", "/api/auth/resend-verification"));
        ui.Http.Route = r =>
        {
            if (r.Method == "GET") return null;
            var response = StubHttpHandler.Error(429, "rate_limited");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return response;
        };
        var error = await Assert.ThrowsAsync<ApiException>(() => ui.Api.ResendAsync("reader@example.test"));
        Assert.True(error.IsCoolingDown);
        Assert.InRange(error.RetryAt!.Value, DateTimeOffset.UtcNow.AddSeconds(115), DateTimeOffset.UtcNow.AddSeconds(125));
        Assert.Equal(2, ui.Http.Count("GET", "/api/auth/csrf"));
        Assert.Equal(2, ui.Http.Count("POST", "/api/auth/resend-verification"));
    }

    [Fact]
    public async Task Unauthorized_clears_messages_history_draft_and_session()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation(1);
        ui.Http.Conversations.Add(conversation);
        ui.Http.Messages[conversation.Id] = [Fixtures.Message(1), Fixtures.Message(2)];
        await ui.Chat.OpenAsync(conversation.Id);
        ui.Chat.Draft = "Private draft";
        ui.Http.Route = r => r.Path == "/api/conversations" ? StubHttpHandler.Error(401, "unauthenticated") : null;
        await Assert.ThrowsAsync<ApiException>(() => ui.Api.ConversationsAsync());
        Assert.Empty(ui.Chat.Messages);
        Assert.Empty(ui.Chat.Conversations);
        Assert.Equal("", ui.Chat.Draft);
        Assert.Null(ui.Session.User);
    }

    [Theory]
    [InlineData("email_unverified", AccessState.VerificationRequired, Role.Regular)]
    [InlineData("not_whitelisted", AccessState.ApprovalRequired, null)]
    [InlineData("admin_required", AccessState.Active, Role.Regular)]
    public async Task Access_failure_rediscovers_current_status_and_removes_stale_privileged_state(string code, AccessState access, Role? role)
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync(Role.Admin);
        await ui.Chat.OpenAsync(null);
        ui.Chat.Draft = "Private";
        ui.Http.CurrentSession = new(ui.Session.User! with { Access = access, Role = role });
        ui.Http.Route = r => r.Path == "/api/admin/access" ? StubHttpHandler.Error(403, code) : null;
        await Assert.ThrowsAsync<ApiException>(() => ui.Api.AccessGrantsAsync());
        Assert.Equal(access, ui.Session.User!.Access);
        Assert.False(ui.Session.IsAdmin);
        Assert.Equal(access == AccessState.Active, ui.Session.CanChat);
        Assert.Empty(ui.Chat.Conversations);
        Assert.Equal("", ui.Chat.Draft);
    }

    [Fact]
    public async Task Logout_network_failure_hides_private_data_without_claiming_the_cookie_was_cleared()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        await ui.Chat.OpenAsync(null);
        ui.Chat.Draft = "Private";
        ui.Http.Route = r => r.Path == "/api/auth/logout" ? throw new HttpRequestException("Simulated offline") : null;
        Assert.False(await ui.Session.SignOutAsync());
        Assert.True(ui.Session.PrivateViewSuspended);
        Assert.False(ui.Session.CanChat);
        Assert.NotNull(ui.Session.User);
        Assert.Equal("", ui.Chat.Draft);
        Assert.Equal("network_error", ui.Session.LogoutError!.Code);
    }

    [Fact]
    public async Task Account_switch_cancels_protected_requests_and_clears_ephemeral_chat_drafts()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        await ui.Chat.OpenAsync(null);
        ui.Chat.Draft = "First account draft";
        ui.Http.CurrentSession = new(Fixtures.User());
        await ui.Session.RefreshAsync();
        Assert.Empty(ui.Chat.Messages);
        Assert.Empty(ui.Chat.Conversations);
        Assert.Equal("", ui.Chat.Draft);
    }
}
