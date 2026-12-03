using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace AutoCV.Sending;

/// <summary>
/// En mail med vedhæftede filer (fx skræddersyet CV + ansøgning). Med InReplyTo/References lander den
/// i samme tråd som en mail fra virksomheden. Cc bruges kun til rigtige modtagere, aldrig i testtilstand.
/// </summary>
public sealed record OutgoingMail(string To, string? ToName, string Subject, string Body, IReadOnlyList<AutoCV.Documents.Attachment> Attachments,
    IReadOnlyList<string>? Cc = null, string? InReplyTo = null, IReadOnlyList<string>? References = null);

/// <summary>Sender via Gmail SMTP med App Password. Én forbindelse genbruges til hele batchen.</summary>
public sealed class MailSender(MailOptions opts) : IAsyncDisposable
{
    private SmtpClient? _smtp;

    public static MimeMessage Build(MailOptions opts, OutgoingMail mail)
    {
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(opts.FromName, opts.FromAddress));
        var to = string.IsNullOrWhiteSpace(opts.TestRecipient) ? mail.To : opts.TestRecipient;
        msg.To.Add(new MailboxAddress(mail.ToName ?? "", to));
        msg.Subject = string.IsNullOrWhiteSpace(opts.TestRecipient) ? mail.Subject : $"[TEST → {mail.To}] {mail.Subject}";
        msg.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(opts.FromAddress.Split('@').Last());
        msg.Date = DateTimeOffset.Now;
        // I testtilstand går alt kun til dig selv, så ingen rigtige personer må stå på Cc
        if (string.IsNullOrWhiteSpace(opts.TestRecipient))
            foreach (var cc in mail.Cc ?? []) msg.Cc.Add(MailboxAddress.Parse(cc));
        if (!string.IsNullOrWhiteSpace(mail.InReplyTo))
        {
            msg.InReplyTo = mail.InReplyTo.Trim('<', '>');
            foreach (var r in mail.References ?? [mail.InReplyTo]) msg.References.Add(r.Trim('<', '>'));
        }

        var builder = new BodyBuilder { TextBody = mail.Body };
        // Enkel HTML-version med samme indhold (ingen tracking, ingen billeder) – godt for spamfiltre.
        builder.HtmlBody = "<div style=\"font-family:Arial,sans-serif;font-size:14px;line-height:1.5\">" +
            string.Join("", mail.Body.Split("\n\n").Select(p => "<p>" + System.Net.WebUtility.HtmlEncode(p).Replace("\n", "<br>") + "</p>")) +
            "</div>";
        foreach (var att in mail.Attachments)
            builder.Attachments.Add(att.FileName, att.Content, new ContentType("application", "pdf"));
        msg.Body = builder.ToMessageBody();
        return msg;
    }

    private async Task<SmtpClient> ConnectAsync(CancellationToken ct)
    {
        if (_smtp is { IsConnected: true, IsAuthenticated: true }) return _smtp;
        _smtp?.Dispose();
        _smtp = new SmtpClient();
        await _smtp.ConnectAsync(opts.SmtpHost, opts.SmtpPort, SecureSocketOptions.StartTls, ct);
        await _smtp.AuthenticateAsync(opts.FromAddress, opts.AppPassword.Replace(" ", ""), ct);
        return _smtp;
    }

    /// <summary>Sender og returnerer Message-ID (bruges til at matche svar).</summary>
    public async Task<string> SendAsync(OutgoingMail mail, CancellationToken ct = default)
    {
        var msg = Build(opts, mail);
        var smtp = await ConnectAsync(ct);
        await smtp.SendAsync(new MailKit.SendRequest(msg), ct);
        return msg.MessageId!;
    }

    /// <summary>Opfølgning i samme tråd (In-Reply-To/References), uden vedhæftning.</summary>
    public async Task<string> SendReplyAsync(string to, string? toName, string subject, string body, string inReplyTo, CancellationToken ct = default)
    {
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(opts.FromName, opts.FromAddress));
        var realTo = string.IsNullOrWhiteSpace(opts.TestRecipient) ? to : opts.TestRecipient;
        msg.To.Add(new MailboxAddress(toName ?? "", realTo));
        msg.Subject = string.IsNullOrWhiteSpace(opts.TestRecipient) ? subject : $"[TEST → {to}] {subject}";
        msg.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(opts.FromAddress.Split('@').Last());
        msg.InReplyTo = inReplyTo;
        msg.References.Add(inReplyTo);
        msg.Body = new TextPart("plain") { Text = body };
        var smtp = await ConnectAsync(ct);
        await smtp.SendAsync(new MailKit.SendRequest(msg), ct);
        return msg.MessageId!;
    }

    /// <summary>Tjekker login uden at sende noget.</summary>
    public async Task VerifyAsync(CancellationToken ct = default)
    {
        await ConnectAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_smtp is not null)
        {
            if (_smtp.IsConnected) await _smtp.DisconnectAsync(true);
            _smtp.Dispose();
        }
    }
}
