using System.Text.Json.Serialization;

namespace Simple2.Contracts;

[JsonConverter(typeof(RoleJsonConverter))]
public enum Role { Regular, Admin }

[JsonConverter(typeof(AccessStateJsonConverter))]
public enum AccessState
{
    [JsonStringEnumMemberName("verificationRequired")] VerificationRequired,
    [JsonStringEnumMemberName("approvalRequired")] ApprovalRequired,
    [JsonStringEnumMemberName("active")] Active
}

[JsonConverter(typeof(MessageRoleJsonConverter))]
public enum MessageRole
{
    [JsonStringEnumMemberName("user")] User,
    [JsonStringEnumMemberName("assistant")] Assistant
}

public static class PublicLimits
{
    public const int MinimumPasswordLength = 12;
    public const int MaximumPasswordLength = 256;
    public const int MaximumEmailLength = 254;
    public const int MaximumDocumentNameLength = 120;
    public const int MaximumDocumentCharacters = 250_000;
    public const long MaximumFileBytes = 10_000_000;
    public const int MaximumQuestionCharacters = 4_000;
    public const int MaximumConversationTitleLength = 80;
    public const int DefaultPageSize = 50;
    public const int MaximumPageSize = 100;
    public static IReadOnlyList<string> SupportedFileExtensions { get; } =
        Array.AsReadOnly(new[] { ".txt", ".md", ".doc", ".docx", ".pdf" });
}

public sealed record SessionDto(SessionUserDto? User);
public sealed record SessionUserDto(Guid Id, string Email, bool EmailConfirmed, Role? Role, AccessState Access);
public sealed record StatusDto(string Message);
public sealed record CsrfDto(string RequestToken);
public sealed record Page<T>(IReadOnlyList<T> Items, int Total, int Offset, int Limit);
public sealed record DocumentDto(Guid Id, string Name, DateTimeOffset AddedAt, int Characters, int Chunks);
public sealed record DocumentUploadOptionsDto(int? MaximumFiles);
public sealed record AccessGrantDto(Guid Id, string Email, Role Role, bool Registered, bool EmailConfirmed);
public sealed record ConversationDto(Guid Id, string Title, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Version);
public sealed record SourceDto(int Number, Guid DocumentId, string DocumentName, string Excerpt);
public sealed record MessageDto(Guid Id, int Sequence, Guid ClientRequestId, MessageRole Role,
    string Content, DateTimeOffset CreatedAt, IReadOnlyList<SourceDto> Sources);
public sealed record MessagePageDto(ConversationDto Conversation, IReadOnlyList<MessageDto> Items,
    bool HasMore, int? NextBeforeSequence);
public sealed record ChatExchangeDto(Guid ConversationId, int Version, MessageDto UserMessage, MessageDto AssistantMessage);
public sealed record ApiError(string Error, string Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string[]>? FieldErrors = null);

public sealed record CredentialsRequest(string Email, string Password);
public sealed record ResendVerificationRequest(string Email);
public sealed record ConfirmEmailRequest(string UserId, string Code);
public sealed record PutAccessGrantRequest(string Email, Role Role);
public sealed record CreateDocumentRequest(string Name, string Content);
public sealed record SendMessageRequest(string Message, Guid ClientRequestId, int ExpectedVersion);
