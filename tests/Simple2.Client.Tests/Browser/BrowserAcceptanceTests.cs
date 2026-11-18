using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Simple2.Client.Tests.Browser;

// Real Kestrel + the actual WASM UI, never component HTTP fixtures. Mail uses isolated private pickup.
public sealed class BrowserAcceptanceTests
{
    [BrowserFact]
    [Trait("Category", "Browser")]
    public async Task Folder_picker_includes_nested_files_and_enforces_the_configured_count()
    {
        await using var host = await BrowserTestHost.StartAsync(documentUploadFileLimit: 2);
        await using var context = await host.ContextAsync();
        var page = await context.NewPageAsync();
        await host.ActiveAccountAsync(page, "admin@example.test");
        await page.GotoAsync("/admin");

        var folder = Path.Combine(host.Directory, "folder-selection");
        var nested = Path.Combine(folder, "nested");
        Directory.CreateDirectory(nested);
        await File.WriteAllTextAsync(Path.Combine(folder, "root.txt"), "Root test document.");
        await File.WriteAllTextAsync(Path.Combine(nested, "nested.txt"), "Nested test document.");
        var unsupported = Path.Combine(nested, "extra.png");
        await File.WriteAllTextAsync(unsupported, "Unsupported test file.");

        var picker = page.GetByLabel("Choose a folder", new() { Exact = true });
        await Assertions.Expect(picker).ToBeEnabledAsync();
        var index = page.GetByRole(AriaRole.Button, new() { Name = "Index selected files", Exact = true });
        await picker.SetInputFilesAsync(folder);
        await Assertions.Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Choose at most 2 files at a time.");
        await Assertions.Expect(index).ToBeDisabledAsync();

        File.Delete(unsupported);
        await picker.SetInputFilesAsync(folder);
        var selection = page.Locator(".upload-results");
        await Assertions.Expect(selection.Locator("li")).ToHaveCountAsync(2);
        await Assertions.Expect(selection).ToContainTextAsync("root.txt");
        await Assertions.Expect(selection).ToContainTextAsync("nested.txt");
        await index.ClickAsync();
        // This host deliberately has no model provider: both real file requests get far enough to use it.
        await Assertions.Expect(selection.Locator("li").Filter(new() { HasTextString = "not configured" })).ToHaveCountAsync(2);
    }

    [BrowserFact]
    [Trait("Category", "Browser")]
    public async Task Browser_cookies_csrf_pending_access_private_history_retries_revocation_restart_and_keyboard_mobile()
    {
        await using var host = await BrowserTestHost.StartAsync();
        await using var adminContext = await host.ContextAsync();
        await using var readerContext = await host.ContextAsync();
        await using var otherContext = await host.ContextAsync();
        await using var pendingContext = await host.ContextAsync();
        var admin = await adminContext.NewPageAsync();
        var reader = await readerContext.NewPageAsync();
        var other = await otherContext.NewPageAsync();
        var pending = await pendingContext.NewPageAsync();
        var mutations = new ConcurrentQueue<IRequest>();
        var readerAdminRequests = 0;
        var pageErrors = 0;
        foreach (var context in new[] { adminContext, readerContext, otherContext, pendingContext })
            context.Request += (_, request) => { if (request.Method is "POST" or "PUT" or "PATCH" or "DELETE") mutations.Enqueue(request); };
        readerContext.Request += (_, request) => { if (new Uri(request.Url).AbsolutePath.StartsWith("/api/admin", StringComparison.Ordinal)) Interlocked.Increment(ref readerAdminRequests); };
        foreach (var page in new[] { admin, reader, other, pending }) page.PageError += (_, _) => Interlocked.Increment(ref pageErrors);

        await host.ActiveAccountAsync(admin, "admin@example.test");
        await Assertions.Expect(admin.GetByRole(AriaRole.Link, new() { Name = "Admin", Exact = true })).ToBeVisibleAsync();
        await host.RegisterAsync(reader, "reader@example.test");
        await host.LoginAsync(reader, "reader@example.test");
        await Assertions.Expect(reader.GetByRole(AriaRole.Heading, new() { Name = "Check your email", Exact = true })).ToBeVisibleAsync();
        await reader.GotoAsync("/chat");
        await Assertions.Expect(reader.GetByRole(AriaRole.Heading, new() { Name = "Check your email", Exact = true })).ToBeVisibleAsync();
        await host.ConfirmAsync(reader, "reader@example.test");
        await reader.GetByRole(AriaRole.Link, new() { Name = "Continue to Chat", Exact = true }).ClickAsync();
        await Assertions.Expect(reader.Locator("#question")).ToBeVisibleAsync();
        await Assertions.Expect(reader.GetByRole(AriaRole.Link, new() { Name = "Admin", Exact = true })).ToHaveCountAsync(0);
        await host.ActiveAccountAsync(other, "other@example.test");
        await host.RegisterAsync(pending, "pending@example.test");
        await host.ConfirmAsync(pending, "pending@example.test");
        await host.LoginAsync(pending, "pending@example.test");
        await Assertions.Expect(pending.GetByRole(AriaRole.Heading, new() { Name = "Waiting for approval", Exact = true })).ToBeVisibleAsync();
        await pending.GotoAsync($"/chat/{Guid.NewGuid():D}");
        await Assertions.Expect(pending.GetByRole(AriaRole.Heading, new() { Name = "Waiting for approval", Exact = true })).ToBeVisibleAsync();
        await OpenAccessAsync(admin);
        await GrantRegularAsync(admin, "pending@example.test");
        await pending.GetByRole(AriaRole.Button, new() { Name = "Check access again", Exact = true }).ClickAsync();
        await Assertions.Expect(pending.Locator("#question")).ToBeVisibleAsync();

        // Empty-corpus exchanges are REAL durable server pairs, deliberately not represented as provider evidence.
        await BrowserTestHost.SendAsync(reader, "A private saved question", 2);
        var savedPath = new Uri(reader.Url).AbsolutePath;
        await Assertions.Expect(reader.Locator(".message-assistant")).ToContainTextAsync("knowledge base is empty");
        await reader.GetByRole(AriaRole.Button, new() { Name = "+ New chat", Exact = true }).ClickAsync();
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(0);
        await Assertions.Expect(reader.Locator(".conversation-list")).ToContainTextAsync("A private saved question");
        await reader.Locator("#question").FillAsync("A multiline draft");
        await reader.Locator("#question").PressAsync("Enter");
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(0);
        await reader.Locator("#question").FillAsync("Second saved conversation");
        await reader.Locator("#question").PressAsync("Control+Enter");
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(2);
        await reader.GotoAsync(savedPath);
        await Assertions.Expect(reader.Locator(".message-user")).ToContainTextAsync("A private saved question");
        await admin.GotoAsync(savedPath);
        await Assertions.Expect(admin.GetByRole(AriaRole.Alert)).ToContainTextAsync("Conversation not found or unavailable");
        await other.GotoAsync(savedPath);
        await Assertions.Expect(other.GetByRole(AriaRole.Alert)).ToContainTextAsync("Conversation not found or unavailable");
        var inaccessible = await otherContext.APIRequest.GetAsync(savedPath.Replace("/chat/", "/api/conversations/", StringComparison.Ordinal) + "/messages");
        Assert.Equal(404, inaccessible.Status);
        await reader.GotoAsync("/admin");
        await Assertions.Expect(reader.GetByRole(AriaRole.Heading, new() { Name = "Administrator access required", Exact = true })).ToBeVisibleAsync();
        await reader.GotoAsync(savedPath);

        // Drop a REAL post-commit response. The browser retries exactly the same logical request.
        string? firstRequestId = null;
        string? retryRequestId = null;
        var dropped = false;
        await readerContext.RouteAsync("**/api/conversations/*/messages", async route =>
        {
            if (route.Request.Method != "POST") { await route.ContinueAsync(); return; }
            using var body = JsonDocument.Parse(route.Request.PostData!);
            var id = body.RootElement.GetProperty("clientRequestId").GetString();
            if (!dropped)
            {
                dropped = true;
                firstRequestId = id;
                await route.FetchAsync(); // The real server commits before the response is discarded.
                await route.AbortAsync();
            }
            else { retryRequestId = id; await route.ContinueAsync(); }
        });
        await reader.Locator("#question").FillAsync("Recover a deliberately lost response");
        await reader.GetByRole(AriaRole.Button, new() { Name = "Send question", Exact = true }).ClickAsync();
        await reader.GetByRole(AriaRole.Button, new() { Name = "Retry same question", Exact = true }).ClickAsync();
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(4);
        Assert.Equal(firstRequestId, retryRequestId);
        Assert.NotNull(firstRequestId);
        await readerContext.UnrouteAllAsync();

        // Real two-tab optimistic concurrency: a conflict reloads but never auto-sends the preserved draft.
        var staleTab = await readerContext.NewPageAsync();
        await staleTab.GotoAsync(savedPath);
        await Assertions.Expect(staleTab.Locator("[data-message-id]")).ToHaveCountAsync(4);
        await BrowserTestHost.SendAsync(reader, "A change in the first tab", 6);
        await staleTab.Locator("#question").FillAsync("A preserved stale-tab draft");
        await staleTab.GetByRole(AriaRole.Button, new() { Name = "Send question", Exact = true }).ClickAsync();
        await Assertions.Expect(staleTab.Locator(".status-line")).ToContainTextAsync("This conversation changed");
        await Assertions.Expect(staleTab.Locator("#question")).ToHaveValueAsync("A preserved stale-tab draft");
        await Assertions.Expect(staleTab.Locator("[data-message-id]")).ToHaveCountAsync(6);
        await staleTab.GetByRole(AriaRole.Button, new() { Name = "Send question", Exact = true }).ClickAsync();
        await Assertions.Expect(staleTab.Locator("[data-message-id]")).ToHaveCountAsync(8);
        await staleTab.CloseAsync();
        await reader.ReloadAsync();
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(8);

        // Client and server failures on uploads, without a configured provider in this non-live suite.
        await admin.GotoAsync("/admin");
        await admin.Locator("#document-files").SetInputFilesAsync([
            new FilePayload { Name = "unsupported.png", MimeType = "image/png", Buffer = [1, 2, 3] },
            new FilePayload { Name = "provider-unavailable.txt", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes("A deliberately unindexed test document.") }
        ]);
        await admin.GetByRole(AriaRole.Button, new() { Name = "Index selected files", Exact = true }).ClickAsync();
        await Assertions.Expect(admin.Locator(".upload-results")).ToContainTextAsync("not configured");
        await Assertions.Expect(admin.Locator(".upload-results")).ToContainTextAsync("Cannot upload");
        await Assertions.Expect(admin.Locator(".record-list>li")).ToHaveCountAsync(0);

        // Role changes are enforced in an already-open browser, not only in cached navigation.
        await OpenAccessAsync(admin);
        await admin.GetByRole(AriaRole.Button, new() { Name = "Make Admin: pending@example.test", Exact = true }).ClickAsync();
        await Assertions.Expect(GrantRow(admin, "pending@example.test").Locator(".badge")).ToHaveTextAsync("Admin");
        await pending.GotoAsync("/admin");
        await Assertions.Expect(pending.Locator("#document-files")).ToBeVisibleAsync();
        await admin.GetByRole(AriaRole.Button, new() { Name = "Make Regular: pending@example.test", Exact = true }).ClickAsync();
        await admin.Locator(".confirmation .danger").ClickAsync();
        await Assertions.Expect(GrantRow(admin, "pending@example.test").Locator(".badge")).ToHaveTextAsync("Regular");
        await pending.GetByRole(AriaRole.Button, new() { Name = "Refresh list", Exact = true }).ClickAsync();
        await Assertions.Expect(pending.GetByRole(AriaRole.Heading, new() { Name = "Administrator access required", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(pending.GetByRole(AriaRole.Link, new() { Name = "Admin", Exact = true })).ToHaveCountAsync(0);
        await RemoveGrantAsync(admin, "pending@example.test");
        await pending.GotoAsync("/chat");
        await Assertions.Expect(pending.GetByRole(AriaRole.Heading, new() { Name = "Waiting for approval", Exact = true })).ToBeVisibleAsync();

        // Narrow layout, keyboard disclosure/focus, and no horizontal overflow.
        await reader.SetViewportSizeAsync(390, 844);
        await Assertions.Expect(reader.Locator("#history-content")).ToBeHiddenAsync();
        await reader.GetByRole(AriaRole.Button, new() { Name = "Show history", Exact = true }).ClickAsync();
        await Assertions.Expect(reader.Locator("#history-content")).ToBeVisibleAsync();
        await reader.Locator("#history-content button").First.FocusAsync();
        await reader.Keyboard.PressAsync("Escape");
        await Assertions.Expect(reader.GetByRole(AriaRole.Button, new() { Name = "Show history", Exact = true })).ToBeFocusedAsync();
        Assert.True(await reader.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
        await BrowserTestHost.SaveScreenshotAsync(reader, "chat-mobile");
        await admin.SetViewportSizeAsync(390, 844);
        await admin.GetByRole(AriaRole.Tab, new() { Name = "Email access", Exact = true }).FocusAsync();
        await admin.Keyboard.PressAsync("ArrowLeft");
        await Assertions.Expect(admin.GetByRole(AriaRole.Tab, new() { Name = "Documents", Exact = true })).ToBeFocusedAsync();
        Assert.True(await admin.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
        await BrowserTestHost.SaveScreenshotAsync(admin, "admin-mobile");
        await admin.Keyboard.PressAsync("ArrowRight");
        var demoteSeed = admin.GetByRole(AriaRole.Button, new() { Name = "Make Regular: seed-admin@example.test", Exact = true });
        await demoteSeed.ClickAsync();
        await Assertions.Expect(admin.Locator(".confirmation").GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true })).ToBeFocusedAsync();
        await admin.Keyboard.PressAsync("Escape");
        await Assertions.Expect(admin.Locator(".confirmation")).ToHaveCountAsync(0);
        await Assertions.Expect(demoteSeed).ToBeFocusedAsync();

        // A failed logout clears rendered data but honestly reports that the cookie may still be active.
        await readerContext.RouteAsync("**/api/auth/logout", route => route.AbortAsync());
        await reader.GetByRole(AriaRole.Button, new() { Name = "Log out", Exact = true }).ClickAsync();
        await Assertions.Expect(reader.GetByRole(AriaRole.Heading, new() { Name = "Log out could not be completed", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(0);
        await readerContext.UnrouteAllAsync();
        await reader.GetByRole(AriaRole.Button, new() { Name = "Retry log out", Exact = true }).ClickAsync();
        await host.LoginAsync(reader, "reader@example.test");
        await reader.GotoAsync(savedPath);
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(8);

        // First-initialization defaults must NOT reappear over runtime Admin decisions on restart.
        await OpenAccessAsync(admin);
        await admin.GetByRole(AriaRole.Button, new() { Name = "Make Regular: seed-admin@example.test", Exact = true }).ClickAsync();
        await admin.Locator(".confirmation .danger").ClickAsync();
        await Assertions.Expect(GrantRow(admin, "seed-admin@example.test").Locator(".badge")).ToHaveTextAsync("Regular");
        await RemoveGrantAsync(admin, "reader@example.test");
        await reader.GetByRole(AriaRole.Button, new() { Name = "Reload messages", Exact = true }).ClickAsync();
        await Assertions.Expect(reader.GetByRole(AriaRole.Heading, new() { Name = "Waiting for approval", Exact = true })).ToBeVisibleAsync();
        await host.RestartAsync();
        await OpenAccessAsync(admin);
        await Assertions.Expect(GrantRow(admin, "seed-admin@example.test").Locator(".badge")).ToHaveTextAsync("Regular");
        await Assertions.Expect(GrantRow(admin, "reader@example.test")).ToHaveCountAsync(0);
        await reader.ReloadAsync();
        await Assertions.Expect(reader.GetByRole(AriaRole.Heading, new() { Name = "Waiting for approval", Exact = true })).ToBeVisibleAsync();
        await GrantRegularAsync(admin, "reader@example.test");
        await reader.GetByRole(AriaRole.Button, new() { Name = "Check access again", Exact = true }).ClickAsync();
        await reader.GotoAsync(savedPath);
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(8);
        await Assertions.Expect(reader.Locator(".message-user").First).ToContainTextAsync("A private saved question");

        var cookies = await readerContext.CookiesAsync();
        Assert.Contains(cookies, x => x.Name == "Simple2.Development.Session");
        Assert.All(cookies, x => Assert.True(x.HttpOnly));
        Assert.Equal(0, await reader.EvaluateAsync<int>("localStorage.length + sessionStorage.length"));
        Assert.Equal(0, await reader.EvaluateAsync<int>("navigator.serviceWorker ? navigator.serviceWorker.getRegistrations().then(x => x.length) : 0"));
        Assert.Equal(0, readerAdminRequests);
        Assert.Equal(0, pageErrors);
        Assert.All(mutations, request => Assert.True(request.Headers.ContainsKey("x-csrf-token"), "Every browser mutation must include CSRF."));
    }

    [BrowserLiveFact]
    [Trait("Category", "BrowserLiveOpenRouter")]
    public async Task Real_browser_upload_grounded_OpenRouter_answer_followup_restart_and_saved_source_after_document_removal()
    {
        await using var host = await BrowserTestHost.StartAsync(live: true);
        await using var adminContext = await host.ContextAsync();
        await using var readerContext = await host.ContextAsync();
        var admin = await adminContext.NewPageAsync();
        var reader = await readerContext.NewPageAsync();
        await host.ActiveAccountAsync(admin, "admin@example.test");
        await host.ActiveAccountAsync(reader, "reader@example.test");
        await admin.GotoAsync("/admin");
        var fixture = $"Browser acceptance fixture {Guid.NewGuid():N}. Project Larkspur's recovery phrase is copper otter 593 and its launch month is October. Project Kestrel's recovery phrase is emerald heron 847 and its launch month is March. These are fictional test projects.";
        await admin.Locator("#document-files").SetInputFilesAsync(new FilePayload { Name = "Browser evidence.txt", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(fixture) });
        await admin.GetByRole(AriaRole.Button, new() { Name = "Index selected files", Exact = true }).ClickAsync();
        await Assertions.Expect(admin.Locator(".success-notice")).ToContainTextAsync("1 document indexed", new() { Timeout = 180_000 });
        await Assertions.Expect(admin.Locator(".record-list>li")).ToHaveCountAsync(1);
        await BrowserTestHost.SendAsync(reader, "What is Project Larkspur's recovery phrase? Cite the source.", 2);
        var savedPath = new Uri(reader.Url).AbsolutePath;
        await Assertions.Expect(reader.Locator(".message-assistant")).ToContainTextAsync(new Regex("copper otter 593", RegexOptions.IgnoreCase));
        await Assertions.Expect(reader.Locator(".message-assistant .message-text")).ToContainTextAsync("[1]");
        await reader.Locator(".source summary").First.FocusAsync();
        await reader.Keyboard.PressAsync("Enter");
        await Assertions.Expect(reader.Locator(".source-excerpt").First).ToBeVisibleAsync();
        await Assertions.Expect(reader.Locator(".source-excerpt").First).ToContainTextAsync("copper otter 593");
        await BrowserTestHost.SaveScreenshotAsync(reader, "live-chat-desktop");
        await host.RestartAsync();
        await reader.ReloadAsync();
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(2);
        await BrowserTestHost.SendAsync(reader, "What is its launch month? Use our previous question to identify the project and cite the evidence.", 4);
        await Assertions.Expect(reader.Locator(".message-assistant").Last).ToContainTextAsync(new Regex("October", RegexOptions.IgnoreCase));
        await reader.GetByRole(AriaRole.Button, new() { Name = "Log out", Exact = true }).ClickAsync();
        await host.LoginAsync(reader, "reader@example.test");
        await reader.GotoAsync(savedPath);
        await Assertions.Expect(reader.Locator("[data-message-id]")).ToHaveCountAsync(4);
        await admin.ReloadAsync();
        await admin.GetByRole(AriaRole.Button, new() { Name = "Delete document: Browser evidence.txt", Exact = true }).ClickAsync();
        await Assertions.Expect(admin.Locator(".confirmation")).ToContainTextAsync("Existing saved answers may still contain its excerpts");
        await admin.Locator(".confirmation .danger").ClickAsync();
        await Assertions.Expect(admin.Locator(".record-list>li")).ToHaveCountAsync(0);
        await reader.ReloadAsync();
        await reader.Locator(".source summary").First.ClickAsync();
        await Assertions.Expect(reader.Locator(".source-excerpt").First).ToContainTextAsync("copper otter 593");
        await reader.SetViewportSizeAsync(390, 844);
        Assert.True(await reader.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
        await BrowserTestHost.SaveScreenshotAsync(reader, "live-chat-mobile");
        var denied = await adminContext.APIRequest.GetAsync(savedPath.Replace("/chat/", "/api/conversations/", StringComparison.Ordinal) + "/messages");
        Assert.Equal(404, denied.Status);
    }

    private static ILocator GrantRow(IPage page, string email) => page.Locator(".record-list>li").Filter(new() { HasText = email });
    private static async Task OpenAccessAsync(IPage page)
    {
        await page.GotoAsync("/admin");
        await page.GetByRole(AriaRole.Tab, new() { Name = "Email access", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator("#grant-email")).ToBeVisibleAsync();
    }
    private static async Task GrantRegularAsync(IPage page, string email)
    {
        await page.Locator("#grant-email").FillAsync(email);
        await page.Locator("#grant-role").SelectOptionAsync("Regular");
        await page.GetByRole(AriaRole.Button, new() { Name = "Save email access", Exact = true }).ClickAsync();
        await page.Locator(".confirmation .danger").ClickAsync();
        await Assertions.Expect(GrantRow(page, email).Locator(".badge")).ToHaveTextAsync("Regular");
    }
    private static async Task RemoveGrantAsync(IPage page, string email)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = $"Remove access: {email}", Exact = true }).ClickAsync();
        await page.Locator(".confirmation .danger").ClickAsync();
        await Assertions.Expect(GrantRow(page, email)).ToHaveCountAsync(0);
    }
}
