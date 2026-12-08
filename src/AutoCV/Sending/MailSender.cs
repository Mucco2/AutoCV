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

/// <summary>Sender via Gmail SMTP med App Password. Forbindelsen genbruges i batchen og fornyes hvert kvarter.</summary>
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

    // Gmail lukker en SMTP-session efter ca. en time ("4.7.0 Connection expired, try reconnecting"), og en batch
    // med minutters pause mellem mails varer længere. Derfor fornyes forbindelsen, når den er ældre end dette.
    private static readonly TimeSpan MaxSessionAge = TimeSpan.FromMinutes(15);
    private DateTime _connectedAt;

    private async Task<SmtpClient> ConnectAsync(CancellationToken ct)
    {
        if (_smtp is { IsConnected: true, IsAuthenticated: true } && DateTime.UtcNow - _connectedAt < MaxSessionAge) return _smtp;
        await DropAsync();
        _smtp = new SmtpClient();
        await _smtp.ConnectAsync(opts.SmtpHost, opts.SmtpPort, SecureSocketOptions.StartTls, ct);
        await _smtp.AuthenticateAsync(opts.FromAddress, opts.AppPassword.Replace(" ", ""), ct);
        _connectedAt = DateTime.UtcNow;
        return _smtp;
    }

    private async Task DropAsync()
    {
        if (_smtp is null) return;
        try { if (_smtp.IsConnected) await _smtp.DisconnectAsync(true); }
        catch (Exception) { /* forbindelsen er allerede lukket i den anden ende */ }
        _smtp.Dispose();
        _smtp = null;
    }

    /// <summary>
    /// true når mailen med sikkerhed ikke er leveret og trygt kan sendes igen på en ny forbindelse: serveren afviste den
    /// midlertidigt (4xx, fx "4.7.0 Connection expired"), eller forbindelsen var lukket, før noget blev sendt.
    /// En forbindelse, der dør midt i afsendelsen, prøves ikke igen, for så kan mailen være nået frem.
    /// </summary>
    public static bool IsSafeToRetry(Exception e) => e switch
    {
        SmtpCommandException c => (int)c.StatusCode is >= 400 and < 500,
        MailKit.ServiceNotConnectedException => true,
        _ => false,
    };

    private async Task SendWithRetryAsync(MimeMessage msg, CancellationToken ct)
    {
        try { await (await ConnectAsync(ct)).SendAsync(new MailKit.SendRequest(msg), ct); }
        catch (Exception e) when (IsSafeToRetry(e))
        {
            await DropAsync();
            await (await ConnectAsync(ct)).SendAsync(new MailKit.SendRequest(msg), ct);
        }
    }

    /// <summary>Sender og returnerer Message-ID (bruges til at matche svar).</summary>
    public async Task<string> SendAsync(OutgoingMail mail, CancellationToken ct = default)
    {
        var msg = Build(opts, mail);
        await SendWithRetryAsync(msg, ct);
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
        await SendWithRetryAsync(msg, ct);
        return msg.MessageId!;
    }

    /// <summary>Tjekker login uden at sende noget.</summary>
    public async Task VerifyAsync(CancellationToken ct = default)
    {
        await ConnectAsync(ct);
    }

    public async ValueTask DisposeAsync() => await DropAsync();
}
