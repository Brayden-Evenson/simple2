using System.Net;
using System.Net.Mail;
using Simple2.Contracts;

namespace Simple2.Server.Configuration;

public sealed class ServerSettings
{
    public string RootDirectory { get; }
    public string DataDirectory { get; }
    public string KeysDirectory { get; }
    public string PickupDirectory { get; }
    public string TempDirectory { get; }
    public Uri PublicBaseUrl { get; }
    public string EmailTransport { get; }
    public string SmtpHost { get; }
    public int SmtpPort { get; }
    public string SmtpSecurity { get; }
    public string SmtpUsername { get; }
    public string SmtpPassword { get; }
    public string SmtpFrom { get; }
    public string OpenRouterApiKey { get; }
    public string ChatbotModel { get; }
    public string EmbeddingModel { get; }
    public int RagSourceCount { get; }
    public int? DocumentUploadFileLimit { get; }
    public TimeSpan ProviderTimeout { get; }
    internal RequestRateLimit SessionReadRateLimit { get; }
    internal RequestRateLimit PublicAuthRateLimit { get; }
    internal RequestRateLimit ChatSendRateLimit { get; }
    internal RequestRateLimit UploadRateLimit { get; }
    internal RequestRateLimit VerificationEmailRateLimit { get; }
    internal RequestRateLimit LoginEmailRateLimit { get; }
    internal int LoginLockoutAttempts { get; }
    internal TimeSpan LoginLockoutDuration { get; }
    public bool IsPrivateHttpEnvironment { get; }
    public string DefaultUserEmails { get; }
    public string DefaultAdminEmails { get; }

    public ServerSettings(IConfiguration config, IWebHostEnvironment environment)
    {
        IsPrivateHttpEnvironment = environment.IsDevelopment() || environment.IsEnvironment("Test");
        RootDirectory = config["Simple2:RootDirectory"] ?? environment.ContentRootPath;
        DataDirectory = PrivatePath(config["DATA_DIRECTORY"] ?? "data", environment);
        KeysDirectory = PrivatePath(config["DATA_PROTECTION_DIRECTORY"] ?? Path.Combine(DataDirectory, "keys"), environment);
        PickupDirectory = PrivatePath(config["EMAIL_PICKUP_DIRECTORY"] ?? Path.Combine(DataDirectory, "mail"), environment);
        TempDirectory = PrivatePath(Path.Combine(DataDirectory, "tmp"), environment);
        var publicUrl = config["PUBLIC_BASE_URL"];
        if (string.IsNullOrWhiteSpace(publicUrl) && IsPrivateHttpEnvironment)
            publicUrl = $"http://localhost:{Integer(config, "PORT", 5000, 1, 65535)}";
        if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(IsPrivateHttpEnvironment && uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/")
            throw new InvalidOperationException("PUBLIC_BASE_URL must be a trusted HTTPS origin (loopback HTTP is allowed only in Development/Test).");
        PublicBaseUrl = uri;
        EmailTransport = config["EMAIL_TRANSPORT"] ?? (IsPrivateHttpEnvironment ? "Pickup" : "Smtp");
        if (EmailTransport != "Smtp" && !(IsPrivateHttpEnvironment && EmailTransport == "Pickup"))
            throw new InvalidOperationException("EMAIL_TRANSPORT must be Smtp; Pickup is allowed only in Development/Test.");
        SmtpHost = config["SMTP_HOST"] ?? "";
        SmtpPort = Integer(config, "SMTP_PORT", 587, 1, 65535);
        SmtpSecurity = config["SMTP_SECURITY"] ?? "StartTls";
        SmtpUsername = config["SMTP_USERNAME"] ?? "";
        SmtpPassword = config["SMTP_PASSWORD"] ?? "";
        SmtpFrom = config["SMTP_FROM"] ?? (IsPrivateHttpEnvironment ? "noreply@localhost.test" : "");
        if (!EmailAddress.IsValid(SmtpFrom)) throw new InvalidOperationException("SMTP_FROM must be a valid email address.");
        if (EmailTransport == "Smtp" && (string.IsNullOrWhiteSpace(SmtpHost) ||
            SmtpSecurity is not ("StartTls" or "SslOnConnect") ||
            (SmtpUsername.Length == 0) != (SmtpPassword.Length == 0)))
            throw new InvalidOperationException("Configure SMTP_HOST, SMTP_SECURITY (StartTls/SslOnConnect), and matching SMTP_USERNAME/SMTP_PASSWORD.");
        OpenRouterApiKey = config["OPENROUTER_API_KEY"] ?? "";
        ChatbotModel = config["CHATBOT_MODEL"] ?? "openai/gpt-4o-mini";
        EmbeddingModel = config["EMBEDDING_MODEL"] ?? "openai/text-embedding-3-small";
        if (string.IsNullOrWhiteSpace(ChatbotModel) || string.IsNullOrWhiteSpace(EmbeddingModel))
            throw new InvalidOperationException("CHATBOT_MODEL and EMBEDDING_MODEL must be nonempty.");
        RagSourceCount = Integer(config, "RAG_SOURCE_COUNT", 5, 1, 100);
        if (!string.IsNullOrWhiteSpace(config["DOCUMENT_UPLOAD_FILE_LIMIT"]))
            DocumentUploadFileLimit = Integer(config, "DOCUMENT_UPLOAD_FILE_LIMIT", 1, 1, int.MaxValue);
        ProviderTimeout = TimeSpan.FromSeconds(Integer(config, "OPENROUTER_TIMEOUT_SECONDS", 60, 5, 120));
        SessionReadRateLimit = ReadRateLimit(config, "SESSION_READ", 120, 60);
        PublicAuthRateLimit = ReadRateLimit(config, "PUBLIC_AUTH", 30, 60);
        ChatSendRateLimit = ReadRateLimit(config, "CHAT_SEND", 20, 60);
        UploadRateLimit = ReadRateLimit(config, "UPLOAD", 5, 600);
        VerificationEmailRateLimit = ReadRateLimit(config, "VERIFICATION_EMAIL", 3, 900);
        LoginEmailRateLimit = ReadRateLimit(config, "LOGIN_EMAIL", 10, 900);
        LoginLockoutAttempts = Integer(config, "RATE_LIMIT_LOGIN_LOCKOUT_ATTEMPTS", 5, 1, int.MaxValue);
        LoginLockoutDuration = TimeSpan.FromSeconds(Integer(config, "RATE_LIMIT_LOGIN_LOCKOUT_SECONDS", 900, 1, 86_400));
        DefaultUserEmails = config["DEFAULT_WHITELISTED_USER_EMAILS"] ?? "";
        DefaultAdminEmails = config["DEFAULT_WHITELISTED_ADMIN_EMAILS"] ?? "";
    }

    public void CreatePrivateDirectories()
    {
        foreach (var path in new[] { DataDirectory, KeysDirectory, TempDirectory }.Concat(
                     EmailTransport == "Pickup" ? new[] { PickupDirectory } : Array.Empty<string>()))
        {
            Directory.CreateDirectory(path);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private string PrivatePath(string value, IWebHostEnvironment environment)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Private data directory settings cannot be empty.");
        var path = Path.GetFullPath(value, RootDirectory);
        var publicRoots = new[]
        {
            environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot"),
            Path.Combine(RootDirectory, "wwwroot"),
            Path.Combine(RootDirectory, "src", "Simple2.Client", "wwwroot"),
            Path.Combine(environment.ContentRootPath, "..", "Simple2.Client", "wwwroot")
        };
        foreach (var publicRoot in publicRoots)
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(publicRoot), path);
            if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                throw new InvalidOperationException("Private data, keys, and mail directories must be outside server and client wwwroot directories.");
        }
        return path;
    }

    private static RequestRateLimit ReadRateLimit(IConfiguration config, string policy, int permits, int windowSeconds) => new(
        Integer(config, $"RATE_LIMIT_{policy}_PERMITS", permits, 1, int.MaxValue),
        TimeSpan.FromSeconds(Integer(config, $"RATE_LIMIT_{policy}_WINDOW_SECONDS", windowSeconds, 1, 86_400)));

    private static int Integer(IConfiguration config, string name, int defaultValue, int minimum, int maximum)
    {
        var raw = config[name];
        if (raw is null) return defaultValue;
        if (!int.TryParse(raw, out var value) || value < minimum || value > maximum)
            throw new InvalidOperationException($"{name} must be an integer from {minimum} to {maximum}.");
        return value;
    }
}

internal readonly record struct RequestRateLimit(int Permits, TimeSpan Window);

internal static class EmailAddress
{
    public static bool IsValid(string? email) => email is { Length: > 0 and <= PublicLimits.MaximumEmailLength } &&
        !email.Any(char.IsControl) && MailAddress.TryCreate(email, out var parsed) &&
        string.Equals(parsed.Address, email, StringComparison.OrdinalIgnoreCase);

    public static string Validate(string? email)
    {
        var trimmed = email?.Trim();
        if (!IsValid(trimmed)) throw Infrastructure.ApiFault.Validation("email", "Enter a valid email address.");
        return trimmed!;
    }
}
