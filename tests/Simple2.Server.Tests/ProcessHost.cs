using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Simple2.Server.Tests;

// Real Kestrel subprocess used for restart/live/publish checks. Never touches normal application data.
internal sealed class ProcessHost : IAsyncDisposable
{
    private readonly Process process;
    private readonly ConcurrentQueue<string> diagnostics = new();
    public Uri Address { get; }
    public bool SimulatesTrustedHttpsProxy { get; }

    private ProcessHost(Process process, Uri address, bool proxy)
    {
        this.process = process;
        Address = address;
        SimulatesTrustedHttpsProxy = proxy;
        process.OutputDataReceived += (_, e) => Capture(e.Data);
        process.ErrorDataReceived += (_, e) => Capture(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public static async Task<ProcessHost> StartAsync(string directory, IReadOnlyDictionary<string, string?>? settings = null,
        string? assembly = null, string environment = "Test", string? workingDirectory = null)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var address = new Uri($"http://127.0.0.1:{port}");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(assembly ?? typeof(Program).Assembly.Location)!
        };
        start.ArgumentList.Add(assembly ?? typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--urls");
        start.ArgumentList.Add(address.AbsoluteUri);
        start.Environment["DOTNET_ENVIRONMENT"] = environment;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        start.Environment["DATA_DIRECTORY"] = directory;
        start.Environment["DATA_PROTECTION_DIRECTORY"] = Path.Combine(directory, "keys");
        start.Environment["EMAIL_PICKUP_DIRECTORY"] = Path.Combine(directory, "mail");
        start.Environment["PUBLIC_BASE_URL"] = environment == "Production" ? "https://simple2.example.test" : address.AbsoluteUri;
        start.Environment["EMAIL_TRANSPORT"] = environment == "Production" ? "Smtp" : "Pickup";
        start.Environment["SMTP_FROM"] = "noreply@example.test";
        start.Environment["SMTP_HOST"] = "smtp.example.test";
        start.Environment["SMTP_SECURITY"] = "StartTls";
        start.Environment["SMTP_USERNAME"] = "";
        start.Environment["SMTP_PASSWORD"] = "";
        start.Environment["OPENROUTER_API_KEY"] = "not-configured-for-process-smoke";
        start.Environment["CHATBOT_MODEL"] = "process-smoke-model";
        start.Environment["EMBEDDING_MODEL"] = "process-smoke-embedding";
        start.Environment["DEFAULT_WHITELISTED_ADMIN_EMAILS"] = "admin@example.test";
        start.Environment["DEFAULT_WHITELISTED_USER_EMAILS"] = "user@example.test";
        start.Environment["Logging__LogLevel__Default"] = "Warning";
        // Do not inherit a broad, insecure forwarded-header switch from an operator's shell.
        start.Environment.Remove("ASPNETCORE_FORWARDEDHEADERS_ENABLED");
        if (settings is not null)
            foreach (var item in settings)
                if (item.Value is null) start.Environment.Remove(item.Key); else start.Environment[item.Key] = item.Value;
        var host = new ProcessHost(Process.Start(start) ?? throw new InvalidOperationException("Could not start the isolated server."), address, environment == "Production");
        try
        {
            using var client = host.Client();
            for (var attempt = 0; attempt < 200; attempt++)
            {
                if (host.process.HasExited) throw new InvalidOperationException("Isolated server exited before startup. " + string.Join("\n", host.diagnostics));
                try
                {
                    if ((await client.GetAsync("/api/auth/me")).IsSuccessStatusCode) return host;
                }
                catch (HttpRequestException) { }
                await Task.Delay(100);
            }
            throw new TimeoutException("Isolated server did not start. " + string.Join("\n", host.diagnostics));
        }
        catch { await host.DisposeAsync(); throw; }
    }

    public HttpClient Client(CookieContainer? cookies = null)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies ?? new(), AllowAutoRedirect = false })
        { BaseAddress = Address, Timeout = TimeSpan.FromMinutes(4) };
        if (SimulatesTrustedHttpsProxy) client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        return client;
    }

    public async Task<Browser> BrowserAsync(CookieContainer? cookies = null)
    {
        var browser = new Browser(Client(cookies));
        await browser.RefreshCsrfAsync();
        return browser;
    }

    private void Capture(string? line)
    {
        if (line is null) return;
        diagnostics.Enqueue(line);
        while (diagnostics.Count > 50) diagnostics.TryDequeue(out _);
    }

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        process.Dispose();
    }
}
