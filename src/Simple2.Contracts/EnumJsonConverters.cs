using System.Text.Json;
using System.Text.Json.Serialization;

namespace Simple2.Contracts;

// DTOs serialize correctly even with a caller's default HttpClient JSON options.
// Unlike the built-in converter, reject numeric values and non-contract casing.
public abstract class ExactStringEnumConverter<TEnum>(IReadOnlyDictionary<TEnum, string> names) : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            foreach (var item in names)
                if (reader.ValueTextEquals(item.Value)) return item.Key;
        throw new JsonException("Expected a contract string enum value.");
    }
    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        if (!names.TryGetValue(value, out var name)) throw new JsonException("Invalid enum value.");
        writer.WriteStringValue(name);
    }
}

public sealed class RoleJsonConverter() : ExactStringEnumConverter<Role>(new Dictionary<Role, string>
{
    [Role.Regular] = "Regular", [Role.Admin] = "Admin"
});
public sealed class AccessStateJsonConverter() : ExactStringEnumConverter<AccessState>(new Dictionary<AccessState, string>
{
    [AccessState.VerificationRequired] = "verificationRequired", [AccessState.ApprovalRequired] = "approvalRequired", [AccessState.Active] = "active"
});
public sealed class MessageRoleJsonConverter() : ExactStringEnumConverter<MessageRole>(new Dictionary<MessageRole, string>
{
    [MessageRole.User] = "user", [MessageRole.Assistant] = "assistant"
});
