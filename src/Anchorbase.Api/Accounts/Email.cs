using System.Collections.Concurrent;
using System.Net;
using System.Net.Mail;
using System.Text.Json;
using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Accounts;

public sealed record EmailMessage(string Id, string To, string Subject, string Text, string? Link, DateTime At);

/// <summary>
/// Sends account emails. With Anchorbase:Smtp:Host set they go out over SMTP; otherwise they are kept in an outbox
/// (memory and a folder) and logged, so a developer can open the links locally.
/// </summary>
public sealed class EmailSender(IOptions<AnchorOptions> options, ILogger<EmailSender> log)
{
    private readonly ConcurrentQueue<EmailMessage> _recent = new();

    /// <summary>The most recent emails, newest first. For the local outbox page and tests; empty when SMTP is used.</summary>
    public IReadOnlyList<EmailMessage> Recent => _recent.Reverse().ToList();

    public bool UsesSmtp => !string.IsNullOrWhiteSpace(options.Value.Smtp.Host);

    public async Task SendAsync(string to, string subject, string text, string? link, CancellationToken ct)
    {
        var message = new EmailMessage(Ids.New("eml"), to, subject, text, link, Clock.Now());
        var smtp = options.Value.Smtp;
        if (UsesSmtp)
        {
            using var client = new SmtpClient(smtp.Host, smtp.Port) { EnableSsl = smtp.UseTls };
            if (!string.IsNullOrEmpty(smtp.User)) client.Credentials = new NetworkCredential(smtp.User, smtp.Password);
            using var mail = new MailMessage { From = new MailAddress(smtp.From), Subject = subject, Body = text };
            mail.To.Add(to);
            await client.SendMailAsync(mail, ct);
            return;
        }

        _recent.Enqueue(message);
        while (_recent.Count > 100) _recent.TryDequeue(out _);
        try
        {
            Directory.CreateDirectory(smtp.OutboxFolder);
            await File.WriteAllTextAsync(Path.Combine(smtp.OutboxFolder, $"{message.At:yyyyMMdd-HHmmss}-{message.Id}.json"),
                JsonSerializer.Serialize(message, Json.Web), ct);
        }
        catch (IOException e)
        {
            log.LogWarning(e, "Could not write the email to the outbox folder");
        }

        log.LogInformation("Email to {To}: {Subject} (not sent: no SMTP host; see /dev/outbox)", to, subject);
    }
}
