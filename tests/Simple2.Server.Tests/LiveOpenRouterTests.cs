using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using MimeKit;
using Simple2.Contracts;
using Simple2.Server.Configuration;

namespace Simple2.Server.Tests;

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SIMPLE2_RUN_LIVE_TESTS") != "1")
            Skip = "Real OpenRouter calls are opt-in (small nonzero cost). Set SIMPLE2_RUN_LIVE_TESTS=1 and supply server model settings; see README live-test commands.";
    }
}

public sealed class LiveOpenRouterTests
{
    [LiveFact]
    [Trait("Category", "LiveOpenRouter")]
    public async Task Real_embeddings_cited_answers_history_after_process_restart_model_change_deletion_and_invalid_key()
    {
        var settings = ProviderSettings();
        var directory = Path.Combine(Path.GetTempPath(), "Simple2.Live", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var userCookies = new CookieContainer();
        var adminCookies = new CookieContainer();
        var fixture = $"Simple2 live fixture {Guid.NewGuid():N}. Project Larkspur's recovery phrase is copper otter 593 and its launch month is October. Project Kestrel's recovery phrase is emerald heron 847 and its launch month is March. These facts describe fictional test projects.";
        Guid conversationId;
        Guid documentId;
        Guid firstRequestId = Guid.NewGuid();
        ChatExchangeDto first;
        try
        {
            await using (var host = await ProcessHost.StartAsync(directory, settings))
            {
                using var admin = await host.BrowserAsync(adminCookies);
                await RegisterConfirmLoginAsync(admin, directory, "admin@example.test");
                using var user = await host.BrowserAsync(userCookies);
                await RegisterConfirmLoginAsync(user, directory, "user@example.test");
                var document = await Browser.ReadAsync<DocumentDto>(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Isolated live OpenRouter fixture", fixture)));
                documentId = document.Id;
                Assert.True(document.Chunks > 0);
                conversationId = (await user.CreateConversationAsync()).Id;
                first = await user.SendAsync(conversationId, "What is Project Larkspur's recovery phrase? Cite the source.", 0, firstRequestId);
                Assert.Contains("copper otter 593", first.AssistantMessage.Content, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("[1]", first.AssistantMessage.Content);
                Assert.Contains(first.AssistantMessage.Sources, x => x.DocumentId == documentId && x.Excerpt.Contains("copper otter 593", StringComparison.Ordinal));
            }
            // New OS process, same isolated DB + DP keys. Existing cookies and original source snapshots survive.
            await using (var restarted = await ProcessHost.StartAsync(directory, settings))
            {
                using var user = await restarted.BrowserAsync(userCookies);
                var session = await Browser.ReadAsync<SessionDto>(await user.Http.GetAsync("/api/auth/me"));
                Assert.Equal("user@example.test", session.User!.Email);
                var page = await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{conversationId}/messages"));
                Assert.Equal(first.AssistantMessage.Id, page.Items[1].Id);
                Assert.Equal(first.AssistantMessage.CreatedAt, page.Items[1].CreatedAt);
                Assert.Equal(first.AssistantMessage.Sources, page.Items[1].Sources);
                var followup = await user.SendAsync(conversationId, "What is its launch month? Use our previous question to identify the project and cite the evidence.", 1);
                Assert.Contains("October", followup.AssistantMessage.Content, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("[1]", followup.AssistantMessage.Content);
                var replay = await user.SendAsync(conversationId, "What is Project Larkspur's recovery phrase? Cite the source.", 0, firstRequestId);
                Assert.Equal(first.AssistantMessage.Id, replay.AssistantMessage.Id);
                Assert.Equal(1, replay.Version);
                await user.Http.PostAsync("/api/auth/logout", null);
                await user.RefreshCsrfAsync();
                await user.LoginAsync("user@example.test");
                Assert.Equal(4, (await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{conversationId}/messages"))).Items.Count);
            }
            var changed = new Dictionary<string, string?>(settings) { ["EMBEDDING_MODEL"] = "simple2-intentionally-incompatible-model" };
            await using (var changedHost = await ProcessHost.StartAsync(directory, changed))
            {
                using var user = await changedHost.BrowserAsync(userCookies);
                await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversationId}/messages", new SendMessageRequest("A new question", Guid.NewGuid(), 2)), HttpStatusCode.Conflict, "embedding_model_mismatch");
                using var admin = await changedHost.BrowserAsync(adminCookies);
                await Browser.ErrorAsync(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Incompatible", "Must not be indexed.")), HttpStatusCode.Conflict, "embedding_model_mismatch");
                Assert.Equal(HttpStatusCode.NoContent, (await admin.Http.DeleteAsync($"/api/admin/documents/{documentId}")).StatusCode);
                var retained = await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{conversationId}/messages"));
                Assert.Equal(first.AssistantMessage.Sources, retained.Items[1].Sources);
            }
            // A real OpenRouter authorization failure, not a mocked HTTP response.
            var invalid = new Dictionary<string, string?>(settings) { ["OPENROUTER_API_KEY"] = "sk-or-v1-simple2-intentionally-invalid-live-acceptance-key" };
            await using (var invalidHost = await ProcessHost.StartAsync(directory, invalid))
            {
                using var admin = await invalidHost.BrowserAsync(adminCookies);
                var response = await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Invalid-key fixture", "This must fail its real OpenRouter embedding request."));
                var safeError = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain(invalid["OPENROUTER_API_KEY"]!, safeError);
                await Browser.ErrorAsync(response, HttpStatusCode.BadGateway, "provider_error");
                Assert.Empty((await Browser.ReadAsync<Page<DocumentDto>>(await admin.Http.GetAsync("/api/admin/documents"))).Items);
                using var user = await invalidHost.BrowserAsync(userCookies);
                var empty = await user.SendAsync(conversationId, "Is any evidence still indexed?", 2);
                Assert.Empty(empty.AssistantMessage.Sources); // succeeds even with the real invalid key: no provider call
                Assert.Contains("empty", empty.AssistantMessage.Content, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static Dictionary<string, string?> ProviderSettings()
    {
        var values = new Dictionary<string, string?>();
        var file = Environment.GetEnvironmentVariable("SIMPLE2_LIVE_ENV_FILE");
        if (!string.IsNullOrWhiteSpace(file))
        {
            var path = Path.GetFullPath(file, TestApp.RepositoryRoot);
            if (!File.Exists(path)) throw new InvalidOperationException("SIMPLE2_LIVE_ENV_FILE does not exist. Provide the ignored _simple/.env path or export provider settings; never commit credentials.");
            values = EnvironmentFile.Parse(File.ReadAllLines(path));
        }
        var selected = new Dictionary<string, string?>();
        foreach (var key in new[] { "OPENROUTER_API_KEY", "CHATBOT_MODEL", "EMBEDDING_MODEL", "RAG_SOURCE_COUNT" })
            selected[key] = Environment.GetEnvironmentVariable(key) ?? values.GetValueOrDefault(key);
        foreach (var key in new[] { "OPENROUTER_API_KEY", "CHATBOT_MODEL", "EMBEDDING_MODEL" })
            if (string.IsNullOrWhiteSpace(selected[key]) || selected[key]!.StartsWith("your-", StringComparison.Ordinal))
                throw new InvalidOperationException($"Live tests requested but {key} is missing. Export the existing server credentials/models or set SIMPLE2_LIVE_ENV_FILE=../_simple/.env. This is not a live success.");
        if (selected["RAG_SOURCE_COUNT"] is null) selected.Remove("RAG_SOURCE_COUNT");
        return selected;
    }

    private static async Task RegisterConfirmLoginAsync(Browser browser, string directory, string email)
    {
        Assert.Equal(HttpStatusCode.Accepted, (await browser.Http.PostAsJsonAsync("/api/auth/register", new CredentialsRequest(email, TestApp.Password))).StatusCode);
        ConfirmEmailRequest? confirmation = null;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(directory, "mail"), "*.eml"))
        {
            var message = await MimeMessage.LoadAsync(file);
            if (!message.To.Mailboxes.Any(x => x.Address == email)) continue;
            var link = new Uri(message.TextBody!.Split('\n').Select(x => x.Trim()).Single(x => x.StartsWith("http://", StringComparison.Ordinal)));
            var query = QueryHelpers.ParseQuery(link.Query);
            confirmation = new(query["userId"].ToString(), query["code"].ToString());
        }
        Assert.NotNull(confirmation);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.Http.PostAsJsonAsync("/api/auth/confirm-email", confirmation)).StatusCode);
        Assert.Equal(AccessState.Active, (await browser.LoginAsync(email)).User!.Access);
    }
}
