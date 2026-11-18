using System.Diagnostics;
using System.Net;
using System.Text;

namespace Simple2.Server.Tests;

public sealed class PublishFactAttribute : FactAttribute
{
    public PublishFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SIMPLE2_RUN_PUBLISH_TESTS") != "1")
            Skip = "Opt-in build/publish smoke check. Set SIMPLE2_RUN_PUBLISH_TESTS=1; uses the real Client if present, otherwise an isolated WASM hosting fixture (not an implemented frontend).";
    }
}

public sealed class PublishHostingTests
{
    [PublishFact]
    [Trait("Category", "PublishHosting")]
    public async Task Real_wasm_assets_and_direct_UI_routes_work_in_development_and_published_production_without_API_fallback_or_private_files()
    {
        var temporary = Path.Combine(Path.GetTempPath(), "Simple2.Publish", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            var client = Path.Combine(TestApp.RepositoryRoot, "src", "Simple2.Client", "Simple2.Client.csproj");
            if (!File.Exists(client)) client = await WriteHostingFixtureAsync(Path.Combine(temporary, "fixture"));
            var output = Path.Combine(temporary, "published");
            var artifacts = Path.Combine(temporary, "build");
            await PublishAsync(client, output, artifacts);
            Assert.True(File.Exists(Path.Combine(output, "wwwroot", "index.html")));
            var webroot = Path.Combine(output, "wwwroot");
            var wasm = Directory.EnumerateFiles(Path.Combine(webroot, "_framework"), "*.wasm")
                .First(x => Path.GetFileName(x).StartsWith("dotnet.native", StringComparison.Ordinal));
            var wasmPath = "/" + Path.GetRelativePath(webroot, wasm).Replace('\\', '/');
            var developmentAssembly = Directory.EnumerateFiles(Path.Combine(artifacts, "bin"), "Simple2.Server.dll", SearchOption.AllDirectories)
                .Single(x => File.Exists(Path.Combine(Path.GetDirectoryName(x)!, "Simple2.Server.runtimeconfig.json")));
            await using (var development = await ProcessHost.StartAsync(Path.Combine(temporary, "development-data"),
                             assembly: developmentAssembly, environment: "Development", workingDirectory: Path.Combine(TestApp.RepositoryRoot, "src", "Simple2.Server")))
                await CheckRoutesAsync(development, wasmPath);
            var canary = "SIMPLE2_SECRET_CANARY_NEVER_IN_STATIC_ASSETS";
            await using (var production = await ProcessHost.StartAsync(Path.Combine(temporary, "production-data"),
                             new Dictionary<string, string?> { ["OPENROUTER_API_KEY"] = canary },
                             assembly: Path.Combine(output, "Simple2.Server.dll"), environment: "Production", workingDirectory: output))
                await CheckRoutesAsync(production, wasmPath);
            foreach (var file in Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                Assert.False(name.StartsWith(".env", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain("Tests", name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(name, new[] { "simple2.db", "simple2.db-wal", "simple2.db-shm" });
                Assert.NotEqual(".eml", Path.GetExtension(file));
                if (file.StartsWith(webroot, StringComparison.OrdinalIgnoreCase))
                {
                    Assert.DoesNotContain(canary, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)));
                    var segments = Path.GetRelativePath(webroot, file).Split(Path.DirectorySeparatorChar);
                    Assert.DoesNotContain(segments, x => x is "keys" or "mail" or "corpus" or "tests");
                }
            }
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    private static async Task CheckRoutesAsync(ProcessHost host, string wasmPath)
    {
        using var client = host.Client();
        foreach (var route in new[] { "/", "/login", "/verify-email?userId=test&code=not-a-real-token", "/chat", $"/chat/{Guid.NewGuid()}", "/admin" })
        {
            var response = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("_framework/blazor.webassembly.js", await response.Content.ReadAsStringAsync());
        }
        var framework = await client.GetAsync("/_framework/blazor.webassembly.js");
        Assert.Equal(HttpStatusCode.OK, framework.StatusCode);
        Assert.True((await framework.Content.ReadAsByteArrayAsync()).Length > 1000);
        var wasm = await client.GetAsync(wasmPath);
        Assert.Equal(HttpStatusCode.OK, wasm.StatusCode);
        Assert.Equal("application/wasm", wasm.Content.Headers.ContentType?.MediaType);
        Assert.True((await wasm.Content.ReadAsByteArrayAsync()).Length > 1000);
        foreach (var path in new[] { "/api/unknown", "/api/unknown.html", "/api/chat" })
            await Browser.ErrorAsync(await client.GetAsync(path), HttpStatusCode.NotFound, "not_found");
        foreach (var path in new[] { "/.env", "/data/simple2.db", "/keys/key.xml", "/mail/message.eml", "/_framework/debug" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }

    private static async Task<string> WriteHostingFixtureAsync(string directory)
    {
        // Backend-owned test fixture, never written into the frontend agent's Client tree.
        Directory.CreateDirectory(Path.Combine(directory, "wwwroot"));
        var project = Path.Combine(directory, "HostingFixture.csproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
              <ItemGroup><PackageReference Include="Microsoft.AspNetCore.Components.WebAssembly" Version="10.0.15" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "Program.cs"), """
            using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
            var builder = WebAssemblyHostBuilder.CreateDefault(args);
            builder.RootComponents.Add<HostingFixture.App>("#app");
            await builder.Build().RunAsync();
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "App.razor"), "<h1>Backend WASM hosting test fixture, not the application frontend</h1>");
        await File.WriteAllTextAsync(Path.Combine(directory, "wwwroot", "index.html"), """
            <!doctype html><html lang="en"><head><meta charset="utf-8"><base href="/"><title>Hosting fixture</title></head>
            <body><div id="app">Loading hosting fixture...</div><script src="_framework/blazor.webassembly.js"></script></body></html>
            """);
        return project;
    }

    private static async Task PublishAsync(string client, string output, string artifacts)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = TestApp.RepositoryRoot, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        foreach (var arg in new[] { "publish", Path.Combine(TestApp.RepositoryRoot, "src", "Simple2.Server", "Simple2.Server.csproj"),
                     "--configuration", "Release", "--output", output, "--artifacts-path", artifacts, "-p:ClientProject=" + client, "-p:BlazorEnableCompression=false" })
            process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None); } }
        Assert.True(process.ExitCode == 0, "Publish failed:\n" + await stdout + "\n" + await stderr);
    }
}
