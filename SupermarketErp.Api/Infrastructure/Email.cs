using System.Net;
using System.Net.Mail;
using System.Text;

namespace SupermarketErp.Api.Infrastructure;

/// <summary>An e-mail with a plain-text body and an HTML alternative.</summary>
public sealed record EmailMessage(string To, string Subject, string TextBody, string HtmlBody);

/// <summary>Sends e-mail. Modules depend on this, never on SMTP itself.</summary>
public interface IEmailSender
{
    /// <summary>False when no mail server is configured: callers record that nothing was sent instead of failing.</summary>
    bool IsConfigured { get; }

    /// <summary>Sends one message. Throws when the mail server refuses it or cannot be reached.</summary>
    Task Send(EmailMessage message, CancellationToken ct);
}

/// <summary>
/// SMTP delivery configured from the environment (or the API's .env file):
/// <c>SMTP_HOST</c> (unset = e-mail disabled), <c>SMTP_PORT</c> (default 25), <c>SMTP_USERNAME</c>/<c>SMTP_PASSWORD</c>
/// (optional), <c>SMTP_ENABLE_SSL</c> (STARTTLS, default false), <c>MAIL_FROM</c> and <c>MAIL_FROM_NAME</c>.
/// In development, Mailpit (docker-compose.sqlserver.yml) listens on localhost:1025 and shows every message at
/// http://localhost:8025 without delivering anything.
/// </summary>
public sealed class SmtpEmailSender(IConfiguration configuration) : IEmailSender
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    private string? Host => configuration["SMTP_HOST"] is { Length: > 0 } host ? host.Trim() : null;

    public bool IsConfigured => Host is not null;

    public async Task Send(EmailMessage message, CancellationToken ct)
    {
        var host = Host ?? throw new InvalidOperationException("SMTP_HOST is not configured.");
        var port = int.TryParse(configuration["SMTP_PORT"], out var configuredPort) ? configuredPort : 25;
        var from = new MailAddress(
            configuration["MAIL_FROM"] is { Length: > 0 } address ? address.Trim() : "achats@supermarket-erp.local",
            configuration["MAIL_FROM_NAME"] is { Length: > 0 } name ? name.Trim() : "Supermarket ERP");

        using var mail = new MailMessage(from, new MailAddress(message.To))
        {
            Subject = message.Subject,
            SubjectEncoding = Encoding.UTF8,
            Body = message.TextBody,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = false
        };
        mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(message.HtmlBody, Encoding.UTF8, "text/html"));

        using var client = new SmtpClient(host, port)
        {
            EnableSsl = bool.TryParse(configuration["SMTP_ENABLE_SSL"], out var ssl) && ssl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (configuration["SMTP_USERNAME"] is { Length: > 0 } username)
            client.Credentials = new NetworkCredential(username, configuration["SMTP_PASSWORD"]);

        // SmtpClient.Timeout only applies to the synchronous Send; bound the async send ourselves.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SendTimeout);
        await client.SendMailAsync(mail, timeout.Token);
    }
}
