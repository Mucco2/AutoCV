using System.Text.RegularExpressions;
using AutoCV.Data;
using AutoCV.Util;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace AutoCV.Sending;

public sealed record InboxReport(int Replies, int Bounces, int AutoReplies, List<string> Lines);

/// <summary>
/// Læser indbakken over IMAP og matcher svar til sendte ansøgninger via In-Reply-To/References
/// eller afsenderens domæne. Bounces (mailer-daemon) markeres, så vi ikke prøver igen.
/// </summary>
public sealed partial class InboxChecker(MailOptions opts)
{
    [GeneratedRegex(@"(fraværende|out of office|autosvar|automatisk svar|auto-?reply|ferie|vacation|er ikke på kontoret)", RegexOptions.IgnoreCase)]
    private static partial Regex AutoReplyRx();

    // Sagssystemer og HR-postkasser sender autosvar med et almindeligt "Re:"-emne og uden Auto-Submitted-header,
    // så de genkendes på de første linjer i teksten (fx "Dette er en automatisk genereret besked", "THIS IS AN AUTO REPLY",
    // eller kundeservicens kvittering "registreret den med sagsnummer CAS-…"). Kundeservice-bots præsenterer sig selv
    // ("Jeg er e-conomics AI-assistent …"), og deres svar betyder, at ansøgningen ikke er nået til et menneske.
    // Rekrutteringssystemer kvitterer med "We have received your application and will be in touch soon" (Copenhagen Atomics).
    [GeneratedRegex(@"\bsagsnummer\b|\bsagsnr\b|oprettet (en )?sag\b|\b(case|ticket) (number|nr|#)|automatisk(t)? (genereret|sendt|besked|svar)|\bautosvar\b|\bauto[- ]?reply\b|automatic reply|automated (message|response|reply)|automatically generated|\b(jeg er|I am|I'm)\s+(\S+\s+){0,2}(AI|virtuel(le)?|virtual|digital(e)?)[- ]?(assistent|assistant|chatbot)\b|vurd[eé]r (din|jeres) samtale|rate (your|the) conversation|give os (din |jeres )?feedback|vi håber,? (at )?du fik den hjælp|how did we do|rate your experience|\bwe(?: have|'ve) received your application and will\b|\bvi har modtaget din ansøgning,? og (vi )?vender tilbage\b", RegexOptions.IgnoreCase)]
    private static partial Regex AutoReplyBodyRx();

    // Afsendernavnet afslører supportbots, fx "Mouseflow AI Assistant from Mouseflow" eller "e-conomic AI fra e-conomic"
    [GeneratedRegex(@"\bAI[- ]?(assistant|assistent|agent)\b|(?-i:\bAI\b)", RegexOptions.IgnoreCase)]
    private static partial Regex BotSenderRx();

    // "Din mail er videresendt til René i cc" / "I have forwarded your email onto our development department":
    // en kort besked om, at ansøgningen er sendt videre, er ikke et svar. Står der "desværre" eller "ikke", er det et svar.
    [GeneratedRegex(@"videresendt|sendt (\S+ ){0,2}videre|\bforwarded\b|\bpassed (\S+ ){0,2}on\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForwardedRx();

    [GeneratedRegex(@"desværre|\bikke\b|\bingen\b|unfortunately|\bnot\b|\bno\b", RegexOptions.IgnoreCase)]
    private static partial Regex NegativeRx();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRx();

    public async Task<InboxReport> CheckAsync(AppDb db, int daysBack = 30, CancellationToken ct = default)
    {
        var sent = await db.Applications.Include(a => a.Company)
            .Where(a => a.SentAt != null && a.MessageId != null)
            .ToListAsync(ct);
        var byMessageId = sent.ToDictionary(a => a.MessageId!.Trim('<', '>'), a => a, StringComparer.OrdinalIgnoreCase);
        var byDomain = sent.GroupBy(a => Domains.EmailDomain(a.ToEmail) ?? "").Where(g => g.Key != "")
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.SentAt).First());

        int replies = 0, bounces = 0, autos = 0;
        var lines = new List<string>();

        using var imap = new ImapClient();
        IMailFolder inbox = null!;
        async Task OpenAsync()
        {
            if (imap.IsConnected) { try { await imap.DisconnectAsync(false, ct); } catch (Exception) { /* forbindelsen er allerede død */ } }
            await imap.ConnectAsync(opts.ImapHost, opts.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await imap.AuthenticateAsync(opts.FromAddress, opts.AppPassword.Replace(" ", ""), ct);
            inbox = imap.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
        }
        await OpenAsync();
        Task<T> Retry<T>(Func<Task<T>> call) => RetryAsync(call, OpenAsync, TimeSpan.FromSeconds(2), ct);

        // Svar kan tidligst komme efter første afsendelse, så der er ingen grund til at søge længere tilbage.
        var since = DateTime.Today.AddDays(-daysBack);
        if (sent.Count > 0 && sent.Min(a => a.SentAt!.Value).ToLocalTime().Date.AddDays(-1) is var firstSent && firstSent > since)
            since = firstSent;
        var uids = await Retry(() => inbox.SearchAsync(SearchQuery.DeliveredAfter(since), ct));

        // Hent kun headers først. Hele mailen (med vedhæftninger) downloades kun for mulige svar og bounces.
        IList<IMessageSummary> summaries = uids.Count == 0
            ? new List<IMessageSummary>()
            : await Retry(() => inbox.FetchAsync(uids, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.References, ct));
        foreach (var s in summaries)
        {
            var env = s.Envelope;
            var sFrom = env?.From.Mailboxes.FirstOrDefault()?.Address?.ToLowerInvariant() ?? "";
            bool maybeBounce = sFrom.StartsWith("mailer-daemon@") || sFrom.StartsWith("postmaster@")
                || env?.Subject?.Contains("Delivery Status Notification", StringComparison.OrdinalIgnoreCase) == true;
            bool maybeReply = (env?.InReplyTo is { } irt && byMessageId.ContainsKey(irt.Trim('<', '>')))
                || (s.References?.Any(r => byMessageId.ContainsKey(r.Trim('<', '>'))) ?? false)
                || (Domains.EmailDomain(sFrom) is { } sd && byDomain.ContainsKey(sd));
            if (!maybeBounce && !maybeReply) continue;

            var msg = await Retry(() => inbox.GetMessageAsync(s.UniqueId, ct));
            var from = msg.From.Mailboxes.FirstOrDefault()?.Address?.ToLowerInvariant() ?? "";
            var text = Text.FixCp1252(msg.TextBody ?? msg.HtmlBody ?? "");

            // 1) Bounce?
            if (from.StartsWith("mailer-daemon@") || from.StartsWith("postmaster@") || msg.Subject?.Contains("Delivery Status Notification", StringComparison.OrdinalIgnoreCase) == true)
            {
                // "Delivery incomplete … Gmail will retry": mailen er ikke afvist endnu. Den endelige besked afgør det.
                if (IsDelayNotice(msg.Subject, text)) continue;
                var app = MatchByHeaders(msg, byMessageId) ?? sent.FirstOrDefault(a => text.Contains(a.ToEmail, StringComparison.OrdinalIgnoreCase));
                if (app is not null && app.Company.Status != CompanyStatus.Bounced)
                {
                    app.Company.Status = CompanyStatus.Bounced;
                    app.Error = "Bounce: " + Text.Truncate(Text.Squash(text), 300);
                    bounces++;
                    lines.Add($"BOUNCE  {app.Company.Name} <{app.ToEmail}>");
                }
                continue;
            }

            // 2) Svar på en ansøgning?
            var match = MatchByHeaders(msg, byMessageId);
            if (match is null && Domains.EmailDomain(from) is { } d && byDomain.TryGetValue(d, out var byD) && msg.Date.UtcDateTime > byD.SentAt)
                match = byD;
            if (match is null) continue;
            if (match.RepliedAt is not null && match.RepliedAt >= msg.Date.UtcDateTime) continue;

            // Helpdesks (Zendesk o.l.) markerer også en medarbejders svar som automatisk. Kun den nyeste kommentar tæller.
            var comment = HelpdeskComment(text);
            if (comment is not null) text = comment;

            // En mail uden egen tekst (fx "VS:" til HR med os på cc) er ikke et svar, så opfølgningen skal stadig sendes
            bool noText = HasNoOwnText(text);
            if (noText || IsAutoReply(msg, StripQuoted(text), trustHeaders: comment is null))
            {
                if (!RegisterAutoReply(match, msg.Date.UtcDateTime)) continue;
                if (noText && ForwardedTo(msg, match, opts.FromAddress) is { } fwdTo) match.FollowUpTo = fwdTo;
                autos++;
                lines.Add(noText
                    ? $"UDEN TEKST {match.Company.Name} → {string.Join(", ", msg.To.Mailboxes.Select(m => m.Address))}: {msg.Subject} (tæller ikke som svar)"
                    : $"AUTOSVAR {match.Company.Name}: {msg.Subject}");
                continue;
            }

            // Kun "sendt videre": firmaet står stadig som sendt, så opfølgningen kommer, hvis ingen vender tilbage
            var own = Text.Squash(StripMailNoise(StripQuoted(text)));
            if (IsForwardNotice(own))
            {
                if (!RegisterAutoReply(match, msg.Date.UtcDateTime)) continue;
                if (ForwardedTo(msg, match, opts.FromAddress) is { } fwdTo) match.FollowUpTo = fwdTo;
                if (match.Company.Status != CompanyStatus.DoNotContact)
                    match.Company.StatusNote = Text.Truncate($"Videresendt {msg.Date.LocalDateTime:dd.MM} ({from}): {own}", 300);
                autos++;
                lines.Add($"VIDERESENDT {match.Company.Name} ({from}): {Text.Truncate(own, 140)} (tæller ikke som svar)");
                continue;
            }

            match.ReplySnippet = MergeReply(own, msg.Date.LocalDateTime, match.ReplySnippet, match.RepliedAt);
            match.RepliedAt = msg.Date.UtcDateTime;
            // "Nej tak → aldrig igen" skal blive ved med at gælde, selv om firmaet skriver igen
            if (match.Company.Status != CompanyStatus.DoNotContact) match.Company.Status = CompanyStatus.Replied;
            replies++;
            lines.Add($"SVAR    {match.Company.Name} ({from}): {Text.Truncate(match.ReplySnippet, 140)}");
        }

        // Gem først: en fejl ved afmelding må ikke koste de svar, der allerede er læst
        await db.SaveChangesAsync(ct);
        try { await imap.DisconnectAsync(true, ct); } catch (Exception e) when (e is IOException or ImapProtocolException) { }
        return new(replies, bounces, autos, lines);
    }

    /// <summary>
    /// Gmail lukker nogle gange forbindelsen midt i et tjek (socket-fejl 10054). Så forbinder vi igen og
    /// prøver samme kald, i alt op til 3 gange. Andre fejl (fx forkert adgangskode) stopper med det samme.
    /// </summary>
    public static async Task<T> RetryAsync<T>(Func<Task<T>> call, Func<Task> reconnect, TimeSpan delay, CancellationToken ct, int attempts = 3)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return await call(); }
            catch (Exception e) when (attempt < attempts && !ct.IsCancellationRequested
                && e is IOException or System.Net.Sockets.SocketException or ImapProtocolException)
            {
                await Task.Delay(delay * attempt, ct);
                await reconnect();
            }
        }
    }

    /// <summary>
    /// Fjerner signaturbilleder ("[cid:image001.png@…]" og deres links) og "&lt;mailto:…&gt;" efter adresser.
    /// Links i selve teksten (fx "HER&lt;https://…/ledige-stillinger&gt;") bevares, for de kan være svaret.
    /// </summary>
    public static string StripMailNoise(string text) =>
        Regex.Replace(Regex.Replace(text, @"\[cid:[^\]]*\](<[^>]*>)?", ""), @"<mailto:[^>]*>", "");

    /// <summary>
    /// Autosvar: emnet ("Fraværende", "Autosvar"), en autosvar-header, eller en af de første linjer i svaret siger,
    /// at mailen er automatisk. Kun begyndelsen tjekkes, så et rigtigt svar, der nævner et autosvar længere nede, stadig tæller.
    /// </summary>
    /// <param name="trustHeaders">false for en kommentar fra en helpdesk, hvis headers altid siger "automatisk"</param>
    public static bool IsAutoReply(MimeMessage msg, string replyText, bool trustHeaders = true)
    {
        if (AutoReplyRx().IsMatch(msg.Subject ?? "")) return true;
        if (!trustHeaders) return AutoReplyBodyRx().IsMatch(Text.Truncate(Text.Squash(replyText), 300));
        if (msg.Headers[HeaderId.AutoSubmitted] is { } submitted && !submitted.Trim().Equals("no", StringComparison.OrdinalIgnoreCase)) return true;
        if (msg.Headers.Contains("X-Autoreply") || msg.Headers.Contains("X-Autorespond")) return true;
        if (msg.Headers[HeaderId.Precedence]?.Trim().Equals("auto_reply", StringComparison.OrdinalIgnoreCase) == true) return true;
        if (msg.From.Mailboxes.FirstOrDefault()?.Name is { } name && BotSenderRx().IsMatch(name)) return true;
        var start = Text.Squash(replyText);
        return AutoReplyBodyRx().IsMatch(start.Length > 300 ? start[..300] : start);
    }

    /// <summary>
    /// Adressen, firmaet sendte ansøgningen videre til (fx personale@ med dig på cc), så opfølgningen går dertil og ikke
    /// til info@. Kun en adresse på samme domæne som ansøgningens modtager, ikke afsenderen selv og ingen "aldrig"-adresse,
    /// og kun når der er præcis én. Ellers null.
    /// </summary>
    public static string? ForwardedTo(MimeMessage msg, Application app, string ownAddress)
    {
        var domain = Domains.EmailDomain(app.ToEmail);
        if (domain is null) return null;
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { app.ToEmail, ownAddress };
        foreach (var m in msg.From.Mailboxes) skip.Add(m.Address);
        var targets = msg.To.Mailboxes.Concat(msg.Cc.Mailboxes).Select(m => m.Address.Trim().ToLowerInvariant())
            .Where(a => !skip.Contains(a) && string.Equals(Domains.EmailDomain(a), domain, StringComparison.OrdinalIgnoreCase)
                        && !Enrichment.EmailExtractor.IsNeverRecipient(a))
            .Distinct().ToList();
        return targets.Count == 1 ? targets[0] : null;
    }

    /// <summary>
    /// Nyeste kommentar i en helpdesk-mail ("Din henvendelse er blevet opdateret", "Please type your reply above this line").
    /// Zendesk sætter Auto-Submitted: auto-generated på alt, også når en medarbejder svarer, så uden dette blev
    /// afslag fra Coop, MOSEK, Dstny og Valizo læst som autosvar. Kommentaren står efter en stiplet linje og starter
    /// med forfatter og tidspunkt ("Heidi, 3. dec. 2026 09.51 CET"). null, hvis mailen ikke er sådan en opdatering
    /// (fx "Din henvendelse er modtaget" uden en kommentar fra en person).
    /// </summary>
    public static string? HelpdeskComment(string text)
    {
        if (!HelpdeskMarkerRx().IsMatch(text)) return null;
        var blocks = Regex.Split(text.Replace("\r", ""), @"\n[ \t]*-{10,}[ \t]*(?:\n|$)");
        foreach (var block in blocks.Skip(1))
        {
            var lines = block.Trim().Split('\n');
            if (lines.Length < 2 || !HelpdeskAuthorRx().IsMatch(lines[0].Trim())) continue;
            var comment = string.Join("\n", lines.Skip(1)).Trim();
            return comment.Length > 0 ? comment : null;
        }
        return null;
    }

    [GeneratedRegex(@"reply above this line|svar oven ?for denne linje|er blevet opdateret|has been updated", RegexOptions.IgnoreCase)]
    private static partial Regex HelpdeskMarkerRx();
    // "Navn, 3. dec. 2026 09.51 CET", "Navn, Dec 7, 2026, 11:45 GMT+1", "Mia Castella, Dec 3, 2026, 1:14 PM CST"
    [GeneratedRegex(@"^[^,\n]{2,60},\s+(\d{1,2}\.?\s+\p{L}+\.?|\p{L}+\.?\s+\d{1,2}),?\s+\d{4},?\s+\d{1,2}[.:]\d{2}")]
    private static partial Regex HelpdeskAuthorRx();

    /// <summary>
    /// true for en forsinkelsesbesked ("Delivery Status Notification (Delay)", "** Delivery incomplete **").
    /// Serveren prøver stadig at levere, så firmaet må ikke markeres som bounced. Kommer der en endelig fejl, fanges den da.
    /// </summary>
    public static bool IsDelayNotice(string? subject, string text) =>
        DelaySubjectRx().IsMatch(subject ?? "") || DelayBodyRx().IsMatch(text);

    [GeneratedRegex(@"\(Delay\)|\bdelayed\b|forsinket", RegexOptions.IgnoreCase)]
    private static partial Regex DelaySubjectRx();
    [GeneratedRegex(@"Delivery incomplete|will retry for|still being retried|will continue to try", RegexOptions.IgnoreCase)]
    private static partial Regex DelayBodyRx();

    /// <summary>
    /// true når mailen kun består af den citerede/videresendte ansøgning, uden et ord fra afsenderen selv.
    /// </summary>
    public static bool HasNoOwnText(string text) => Text.Squash(StripMailNoise(StripQuoted(text))).Length == 0;

    /// <summary>
    /// true for en kort besked, der kun siger, at ansøgningen er sendt videre (fx til udviklingsafdelingen eller en kollega i cc).
    /// </summary>
    public static bool IsForwardNotice(string ownText) =>
        ownText.Length <= 200 && ForwardedRx().IsMatch(ownText) && !NegativeRx().IsMatch(ownText);

    /// <summary>
    /// true første gang et autosvar ses. Tidspunktet gemmes, så samme autosvar ikke vises igen ved hvert tjek.
    /// </summary>
    public static bool RegisterAutoReply(Application app, DateTime receivedUtc)
    {
        if (app.AutoReplyAt is { } seen && seen >= receivedUtc) return false;
        app.AutoReplyAt = receivedUtc;
        return true;
    }

    /// <summary>
    /// Nyeste svar først. Kommer der flere svar i samme tråd (fx "nej tak" og senere "vi holder kontakten"),
    /// bevares det tidligere svar under det nye i stedet for at blive overskrevet.
    /// </summary>
    public static string MergeReply(string newText, DateTime newDateLocal, string? previous, DateTime? previousUtc)
    {
        var fresh = Text.Truncate(newText, 500);
        if (string.IsNullOrWhiteSpace(previous) || previousUtc is null) return fresh;
        var stamped = previous.StartsWith('[') ? previous : $"[{previousUtc.Value.ToLocalTime():dd.MM}] {previous}";
        return Text.Truncate($"[{newDateLocal:dd.MM}] {fresh} ‖ {stamped}", 1500);
    }

    private static Application? MatchByHeaders(MimeMessage msg, Dictionary<string, Application> byMessageId)
    {
        if (msg.InReplyTo is { } irt && byMessageId.TryGetValue(irt.Trim('<', '>'), out var a)) return a;
        foreach (var r in msg.References)
            if (byMessageId.TryGetValue(r.Trim('<', '>'), out var b)) return b;
        // Bounces indeholder ofte den oprindelige Message-ID i teksten
        var body = msg.TextBody ?? "";
        foreach (var (id, app) in byMessageId)
            if (body.Contains(id, StringComparison.OrdinalIgnoreCase)) return app;
        return null;
    }

    /// <summary>
    /// Fjerner den citerede tråd under svaret. Zoho Desk skriver "---- on Fri, 04 Dec 2026 … wrote ----" over citatet.
    /// </summary>
    public static string StripQuoted(string text)
    {
        var lines = text.Replace("\r", "").Split('\n');
        var keep = new List<string>();
        foreach (var l in lines)
        {
            if (l.StartsWith(">")) continue;
            // "On … wrote:", "Den … skrev Navn <mail>:" (Gmail på dansk) og Zohos "---- on … wrote ----". Linjen skal have en dato (et tal).
            if (Regex.IsMatch(l, @"^\s*-*\s*(Den|On)\s(?=.*\d).+\s(skrev|wrote)(:|\s*-+|\s.+:)?\s*$", RegexOptions.IgnoreCase)) break;
            if (l.StartsWith("-----Original") || l.StartsWith("Fra:") || l.StartsWith("From:")) break;
            keep.Add(l);
        }
        return string.Join("\n", keep);
    }
}
