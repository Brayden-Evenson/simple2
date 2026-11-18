using System.Text.Json;
using System.Text.Json.Serialization;
using Simple2.Contracts;

namespace Simple2.Server.Infrastructure;

public sealed class ApiFault(int status, string code, string safeMessage, Dictionary<string, string[]>? fields = null) : Exception(safeMessage)
{
    public int Status { get; } = status;
    public ApiError Error { get; } = new(safeMessage, code, fields);
    public static ApiFault Validation(string field, string message) => new(400, "validation_failed", "Check the supplied values.", new() { [field] = [message] });
    public static ApiFault NotFound() => new(404, "not_found", "The requested resource was not found.");
    public static ApiFault Busy() => new(409, "conversation_busy", "This conversation has an operation in progress. Wait and try again.");
    public static ApiFault ModelMismatch() => new(409, "embedding_model_mismatch", "The corpus uses a different embedding model or vector size. Delete and reindex the documents before continuing.");
    public static ApiFault AdminSafety() => new(409, "admin_safety", "You cannot remove or demote yourself or the last administrator with a confirmed account.");
}

internal static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = Create();
    public static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            MaxDepth = 32
        };
        // Contract enum attributes own conversion; a global built-in converter would override them
        // and silently accept non-contract casing.
        return options;
    }
}

internal static class Pagination
{
    public static (int Offset, int Limit) Validate(int? offset, int? limit)
    {
        var start = offset ?? 0;
        var count = limit ?? PublicLimits.DefaultPageSize;
        if (start < 0) throw ApiFault.Validation("offset", "Offset must be zero or greater.");
        if (count < 1 || count > PublicLimits.MaximumPageSize)
            throw ApiFault.Validation("limit", $"Limit must be between 1 and {PublicLimits.MaximumPageSize}.");
        return (start, count);
    }
}

internal static class TextBounds
{
    public static string Clip(string text, int maximum) => text.Length <= maximum ? text :
        text[..(char.IsHighSurrogate(text[maximum - 1]) ? maximum - 1 : maximum)];
}
