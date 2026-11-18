using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Simple2.Contracts;
using Simple2.Server.Configuration;
using Simple2.Server.Data;

namespace Simple2.Server.Tests;

public sealed class InitializationTests
{
    [Fact]
    public async Task Defaults_are_normalized_deduplicated_admin_wins_and_no_accounts_are_created()
    {
        await using var app = new TestApp(settings: new()
        {
            ["DEFAULT_WHITELISTED_USER_EMAILS"] = " user@Example.test, ,USER@example.test, both@example.test,regular@example.test, ",
            ["DEFAULT_WHITELISTED_ADMIN_EMAILS"] = " admin@example.test, BOTH@example.test,Admin@example.test, "
        });
        using var browser = await app.BrowserAsync();
        var grants = await app.InDbAsync(db => db.AccessGrants.ToListAsync());
        Assert.Equal(4, grants.Count);
        Assert.Equal(Role.Admin, grants.Single(x => x.NormalizedEmail == "BOTH@EXAMPLE.TEST").Role);
        Assert.Equal(0, await app.InDbAsync(db => db.Users.CountAsync()));
        Assert.Equal(1, await app.InDbAsync(db => db.InitializationStates.CountAsync(x => x.Name == DatabaseInitialization.DefaultAccessSeeded)));
    }

    [Theory]
    [InlineData("DEFAULT_WHITELISTED_USER_EMAILS")]
    [InlineData("DEFAULT_WHITELISTED_ADMIN_EMAILS")]
    public async Task Invalid_defaults_fail_startup_with_setting_name_and_no_partial_seed(string setting)
    {
        await using var app = new TestApp(settings: new() { [setting] = "valid@example.test, not-an-address" });
        var error = await Assert.ThrowsAnyAsync<Exception>(async () => { using var browser = await app.BrowserAsync(); });
        Assert.Contains(setting, error.ToString());
        var database = Path.Combine(app.PrivateDirectory, "simple2.db");
        Assert.False(File.Exists(database)); // Validation precedes migrations and seeding.
    }

    [Fact]
    public async Task Empty_lists_are_valid_and_explicit_bootstrap_is_guarded_and_creates_only_a_grant()
    {
        await using var app = new TestApp(settings: new() { ["DEFAULT_WHITELISTED_USER_EMAILS"] = " , ", ["DEFAULT_WHITELISTED_ADMIN_EMAILS"] = "" });
        using var browser = await app.BrowserAsync();
        Assert.Equal(0, await app.InDbAsync(db => db.AccessGrants.CountAsync()));
        await DatabaseInitialization.BootstrapAdminAsync(app.Services, " bootstrap@example.test ");
        Assert.Equal(Role.Admin, (await app.InDbAsync(db => db.AccessGrants.SingleAsync())).Role);
        Assert.Equal(0, await app.InDbAsync(db => db.Users.CountAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitialization.BootstrapAdminAsync(app.Services, "another@example.test"));
    }

    [Fact]
    public async Task Marker_prevents_regrant_and_repromotion_after_restart_and_changed_environment_defaults()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Simple2.Tests", Guid.NewGuid().ToString("N"));
        await using (var first = new TestApp(directory, cleanup: false))
        {
            using var browser = await first.BrowserAsync();
            await first.SetGrantAsync("user@example.test", null);
            await first.SetGrantAsync("admin@example.test", Role.Regular);
        }
        await using (var restarted = new TestApp(directory, new()
        {
            ["DEFAULT_WHITELISTED_USER_EMAILS"] = "user@example.test,new-user@example.test",
            ["DEFAULT_WHITELISTED_ADMIN_EMAILS"] = "ADMIN@example.test,new-admin@example.test"
        }))
        {
            using var browser = await restarted.BrowserAsync();
            var grants = await restarted.InDbAsync(db => db.AccessGrants.ToListAsync());
            var retained = Assert.Single(grants);
            Assert.Equal("ADMIN@EXAMPLE.TEST", retained.NormalizedEmail);
            Assert.Equal(Role.Regular, retained.Role);
            Assert.Equal(1, await restarted.InDbAsync(db => db.InitializationStates.CountAsync()));
        }
        await using var fresh = new TestApp(settings: new() { ["DEFAULT_WHITELISTED_ADMIN_EMAILS"] = "new-admin@example.test" });
        using var freshBrowser = await fresh.BrowserAsync();
        Assert.True(await fresh.InDbAsync(db => db.AccessGrants.AnyAsync(x => x.NormalizedEmail == "NEW-ADMIN@EXAMPLE.TEST")));
    }

    [Fact]
    public async Task Seeding_and_marker_commit_atomically_and_upserts_do_not_demote_existing_admins()
    {
        await using var app = new TestApp();
        using var browser = await app.BrowserAsync();
        await app.InDbAsync(async db =>
        {
            await db.InitializationStates.ExecuteDeleteAsync();
            await db.AccessGrants.ExecuteDeleteAsync();
            db.AccessGrants.Add(new AccessGrant { Email = "user@example.test", NormalizedEmail = "USER@EXAMPLE.TEST", Role = Role.Admin });
            await db.SaveChangesAsync();
            // Fail marker insertion AFTER the grant changes. The same transaction must roll everything back.
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER RejectSeed BEFORE INSERT ON InitializationStates BEGIN SELECT RAISE(ABORT, 'simulated seed failure'); END;");
            return 0;
        });
        await Assert.ThrowsAnyAsync<Exception>(() => DatabaseInitialization.InitializeAsync(app.Services));
        Assert.Equal(0, await app.InDbAsync(db => db.InitializationStates.CountAsync()));
        Assert.Single(await app.InDbAsync(db => db.AccessGrants.ToListAsync()));
        await app.InDbAsync(async db => { await db.Database.ExecuteSqlRawAsync("DROP TRIGGER RejectSeed;"); return 0; });
        await DatabaseInitialization.InitializeAsync(app.Services);
        Assert.Equal(1, await app.InDbAsync(db => db.InitializationStates.CountAsync()));
        Assert.Equal(Role.Admin, (await app.InDbAsync(db => db.AccessGrants.SingleAsync(x => x.NormalizedEmail == "USER@EXAMPLE.TEST"))).Role);
    }

    [Fact]
    public void Dotenv_is_simple_quoted_and_lower_priority_than_environment_and_command_line()
    {
        var defaults = EnvironmentFile.Parse(["# comment", "PORT=5000", "OPENROUTER_API_KEY='not-a-real-key#fragment'", "CHATBOT_MODEL=default-model # comment"]);
        Assert.Equal("not-a-real-key#fragment", defaults["OPENROUTER_API_KEY"]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(defaults)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PORT"] = "6000" })
            .AddCommandLine(["--PORT=7000"]).Build();
        Assert.Equal("7000", configuration["PORT"]);
        Assert.Equal("default-model", configuration["CHATBOT_MODEL"]);
    }

    [Fact]
    public void Published_host_does_not_read_an_unrelated_ancestor_dotenv_and_real_configuration_wins()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Simple2.Env", Guid.NewGuid().ToString("N"));
        var published = Path.Combine(directory, "published");
        Directory.CreateDirectory(published);
        try
        {
            File.WriteAllText(Path.Combine(directory, ".env"), "PORT=9999");
            var configuration = new ConfigurationManager();
            Assert.Equal(published, EnvironmentFile.AddDefaults(configuration, published));
            Assert.Null(configuration["PORT"]);
            File.WriteAllText(Path.Combine(published, ".env"), "PORT=5000");
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["PORT"] = "6000" });
            configuration.AddCommandLine(["--PORT=7000"]);
            Assert.Equal(published, EnvironmentFile.AddDefaults(configuration, published));
            Assert.Equal("7000", configuration["PORT"]);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void Default_parser_reuses_identity_normalizer()
    {
        var normalized = DatabaseInitialization.ParseDefaults("User@example.test", "USER@EXAMPLE.test", new UpperInvariantLookupNormalizer());
        Assert.Single(normalized);
        Assert.Equal(Role.Admin, normalized["USER@EXAMPLE.TEST"].Role);
    }
}
