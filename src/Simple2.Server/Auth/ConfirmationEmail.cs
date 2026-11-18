using System.Text;
using MailKit.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using MimeKit;
using Simple2.Server.Configuration;
using Simple2.Server.Data;
using Simple2.Server.Infrastructure;

namespace Simple2.Server.Auth;

public interface IConfirmationEmail
{
    Task SendAsync(AppUser user, string encodedToken, CancellationToken cancellationToken);
}

public sealed class ConfirmationEmail(ServerSettings settings) : IConfirmationEmail
{
    public async Task SendAsync(AppUser user, string encodedToken, CancellationToken cancellationToken)
    {
        var uri = new Uri(settings.PublicBaseUrl, $"verify-email?userId={user.Id:D}&code={Uri.EscapeDataString(encodedToken)}");
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(settings.SmtpFrom));
        message.To.Add(MailboxAddress.Parse(user.Email!));
        message.Subject = "Confirm your Simple2 email";
        message.Body = new TextPart("plain")
        {
            Text = $"Confirm your email address by opening this link and completing confirmation:\n\n{uri.AbsoluteUri}\n\nThis link expires in 24 hours. Confirmation does not grant access or sign you in. If you did not request this, ignore this email."
        };
        try
        {
            if (settings.EmailTransport == "Pickup")
            {
                var path = Path.Combine(settings.PickupDirectory, $"{Guid.NewGuid():N}.eml");
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                await message.WriteToAsync(output, cancellationToken);
                return;
            }
            using var smtp = new MailKit.Net.Smtp.SmtpClient { Timeout = 15_000, CheckCertificateRevocation = true };
            await smtp.ConnectAsync(settings.SmtpHost, settings.SmtpPort,
                settings.SmtpSecurity == "SslOnConnect" ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, cancellationToken);
            if (settings.SmtpUsername.Length != 0) await smtp.AuthenticateAsync(settings.SmtpUsername, settings.SmtpPassword, cancellationToken);
            await smtp.SendAsync(message, cancellationToken);
            await smtp.DisconnectAsync(true, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Never log SMTP exception messages: they can contain addresses or protocol data.
            throw new ApiFault(503, "email_unavailable", "Email delivery is temporarily unavailable. Try resending confirmation later.");
        }
    }

    public static async Task<string> TokenAsync(UserManager<AppUser> users, AppUser user) =>
        WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await users.GenerateEmailConfirmationTokenAsync(user)));
}
