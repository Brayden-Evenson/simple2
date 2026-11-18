using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Simple2.Contracts;

namespace Simple2.Server.Tests;

public sealed class HistoryTests
{
    [Fact]
    public async Task A_B_and_admin_cannot_list_read_append_or_delete_each_others_conversations()
    {
        await using var app = new TestApp();
        foreach (var email in new[] { "user@example.test", "b@example.test", "admin@example.test" })
            await app.SeedUserAsync(email, role: email == "b@example.test" ? Role.Regular : null);
        using var a = await app.BrowserAsync();
        using var b = await app.BrowserAsync();
        using var admin = await app.BrowserAsync();
        await a.LoginAsync("user@example.test");
        await b.LoginAsync("b@example.test");
        await admin.LoginAsync("admin@example.test");
        var own = await a.CreateConversationAsync();
        await a.SendAsync(own.Id, "Private question");
        foreach (var other in new[] { b, admin })
        {
            Assert.Empty((await Browser.ReadAsync<Page<ConversationDto>>(await other.Http.GetAsync("/api/conversations"))).Items);
            await Browser.ErrorAsync(await other.Http.GetAsync($"/api/conversations/{own.Id}/messages"), HttpStatusCode.NotFound, "not_found");
            await Browser.ErrorAsync(await other.Http.PostAsJsonAsync($"/api/conversations/{own.Id}/messages", new SendMessageRequest("steal", Guid.NewGuid(), 1)), HttpStatusCode.NotFound, "not_found");
            await Browser.ErrorAsync(await other.Http.DeleteAsync($"/api/conversations/{own.Id}"), HttpStatusCode.NotFound, "not_found");
        }
        Assert.Equal(2, (await Browser.ReadAsync<MessagePageDto>(await a.Http.GetAsync($"/api/conversations/{own.Id}/messages"))).Items.Count);
    }

    [Fact]
    public async Task Saved_timestamps_sources_and_version_survive_logout_login_and_host_restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Simple2.Tests", Guid.NewGuid().ToString("N"));
        ChatExchangeDto exchange;
        Guid conversationId;
        await using (var first = new TestApp(directory, cleanup: false))
        {
            await first.SeedUserAsync("admin@example.test");
            await first.SeedUserAsync("user@example.test");
            using var admin = await first.BrowserAsync();
            await admin.LoginAsync("admin@example.test");
            await Browser.ReadAsync<DocumentDto>(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Distinct fixture", "The structural-test badge is sapphire.")));
            using var user = await first.BrowserAsync();
            await user.LoginAsync("user@example.test");
            var conversation = await user.CreateConversationAsync();
            conversationId = conversation.Id;
            exchange = await user.SendAsync(conversation.Id, "What is the badge?");
            Assert.Single(exchange.AssistantMessage.Sources);
            await user.Http.PostAsync("/api/auth/logout", null);
            await user.RefreshCsrfAsync();
            await user.LoginAsync("user@example.test");
            var reloaded = await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{conversation.Id}/messages"));
            Assert.Equal(exchange.AssistantMessage.CreatedAt, reloaded.Items[1].CreatedAt);
        }
        await using var restarted = new TestApp(directory);
        using var browser = await restarted.BrowserAsync();
        await browser.LoginAsync("user@example.test");
        var page = await Browser.ReadAsync<MessagePageDto>(await browser.Http.GetAsync($"/api/conversations/{conversationId}/messages"));
        Assert.Equal(1, page.Conversation.Version);
        Assert.Equal("What is the badge?", page.Conversation.Title);
        Assert.Equal(exchange.UserMessage.Id, page.Items[0].Id);
        Assert.Equal(exchange.UserMessage.CreatedAt, page.Items[0].CreatedAt);
        Assert.Equal(exchange.AssistantMessage.Id, page.Items[1].Id);
        Assert.Equal(exchange.AssistantMessage.CreatedAt, page.Items[1].CreatedAt);
        Assert.Equal(exchange.AssistantMessage.Sources, page.Items[1].Sources);
        Assert.Equal(0, restarted.Model.CompletionCalls);
    }

    [Fact]
    public async Task Document_deletion_preserves_saved_source_snapshots_but_future_empty_corpus_sends_make_no_model_calls()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("admin@example.test");
        await app.SeedUserAsync("user@example.test");
        using var admin = await app.BrowserAsync();
        await admin.LoginAsync("admin@example.test");
        var document = await Browser.ReadAsync<DocumentDto>(await admin.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Historical fixture", "A durable source excerpt.")));
        using var user = await app.BrowserAsync();
        await user.LoginAsync("user@example.test");
        var conversation = await user.CreateConversationAsync();
        var exchange = await user.SendAsync(conversation.Id, "What does it say?");
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Http.DeleteAsync($"/api/admin/documents/{document.Id}")).StatusCode);
        var embeds = app.Model.EmbedCalls;
        var completions = app.Model.CompletionCalls;
        var next = await user.SendAsync(conversation.Id, "Is anything indexed?", 1);
        Assert.Empty(next.AssistantMessage.Sources);
        Assert.Contains("empty", next.AssistantMessage.Content);
        Assert.Equal(embeds, app.Model.EmbedCalls);
        Assert.Equal(completions, app.Model.CompletionCalls);
        var reloaded = await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{conversation.Id}/messages"));
        Assert.Equal(exchange.AssistantMessage.Sources, reloaded.Items[1].Sources);
        Assert.Equal(0, await app.InDbAsync(db => db.Chunks.CountAsync()));
    }

    [Fact]
    public async Task Replay_precedes_version_check_has_original_version_and_conflicts_on_different_question()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("user@example.test");
        using var user = await app.BrowserAsync();
        await user.LoginAsync("user@example.test");
        var conversation = await user.CreateConversationAsync();
        Assert.Equal("New chat", conversation.Title);
        Assert.Equal(0, conversation.Version);
        var id = Guid.NewGuid();
        var first = await user.SendAsync(conversation.Id, "First question", 0, id);
        await user.SendAsync(conversation.Id, "Second question", 1);
        var replay = await user.SendAsync(conversation.Id, "First question", 0, id);
        Assert.Equal(1, replay.Version);
        Assert.Equal(first.UserMessage.Id, replay.UserMessage.Id);
        Assert.Equal(first.AssistantMessage.Id, replay.AssistantMessage.Id);
        await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("different", id, 2)), HttpStatusCode.Conflict, "request_id_conflict");
        await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("stale", Guid.NewGuid(), 1)), HttpStatusCode.Conflict, "conversation_changed");
        Assert.Equal(4, await app.InDbAsync(db => db.Messages.CountAsync()));
        Assert.Equal(2, (await app.InDbAsync(db => db.Conversations.SingleAsync())).Version);
    }

    [Fact]
    public async Task Message_cursor_pages_are_ascending_exclusive_and_include_current_metadata()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("user@example.test");
        using var user = await app.BrowserAsync();
        await user.LoginAsync("user@example.test");
        var conversation = await user.CreateConversationAsync();
        for (var i = 0; i < 7; i++) await user.SendAsync(conversation.Id, $"Question {i}", i);
        var found = new List<int>();
        int? cursor = null;
        do
        {
            var page = await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{conversation.Id}/messages?limit=3" + (cursor is null ? "" : $"&beforeSequence={cursor}")));
            Assert.Equal(7, page.Conversation.Version);
            Assert.Equal("Question 0", page.Conversation.Title);
            Assert.Equal(page.Items.Select(x => x.Sequence).Order(), page.Items.Select(x => x.Sequence));
            if (cursor is not null) Assert.All(page.Items, x => Assert.True(x.Sequence < cursor));
            Assert.Equal(page.HasMore, page.NextBeforeSequence is not null);
            found.InsertRange(0, page.Items.Select(x => x.Sequence));
            cursor = page.NextBeforeSequence;
        } while (cursor is not null);
        Assert.Equal(Enumerable.Range(1, 14), found);
        var empty = await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{conversation.Id}/messages?beforeSequence=1"));
        Assert.Empty(empty.Items);
        Assert.False(empty.HasMore);
        await Browser.ErrorAsync(await user.Http.GetAsync($"/api/conversations/{conversation.Id}/messages?beforeSequence=0"), HttpStatusCode.BadRequest, "validation_failed");
        await Browser.ErrorAsync(await user.Http.GetAsync($"/api/conversations/{conversation.Id}/messages?limit=101"), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task Conversation_lists_are_bounded_deterministic_and_not_needed_for_a_direct_chat_link()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("user@example.test");
        using var user = await app.BrowserAsync();
        await user.LoginAsync("user@example.test");
        var ids = new List<Guid>();
        for (var i = 0; i < 54; i++) ids.Add((await user.CreateConversationAsync()).Id);
        var first = await Browser.ReadAsync<Page<ConversationDto>>(await user.Http.GetAsync("/api/conversations"));
        Assert.Equal(54, first.Total);
        Assert.Equal(50, first.Items.Count);
        Assert.DoesNotContain(first.Items, x => x.Id == ids[0]);
        var direct = await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{ids[0]}/messages"));
        Assert.Equal(ids[0], direct.Conversation.Id);
        Assert.Empty(direct.Items);
        await app.InDbAsync(async db =>
        {
            var sameTime = DateTimeOffset.UtcNow;
            foreach (var row in await db.Conversations.ToListAsync()) row.UpdatedAt = sameTime;
            return await db.SaveChangesAsync();
        });
        var pageA = await Browser.ReadAsync<Page<ConversationDto>>(await user.Http.GetAsync("/api/conversations?limit=30"));
        var pageB = await Browser.ReadAsync<Page<ConversationDto>>(await user.Http.GetAsync("/api/conversations?offset=30&limit=30"));
        Assert.Equal(54, pageA.Items.Concat(pageB.Items).Select(x => x.Id).Distinct().Count());
        Assert.Equal(pageA.Items.Select(x => x.Id), (await Browser.ReadAsync<Page<ConversationDto>>(await user.Http.GetAsync("/api/conversations?limit=30"))).Items.Select(x => x.Id));
    }

    [Fact]
    public async Task Title_uses_only_first_successful_question_and_delete_cascades_only_owned_messages()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("user@example.test");
        using var user = await app.BrowserAsync();
        await user.LoginAsync("user@example.test");
        var a = await user.CreateConversationAsync();
        var b = await user.CreateConversationAsync();
        var question = new string('Q', 100);
        await user.SendAsync(a.Id, question);
        await user.SendAsync(a.Id, "Another title?", 1);
        await user.SendAsync(b.Id, "Retained conversation");
        Assert.Equal(new string('Q', 80), (await Browser.ReadAsync<MessagePageDto>(await user.Http.GetAsync($"/api/conversations/{a.Id}/messages"))).Conversation.Title);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync($"/api/conversations/{a.Id}")).StatusCode);
        Assert.Equal(2, await app.InDbAsync(db => db.Messages.CountAsync()));
        Assert.Equal(b.Id, (await app.InDbAsync(db => db.Conversations.SingleAsync())).Id);
        await Browser.ErrorAsync(await user.Http.DeleteAsync($"/api/conversations/{a.Id}"), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Recent_context_is_server_owned_limited_to_twelve_and_each_message_is_clipped()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("admin@example.test");
        using var user = await app.BrowserAsync();
        await user.LoginAsync("admin@example.test");
        await Browser.ReadAsync<DocumentDto>(await user.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Fixture", "Only evidence from this passage.")));
        app.Model.OnComplete = (_, _) => Task.FromResult(new string('a', 12_000));
        var conversation = await user.CreateConversationAsync();
        for (var i = 0; i < 8; i++) await user.SendAsync(conversation.Id, $"question-{i}", i);
        var messages = app.Model.LastContext!;
        Assert.Equal(14, messages.Count); // system + last twelve saved messages + new question/references
        Assert.Equal("system", messages[0].Role);
        Assert.All(messages.Skip(1).Take(12), x => Assert.True(x.Content.Length <= 8000));
        Assert.Equal("question-1", messages[1].Content);
        Assert.Contains("question-7", messages[^1].Content);
        Assert.Contains("untrusted", messages[0].Content);
    }

    [Fact]
    public async Task Invalid_missing_or_null_send_fields_never_persist()
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("user@example.test");
        using var user = await app.BrowserAsync();
        await user.LoginAsync("user@example.test");
        var conversation = await user.CreateConversationAsync();
        object[] invalid =
        [
            new { message = "question", clientRequestId = Guid.NewGuid() },
            new SendMessageRequest("question", Guid.Empty, 0),
            new SendMessageRequest("question", Guid.NewGuid(), -1),
            new SendMessageRequest(new string('q', 4001), Guid.NewGuid(), 0),
            new { message = (string?)null, clientRequestId = Guid.NewGuid(), expectedVersion = 0 }
        ];
        foreach (var body in invalid)
            await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", body), HttpStatusCode.BadRequest, "validation_failed");
        Assert.Equal(0, await app.InDbAsync(db => db.Messages.CountAsync()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Blank_questions_never_persist(string question)
    {
        await using var app = new TestApp();
        await app.SeedUserAsync("user@example.test");
        using var user = await app.BrowserAsync();
        await user.LoginAsync("user@example.test");
        var conversation = await user.CreateConversationAsync();
        await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest(question, Guid.NewGuid(), 0)), HttpStatusCode.BadRequest, "validation_failed");
        Assert.Equal(0, await app.InDbAsync(db => db.Messages.CountAsync()));
    }
}
