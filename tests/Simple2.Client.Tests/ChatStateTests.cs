using System.Net;
using Simple2.Client.Api;
using Simple2.Contracts;

namespace Simple2.Client.Tests;

public sealed class ChatStateTests
{
    [Fact]
    public async Task Blank_chat_does_not_create_or_delete_history_until_a_question_is_submitted()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var saved = Fixtures.Conversation(1, "Earlier question");
        ui.Http.Conversations.Add(saved);
        await ui.Chat.OpenAsync(null);
        Assert.Single(ui.Chat.Conversations);
        Assert.Equal(0, ui.Http.Count("POST", "/api/conversations"));
        await ui.Chat.OpenAsync(saved.Id);
        await ui.Chat.OpenAsync(null);
        Assert.Single(ui.Chat.Conversations);
        Assert.DoesNotContain(ui.Http.Calls, x => x.Method == "DELETE");
    }

    [Fact]
    public async Task Lists_are_paginated_and_newest_message_pages_prepend_earlier_messages_without_duplicates()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        for (var index = 0; index < 55; index++) ui.Http.Conversations.Add(Fixtures.Conversation());
        var selected = ui.Http.Conversations[^1]; // Direct link outside the first sidebar page.
        ui.Http.Messages[selected.Id] = Enumerable.Range(1, 105).Select(x => Fixtures.Message(x)).ToList();
        await ui.Chat.OpenAsync(selected.Id);
        Assert.Equal(selected.Id, ui.Chat.Conversation!.Id);
        Assert.Equal(50, ui.Chat.Conversations.Count);
        Assert.True(ui.Chat.HasMoreConversations);
        await ui.Chat.LoadConversationsAsync();
        Assert.Equal(55, ui.Chat.Conversations.Count);
        Assert.False(ui.Chat.HasMoreConversations);
        Assert.Equal(Enumerable.Range(56, 50), ui.Chat.Messages.Select(x => x.Sequence));
        await ui.Chat.LoadEarlierAsync();
        Assert.Equal(Enumerable.Range(6, 100), ui.Chat.Messages.Select(x => x.Sequence));
        await ui.Chat.LoadEarlierAsync();
        Assert.Equal(Enumerable.Range(1, 105), ui.Chat.Messages.Select(x => x.Sequence));
        Assert.False(ui.Chat.HasEarlier);
    }

    [Fact]
    public async Task Older_page_metadata_cannot_regress_version_and_saved_sources_need_no_document_api()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation(30);
        ui.Http.Conversations.Add(conversation);
        var source = new SourceDto(1, Guid.NewGuid(), "Deleted document", "Historical excerpt <not HTML>");
        ui.Http.Messages[conversation.Id] = Enumerable.Range(3, 50).Select(x => Fixtures.Message(x, sources: x == 52 ? [source] : [])).ToList();
        ui.Http.Route = r => r.Path.EndsWith("/messages", StringComparison.Ordinal) ? StubHttpHandler.Json(r.IntQuery("beforeSequence") is not null
            ? new MessagePageDto(conversation with { Version = 1 }, [Fixtures.Message(1), Fixtures.Message(2)], false, null)
            : new MessagePageDto(conversation, ui.Http.Messages[conversation.Id], true, 3)) : null;
        await ui.Chat.OpenAsync(conversation.Id);
        await ui.Chat.LoadEarlierAsync();
        Assert.Equal(30, ui.Chat.Conversation!.Version);
        Assert.Equal(source, Assert.Single(ui.Chat.Messages[^1].Sources));
        Assert.DoesNotContain(ui.Http.Calls, x => x.Path.StartsWith("/api/admin", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(502, "provider_error")]
    [InlineData(504, "provider_timeout")]
    [InlineData(400, "validation_failed")]
    public async Task Definite_precommit_failure_preserves_draft_and_created_conversation_for_retry(int status, string code)
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        await ui.Chat.OpenAsync(null);
        ui.Chat.Draft = "First question";
        ui.Http.Route = r => r.Method == "POST" && r.Path.EndsWith("/messages", StringComparison.Ordinal) ? StubHttpHandler.Error(status, code) : null;
        await ui.Chat.SendAsync();
        Assert.Equal("First question", ui.Chat.Draft);
        Assert.Empty(ui.Chat.Messages);
        Assert.Null(ui.Chat.Pending);
        Assert.NotNull(ui.Chat.Conversation);
        var id = ui.Chat.Conversation.Id;
        ui.Http.Route = r => IsSend(r) ? Save(ui, id, r.Read<SendMessageRequest>(), 1) : null;
        await ui.Chat.SendAsync();
        Assert.Equal(1, ui.Http.Count("POST", "/api/conversations"));
        Assert.Equal(2, ui.Chat.Messages.Count);
        Assert.Equal("", ui.Chat.Draft);
        Assert.Equal(1, ui.Chat.Conversation!.Version);
    }

    [Fact]
    public async Task Ambiguous_retry_uses_identical_id_and_question_then_refreshes_an_older_replay_version()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation();
        ui.Http.Conversations.Add(conversation);
        await ui.Chat.OpenAsync(conversation.Id);
        ui.Chat.Draft = "A durable question";
        ChatExchangeDto? committed = null;
        var attempts = new List<SendMessageRequest>();
        ui.Http.Route = r =>
        {
            if (!IsSend(r)) return null;
            var request = r.Read<SendMessageRequest>();
            attempts.Add(request);
            if (committed is null)
            {
                committed = Fixtures.Exchange(conversation.Id, request, 1);
                ui.Http.Messages[conversation.Id] = [committed.UserMessage, committed.AssistantMessage, Fixtures.Message(3), Fixtures.Message(4), Fixtures.Message(5), Fixtures.Message(6)];
                ui.Http.Conversations[0] = conversation with { Version = 3 };
                throw new HttpRequestException("Simulated lost response AFTER commit");
            }
            return StubHttpHandler.Json(committed); // Its version 1 is older than the current version 3.
        };
        await ui.Chat.SendAsync();
        Assert.NotNull(ui.Chat.Pending);
        Assert.True(ui.Chat.Pending.Uncertain);
        Assert.Equal("A durable question", ui.Chat.Draft);
        ui.Chat.Draft = "Must not replace an unresolved question";
        await ui.Chat.SendAsync();
        Assert.Equal(attempts[0], attempts[1]);
        Assert.Equal(3, ui.Chat.Conversation!.Version);
        Assert.Equal(6, ui.Chat.Messages.Count);
        Assert.Equal(6, ui.Chat.Messages.Select(x => x.Id).Distinct().Count());
        Assert.Null(ui.Chat.Pending);
        ui.Chat.Draft = "A new intentional question";
        ui.Http.Route = r => IsSend(r) ? Save(ui, conversation.Id, r.Read<SendMessageRequest>(), 4) : null;
        await ui.Chat.SendAsync();
        var latest = ui.Http.Calls.Last(IsSend).Read<SendMessageRequest>();
        Assert.Equal(3, latest.ExpectedVersion);
        Assert.NotEqual(attempts[0].ClientRequestId, latest.ClientRequestId);
    }

    [Fact]
    public async Task Reconciliation_can_find_a_committed_request_beyond_the_newest_page_without_resending()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation();
        ui.Http.Conversations.Add(conversation);
        await ui.Chat.OpenAsync(conversation.Id);
        ui.Chat.Draft = "Lost response";
        ui.Http.Route = r =>
        {
            if (!IsSend(r)) return null;
            var exchange = Fixtures.Exchange(conversation.Id, r.Read<SendMessageRequest>(), 1);
            ui.Http.Messages[conversation.Id] = [exchange.UserMessage, exchange.AssistantMessage, .. Enumerable.Range(3, 118).Select(x => Fixtures.Message(x))];
            ui.Http.Conversations[0] = conversation with { Version = 60 };
            throw new HttpRequestException("Simulated dropped response");
        };
        await ui.Chat.SendAsync();
        await ui.Chat.CheckSavedAsync();
        Assert.Null(ui.Chat.Pending);
        Assert.Equal("", ui.Chat.Draft);
        Assert.Equal(120, ui.Chat.Messages.Count);
        Assert.Equal(1, ui.Http.Calls.Count(IsSend));
        Assert.Equal(60, ui.Chat.Conversation!.Version);
    }

    [Fact]
    public async Task Busy_retry_keeps_request_id_but_stale_version_requires_review_and_a_new_intentional_send()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation();
        ui.Http.Conversations.Add(conversation);
        await ui.Chat.OpenAsync(conversation.Id);
        ui.Chat.Draft = "Preserve this";
        ui.Http.Route = r => IsSend(r) ? StubHttpHandler.Error(409, "conversation_busy") : null;
        await ui.Chat.SendAsync();
        var pending = ui.Chat.Pending!;
        Assert.False(pending.Uncertain);
        ui.Http.Conversations[0] = conversation with { Version = 1 };
        ui.Http.Messages[conversation.Id] = [Fixtures.Message(1), Fixtures.Message(2)];
        ui.Http.Route = r => IsSend(r) ? StubHttpHandler.Error(409, "conversation_changed") : null;
        await ui.Chat.SendAsync();
        Assert.Null(ui.Chat.Pending);
        Assert.Equal("Preserve this", ui.Chat.Draft);
        Assert.Equal(1, ui.Chat.Conversation!.Version);
        Assert.Equal(2, ui.Http.Calls.Count(IsSend)); // Reload never silently sends the draft.
        Assert.All(ui.Http.Calls.Where(IsSend), r => Assert.Equal(pending.ClientRequestId, r.Read<SendMessageRequest>().ClientRequestId));
        ui.Http.Route = r => IsSend(r) ? Save(ui, conversation.Id, r.Read<SendMessageRequest>(), 2) : null;
        await ui.Chat.SendAsync();
        Assert.NotEqual(pending.ClientRequestId, ui.Http.Calls.Last(IsSend).Read<SendMessageRequest>().ClientRequestId);
    }

    [Fact]
    public async Task Request_id_conflict_is_reconciled_and_blocked_until_user_explicitly_releases_the_draft()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var conversation = Fixtures.Conversation();
        ui.Http.Conversations.Add(conversation);
        await ui.Chat.OpenAsync(conversation.Id);
        ui.Chat.Draft = "My preserved question";
        ui.Http.Route = r =>
        {
            if (!IsSend(r)) return null;
            var request = r.Read<SendMessageRequest>();
            ui.Http.Messages[conversation.Id] = [Fixtures.Message(1, request.ClientRequestId, "A DIFFERENT question"), Fixtures.Message(2, request.ClientRequestId)];
            ui.Http.Conversations[0] = conversation with { Version = 1 };
            return StubHttpHandler.Error(409, "request_id_conflict");
        };
        await ui.Chat.SendAsync();
        Assert.True(ui.Chat.Pending!.ConflictReviewed);
        await ui.Chat.SendAsync();
        Assert.Equal(1, ui.Http.Calls.Count(IsSend));
        ui.Chat.ReleaseConflictedDraft();
        Assert.Null(ui.Chat.Pending);
        Assert.Equal("My preserved question", ui.Chat.Draft);
        Assert.Equal(1, ui.Http.Calls.Count(IsSend));
    }

    [Fact]
    public async Task Duplicate_send_is_blocked_and_late_response_cannot_update_another_conversation()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var a = Fixtures.Conversation();
        var b = Fixtures.Conversation(1, "Conversation B");
        ui.Http.Conversations.AddRange([a, b]);
        ui.Http.Messages[b.Id] = [Fixtures.Message(1, content: "B question"), Fixtures.Message(2, content: "B answer")];
        await ui.Chat.OpenAsync(a.Id);
        var received = new TaskCompletionSource<SendMessageRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Http.AsyncRoute = async (r, _) =>
        {
            if (!IsSend(r)) return null;
            received.TrySetResult(r.Read<SendMessageRequest>());
            return await release.Task; // Deliberately ignore cancellation to exercise stale-response checks.
        };
        ui.Chat.Draft = "Question A";
        var sending = ui.Chat.SendAsync();
        var request = await received.Task;
        await ui.Chat.SendAsync();
        Assert.Equal(1, ui.Http.Calls.Count(IsSend));
        await ui.Chat.OpenAsync(b.Id);
        release.SetResult(Save(ui, a.Id, request, 1));
        await sending;
        Assert.Equal(b.Id, ui.Chat.Conversation!.Id);
        Assert.Equal(new[] { "B question", "B answer" }, ui.Chat.Messages.Select(x => x.Content));
        Assert.Equal("", ui.Chat.Draft);
        await ui.Chat.OpenAsync(a.Id);
        Assert.Null(ui.Chat.Pending); // Reconciled against the durable pair when A was reopened.
        Assert.Equal("Question A", ui.Chat.Messages[0].Content);
    }

    [Fact]
    public async Task Late_message_page_and_late_401_from_old_account_do_not_overwrite_current_identity_or_chat()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var old = Fixtures.Conversation();
        var current = Fixtures.Conversation();
        ui.Http.Conversations.AddRange([old, current]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Http.AsyncRoute = async (r, _) =>
        {
            if (r.Path != $"/api/conversations/{old.Id:D}/messages") return null;
            entered.TrySetResult();
            return await release.Task;
        };
        var opening = ui.Chat.OpenAsync(old.Id);
        await entered.Task;
        ui.Http.CurrentSession = new(Fixtures.User());
        await ui.Session.RefreshAsync();
        var user = ui.Session.User;
        await ui.Chat.OpenAsync(current.Id);
        release.SetResult(StubHttpHandler.Error(401, "unauthenticated"));
        await opening;
        Assert.Equal(user, ui.Session.User);
        Assert.True(ui.Session.CanChat);
        Assert.Equal(current.Id, ui.Chat.Conversation!.Id);
    }

    [Fact]
    public async Task Ownership_404_is_generic_and_busy_delete_does_not_clear_saved_messages()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        await ui.Chat.OpenAsync(Guid.NewGuid());
        Assert.True(ui.Chat.NotFound);
        Assert.Equal("Conversation not found or unavailable.", ui.Chat.MessageError!.Message);
        var conversation = Fixtures.Conversation(1);
        ui.Http.Conversations.Add(conversation);
        ui.Http.Messages[conversation.Id] = [Fixtures.Message(1), Fixtures.Message(2)];
        await ui.Chat.OpenAsync(conversation.Id);
        ui.Http.Route = r => r.Method == "DELETE" ? StubHttpHandler.Error(409, "conversation_busy") : null;
        await ui.Chat.DeleteConversationAsync(conversation.Id);
        Assert.Equal(2, ui.Chat.Messages.Count);
        Assert.Equal("conversation_busy", ui.Chat.ListError!.Code);
        ui.Http.Route = null;
        string? target = null;
        ui.Chat.NavigateRequested += (path, _) => target = path;
        await ui.Chat.DeleteConversationAsync(conversation.Id);
        Assert.Equal("/chat", target);
        Assert.Empty(ui.Http.Conversations);
    }

    [Fact]
    public async Task A_slow_old_history_list_cannot_overwrite_the_new_title_after_a_successful_first_send()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        ui.Http.AsyncRoute = async (request, _) =>
        {
            if (request.Path != "/api/conversations" || request.Method != "GET" || Interlocked.Increment(ref reads) != 1) return null;
            entered.TrySetResult();
            return await release.Task;
        };
        var opening = ui.Chat.OpenAsync(null);
        await entered.Task;
        ui.Chat.Draft = "The authoritative first question";
        ui.Http.Route = request => IsSend(request) ? Save(ui, ui.Chat.Conversation!.Id, request.Read<SendMessageRequest>(), 1) : null;
        await ui.Chat.SendAsync();
        release.SetResult(StubHttpHandler.Json(new Page<ConversationDto>([], 0, 0, 50)));
        await opening;
        Assert.Equal("The authoritative first question", Assert.Single(ui.Chat.Conversations).Title);
        Assert.Equal(1, ui.Chat.ConversationTotal);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Invalid_question_is_local_and_never_creates_an_empty_server_conversation()
    {
        using var ui = new UiTestContext();
        await ui.SignInAsync();
        await ui.Chat.OpenAsync(null);
        ui.Chat.Draft = new string('x', PublicLimits.MaximumQuestionCharacters + 1);
        await ui.Chat.SendAsync();
        Assert.Equal("validation_failed", ui.Chat.SendError!.Code);
        Assert.Equal(0, ui.Http.Count("POST", "/api/conversations"));
    }

    private static bool IsSend(CapturedRequest request) => request.Method == "POST" && request.Path.EndsWith("/messages", StringComparison.Ordinal);
    private static HttpResponseMessage Save(UiTestContext ui, Guid id, SendMessageRequest request, int version)
    {
        var exchange = Fixtures.Exchange(id, request, version);
        var index = ui.Http.Conversations.FindIndex(x => x.Id == id);
        ui.Http.Conversations[index] = ui.Http.Conversations[index] with { Version = version, Title = request.Message, UpdatedAt = DateTimeOffset.UtcNow };
        if (!ui.Http.Messages.TryGetValue(id, out var messages)) ui.Http.Messages[id] = messages = [];
        messages.AddRange([exchange.UserMessage, exchange.AssistantMessage]);
        return StubHttpHandler.Json(exchange, HttpStatusCode.OK);
    }
}
