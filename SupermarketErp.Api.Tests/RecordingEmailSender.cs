using System.Collections.Concurrent;
using SupermarketErp.Api.Infrastructure;

namespace SupermarketErp.Api.Tests;

/// <summary>Stands in for SMTP in tests: keeps every message, or fails on demand.</summary>
public sealed class RecordingEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();

    public bool IsConfigured { get; set; } = true;

    /// <summary>When set, sending to this address fails like an unreachable mail server.</summary>
    public string? FailFor { get; set; }

    public IReadOnlyList<EmailMessage> Sent => _sent.ToArray();

    public Task Send(EmailMessage message, CancellationToken ct)
    {
        if (message.To == FailFor) throw new System.Net.Mail.SmtpException("Connection refused (test)");
        _sent.Enqueue(message);
        return Task.CompletedTask;
    }
}
