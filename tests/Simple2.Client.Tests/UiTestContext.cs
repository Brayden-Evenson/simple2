using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Simple2.Client.Api;
using Simple2.Contracts;

namespace Simple2.Client.Tests;

internal sealed class UiTestContext : BunitContext
{
    public StubHttpHandler Http { get; } = new();
    public Simple2Api Api => Services.GetRequiredService<Simple2Api>();
    public SessionState Session => Services.GetRequiredService<SessionState>();
    public ChatState Chat => Services.GetRequiredService<ChatState>();
    public NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();
    public UiTestContext()
    {
        Services.AddSingleton(new HttpClient(Http) { BaseAddress = new Uri("http://localhost/") });
        Services.AddSingleton<Simple2Api>();
        Services.AddSingleton<SessionState>();
        Services.AddSingleton<ChatState>();
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.Setup<double[]>("simple2.captureScroll", _ => true).SetResult([10, 200]);
    }
    public async Task SignInAsync(Role role = Role.Regular, AccessState access = AccessState.Active)
    {
        Http.CurrentSession = new(Fixtures.User(role, access));
        await Session.InitializeAsync();
    }
}

internal sealed class StubHttpHandler : HttpMessageHandler
{
    public ConcurrentQueue<CapturedRequest> Calls { get; } = new();
    public SessionDto CurrentSession { get; set; } = new(null);
    public SessionDto? LoginResult { get; set; }
    public List<ConversationDto> Conversations { get; } = [];
    public Dictionary<Guid, List<MessageDto>> Messages { get; } = [];
    public List<DocumentDto> Documents { get; } = [];
    public List<AccessGrantDto> Grants { get; } = [];
    public Func<CapturedRequest, HttpResponseMessage?>? Route { get; set; }
    public Func<CapturedRequest, CancellationToken, Task<HttpResponseMessage?>>? AsyncRoute { get; set; }
    private int tokenCount;
    public int Count(string method, string path) => Calls.Count(x => x.Method == method && x.Path == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var captured = new CapturedRequest(request.Method.Method, request.RequestUri!,
            request.Headers.ToDictionary(x => x.Key, x => string.Join(",", x.Value), StringComparer.OrdinalIgnoreCase),
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken),
            request.Content?.Headers.ContentType?.MediaType);
        Calls.Enqueue(captured);
        if (AsyncRoute is { } asyncRoute && await asyncRoute(captured, cancellationToken) is { } asynchronous) return asynchronous;
        if (Route?.Invoke(captured) is { } routed) return routed;
        if (captured.Path == "/api/auth/me") return Json(CurrentSession);
        if (captured.Path == "/api/auth/csrf") return Json(new CsrfDto($"test-token-{Interlocked.Increment(ref tokenCount)}"));
        if (captured.Path == "/api/auth/login") { CurrentSession = LoginResult ?? CurrentSession; return Json(CurrentSession); }
        if (captured.Path is "/api/auth/register" or "/api/auth/resend-verification") return Json(new StatusDto("Generic confirmation instructions."), HttpStatusCode.Accepted);
        if (captured.Path == "/api/auth/logout") { CurrentSession = new(null); return Empty(); }
        if (captured.Path == "/api/auth/confirm-email") return Empty();
        if (captured.Path == "/api/admin/documents/upload-options" && captured.Method == "GET") return Json(new DocumentUploadOptionsDto(null));
        if (captured.Path == "/api/admin/documents" && captured.Method == "GET") return Json(Page(Documents, captured));
        if (captured.Path == "/api/admin/access" && captured.Method == "GET") return Json(Page(Grants, captured));
        if (captured.Path == "/api/conversations" && captured.Method == "GET") return Json(Page(Conversations, captured));
        if (captured.Path == "/api/conversations" && captured.Method == "POST")
        {
            var conversation = Fixtures.Conversation();
            Conversations.Insert(0, conversation);
            Messages[conversation.Id] = [];
            return Json(conversation, HttpStatusCode.Created);
        }
        var parts = captured.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && parts[1] == "conversations" && Guid.TryParse(parts[2], out var id))
        {
            var conversation = Conversations.FirstOrDefault(x => x.Id == id);
            if (conversation is null) return Error(404, "not_found");
            if (parts.Length == 3 && captured.Method == "DELETE") { Conversations.Remove(conversation); Messages.Remove(id); return Empty(); }
            if (parts.Length == 4 && captured.Method == "GET")
            {
                var all = Messages.GetValueOrDefault(id) ?? [];
                var before = captured.IntQuery("beforeSequence") ?? int.MaxValue;
                var limit = captured.IntQuery("limit") ?? PublicLimits.DefaultPageSize;
                var matching = all.Where(x => x.Sequence < before).OrderByDescending(x => x.Sequence).ToArray();
                var items = matching.Take(limit).Reverse().ToArray();
                var hasMore = matching.Length > limit;
                return Json(new MessagePageDto(conversation, items, hasMore, hasMore ? items[0].Sequence : null));
            }
        }
        return Error(404, "not_found");
    }
    private static Page<T> Page<T>(List<T> all, CapturedRequest request)
    {
        var offset = request.IntQuery("offset") ?? 0;
        var limit = request.IntQuery("limit") ?? PublicLimits.DefaultPageSize;
        return new(all.Skip(offset).Take(limit).ToArray(), all.Count, offset, limit);
    }
    public static HttpResponseMessage Json<T>(T value, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(value) };
    public static HttpResponseMessage Empty() => new(HttpStatusCode.NoContent);
    public static HttpResponseMessage Error(int status, string code, string text = "A safe test error.", Dictionary<string, string[]>? fields = null) =>
        Json(new ApiError(text, code, fields), (HttpStatusCode)status);
}

internal sealed class CapturedRequest(string method, Uri uri, Dictionary<string, string> headers, string body, string? contentType)
{
    public string Method { get; } = method;
    public string Path { get; } = uri.AbsolutePath;
    public Uri Uri { get; } = uri;
    public Dictionary<string, string> Headers { get; } = headers;
    public string Body { get; } = body;
    public string? ContentType { get; } = contentType;
    public T Read<T>() => JsonSerializer.Deserialize<T>(Body, JsonSerializerOptions.Web)!;
    public int? IntQuery(string key)
    {
        foreach (var part in Uri.Query.TrimStart('?').Split('&'))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0] == key && int.TryParse(pair[1], out var number)) return number;
        }
        return null;
    }
}

internal static class Fixtures
{
    public static SessionUserDto User(Role role = Role.Regular, AccessState access = AccessState.Active) =>
        new(Guid.NewGuid(), "reader@example.test", access != AccessState.VerificationRequired, role, access);
    public static ConversationDto Conversation(int version = 0, string title = "New chat") =>
        new(Guid.NewGuid(), title, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, version);
    public static MessageDto Message(int sequence, Guid? request = null, string? content = null, IReadOnlyList<SourceDto>? sources = null) =>
        new(Guid.NewGuid(), sequence, request ?? Guid.NewGuid(), sequence % 2 == 1 ? MessageRole.User : MessageRole.Assistant,
            content ?? $"Saved message {sequence}", DateTimeOffset.UtcNow, sources ?? []);
    public static ChatExchangeDto Exchange(Guid conversation, SendMessageRequest request, int version) =>
        new(conversation, version, Message(version * 2 - 1, request.ClientRequestId, request.Message), Message(version * 2, request.ClientRequestId, "A saved answer."));
}
