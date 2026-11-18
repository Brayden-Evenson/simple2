using System.Net;
using AngleSharp.Html.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Simple2.Client.Pages;
using Simple2.Contracts;

namespace Simple2.Client.Tests;

public sealed class AccountComponentTests
{
    [Fact]
    public async Task Startup_stays_neutral_until_discovery_finishes()
    {
        using var ui = new UiTestContext();
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Http.AsyncRoute = (r, _) => r.Path == "/api/auth/me" ? release.Task : Task.FromResult<HttpResponseMessage?>(null);
        var cut = ui.Render<App>();
        Assert.Contains("Checking your session", cut.Markup);
        Assert.Empty(cut.FindAll("nav"));
        release.SetResult(StubHttpHandler.Json(new SessionDto(Fixtures.User(Role.Admin))));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("nav[aria-label='Main navigation']")));
        Assert.Contains("Admin", cut.Find("nav").TextContent);
    }

    [Theory]
    [InlineData(Role.Regular, AccessState.Active, false, "What would you like to know?")]
    [InlineData(Role.Admin, AccessState.Active, true, "What would you like to know?")]
    [InlineData(Role.Admin, AccessState.VerificationRequired, false, "Check your email")]
    [InlineData(Role.Regular, AccessState.ApprovalRequired, false, "Waiting for approval")]
    public async Task Navigation_and_direct_chat_routes_follow_active_access_not_role_alone(Role role, AccessState access, bool admin, string heading)
    {
        using var ui = new UiTestContext();
        ui.Http.CurrentSession = new(Fixtures.User(role, access));
        ui.Navigation.NavigateTo("/chat");
        var cut = ui.Render<App>();
        await cut.WaitForAssertionAsync(() => Assert.Contains(heading, cut.Find("h1").TextContent));
        Assert.Equal(admin, cut.FindAll("nav a").Any(x => x.TextContent == "Admin"));
        if (access != AccessState.Active) Assert.EndsWith("/login", ui.Navigation.Uri);
        Assert.DoesNotContain(ui.Http.Calls, x => x.Path.StartsWith("/api/admin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Anonymous_direct_chat_and_regular_direct_admin_are_denied_without_management_requests()
    {
        using var anonymous = new UiTestContext();
        anonymous.Navigation.NavigateTo($"/chat/{Guid.NewGuid():D}");
        var login = anonymous.Render<App>();
        await login.WaitForAssertionAsync(() => Assert.EndsWith("/login", anonymous.Navigation.Uri));
        Assert.Equal(0, anonymous.Http.Count("GET", "/api/conversations"));
        using var regular = new UiTestContext();
        await regular.SignInAsync();
        regular.Navigation.NavigateTo("/admin");
        var admin = regular.Render<App>();
        await admin.WaitForAssertionAsync(() => Assert.Contains("Administrator access required", admin.Markup));
        Assert.DoesNotContain(regular.Http.Calls, x => x.Path.StartsWith("/api/admin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unauthorized_response_removes_rendered_transcripts_and_redirects_to_login()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation(1);
        ui.Http.Conversations.Add(conversation);
        ui.Http.Messages[conversation.Id] = [Fixtures.Message(1, content: "Private question"), Fixtures.Message(2, content: "Private answer")];
        ui.Navigation.NavigateTo($"/chat/{conversation.Id:D}");
        var cut = ui.Render<App>();
        await cut.WaitForAssertionAsync(() => Assert.Contains("Private answer", cut.Markup));
        ui.Http.Route = r => r.Path.EndsWith("/messages", StringComparison.Ordinal) ? StubHttpHandler.Error(401, "unauthenticated") : null;
        await cut.FindAll("button").Single(x => x.TextContent == "Reload messages").ClickAsync(new());
        await cut.WaitForAssertionAsync(() => Assert.EndsWith("/login", ui.Navigation.Uri));
        Assert.DoesNotContain("Private answer", cut.Markup);
        Assert.DoesNotContain("Private question", cut.Markup);
    }

    [Fact]
    public async Task Registration_validates_locally_blocks_duplicates_uses_generic_instructions_and_clears_password()
    {
        using var ui = new UiTestContext();
        await ui.Session.InitializeAsync();
        var cut = ui.Render<Login>();
        cut.FindAll("button").Single(x => x.TextContent == "Create account").Click();
        cut.Find("#account-email").Input("bad-email");
        cut.Find("#account-password").Input("Valid-password123!");
        cut.Find("form").Submit();
        Assert.Contains("Enter a valid email", cut.Markup);
        Assert.Equal(0, ui.Http.Count("POST", "/api/auth/register"));
        cut.Find("#account-email").Input("reader@example.test");
        cut.Find("#account-password").Input("Valid-password123!");
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Http.AsyncRoute = async (r, _) =>
        {
            if (r.Path != "/api/auth/register") return null;
            received.TrySetResult();
            return await release.Task;
        };
        var submit = cut.Find("form").SubmitAsync(EventArgs.Empty);
        await received.Task;
        await cut.Find("form").SubmitAsync(EventArgs.Empty);
        Assert.True(cut.Find("button[type='submit']").HasAttribute("disabled"));
        Assert.Equal(1, ui.Http.Count("POST", "/api/auth/register"));
        release.SetResult(StubHttpHandler.Json(new StatusDto("Generic"), HttpStatusCode.Accepted));
        await submit;
        Assert.Contains("If this address can receive confirmation", cut.Markup);
        Assert.Equal("", ((IHtmlInputElement)cut.Find("#account-password")).Value);
        cut.Find("#account-password").Input("Must be cleared");
        cut.FindAll("button").Single(x => x.TextContent == "Sign in").Click();
        Assert.Equal("", ((IHtmlInputElement)cut.Find("#account-password")).Value);
        Assert.Equal("current-password", cut.Find("#account-password").GetAttribute("autocomplete"));
        Assert.DoesNotContain("Forgot password", cut.Markup);
    }

    [Fact]
    public async Task Login_failure_is_safe_and_password_is_not_retained_or_sent_with_extra_authority()
    {
        using var ui = new UiTestContext();
        await ui.Session.InitializeAsync();
        ui.Http.Route = r => r.Path == "/api/auth/login" ? StubHttpHandler.Error(401, "invalid_credentials", "Unable to sign in.") : null;
        var cut = ui.Render<Login>();
        cut.Find("#account-email").Input("reader@example.test");
        cut.Find("#account-password").Input("Example-password123!");
        await cut.Find("form").SubmitAsync(EventArgs.Empty);
        Assert.Contains("Unable to sign in", cut.Markup);
        Assert.Equal("", ((IHtmlInputElement)cut.Find("#account-password")).Value);
        var body = ui.Http.Calls.Single(x => x.Path == "/api/auth/login").Body;
        Assert.DoesNotContain("role", body);
        Assert.DoesNotContain("remember", body);
        Assert.Null(ui.Session.User);
    }

    [Fact]
    public async Task Verification_posts_once_cleans_query_and_decodes_only_once_then_shows_pending_approval()
    {
        using var ui = new UiTestContext();
        var user = Fixtures.User(Role.Regular, AccessState.VerificationRequired);
        ui.Http.CurrentSession = new(user);
        ui.Http.Route = r =>
        {
            if (r.Path != "/api/auth/confirm-email") return null;
            ui.Http.CurrentSession = new(user with { EmailConfirmed = true, Access = AccessState.ApprovalRequired, Role = null });
            return StubHttpHandler.Empty();
        };
        ui.Navigation.NavigateTo($"/verify-email?userId={user.Id:D}&code=a%252Bb");
        var cut = ui.Render<App>();
        await cut.WaitForAssertionAsync(() => Assert.Contains("Email confirmed", cut.Find("h1").TextContent));
        Assert.Contains("an administrator must approve", cut.Markup);
        var confirmation = Assert.Single(ui.Http.Calls, x => x.Path == "/api/auth/confirm-email");
        Assert.Equal("a%2Bb", confirmation.Read<ConfirmEmailRequest>().Code);
        Assert.Single(ui.JSInterop.Invocations, x => x.Identifier == "simple2.clearVerificationQuery");
        cut.Render(ParameterView.Empty);
        Assert.Equal(1, ui.Http.Count("POST", "/api/auth/confirm-email"));
        Assert.Equal(AccessState.ApprovalRequired, ui.Session.User!.Access);
    }

    [Fact]
    public async Task Confirmation_neither_signs_in_anonymous_visitors_nor_switches_an_existing_identity()
    {
        using var anonymous = new UiTestContext();
        anonymous.Navigation.NavigateTo($"/verify-email?userId={Guid.NewGuid():D}&code=test-code");
        var a = anonymous.Render<App>();
        await a.WaitForAssertionAsync(() => Assert.Contains("You can now sign in", a.Markup));
        Assert.Null(anonymous.Session.User);
        using var signedIn = new UiTestContext();
        await signedIn.SignInAsync();
        var original = signedIn.Session.User;
        signedIn.Navigation.NavigateTo($"/verify-email?userId={Guid.NewGuid():D}&code=test-code");
        var b = signedIn.Render<App>();
        await b.WaitForAssertionAsync(() => Assert.Contains("You are still signed in as", b.Markup));
        Assert.Equal(original, signedIn.Session.User);
        Assert.Equal(0, signedIn.Http.Count("POST", "/api/auth/login"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_and_expired_links_show_recovery_without_exposing_the_token(bool expired)
    {
        using var ui = new UiTestContext();
        var code = "private-test-token";
        if (expired) ui.Http.Route = r => r.Path == "/api/auth/confirm-email" ? StubHttpHandler.Error(400, "invalid_confirmation", "This confirmation link is invalid or expired.") : null;
        ui.Navigation.NavigateTo(expired ? $"/verify-email?userId={Guid.NewGuid():D}&code={code}" : "/verify-email");
        var cut = ui.Render<App>();
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("[role='alert']")));
        Assert.Contains("Return to sign in / resend", cut.Markup);
        Assert.DoesNotContain(code, cut.Markup);
        Assert.Equal(expired ? 1 : 0, ui.Http.Count("POST", "/api/auth/confirm-email"));
    }
}
