using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Playwright;
using MimeKit;
using Xunit.Sdk;

namespace Simple2.Client.Tests.Browser;

internal sealed class BrowserTestHost : IAsyncDisposable
{
    public const string Password = "Browser-password123!";
    private static readonly Lazy<Task> Build = new(BuildServerAsync);
    private readonly Dictionary<string, string> settings;
    private Process? process;
    private IPlaywright? playwright;
    public IBrowser Browser { get; private set; } = default!;
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "Simple2.Browser", Guid.NewGuid().ToString("N"));
    public string Origin { get; }
    private readonly string? publishedDirectory = Environment.GetEnvironmentVariable("SIMPLE2_BROWSER_PUBLISHED_DIRECTORY") is { Length: > 0 } published
        ? Path.GetFullPath(published, Root) : null;
    public static string Root
    {
        get
        {
            for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
                if (File.Exists(Path.Combine(current.FullName, "Simple2.slnx"))) return current.FullName;
            throw new InvalidOperationException("Run browser tests from the Simple2 checkout.");
        }
    }

    private BrowserTestHost(bool live, int? documentUploadFileLimit)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        settings = new()
        {
            ["DOTNET_ENVIRONMENT"] = "Development", ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["DATA_DIRECTORY"] = Directory, ["DATA_PROTECTION_DIRECTORY"] = Path.Combine(Directory, "keys"),
            ["EMAIL_PICKUP_DIRECTORY"] = Path.Combine(Directory, "mail"), ["EMAIL_TRANSPORT"] = "Pickup",
            ["PUBLIC_BASE_URL"] = Origin, ["SMTP_FROM"] = "noreply@example.test", ["SMTP_USERNAME"] = "", ["SMTP_PASSWORD"] = "",
            ["DEFAULT_WHITELISTED_ADMIN_EMAILS"] = "admin@example.test,seed-admin@example.test",
            ["DEFAULT_WHITELISTED_USER_EMAILS"] = "reader@example.test,other@example.test",
            ["OPENROUTER_API_KEY"] = "", ["CHATBOT_MODEL"] = "browser-empty-corpus", ["EMBEDDING_MODEL"] = "browser-empty-corpus",
            ["DOCUMENT_UPLOAD_FILE_LIMIT"] = documentUploadFileLimit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            ["Logging__LogLevel__Default"] = "Warning"
        };
        if (live)
            foreach (var pair in ProviderSettings()) settings[pair.Key] = pair.Value;
    }

    public static async Task<BrowserTestHost> StartAsync(bool live = false, int? documentUploadFileLimit = null)
    {
        var host = new BrowserTestHost(live, documentUploadFileLimit);
        try
        {
            if (host.publishedDirectory is null) await Build.Value;
            else if (!File.Exists(Path.Combine(host.publishedDirectory, "Simple2.Server.dll")))
                throw new InvalidOperationException("SIMPLE2_BROWSER_PUBLISHED_DIRECTORY must contain a published Server and actual Client assets.");
            System.IO.Directory.CreateDirectory(host.Directory);
            await host.StartProcessAsync();
            host.playwright = await Playwright.CreateAsync();
            host.Browser = await host.playwright.Chromium.LaunchAsync(new()
            {
                Headless = true,
                Channel = Environment.GetEnvironmentVariable("SIMPLE2_BROWSER_CHANNEL") ?? (OperatingSystem.IsWindows() ? "msedge" : null)
            });
            return host;
        }
        catch { await host.DisposeAsync(); throw; }
    }

    public async Task<IBrowserContext> ContextAsync() => await Browser.NewContextAsync(new()
    {
        BaseURL = Origin, ViewportSize = new() { Width = 1280, Height = 960 },
        ReducedMotion = ReducedMotion.Reduce,
        ServiceWorkers = ServiceWorkerPolicy.Block // The application intentionally has none.
    });

    public async Task RestartAsync()
    {
        await StopProcessAsync();
        await StartProcessAsync();
    }

    private async Task StartProcessAsync()
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = publishedDirectory ?? Path.Combine(Root, "src", "Simple2.Server"), UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(publishedDirectory is null
            ? Path.Combine(Root, "src", "Simple2.Server", "bin", "Release", "net10.0", "Simple2.Server.dll")
            : Path.Combine(publishedDirectory, "Simple2.Server.dll"));
        start.ArgumentList.Add("--urls");
        start.ArgumentList.Add(Origin);
        start.Environment.Remove("ASPNETCORE_FORWARDEDHEADERS_ENABLED");
        foreach (var setting in settings) start.Environment[setting.Key] = setting.Value;
        process = new Process { StartInfo = start };
        // Drain diagnostics without collecting bodies, URLs, tokens, or credentials in test output.
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var http = new HttpClient { BaseAddress = new Uri(Origin), Timeout = TimeSpan.FromSeconds(2) };
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (process.HasExited) throw new InvalidOperationException("The isolated browser-test server exited. Check server build/configuration; sensitive diagnostics are suppressed.");
            try { if ((await http.GetAsync("/api/auth/me")).IsSuccessStatusCode) return; }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            await Task.Delay(100);
        }
        throw new TimeoutException("The isolated browser-test server did not become ready.");
    }

    public async Task RegisterAsync(IPage page, string email)
    {
        await page.GotoAsync("/login");
        await page.GetByRole(AriaRole.Button, new() { Name = "Create account", Exact = true }).ClickAsync();
        await page.GetByLabel("Email", new() { Exact = true }).FillAsync(email);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(Password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Create account", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Status)).ToContainTextAsync("If this address can receive confirmation");
    }

    public async Task ConfirmAsync(IPage page, string email)
    {
        string? link = null;
        foreach (var file in System.IO.Directory.EnumerateFiles(Path.Combine(Directory, "mail"), "*.eml"))
        {
            using var message = await MimeMessage.LoadAsync(file);
            if (!message.To.Mailboxes.Any(x => string.Equals(x.Address, email, StringComparison.OrdinalIgnoreCase))) continue;
            link = message.TextBody?.Split('\n').Select(x => x.Trim()).Single(x => x.StartsWith(Origin, StringComparison.Ordinal));
        }
        if (link is null) throw new XunitException("The isolated pickup mail did not contain the expected confirmation link.");
        try { await page.GotoAsync(link); }
        catch (PlaywrightException) { throw new XunitException("Email-link navigation failed; confirmation-token diagnostics suppressed."); }
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Email confirmed", Exact = true })).ToBeVisibleAsync();
        Assert.True(string.IsNullOrEmpty(new Uri(page.Url).Query), "The confirmation query must be removed from browser history.");
    }

    public async Task LoginAsync(IPage page, string email)
    {
        await page.GotoAsync("/login");
        await page.GetByLabel("Email", new() { Exact = true }).FillAsync(email);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(Password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator(".account-email")).ToHaveTextAsync(email);
    }

    public async Task ActiveAccountAsync(IPage page, string email)
    {
        await RegisterAsync(page, email);
        await ConfirmAsync(page, email);
        await LoginAsync(page, email);
        await Assertions.Expect(page.Locator("#question")).ToBeVisibleAsync();
    }

    public static async Task SendAsync(IPage page, string question, int expectedSavedMessages)
    {
        await page.Locator("#question").FillAsync(question);
        await page.GetByRole(AriaRole.Button, new() { Name = "Send question", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator("[data-message-id]")).ToHaveCountAsync(expectedSavedMessages, new() { Timeout = 180_000 });
        await Assertions.Expect(page.Locator("#question")).ToHaveValueAsync("");
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Send question", Exact = true })).ToBeVisibleAsync();
    }

    public static async Task SaveScreenshotAsync(IPage page, string name)
    {
        var directory = Environment.GetEnvironmentVariable("SIMPLE2_BROWSER_SCREENSHOT_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory)) return;
        System.IO.Directory.CreateDirectory(directory);
        await page.ScreenshotAsync(new() { Path = Path.Combine(directory, name + ".png"), FullPage = true });
    }

    private static async Task BuildServerAsync()
    {
        using var build = new Process { StartInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        } };
        foreach (var argument in new[] { "build", "src/Simple2.Server", "-c", "Release", "--nologo", "-v", "quiet" }) build.StartInfo.ArgumentList.Add(argument);
        build.Start();
        var stdout = build.StandardOutput.ReadToEndAsync();
        var stderr = build.StandardError.ReadToEndAsync();
        await build.WaitForExitAsync();
        await Task.WhenAll(stdout, stderr);
        if (build.ExitCode != 0) throw new InvalidOperationException("Build the Server in Release before browser acceptance; build diagnostics suppressed.");
    }

    private static Dictionary<string, string> ProviderSettings()
    {
        var values = new Dictionary<string, string>();
        var file = Environment.GetEnvironmentVariable("SIMPLE2_BROWSER_LIVE_ENV_FILE");
        if (!string.IsNullOrWhiteSpace(file))
        {
            foreach (var line in File.ReadAllLines(Path.GetFullPath(file, Root)))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                var pair = trimmed.Split('=', 2);
                if (pair.Length == 2) values[pair[0].Trim()] = pair[1].Trim().Trim('"', '\'');
            }
        }
        var selected = new Dictionary<string, string>();
        foreach (var key in new[] { "OPENROUTER_API_KEY", "CHATBOT_MODEL", "EMBEDDING_MODEL", "RAG_SOURCE_COUNT" })
        {
            var value = Environment.GetEnvironmentVariable(key) ?? values.GetValueOrDefault(key);
            if (!string.IsNullOrWhiteSpace(value)) selected[key] = value;
        }
        foreach (var required in new[] { "OPENROUTER_API_KEY", "CHATBOT_MODEL", "EMBEDDING_MODEL" })
            if (!selected.TryGetValue(required, out var value) || value.StartsWith("your-", StringComparison.Ordinal))
                throw new InvalidOperationException($"Live browser acceptance requested but {required} is missing. Export server settings or set SIMPLE2_BROWSER_LIVE_ENV_FILE; no live success is claimed.");
        return selected;
    }

    private async Task StopProcessAsync()
    {
        if (process is null) return;
        if (!process.HasExited) process.Kill(true);
        await process.WaitForExitAsync();
        process.Dispose();
        process = null;
    }
    public async ValueTask DisposeAsync()
    {
        if (Browser is not null) await Browser.CloseAsync();
        playwright?.Dispose();
        await StopProcessAsync();
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
    }
}

public sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SIMPLE2_RUN_BROWSER_TESTS") != "1")
            Skip = "Real browser/host acceptance is opt-in. Set SIMPLE2_RUN_BROWSER_TESTS=1; see FRONTEND_HANDOFF.md.";
    }
}
public sealed class BrowserLiveFactAttribute : FactAttribute
{
    public BrowserLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SIMPLE2_RUN_BROWSER_LIVE_TESTS") != "1")
            Skip = "Real browser + OpenRouter calls are opt-in and cost money. Set SIMPLE2_RUN_BROWSER_LIVE_TESTS=1 and server model settings; see FRONTEND_HANDOFF.md.";
    }
}
