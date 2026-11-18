using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Simple2.Server.Configuration;
using Simple2.Server.Infrastructure;
using Simple2.Server.Rag;

namespace Simple2.Server.Tests;

// Adapter validation tests use explicitly simulated HTTP responses. LiveOpenRouterTests makes the real calls.
public sealed class OpenRouterTests
{
    [Fact]
    public async Task Embeddings_validate_indexes_and_reorder_only_by_explicit_index()
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal("https://openrouter.ai/api/v1/embeddings", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-key-not-real", request.Headers.Authorization.Parameter);
            return Task.FromResult(Json("{\"data\":[{\"index\":1,\"embedding\":[0,2]},{\"index\":0,\"embedding\":[3,0]}]}"));
        });
        var vectors = await Client(handler).EmbedAsync(["one", "two"], CancellationToken.None);
        Assert.Equal(new double[] { 3, 0 }, vectors[0]);
        Assert.Equal(new double[] { 0, 2 }, vectors[1]);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"data\":[]}")]
    [InlineData("{\"data\":[{\"index\":1,\"embedding\":[1]}]}")]
    [InlineData("{\"data\":[{\"index\":-1,\"embedding\":[1]}]}")]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[]}]}")]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[0,0]}]}")]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1e999]}]}")]
    [InlineData("{\"data\":[{\"embedding\":[1]}]}")]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[\"not-a-number\"]}]}")]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1]},{\"index\":0,\"embedding\":[1]}]}")]
    [InlineData("not-json")]
    public async Task Unusable_embedding_responses_are_safe_provider_errors(string json)
    {
        var fault = await Assert.ThrowsAsync<ApiFault>(() => Client(new Handler((_, _) => Task.FromResult(Json(json)))).EmbedAsync(["fixture"], CancellationToken.None));
        Assert.Equal(502, fault.Status);
        Assert.Equal("provider_invalid_response", fault.Error.Code);
    }

    [Theory]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1]},{\"index\":0,\"embedding\":[1]}]}")]
    [InlineData("{\"data\":[{\"index\":0,\"embedding\":[1]},{\"index\":1,\"embedding\":[1,2]}]}")]
    public async Task Duplicate_indexes_and_dimension_mismatch_are_rejected_for_full_batches(string json)
    {
        Assert.Equal("provider_invalid_response", (await Assert.ThrowsAsync<ApiFault>(() => Client(new Handler((_, _) => Task.FromResult(Json(json)))).EmbedAsync(["one", "two"], CancellationToken.None))).Error.Code);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"choices\":[]}")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":null}}]}")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\" \"}}]}")]
    public async Task Empty_or_malformed_chat_responses_are_rejected(string json)
    {
        var fault = await Assert.ThrowsAsync<ApiFault>(() => Client(new Handler((_, _) => Task.FromResult(Json(json)))).CompleteAsync([new("user", "fixture")], CancellationToken.None));
        Assert.Equal("provider_invalid_response", fault.Error.Code);
    }

    [Fact]
    public async Task Completion_uses_openrouter_bounded_tokens_and_preserves_roles()
    {
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal("https://openrouter.ai/api/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(1024, json.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.False(json.RootElement.GetProperty("stream").GetBoolean());
            Assert.Equal("system", json.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
            return Json("{\"choices\":[{\"message\":{\"content\":\" Grounded answer [1]. \"}}]}");
        });
        Assert.Equal("Grounded answer [1].", await Client(handler).CompleteAsync([new("system", "rules"), new("user", "fixture")], CancellationToken.None));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task Provider_errors_never_expose_response_bodies_or_keys(int status)
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("provider-private-detail test-key-not-real") }));
        var fault = await Assert.ThrowsAsync<ApiFault>(() => Client(handler).EmbedAsync(["fixture"], CancellationToken.None));
        Assert.Equal(502, fault.Status);
        Assert.DoesNotContain("provider-private-detail", fault.Message);
        Assert.DoesNotContain("test-key-not-real", fault.Message);
    }

    [Fact]
    public async Task Transport_failures_are_safe_and_caller_cancellation_is_not_a_provider_timeout()
    {
        var fault = await Assert.ThrowsAsync<ApiFault>(() => Client(new Handler((_, _) => throw new HttpRequestException("private network diagnostics"))).EmbedAsync(["fixture"], CancellationToken.None));
        Assert.Equal("provider_error", fault.Error.Code);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(new Handler(async (_, ct) => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return Json("{}"); })).EmbedAsync(["fixture"], cancel.Token));
    }

    [Fact]
    public async Task Adapter_timeout_has_a_distinct_504_error()
    {
        var fault = await Assert.ThrowsAsync<ApiFault>(() => Client(new Handler(async (_, ct) => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return Json("{}"); }), timeoutSeconds: 5).EmbedAsync(["fixture"], CancellationToken.None));
        Assert.Equal(504, fault.Status);
        Assert.Equal("provider_timeout", fault.Error.Code);
    }

    [Fact]
    public async Task Too_many_dimensions_and_huge_response_bodies_are_rejected()
    {
        var json = JsonSerializer.Serialize(new { data = new[] { new { index = 0, embedding = Enumerable.Repeat(1d, 16_385) } } });
        await Assert.ThrowsAsync<ApiFault>(() => Client(new Handler((_, _) => Task.FromResult(Json(json)))).EmbedAsync(["fixture"], CancellationToken.None));
        var response = Json("{}");
        response.Content.Headers.ContentLength = 16_000_001;
        await Assert.ThrowsAsync<ApiFault>(() => Client(new Handler((_, _) => Task.FromResult(response))).EmbedAsync(["fixture"], CancellationToken.None));
    }

    private static OpenRouterClient Client(HttpMessageHandler handler, int timeoutSeconds = 60)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OPENROUTER_API_KEY"] = "test-key-not-real", ["PUBLIC_BASE_URL"] = "https://trusted.example.test",
            ["OPENROUTER_TIMEOUT_SECONDS"] = timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }).Build();
        return new OpenRouterClient(new HttpClient(handler), new ServerSettings(config, new EnvironmentStub()));
    }
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}

internal sealed class EnvironmentStub : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Simple2.Server";
    public string EnvironmentName { get; set; } = "Test";
    public string ContentRootPath { get; set; } = TestApp.RepositoryRoot;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = Path.Combine(TestApp.RepositoryRoot, "wwwroot");
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
