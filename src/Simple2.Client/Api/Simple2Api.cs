using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using Simple2.Contracts;

namespace Simple2.Client.Api;

// The browser owns same-origin cookies. Only the request token lives here, in memory.
public sealed class Simple2Api(HttpClient http) : IDisposable
{
    private readonly SemaphoreSlim csrfLock = new(1, 1);
    private CancellationTokenSource protectedRequests = new();
    private string? csrfToken;
    private int csrfEpoch;
    public Func<ApiException, Task>? AccessFailure { get; set; }

    public void InvalidateProtectedRequests()
    {
        var previous = protectedRequests;
        protectedRequests = new();
        previous.Cancel();
        previous.Dispose();
    }

    public void InvalidateCsrf()
    {
        csrfEpoch++;
        csrfToken = null;
    }

    public async Task RefreshCsrfAsync(CancellationToken cancellationToken = default)
    {
        InvalidateCsrf();
        await EnsureCsrfAsync(cancellationToken);
    }

    public async Task EnsureCsrfAsync(CancellationToken cancellationToken = default)
    {
        if (csrfToken is not null) return;
        await csrfLock.WaitAsync(cancellationToken);
        try
        {
            while (csrfToken is null)
            {
                var epoch = csrfEpoch;
                var result = await RequestAsync<CsrfDto>(HttpMethod.Get, "api/auth/csrf", cancellationToken: cancellationToken);
                if (epoch != csrfEpoch) continue;
                if (string.IsNullOrWhiteSpace(result.RequestToken))
                    throw new ApiException("The server did not provide a security token. Try again.", "invalid_response");
                csrfToken = result.RequestToken;
            }
        }
        finally { csrfLock.Release(); }
    }

    public Task<SessionDto> MeAsync(CancellationToken ct = default) =>
        RequestAsync<SessionDto>(HttpMethod.Get, "api/auth/me", cancellationToken: ct);
    public Task<SessionDto> LoginAsync(CredentialsRequest request, CancellationToken ct = default) =>
        RequestAsync<SessionDto>(HttpMethod.Post, "api/auth/login", JsonContent.Create(request), cancellationToken: ct);
    public Task<StatusDto> RegisterAsync(CredentialsRequest request, CancellationToken ct = default) =>
        RequestAsync<StatusDto>(HttpMethod.Post, "api/auth/register", JsonContent.Create(request), cancellationToken: ct);
    public Task<StatusDto> ResendAsync(string email, CancellationToken ct = default) =>
        RequestAsync<StatusDto>(HttpMethod.Post, "api/auth/resend-verification", JsonContent.Create(new ResendVerificationRequest(email)), cancellationToken: ct);
    public Task ConfirmEmailAsync(ConfirmEmailRequest request, CancellationToken ct = default) =>
        NoContentAsync(HttpMethod.Post, "api/auth/confirm-email", JsonContent.Create(request), ct: ct);
    public Task LogoutAsync(CancellationToken ct = default) => NoContentAsync(HttpMethod.Post, "api/auth/logout", ct: ct);

    public Task<Page<ConversationDto>> ConversationsAsync(int offset = 0, CancellationToken ct = default) =>
        RequestAsync<Page<ConversationDto>>(HttpMethod.Get, $"api/conversations?offset={offset}&limit={PublicLimits.DefaultPageSize}", isProtected: true, cancellationToken: ct);
    public Task<ConversationDto> CreateConversationAsync(CancellationToken ct = default) =>
        RequestAsync<ConversationDto>(HttpMethod.Post, "api/conversations", isProtected: true, cancellationToken: ct);
    public Task DeleteConversationAsync(Guid id, CancellationToken ct = default) =>
        NoContentAsync(HttpMethod.Delete, $"api/conversations/{id:D}", isProtected: true, ct: ct);
    public Task<MessagePageDto> MessagesAsync(Guid id, int? beforeSequence = null, CancellationToken ct = default) =>
        RequestAsync<MessagePageDto>(HttpMethod.Get,
            $"api/conversations/{id:D}/messages?limit={PublicLimits.DefaultPageSize}" + (beforeSequence is { } before ? $"&beforeSequence={before}" : ""),
            isProtected: true, cancellationToken: ct);
    public Task<ChatExchangeDto> SendMessageAsync(Guid id, SendMessageRequest request, CancellationToken ct = default) =>
        RequestAsync<ChatExchangeDto>(HttpMethod.Post, $"api/conversations/{id:D}/messages", JsonContent.Create(request), true, cancellationToken: ct);

    public Task<DocumentUploadOptionsDto> DocumentUploadOptionsAsync(CancellationToken ct = default) =>
        RequestAsync<DocumentUploadOptionsDto>(HttpMethod.Get, "api/admin/documents/upload-options", isProtected: true, cancellationToken: ct);
    public Task<Page<DocumentDto>> DocumentsAsync(int offset = 0, CancellationToken ct = default) =>
        RequestAsync<Page<DocumentDto>>(HttpMethod.Get, $"api/admin/documents?offset={offset}&limit={PublicLimits.DefaultPageSize}", isProtected: true, cancellationToken: ct);
    public Task DeleteDocumentAsync(Guid id, CancellationToken ct = default) =>
        NoContentAsync(HttpMethod.Delete, $"api/admin/documents/{id:D}", isProtected: true, ct: ct);
    public Task<DocumentDto> CreateDocumentAsync(CreateDocumentRequest request, CancellationToken ct = default) =>
        RequestAsync<DocumentDto>(HttpMethod.Post, "api/admin/documents", JsonContent.Create(request), true, cancellationToken: ct);
    public async Task<DocumentDto> UploadAsync(IBrowserFile file, CancellationToken ct = default)
    {
        if (file.Size is <= 0 or > PublicLimits.MaximumFileBytes)
            throw ApiException.Validation("file", "Choose a nonempty file up to 10,000,000 bytes.");
        using var multipart = new MultipartFormDataContent();
        var stream = file.OpenReadStream(PublicLimits.MaximumFileBytes, ct);
        var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(content, "file", file.Name);
        try { return await RequestAsync<DocumentDto>(HttpMethod.Post, "api/admin/documents/file", multipart, true, cancellationToken: ct); }
        catch (IOException) { throw new ApiException("The file could not be read. Select it again and retry.", "file_read_error"); }
    }
    public Task<Page<AccessGrantDto>> AccessGrantsAsync(int offset = 0, CancellationToken ct = default) =>
        RequestAsync<Page<AccessGrantDto>>(HttpMethod.Get, $"api/admin/access?offset={offset}&limit={PublicLimits.DefaultPageSize}", isProtected: true, cancellationToken: ct);
    public Task<AccessGrantDto> PutAccessAsync(PutAccessGrantRequest request, CancellationToken ct = default) =>
        RequestAsync<AccessGrantDto>(HttpMethod.Put, "api/admin/access", JsonContent.Create(request), true, cancellationToken: ct);
    public Task DeleteAccessAsync(Guid id, CancellationToken ct = default) =>
        NoContentAsync(HttpMethod.Delete, $"api/admin/access/{id:D}", isProtected: true, ct: ct);

    private async Task<T> RequestAsync<T>(HttpMethod method, string path, HttpContent? content = null,
        bool isProtected = false, CancellationToken cancellationToken = default) where T : class =>
        (await SendAsync<T>(method, path, content, isProtected, true, cancellationToken))!;

    private async Task NoContentAsync(HttpMethod method, string path, HttpContent? content = null,
        bool isProtected = false, CancellationToken ct = default) =>
        await SendAsync<object>(method, path, content, isProtected, false, ct);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, HttpContent? content, bool isProtected,
        bool expectBody, CancellationToken cancellationToken) where T : class
    {
        var mutation = method != HttpMethod.Get;
        using var linked = isProtected
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, protectedRequests.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linked.Token;
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.SameOrigin);
        request.SetBrowserRequestCache(BrowserRequestCache.NoStore);
        try
        {
            if (mutation)
            {
                await EnsureCsrfAsync(ct);
                request.Headers.Add("X-CSRF-TOKEN", csrfToken);
            }
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            ct.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
            {
                ApiError? body = null;
                try { body = await response.Content.ReadFromJsonAsync<ApiError>(ct); }
                catch (Exception e) when (e is JsonException or NotSupportedException) { }
                var retry = response.Headers.RetryAfter;
                DateTimeOffset? retryAt = retry?.Date ?? (retry?.Delta is { } delay ? DateTimeOffset.UtcNow + delay : null);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) retryAt ??= DateTimeOffset.UtcNow.AddMinutes(1);
                var error = ApiException.FromResponse(body, (int)response.StatusCode, retryAt, mutation);
                if (error.Code == "csrf_invalid") InvalidateCsrf(); // Next intentional attempt obtains a fresh token, never replays here.
                if (error.IsAccessFailure && error.Code != "invalid_credentials" && AccessFailure is { } handle)
                    await handle(error);
                throw error;
            }
            if (!expectBody) return null; // 204 is an ordinary success for confirmation/logout/deletion.
            if (response.StatusCode == HttpStatusCode.NoContent)
                throw InvalidResponse(mutation);
            T? result;
            try { result = await response.Content.ReadFromJsonAsync<T>(ct); }
            catch (Exception e) when (e is JsonException or NotSupportedException) { throw InvalidResponse(mutation); }
            ct.ThrowIfCancellationRequested();
            return result ?? throw InvalidResponse(mutation);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new ApiException("The request timed out. Its outcome may be uncertain; check saved data before retrying.", "request_timeout", mayHaveCommitted: mutation); }
        catch (HttpRequestException)
        { throw new ApiException("The server could not be reached. Check your connection and try again.", "network_error", mayHaveCommitted: mutation); }
    }

    private static ApiException InvalidResponse(bool mutation) =>
        new("The server returned an unexpected response. Reload saved data before retrying a change.", "invalid_response", mayHaveCommitted: mutation);

    public void Dispose()
    {
        protectedRequests.Cancel();
        protectedRequests.Dispose();
        csrfLock.Dispose();
    }
}
