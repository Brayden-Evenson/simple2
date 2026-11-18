using System.ComponentModel.DataAnnotations;
using Simple2.Contracts;

namespace Simple2.Client.Api;

public static class InputValidation
{
    public static ApiException? Email(string email) =>
        string.IsNullOrWhiteSpace(email) || email.Trim().Length > PublicLimits.MaximumEmailLength || !new EmailAddressAttribute().IsValid(email.Trim())
            ? ApiException.Validation("email", "Enter a valid email address.") : null;

    public static ApiException? Credentials(string email, string password, bool registration)
    {
        if (Email(email) is { } error) return error;
        if (password.Length == 0 || password.Length > PublicLimits.MaximumPasswordLength)
            return ApiException.Validation("password", $"Enter a password up to {PublicLimits.MaximumPasswordLength} characters.");
        if (registration && (password.Length < PublicLimits.MinimumPasswordLength || !password.Any(char.IsUpper) ||
            !password.Any(char.IsLower) || !password.Any(char.IsDigit) || password.All(char.IsLetterOrDigit)))
            return ApiException.Validation("password", $"Use {PublicLimits.MinimumPasswordLength}–{PublicLimits.MaximumPasswordLength} characters, including uppercase, lowercase, a number, and a symbol.");
        return null;
    }
}
