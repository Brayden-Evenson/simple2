using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MimeKit;
using Simple2.Contracts;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;
using Simple2.Server.Rag;

namespace Simple2.Server.Tests;

internal class TestApp : WebApplicationFactory<Program>
{
    public const string Password = "A-strong-password-194!";
    public static readonly string RepositoryRoot = FindRoot();
    public string PrivateDirectory { get; }
    public Dictionary<string, string?> Settings { get; }
    public SimulatedModel Model { get; } = new();
    private readonly bool cleanup;
    private readonly Action<IServiceCollection>? configure;
    private readonly string environment;

    public TestApp(string? directory = null, Dictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configure = null, bool cleanup = true, string environment = "Test")
    {
        PrivateDirectory = directory ?? Path.Combine(Path.GetTempPath(), "Simple2.Tests", Guid.NewGuid().ToString("N"));
        this.cleanup = cleanup;
        this.configure = configure;
        this.environment = environment;
        Settings = new()
        {
            ["DATA_DIRECTORY"] = PrivateDirectory,
            ["DATA_PROTECTION_DIRECTORY"] = Path.Combine(PrivateDirectory, "keys"),
            ["EMAIL_PICKUP_DIRECTORY"] = Path.Combine(PrivateDirectory, "mail"),
            ["EMAIL_TRANSPORT"] = "Pickup",
            ["SMTP_FROM"] = "noreply@example.test",
            ["PUBLIC_BASE_URL"] = "https://trusted.example.test",
            ["OPENROUTER_API_KEY"] = "simulated-structural-tests-only",
            ["CHATBOT_MODEL"] = "structural-test-chat",
            ["EMBEDDING_MODEL"] = "structural-test-embedding",
            ["DEFAULT_WHITELISTED_ADMIN_EMAILS"] = "admin@example.test",
            ["DEFAULT_WHITELISTED_USER_EMAILS"] = "user@example.test"
        };
        if (settings is not null) foreach (var pair in settings) Settings[pair.Key] = pair.Value;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(Path.Combine(RepositoryRoot, "src", "Simple2.Server"));
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(Settings));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IModelClient>();
            services.AddSingleton<IModelClient>(Model);
            configure?.Invoke(services);
        });
    }

    public async Task<Browser> BrowserAsync()
    {
        var browser = new Browser(CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true
        }));
        await browser.RefreshCsrfAsync();
        return browser;
    }

    public async Task<AppUser> SeedUserAsync(string email, bool confirmed = true, Role? role = null)
    {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { Id = Guid.NewGuid(), Email = email, UserName = email, EmailConfirmed = confirmed };
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        if (role is not null) await SetGrantAsync(email, role, scope.ServiceProvider);
        return user;
    }

    public async Task SetGrantAsync(string email, Role? role, IServiceProvider? services = null)
    {
        if (services is null)
        {
            await using var scope = Services.CreateAsyncScope();
            await SetGrantAsync(email, role, scope.ServiceProvider);
            return;
        }
        var db = services.GetRequiredService<AppDbContext>();
        var normalized = services.GetRequiredService<ILookupNormalizer>().NormalizeEmail(email);
        var grant = await db.AccessGrants.SingleOrDefaultAsync(x => x.NormalizedEmail == normalized);
        if (role is null) { if (grant is not null) db.Remove(grant); }
        else if (grant is not null) grant.Role = role.Value;
        else db.Add(new AccessGrant { Email = email, NormalizedEmail = normalized, Role = role.Value, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    public async Task<ConfirmEmailRequest> ConfirmationAsync(string email)
    {
        foreach (var path in Directory.EnumerateFiles(Path.Combine(PrivateDirectory, "mail"), "*.eml").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            var message = await MimeMessage.LoadAsync(path);
            if (!message.To.Mailboxes.Any(x => x.Address.Equals(email, StringComparison.OrdinalIgnoreCase))) continue;
            var line = message.TextBody!.Split('\n').Select(x => x.Trim()).Single(x => x.StartsWith("https://", StringComparison.Ordinal));
            var uri = new Uri(line);
            Assert.Equal("trusted.example.test", uri.Host);
            var query = QueryHelpers.ParseQuery(uri.Query);
            return new(query["userId"].ToString(), query["code"].ToString());
        }
        throw new Xunit.Sdk.XunitException("No confirmation email found in the isolated pickup directory.");
    }

    public async Task<T> InDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (cleanup && Directory.Exists(PrivateDirectory)) Directory.Delete(PrivateDirectory, true);
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Simple2.slnx"))) return directory.FullName;
        throw new InvalidOperationException("Run tests inside the Simple2 checkout.");
    }
}

internal sealed class Browser(HttpClient http) : IDisposable
{
    public HttpClient Http { get; } = http;
    public string Csrf { get; private set; } = "";
    public async Task RefreshCsrfAsync()
    {
        var csrf = await ReadAsync<CsrfDto>(await Http.GetAsync("/api/auth/csrf"));
        Csrf = csrf.RequestToken;
        Http.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        Http.DefaultRequestHeaders.Add("X-CSRF-TOKEN", Csrf);
    }
    public async Task<SessionDto> LoginAsync(string email, string? password = null)
    {
        var result = await ReadAsync<SessionDto>(await Http.PostAsJsonAsync("/api/auth/login", new CredentialsRequest(email, password ?? TestApp.Password)));
        await RefreshCsrfAsync();
        return result;
    }
    public async Task<ConversationDto> CreateConversationAsync() => await ReadAsync<ConversationDto>(await Http.PostAsync("/api/conversations", null));
    public async Task<ChatExchangeDto> SendAsync(Guid id, string message, int version = 0, Guid? requestId = null) =>
        await ReadAsync<ChatExchangeDto>(await Http.PostAsJsonAsync($"/api/conversations/{id}/messages", new SendMessageRequest(message, requestId ?? Guid.NewGuid(), version)));
    public static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.IsSuccessStatusCode, $"Expected success; received {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            return (await response.Content.ReadFromJsonAsync<T>(JsonDefaults.Options))!;
        }
    }
    public static async Task ErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ApiError>(JsonDefaults.Options);
            Assert.Equal(code, error!.Code);
            Assert.False(string.IsNullOrWhiteSpace(error.Error));
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Null(response.Headers.Location);
        }
    }
    public void Dispose() => Http.Dispose();
}
