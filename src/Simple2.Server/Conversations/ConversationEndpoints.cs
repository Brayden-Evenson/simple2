using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Simple2.Contracts;
using Simple2.Server.Auth;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;
using Simple2.Server.Rag;

namespace Simple2.Server.Conversations;

public static class ConversationEndpoints
{
    public static void MapConversations(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/conversations").RequireAuthorization("ChatAccess");
        group.MapGet("", async (int? offset, int? limit, HttpContext context, AppDbContext db, AccessControl access) =>
        {
            var (start, count) = Pagination.Validate(offset, limit);
            var caller = await access.RequireAsync(context.User, false, context.RequestAborted);
            var query = db.Conversations.AsNoTracking().Where(x => x.OwnerId == caller.UserId);
            var total = await query.CountAsync(context.RequestAborted);
            var conversations = await query.OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id).Skip(start).Take(count)
                .Select(x => new ConversationDto(x.Id, x.Title, x.CreatedAt, x.UpdatedAt, x.Version)).ToListAsync(context.RequestAborted);
            return Results.Ok(new Page<ConversationDto>(conversations, total, start, count));
        });
        group.MapPost("", async (HttpContext context, AppDbContext db, AccessControl access, DatabaseWriteGate writes, TimeProvider time) =>
        {
            using var write = await writes.EnterAsync(context.RequestAborted);
            await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
            var caller = await access.RequireAsync(context.User, false, context.RequestAborted);
            var now = time.GetUtcNow();
            var conversation = new Conversation { OwnerId = caller.UserId, CreatedAt = now, UpdatedAt = now };
            db.Conversations.Add(conversation);
            await db.SaveChangesAsync(context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
            return Results.Created($"/api/conversations/{conversation.Id:D}/messages", Dto(conversation));
        });
        group.MapDelete("/{id:guid}", async (Guid id, HttpContext context, AppDbContext db, AccessControl access,
            ConversationLocks conversations, DatabaseWriteGate writes) =>
        {
            var caller = await access.RequireAsync(context.User, false, context.RequestAborted);
            if (!await db.Conversations.AnyAsync(x => x.Id == id && x.OwnerId == caller.UserId, context.RequestAborted)) throw ApiFault.NotFound();
            using var send = conversations.Enter(id);
            using var write = await writes.EnterAsync(context.RequestAborted);
            await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
            await access.RequireAsync(context.User, false, context.RequestAborted);
            var conversation = await db.Conversations.SingleOrDefaultAsync(x => x.Id == id && x.OwnerId == caller.UserId, context.RequestAborted) ?? throw ApiFault.NotFound();
            db.Conversations.Remove(conversation);
            await db.SaveChangesAsync(context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
            return Results.NoContent();
        });
        group.MapGet("/{id:guid}/messages", async (Guid id, int? beforeSequence, int? limit, HttpContext context, AppDbContext db, AccessControl access) =>
        {
            var (_, count) = Pagination.Validate(null, limit);
            if (beforeSequence is <= 0) throw ApiFault.Validation("beforeSequence", "The cursor must be positive.");
            var caller = await access.RequireAsync(context.User, false, context.RequestAborted);
            // Metadata and messages must be from the same SQLite snapshot.
            await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
            var conversation = await db.Conversations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.OwnerId == caller.UserId, context.RequestAborted) ?? throw ApiFault.NotFound();
            var messages = await db.Messages.AsNoTracking().Where(x => x.ConversationId == id && (beforeSequence == null || x.Sequence < beforeSequence))
                .OrderByDescending(x => x.Sequence).Take(count + 1).ToListAsync(context.RequestAborted);
            var hasMore = messages.Count > count;
            var page = messages.Take(count).Reverse().Select(Dto).ToArray();
            await transaction.CommitAsync(context.RequestAborted);
            return Results.Ok(new MessagePageDto(Dto(conversation), page, hasMore, hasMore ? page[0].Sequence : null));
        });
        group.MapPost("/{id:guid}/messages", async (Guid id, SendMessageRequest request, HttpContext context, ConversationSender sender) =>
            Results.Ok(await sender.SendAsync(id, request, context, context.RequestAborted))).RequireRateLimiting("chat-send");
    }

    internal static ConversationDto Dto(Conversation x) => new(x.Id, x.Title, x.CreatedAt, x.UpdatedAt, x.Version);
    internal static MessageDto Dto(Message x) => new(x.Id, x.Sequence, x.ClientRequestId, x.Role, x.Content, x.CreatedAt,
        x.Role == MessageRole.User ? [] : JsonSerializer.Deserialize<SourceDto[]>(x.SourcesJson, JsonDefaults.Options)!);
}

public sealed class ConversationSender(AppDbContext db, AccessControl access, ConversationLocks locks,
    DatabaseWriteGate writes, RagEngine rag, TimeProvider time)
{
    public async Task<ChatExchangeDto> SendAsync(Guid id, SendMessageRequest request, HttpContext context, CancellationToken cancellationToken)
    {
        var question = request.Message?.Trim();
        if (string.IsNullOrWhiteSpace(question) || question.Length > PublicLimits.MaximumQuestionCharacters)
            throw ApiFault.Validation("message", $"Use a question from 1 to {PublicLimits.MaximumQuestionCharacters:N0} characters.");
        if (request.ClientRequestId == Guid.Empty) throw ApiFault.Validation("clientRequestId", "Supply a fresh nonempty GUID for this logical send.");
        if (request.ExpectedVersion < 0) throw ApiFault.Validation("expectedVersion", "Version must be zero or greater.");
        var caller = await access.RequireAsync(context.User, false, cancellationToken);
        if (!await db.Conversations.AnyAsync(x => x.Id == id && x.OwnerId == caller.UserId, cancellationToken)) throw ApiFault.NotFound();
        using var send = locks.Enter(id);
        await access.RequireAsync(context.User, false, cancellationToken);
        var conversation = await db.Conversations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.OwnerId == caller.UserId, cancellationToken) ?? throw ApiFault.NotFound();
        var replay = await db.Messages.AsNoTracking().Where(x => x.ConversationId == id && x.ClientRequestId == request.ClientRequestId)
            .OrderBy(x => x.Sequence).ToListAsync(cancellationToken);
        if (replay.Count != 0)
        {
            if (replay.Count != 2 || replay[0].Content != question)
                throw new ApiFault(409, "request_id_conflict", "This request ID was already used for a different question. Reload this conversation.");
            return new(id, replay[1].Sequence / 2, ConversationEndpoints.Dto(replay[0]), ConversationEndpoints.Dto(replay[1]));
        }
        if (conversation.Version != request.ExpectedVersion) throw Changed();
        var history = await db.Messages.AsNoTracking().Where(x => x.ConversationId == id)
            .OrderByDescending(x => x.Sequence).Take(12).ToListAsync(cancellationToken);
        history.Reverse();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(150));
        GeneratedAnswer answer;
        try { answer = await rag.AnswerAsync(question, history, timeout.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new ApiFault(504, "provider_timeout", "Answer generation timed out. Try again later."); }
        // No SQLite transaction is held while calling the model provider.
        using var write = await writes.EnterAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await access.RequireAsync(context.User, false, cancellationToken);
        var current = await db.Conversations.SingleOrDefaultAsync(x => x.Id == id && x.OwnerId == caller.UserId, cancellationToken) ?? throw ApiFault.NotFound();
        if (current.Version != request.ExpectedVersion || current.Version >= int.MaxValue / 2) throw Changed();
        var now = time.GetUtcNow();
        var userMessage = new Message { ConversationId = id, Sequence = current.Version * 2 + 1, ClientRequestId = request.ClientRequestId, Role = MessageRole.User, Content = question, CreatedAt = now };
        var assistantMessage = new Message { ConversationId = id, Sequence = userMessage.Sequence + 1, ClientRequestId = request.ClientRequestId, Role = MessageRole.Assistant, Content = answer.Content, CreatedAt = now, SourcesJson = JsonSerializer.Serialize(answer.Sources, JsonDefaults.Options) };
        db.Messages.AddRange(userMessage, assistantMessage);
        current.Version++;
        current.UpdatedAt = now;
        if (current.Version == 1) current.Title = TextBounds.Clip(question, PublicLimits.MaximumConversationTitleLength);
        await db.SaveChangesAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // Once commit starts, finish it even if the response connection is lost. Request ID recovers the result.
        await transaction.CommitAsync(CancellationToken.None);
        return new(id, current.Version, ConversationEndpoints.Dto(userMessage), ConversationEndpoints.Dto(assistantMessage));
    }

    private static ApiFault Changed() => new(409, "conversation_changed", "This conversation changed in another request. Reload before sending a new question.");
}
