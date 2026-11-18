using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Simple2.Contracts;
using Simple2.Server.Admin;
using Simple2.Server.Auth;
using Simple2.Server.Configuration;
using Simple2.Server.Conversations;
using Simple2.Server.Data;
using Simple2.Server.Documents;
using Simple2.Server.Infrastructure;
using Simple2.Server.Rag;

if (args.Length == 3 && args[0] == "--extract-file")
{
    Environment.ExitCode = await ExtractionWorker.RunAsync(args[1], args[2]);
    return;
}
var bootstrap = args.Length == 2 && args[0] == "--bootstrap-admin" ? args[1] : null;
if (args.Any(x => x.StartsWith("--bootstrap-admin", StringComparison.Ordinal)) && bootstrap is null)
    throw new InvalidOperationException("Usage: --bootstrap-admin admin@example.com (no other arguments).");
var builder = WebApplication.CreateBuilder(bootstrap is null ? args : Array.Empty<string>());
var root = EnvironmentFile.AddDefaults(builder.Configuration, builder.Environment.ContentRootPath);
builder.Configuration["Simple2:RootDirectory"] = root;
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
{
    var port = builder.Configuration["PORT"] ?? "5000";
    if (!int.TryParse(port, out var parsed) || parsed is < 1 or > 65535) throw new InvalidOperationException("PORT must be from 1 to 65535.");
    builder.WebHost.UseUrls($"http://localhost:{parsed}");
}
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = PublicLimits.MaximumFileBytes + 16_384);
builder.WebHost.UseStaticWebAssets();
// Hosting diagnostic URLs include query strings. Confirmation links must never enter logs.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.HttpLogging", LogLevel.None);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
{
    var contract = JsonDefaults.Create();
    options.SerializerOptions.PropertyNamingPolicy = contract.PropertyNamingPolicy;
    options.SerializerOptions.UnmappedMemberHandling = contract.UnmappedMemberHandling;
    options.SerializerOptions.RespectRequiredConstructorParameters = contract.RespectRequiredConstructorParameters;
    options.SerializerOptions.RespectNullableAnnotations = contract.RespectNullableAnnotations;
    options.SerializerOptions.MaxDepth = contract.MaxDepth;
    foreach (var converter in contract.Converters) options.SerializerOptions.Converters.Add(converter);
});
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddSingleton<ServerSettings>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DatabaseWriteGate>();
builder.Services.AddSingleton<ConversationLocks>();
builder.Services.AddSingleton<EmailThrottle>();
builder.Services.AddSingleton<IConfirmationEmail, ConfirmationEmail>();
builder.Services.AddScoped<AccessControl>();
builder.Services.AddScoped<ConversationSender>();
builder.Services.AddScoped<DocumentIngestion>();
builder.Services.AddScoped<DocumentExtraction>();
builder.Services.AddScoped<RagEngine>();
builder.Services.AddHttpClient<IModelClient, OpenRouterClient>(http => http.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
builder.Services.AddDbContext<AppDbContext>((services, options) =>
{
    var settings = services.GetRequiredService<ServerSettings>();
    options.UseSqlite(new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(settings.DataDirectory, "simple2.db"), ForeignKeys = true, DefaultTimeout = 15, Pooling = false
    }.ToString());
});
builder.Services.AddIdentityCore<AppUser>(options =>
{
    options.User.RequireUniqueEmail = true;
    options.User.AllowedUserNameCharacters = string.Empty; // Username is the already validated email, including international addresses.
    options.Password.RequiredLength = PublicLimits.MinimumPasswordLength;
    options.Password.RequireDigit = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireNonAlphanumeric = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    options.Lockout.AllowedForNewUsers = true;
    options.SignIn.RequireConfirmedEmail = false;
    options.SignIn.RequireConfirmedAccount = false;
}).AddEntityFrameworkStores<AppDbContext>().AddSignInManager().AddDefaultTokenProviders();
builder.Services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = TimeSpan.FromHours(24));
builder.Services.AddDataProtection().SetApplicationName("Simple2");
builder.Services.AddOptions<KeyManagementOptions>().Configure<ServerSettings, ILoggerFactory>((options, settings, logs) =>
    options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(settings.KeysDirectory), logs));
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddCookie(IdentityConstants.ApplicationScheme);
builder.Services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme).Configure<ServerSettings>((options, settings) =>
{
    options.Cookie.Name = settings.IsPrivateHttpEnvironment ? "Simple2.Development.Session" : "__Host-Simple2.Session";
    options.Cookie.Domain = null;
    options.Cookie.Path = "/";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = settings.IsPrivateHttpEnvironment ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = false;
    options.Events.OnRedirectToLogin = context => WriteCookieFailure(context, 401, "unauthenticated", "Sign in to continue.");
    options.Events.OnRedirectToAccessDenied = context => WriteCookieFailure(context, 403, "admin_required", "Access is not permitted.");
    options.Events.OnValidatePrincipal = async context =>
    {
        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
        var idText = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var stamp = context.Principal?.FindFirstValue("AspNet.Identity.SecurityStamp");
        if (!Guid.TryParse(idText, out var id) || !await db.Users.AsNoTracking().AnyAsync(x => x.Id == id && x.SecurityStamp == stamp, context.HttpContext.RequestAborted))
            context.RejectPrincipal();
    };
});
builder.Services.AddAntiforgery();
builder.Services.AddOptions<AntiforgeryOptions>().Configure<ServerSettings>((options, settings) =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = settings.IsPrivateHttpEnvironment ? "Simple2.Development.Csrf" : "__Host-Simple2.Csrf";
    options.Cookie.Path = "/";
    options.Cookie.Domain = null;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = settings.IsPrivateHttpEnvironment ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
});
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("ChatAccess", policy => policy.AddRequirements(new AccessRequirement(false)));
    options.AddPolicy("AdminAccess", policy => policy.AddRequirements(new AccessRequirement(true)));
});
builder.Services.AddScoped<IAuthorizationHandler, AccessHandler>();
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, JsonAuthorizationResultHandler>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.OnRejected = async (context, ct) =>
    {
        var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)) : 60;
        context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.HttpContext.Response.WriteAsJsonAsync(new ApiError("Too many requests. Try again later.", "rate_limited"), JsonDefaults.Options, ct);
    };
    options.AddPolicy("session-read", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "loopback", _ =>
        new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    options.AddPolicy("public-auth", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "loopback", _ =>
        new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    options.AddPolicy("chat-send", context => RateLimitPartition.GetFixedWindowLimiter(context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous", _ =>
        new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    options.AddPolicy("upload", context => RateLimitPartition.GetFixedWindowLimiter(context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous", _ =>
        new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(10), QueueLimit = 0, AutoReplenishment = true }));
});

var app = builder.Build();
var settings = app.Services.GetRequiredService<ServerSettings>();
settings.CreatePrivateDirectories();
await DatabaseInitialization.InitializeAsync(app.Services);
if (bootstrap is not null)
{
    await DatabaseInitialization.BootstrapAdminAsync(app.Services, bootstrap);
    app.Logger.LogInformation("Admin grant bootstrapped. Register and confirm the email; no user or password was created.");
    await app.DisposeAsync();
    return;
}
// Default known proxies are loopback only. Do NOT trust arbitrary forwarded headers.
app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
app.UseSafeErrorsAndHeaders();
app.UseStatusCodePages(async status =>
{
    var response = status.HttpContext.Response;
    var code = response.StatusCode == 404 ? "not_found" : response.StatusCode == 405 ? "method_not_allowed" : "request_failed";
    await response.WriteAsJsonAsync(new ApiError("The request could not be completed.", code), JsonDefaults.Options, status.HttpContext.RequestAborted);
});
if (!settings.IsPrivateHttpEnvironment) app.UseHsts();
app.UseBlazorFrameworkFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseApiCsrf();
app.MapAuth();
app.MapAccessGrants();
app.MapDocuments();
app.MapConversations();
app.MapUiAndApiFallbacks();
await app.RunAsync();

static Task WriteCookieFailure(RedirectContext<CookieAuthenticationOptions> context, int status, string code, string message)
{
    context.Response.StatusCode = status;
    return context.Response.WriteAsJsonAsync(new ApiError(message, code), JsonDefaults.Options, context.HttpContext.RequestAborted);
}

public partial class Program;
