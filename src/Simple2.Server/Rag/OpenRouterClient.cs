using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Simple2.Server.Configuration;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Rag;

public sealed record ModelMessage(string Role, string Content);

public interface IModelClient
{
    Task<IReadOnlyList<double[]>> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken);
    Task<string> CompleteAsync(IReadOnlyList<ModelMessage> messages, CancellationToken cancellationToken);
}

public sealed class OpenRouterClient(HttpClient http, ServerSettings settings) : IModelClient
{
    private const int MaximumResponseBytes = 16_000_000;
    public async Task<IReadOnlyList<double[]>> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        if (inputs.Count is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(inputs));
        using var json = await PostAsync("embeddings", new { model = settings.EmbeddingModel, input = inputs }, cancellationToken);
        try
        {
            var data = json.RootElement.GetProperty("data");
            if (data.GetArrayLength() != inputs.Count) throw InvalidResponse();
            var vectors = new double[inputs.Count][];
            var dimension = 0;
            foreach (var item in data.EnumerateArray())
            {
                var index = item.GetProperty("index").GetInt32();
                if (index < 0 || index >= vectors.Length || vectors[index] is not null) throw InvalidResponse();
                var vector = item.GetProperty("embedding").EnumerateArray().Select(x => x.GetDouble()).ToArray();
                ValidateVector(vector);
                if (dimension != 0 && vector.Length != dimension) throw InvalidResponse();
                dimension = vector.Length;
                vectors[index] = vector;
            }
            if (vectors.Any(x => x is null)) throw InvalidResponse();
            return vectors;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { throw InvalidResponse(); }
    }

    public async Task<string> CompleteAsync(IReadOnlyList<ModelMessage> messages, CancellationToken cancellationToken)
    {
        using var json = await PostAsync("chat/completions", new
        {
            model = settings.ChatbotModel,
            messages = messages.Select(x => new { role = x.Role, content = x.Content }),
            max_tokens = 1024,
            temperature = 0.2,
            stream = false
        }, cancellationToken);
        try
        {
            var content = json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(content) || content.Length > 16_000) throw InvalidResponse();
            return content;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        { throw InvalidResponse(); }
    }

    private async Task<JsonDocument> PostAsync(string path, object body, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.OpenRouterApiKey) || settings.OpenRouterApiKey == "your-openrouter-api-key")
            throw new ApiFault(503, "provider_not_configured", "The model provider is not configured. Contact the administrator.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.ProviderTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("https://openrouter.ai/api/v1/" + path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.OpenRouterApiKey);
            request.Headers.Add("HTTP-Referer", settings.PublicBaseUrl.GetLeftPart(UriPartial.Authority));
            request.Headers.Add("X-Title", "Simple2");
            request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new ApiFault(502, "provider_error", "The model provider could not complete the request. Try again later.");
            if (response.Content.Headers.ContentLength > MaximumResponseBytes) throw InvalidResponse();
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new MemoryStream();
            var buffer = new byte[16_384];
            int read;
            while ((read = await input.ReadAsync(buffer, timeout.Token)) != 0)
            {
                if (output.Length + read > MaximumResponseBytes) throw InvalidResponse();
                await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            }
            try { return JsonDocument.Parse(output.GetBuffer().AsMemory(0, checked((int)output.Length)), new JsonDocumentOptions { MaxDepth = 32 }); }
            catch (JsonException) { throw InvalidResponse(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new ApiFault(504, "provider_timeout", "The model provider timed out. Try again later."); }
        catch (HttpRequestException)
        { throw new ApiFault(502, "provider_error", "The model provider could not complete the request. Try again later."); }
        catch (IOException)
        { throw new ApiFault(502, "provider_error", "The model provider could not complete the request. Try again later."); }
    }

    internal static void ValidateVector(double[] vector)
    {
        if (vector.Length is < 1 or > 16_384 || vector.Any(x => !double.IsFinite(x))) throw InvalidResponse();
        var norm = vector.Sum(x => x * x);
        if (!double.IsFinite(norm) || norm <= 0) throw InvalidResponse();
    }
    private static ApiFault InvalidResponse() => new(502, "provider_invalid_response", "The model provider returned an unusable response. Try again later.");
}
