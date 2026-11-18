using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Simple2.Client.Api;
using Simple2.Client.Components;
using Simple2.Client.Pages;
using Simple2.Contracts;

namespace Simple2.Client.Tests;

public sealed class AdminComponentTests
{
    [Fact]
    public async Task Upload_limits_and_extensions_are_validated_before_opening_a_stream()
    {
        var batch = new UploadBatch();
        batch.Select([new TestBrowserFile("too-big.txt", "text", PublicLimits.MaximumFileBytes + 1), new TestBrowserFile("image.png", "text"), new TestBrowserFile("valid.MD", "text")]);
        Assert.Equal(2, batch.Items.Count(x => x.Invalid));
        var uploads = 0;
        await batch.RunAsync((file, _) =>
        {
            uploads++;
            return Task.FromResult(new DocumentDto(Guid.NewGuid(), file.Name, DateTimeOffset.UtcNow, 4, 1));
        }, default);
        Assert.Equal(1, uploads);
        Assert.True(batch.Items[^1].Uploaded);
    }

    [Fact]
    public void File_count_limit_rejects_the_entire_selection_and_defaults_to_unlimited()
    {
        var batch = new UploadBatch();
        var files = Enumerable.Range(0, 25).Select(x => new TestBrowserFile($"{x}.txt", "text")).ToArray();
        batch.Select(files, maximumFiles: 25);
        Assert.Equal(25, batch.Items.Count);
        batch.Select(files, maximumFiles: 24);
        Assert.Empty(batch.Items);
        Assert.False(batch.CanRun);
        Assert.Equal("validation_failed", batch.Error!.Code);
        batch.Select(files);
        Assert.Equal(25, batch.Items.Count);
        Assert.Null(batch.Error);
    }

    [Fact]
    public async Task Batch_is_sequential_and_retry_never_resubmits_successful_files()
    {
        var batch = new UploadBatch();
        batch.Select([new TestBrowserFile("one.txt", "text"), new TestBrowserFile("two.txt", "text"), new TestBrowserFile("three.txt", "text")]);
        var inFlight = 0;
        var maximumInFlight = 0;
        var attempted = new List<string>();
        var fail = true;
        async Task<DocumentDto> Upload(Microsoft.AspNetCore.Components.Forms.IBrowserFile file, CancellationToken _)
        {
            attempted.Add(file.Name);
            maximumInFlight = Math.Max(maximumInFlight, ++inFlight);
            await Task.Yield();
            inFlight--;
            if (file.Name == "two.txt" && fail) throw new ApiException("Simulated provider failure", "provider_error", 502);
            return new(Guid.NewGuid(), file.Name, DateTimeOffset.UtcNow, 4, 1);
        }
        Assert.Equal(2, await batch.RunAsync(Upload, default));
        Assert.Equal(1, maximumInFlight);
        Assert.Single(batch.Items, x => x.Error is not null);
        fail = false;
        Assert.Equal(1, await batch.RunAsync(Upload, default));
        Assert.Equal(new[] { "one.txt", "two.txt", "three.txt", "two.txt" }, attempted);
        Assert.All(batch.Items, x => Assert.True(x.Uploaded));
    }

    [Fact]
    public async Task Rate_limited_batch_stops_without_automatically_attempting_remaining_files()
    {
        var batch = new UploadBatch();
        batch.Select([new TestBrowserFile("one.txt", "text"), new TestBrowserFile("two.txt", "text")]);
        var calls = 0;
        Task<DocumentDto> Upload(Microsoft.AspNetCore.Components.Forms.IBrowserFile _, CancellationToken __)
        {
            calls++;
            throw new ApiException("Wait", "rate_limited", 429, retryAt: DateTimeOffset.UtcNow.AddMinutes(1));
        }
        await batch.RunAsync(Upload, default);
        Assert.Equal(1, calls);
        Assert.True(batch.Error!.IsCoolingDown);
        Assert.False(batch.CanRun);
        await batch.RunAsync(Upload, default);
        Assert.Equal(1, calls);
        Assert.Null(batch.Items[1].Error); // Not silently represented as attempted.
    }

    [Fact]
    public async Task Document_delete_has_historical_excerpt_warning_confirmation_and_204_refresh()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync(Role.Admin);
        var document = new DocumentDto(Guid.NewGuid(), "Distinctive notes.txt", DateTimeOffset.UtcNow, 10, 1);
        ui.Http.Documents.Add(document);
        ui.Http.Route = r =>
        {
            if (r.Method != "DELETE") return null;
            ui.Http.Documents.Clear();
            return StubHttpHandler.Empty();
        };
        var cut = ui.Render<DocumentsPanel>();
        Assert.Contains(document.Name, cut.Markup);
        Assert.Contains("Original files are not retained", cut.Markup);
        cut.Find($"#delete-document-{document.Id:N}").Click();
        Assert.Equal(0, ui.Http.Count("DELETE", $"/api/admin/documents/{document.Id:D}"));
        Assert.Contains("Existing saved answers may still contain its excerpts", cut.Find(".confirmation").TextContent);
        await cut.Find(".confirmation .danger").ClickAsync(new());
        Assert.Equal(1, ui.Http.Count("DELETE", $"/api/admin/documents/{document.Id:D}"));
        Assert.Empty(cut.FindAll(".record-list>li"));
        Assert.Contains("Saved excerpts are unchanged", cut.Markup);
    }

    [Fact]
    public async Task Self_changes_are_disabled_and_last_admin_failure_has_actionable_guidance()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync(Role.Admin);
        var own = new AccessGrantDto(Guid.NewGuid(), ui.Session.User!.Email.ToUpperInvariant(), Role.Admin, true, true);
        var other = new AccessGrantDto(Guid.NewGuid(), "another@example.test", Role.Admin, true, true);
        ui.Http.Grants.AddRange([own, other]);
        ui.Http.Route = r => r.Method == "PUT" ? StubHttpHandler.Error(409, "admin_safety", "Keep a usable administrator.") : null;
        var cut = ui.Render<AccessPanel>();
        Assert.True(cut.Find($"#demote-{own.Id:N}").HasAttribute("disabled"));
        Assert.True(cut.Find($"#revoke-{own.Id:N}").HasAttribute("disabled"));
        cut.Find($"#demote-{other.Id:N}").Click();
        Assert.Contains("Keeps chat and saved-history access", cut.Find(".confirmation").TextContent);
        await cut.Find(".confirmation .danger").ClickAsync(new());
        Assert.Contains("Keep another registered, verified Admin", cut.Markup);
        Assert.Equal(2, cut.FindAll(".record-list>li").Count);
        var request = Assert.Single(ui.Http.Calls, x => x.Method == "PUT").Read<PutAccessGrantRequest>();
        Assert.Equal(Role.Regular, request.Role);
    }

    [Fact]
    public async Task Promotion_upserts_normalized_email_without_duplicate_rows_and_removal_is_not_account_deletion()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync(Role.Admin);
        var id = Guid.NewGuid();
        ui.Http.Grants.Add(new(id, "future@example.test", Role.Regular, false, false));
        ui.Http.Route = r =>
        {
            if (r.Method == "PUT")
            {
                var result = new AccessGrantDto(id, "future@example.test", r.Read<PutAccessGrantRequest>().Role, false, false);
                ui.Http.Grants.Clear();
                ui.Http.Grants.Add(result);
                return StubHttpHandler.Json(result);
            }
            if (r.Method == "DELETE") { ui.Http.Grants.Clear(); return StubHttpHandler.Empty(); }
            return null;
        };
        var cut = ui.Render<AccessPanel>();
        cut.Find("#grant-email").Input("FUTURE@example.test");
        cut.Find("#grant-role").Change("Admin");
        await cut.Find("form").SubmitAsync(EventArgs.Empty);
        Assert.Single(cut.FindAll(".record-list>li"));
        Assert.Contains("Chat and Admin access", cut.Markup);
        Assert.Contains("Not registered — grant only", cut.Markup);
        cut.Find($"#revoke-{id:N}").Click();
        Assert.Contains("Removes both chat and Admin rights", cut.Find(".confirmation").TextContent);
        Assert.Contains("account and saved history are retained", cut.Find(".confirmation").TextContent);
        await cut.Find(".confirmation .danger").ClickAsync(new());
        Assert.Empty(cut.FindAll(".record-list>li"));
        Assert.Equal(1, ui.Http.Count("DELETE", $"/api/admin/access/{id:D}"));
    }

    [Fact]
    public async Task Regular_grant_form_requires_intentional_confirmation_before_possible_demotion()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync(Role.Admin);
        var cut = ui.Render<AccessPanel>();
        cut.Find("#grant-email").Input("person@example.test");
        await cut.Find("form").SubmitAsync(EventArgs.Empty);
        Assert.Equal(0, ui.Http.Count("PUT", "/api/admin/access"));
        Assert.Contains("removes all management rights", cut.Find(".confirmation").TextContent);
        await cut.Find(".confirmation").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll(".confirmation"));
        Assert.Equal("save-grant", Assert.Single(ui.JSInterop.Invocations, x => x.Identifier == "simple2.focusById").Arguments[0]);
        Assert.Equal(0, ui.Http.Count("PUT", "/api/admin/access"));
    }

    [Fact]
    public async Task Keyboard_tab_switch_cancels_abandoned_admin_panel_and_late_documents_do_not_appear()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync(Role.Admin);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Http.AsyncRoute = async (r, _) =>
        {
            if (r.Path != "/api/admin/documents") return null;
            entered.TrySetResult();
            return await release.Task;
        };
        var cut = ui.Render<Admin>();
        await entered.Task;
        await cut.Find("#documents-tab").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal("true", cut.Find("#access-tab").GetAttribute("aria-selected"));
        release.SetResult(StubHttpHandler.Json(new Page<DocumentDto>([new(Guid.NewGuid(), "Old panel secret", DateTimeOffset.UtcNow, 4, 1)], 1, 0, 50)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("#access-panel")));
        Assert.DoesNotContain("Old panel secret", cut.Markup);
        Assert.Empty(cut.FindAll("#documents-panel"));
    }

    [Fact]
    public async Task Admin_demotion_removes_navigation_and_guarded_panel_even_in_an_open_page()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync(Role.Admin);
        ui.Navigation.NavigateTo("/admin");
        var cut = ui.Render<App>();
        ui.Http.CurrentSession = new(ui.Session.User! with { Role = Role.Regular });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Http.AsyncRoute = async (request, _) =>
        {
            if (request.Path != "/api/auth/me") return null;
            entered.TrySetResult();
            return await release.Task;
        };
        ui.Http.Route = r => r.Path == "/api/admin/documents" ? StubHttpHandler.Error(403, "admin_required") : null;
        var refresh = cut.FindAll("button").Single(x => x.TextContent == "Refresh list").ClickAsync(new());
        await entered.Task;
        await cut.WaitForAssertionAsync(() => Assert.Contains("Checking administrator access", cut.Markup));
        Assert.EndsWith("/admin", ui.Navigation.Uri); // Do not bounce through Login while a 403 is being rediscovered.
        Assert.Empty(cut.FindAll("#document-files"));
        release.SetResult(StubHttpHandler.Json(ui.Http.CurrentSession));
        await refresh;
        await cut.WaitForAssertionAsync(() => Assert.Contains("Administrator access required", cut.Markup));
        Assert.DoesNotContain(cut.FindAll("nav a"), x => x.TextContent == "Admin");
        Assert.Empty(cut.FindAll("#document-files"));
        Assert.True(ui.Session.CanChat);
    }
}
