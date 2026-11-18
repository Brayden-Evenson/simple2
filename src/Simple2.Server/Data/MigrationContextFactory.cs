using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.FileProviders;
using Simple2.Server.Configuration;

namespace Simple2.Server.Data;

// EF commands use the same .env/environment/CLI precedence, without starting the HTTP host or seeding grants.
public sealed class MigrationContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationManager();
        configuration.AddEnvironmentVariables();
        configuration.AddCommandLine(args);
        var root = EnvironmentFile.AddDefaults(configuration, Directory.GetCurrentDirectory());
        configuration["Simple2:RootDirectory"] = root;
        var settings = new ServerSettings(configuration, new MigrationEnvironment
        {
            ContentRootPath = Path.Combine(root, "src", "Simple2.Server"),
            WebRootPath = Path.Combine(root, "src", "Simple2.Server", "wwwroot"),
            EnvironmentName = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ??
                              Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development"
        });
        settings.CreatePrivateDirectories();
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(settings.DataDirectory, "simple2.db"), ForeignKeys = true, Pooling = false, DefaultTimeout = 15
            }.ToString()).Options);
    }

    private sealed class MigrationEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Simple2.Server";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
