using Simple2.Contracts;

namespace Simple2.Client.Api;

public sealed class ApiException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public IReadOnlyDictionary<string, string[]> FieldErrors { get; }
    public DateTimeOffset? RetryAt { get; }
    public bool IsCoolingDown => RetryAt > DateTimeOffset.UtcNow;
    public bool MayHaveCommitted { get; }
    public bool IsAccessFailure => StatusCode == 401 || StatusCode == 403 &&
        Code is "email_unverified" or "not_whitelisted" or "admin_required";

    public ApiException(string message, string code, int statusCode = 0,
        IReadOnlyDictionary<string, string[]>? fieldErrors = null, DateTimeOffset? retryAt = null,
        bool mayHaveCommitted = false) : base(message)
    {
        Code = code;
        StatusCode = statusCode;
        FieldErrors = fieldErrors ?? new Dictionary<string, string[]>();
        RetryAt = retryAt;
        MayHaveCommitted = mayHaveCommitted;
    }

    public static ApiException Validation(string field, string message) =>
        new("Check the supplied values.", "validation_failed", 400,
            new Dictionary<string, string[]> { [field] = [message] });

    internal static ApiException FromResponse(ApiError? error, int status, DateTimeOffset? retryAt, bool mutation) =>
        new(error?.Error ?? "The server could not complete the request. Try again later.",
            error?.Code ?? "request_failed", status, error?.FieldErrors, retryAt,
            mutation && (status >= 500 && error?.Code is not
                ("provider_error" or "provider_timeout" or "provider_invalid_response" or "provider_not_configured" or "email_unavailable")));
}
