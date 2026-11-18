using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Simple2.Contracts;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Tests;

public sealed class SendLifecycleTests
{
    [Fact]
    public async Task Configured_chat_send_limit_is_per_user()
    {
        await using var app = new TestApp(settings: new()
        {
            ["RATE_LIMIT_CHAT_SEND_PERMITS"] = "1", ["RATE_LIMIT_CHAT_SEND_WINDOW_SECONDS"] = "180"
        });
        await app.SeedUserAsync("user@example.test", role: Role.Regular);
        await app.SeedUserAsync("other@example.test", role: Role.Regular);
        using var user = await app.BrowserAsync();
        using var other = await app.BrowserAsync();
        await user.LoginAsync("user@example.test");
        await other.LoginAsync("other@example.test");
        var first = await user.CreateConversationAsync();
        var second = await user.CreateConversationAsync();
        await user.SendAsync(first.Id, "First question");
        var response = await user.Http.PostAsJsonAsync($"/api/conversations/{second.Id}/messages", new SendMessageRequest("Second question", Guid.NewGuid(), 0));
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 120, 180);
        await Browser.ErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limited");
        await other.SendAsync((await other.CreateConversationAsync()).Id, "Another user's question");
    }

    [Fact]
    public async Task Concurrent_send_and_delete_are_busy_stale_send_conflicts_and_locks_are_removed()
    {
        await using var app = new TestApp();
        using var user = await IndexedAdminAsync(app);
        var conversation = await user.CreateConversationAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Model.OnComplete = async (_, ct) => { entered.SetResult(); await release.Task.WaitAsync(ct); return "Simulated answer [1]."; };
        var first = user.SendAsync(conversation.Id, "first");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("concurrent", Guid.NewGuid(), 0)), HttpStatusCode.Conflict, "conversation_busy");
        await Browser.ErrorAsync(await user.Http.DeleteAsync($"/api/conversations/{conversation.Id}"), HttpStatusCode.Conflict, "conversation_busy");
        release.SetResult();
        Assert.Equal(1, (await first).Version);
        await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("stale", Guid.NewGuid(), 0)), HttpStatusCode.Conflict, "conversation_changed");
        Assert.Equal(1, app.Model.CompletionCalls);
        Assert.Equal(0, app.Services.GetRequiredService<ConversationLocks>().Count);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Http.DeleteAsync($"/api/conversations/{conversation.Id}")).StatusCode);
        Assert.Equal(0, await app.InDbAsync(db => db.Messages.CountAsync()));
    }

    [Theory]
    [InlineData(502, "provider_error")]
    [InlineData(504, "provider_timeout")]
    public async Task Simulated_provider_failures_save_neither_half_and_leave_version_and_title_unchanged(int status, string code)
    {
        await using var app = new TestApp();
        using var user = await IndexedAdminAsync(app);
        var conversation = await user.CreateConversationAsync();
        app.Model.OnComplete = (_, _) => throw new ApiFault(status, code, "Simulated provider failure.");
        var requestId = Guid.NewGuid();
        await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", requestId, 0)), (HttpStatusCode)status, code);
        await AssertEmptyAsync(app, conversation.Id);
        app.Model.OnComplete = null;
        Assert.Equal(1, (await user.SendAsync(conversation.Id, "question", 0, requestId)).Version);
        Assert.Equal(2, await app.InDbAsync(db => db.Messages.CountAsync()));
    }

    [Fact]
    public async Task Revoked_user_cannot_commit_or_receive_a_protected_generated_answer()
    {
        await using var app = new TestApp();
        using var user = await IndexedAdminAsync(app);
        var conversation = await user.CreateConversationAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Model.OnComplete = async (_, ct) => { entered.SetResult(); await release.Task.WaitAsync(ct); return "Must never be returned."; };
        var pending = user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", Guid.NewGuid(), 0));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await app.SetGrantAsync("admin@example.test", null);
        release.SetResult();
        var response = await pending;
        Assert.DoesNotContain("Must never be returned", await response.Content.ReadAsStringAsync());
        await Browser.ErrorAsync(response, HttpStatusCode.Forbidden, "not_whitelisted");
        await AssertEmptyAsync(app, conversation.Id);
    }

    [Fact]
    public async Task Cancellation_before_commit_saves_no_messages_and_releases_the_lock()
    {
        await using var app = new TestApp();
        using var user = await IndexedAdminAsync(app);
        var conversation = await user.CreateConversationAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Model.OnComplete = async (_, ct) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return "unreachable"; }
            finally { finished.TrySetResult(); }
        };
        using var cancel = new CancellationTokenSource();
        var pending = user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", Guid.NewGuid(), 0), cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForUnlockAsync(app);
        await AssertEmptyAsync(app, conversation.Id);
    }

    [Fact]
    public async Task Cancellation_after_SQL_save_but_before_commit_still_rolls_back_the_pair()
    {
        using var cancel = new CancellationTokenSource();
        var interceptor = new CancelAfterSave(cancel);
        await using var app = new TestApp(configure: services => services.AddDbContext<AppDbContext>((_, options) => options.AddInterceptors(interceptor)));
        using var user = await IndexedAdminAsync(app);
        var conversation = await user.CreateConversationAsync();
        interceptor.Armed = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", Guid.NewGuid(), 0), cancel.Token));
        await WaitForUnlockAsync(app);
        await AssertEmptyAsync(app, conversation.Id);
    }

    [Fact]
    public async Task Failed_database_save_rolls_back_the_entire_pair()
    {
        await using var app = new TestApp();
        using var user = await IndexedAdminAsync(app);
        var conversation = await user.CreateConversationAsync();
        await app.InDbAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER RejectAssistant BEFORE INSERT ON Messages WHEN NEW.Role = 'Assistant' BEGIN SELECT RAISE(ABORT, 'simulated write failure'); END;");
            return 0;
        });
        await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", Guid.NewGuid(), 0)), HttpStatusCode.InternalServerError, "internal_error");
        await AssertEmptyAsync(app, conversation.Id);
        Assert.Equal(0, app.Services.GetRequiredService<ConversationLocks>().Count);
    }

    [Fact]
    public async Task Failed_commit_rolls_back_both_messages_and_version()
    {
        var failure = new FailingCommit();
        await using var app = new TestApp(configure: services => services.AddDbContext<AppDbContext>((_, options) => options.AddInterceptors(failure)));
        using var user = await IndexedAdminAsync(app);
        var conversation = await user.CreateConversationAsync();
        failure.Armed = true;
        await Browser.ErrorAsync(await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", Guid.NewGuid(), 0)), HttpStatusCode.InternalServerError, "internal_error");
        await AssertEmptyAsync(app, conversation.Id);
    }

    [Fact]
    public async Task Deliberately_dropped_committed_response_is_recovered_by_same_request_without_another_model_call()
    {
        await using var app = new TestApp();
        using var user = await IndexedAdminAsync(app);
        var conversation = await user.CreateConversationAsync();
        var id = Guid.NewGuid();
        // Drop the completed response without reading any success JSON, then retry exactly the logical send.
        (await user.Http.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new SendMessageRequest("question", id, 0))).Dispose();
        var replay = await user.SendAsync(conversation.Id, "question", 0, id);
        Assert.Equal(1, replay.Version);
        Assert.Equal(1, app.Model.CompletionCalls);
        Assert.Equal(2, app.Model.EmbedCalls); // one ingestion, one query
        Assert.Equal(2, await app.InDbAsync(db => db.Messages.CountAsync()));
    }

    [Fact]
    public void Keyed_locks_are_nonblocking_remove_entries_and_release_idempotently()
    {
        var locks = new ConversationLocks();
        for (var i = 0; i < 10_000; i++)
        {
            var id = Guid.NewGuid();
            var lease = locks.Enter(id);
            Assert.Equal("conversation_busy", Assert.Throws<ApiFault>(() => locks.Enter(id)).Error.Code);
            lease.Dispose();
            lease.Dispose();
        }
        Assert.Equal(0, locks.Count);
    }

    private static async Task<Browser> IndexedAdminAsync(TestApp app)
    {
        await app.SeedUserAsync("admin@example.test");
        var browser = await app.BrowserAsync();
        await browser.LoginAsync("admin@example.test");
        await Browser.ReadAsync<DocumentDto>(await browser.Http.PostAsJsonAsync("/api/admin/documents", new CreateDocumentRequest("Fixture", "A simulated structural-test passage.")));
        return browser;
    }
    private static async Task AssertEmptyAsync(TestApp app, Guid id)
    {
        Assert.Equal(0, await app.InDbAsync(db => db.Messages.CountAsync()));
        var conversation = await app.InDbAsync(db => db.Conversations.SingleAsync(x => x.Id == id));
        Assert.Equal(0, conversation.Version);
        Assert.Equal("New chat", conversation.Title);
    }
    private static async Task WaitForUnlockAsync(TestApp app)
    {
        var locks = app.Services.GetRequiredService<ConversationLocks>();
        for (var i = 0; i < 100 && locks.Count != 0; i++) await Task.Delay(10);
        Assert.Equal(0, locks.Count);
    }
    private sealed class CancelAfterSave(CancellationTokenSource cancel) : SaveChangesInterceptor
    {
        public bool Armed;
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Armed) { Armed = false; cancel.Cancel(); }
            return ValueTask.FromResult(result);
        }
    }
    private sealed class FailingCommit : DbTransactionInterceptor
    {
        public bool Armed;
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Armed) { Armed = false; throw new InvalidOperationException("Simulated commit failure."); }
            return ValueTask.FromResult(result);
        }
    }
}
