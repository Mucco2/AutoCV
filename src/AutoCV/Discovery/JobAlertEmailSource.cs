using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using AngleSharp.Html.Parser;
using AutoCV.Data;
using AutoCV.Util;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

namespace AutoCV.Discovery;

/// <summary>
/// Jobagent-mails fra LinkedIn, The Hub, Jobnet m.fl. i DIN egen Gmail.
/// LinkedIn/Jobnet/The Hub må ikke scrapes (vilkår, login), men de sender gerne jobagenter på mail.
/// Vi læser KUN mails fra de kendte jobsider, og Claude trækker job/firma/by ud af dem.
/// Hver mail læses kun én gang: dens Message-ID gemmes i <paramref name="seenPath"/>, så næste kørsel ikke betaler for den igen.
/// </summary>
public sealed class JobAlertEmailSource(MailOptions mail, AnthropicClient? claude, ClaudeOptions claudeOpts, int daysBack = 21, string? seenPath = null) : ILeadSource
{
    public string Name => "jobalerts";
    public string Description => "Jobagent-mails i din Gmail fra LinkedIn, The Hub, Jobnet, Jobindex m.fl.";

    /// <summary>Kun mails fra disse domæner bliver læst.</summary>
    public static readonly (string domain, string site)[] Senders =
    [
        ("linkedin.com", "LinkedIn"), ("thehub.io", "The Hub"), ("jobnet.dk", "Jobnet"), ("star.dk", "Jobnet"),
        ("jobindex.dk", "Jobindex"), ("it-jobbank.dk", "IT-Jobbank"), ("graduateland.com", "Graduateland"), ("laerepladsen.dk", "lærepladsen.dk"),
    ];

    public async Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mail.FromAddress) || string.IsNullOrWhiteSpace(mail.AppPassword)) { log("Jobagent-mails kræver Gmail-opsætningen (App Password)."); return []; }
        if (claude is null) { log("Jobagent-mails kræver Claude API-nøglen (til at læse mailene)."); return []; }

        var result = new List<Company>();
        using var imap = new ImapClient();
        await imap.ConnectAsync(mail.ImapHost, mail.ImapPort, SecureSocketOptions.SslOnConnect, ct);
        await imap.AuthenticateAsync(mail.FromAddress, mail.AppPassword.Replace(" ", ""), ct);
        var inbox = imap.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);

        SearchQuery? fromAny = null;
        foreach (var (domain, _) in Senders)
            fromAny = fromAny is null ? SearchQuery.FromContains(domain) : fromAny.Or(SearchQuery.FromContains(domain));
        var uids = await inbox.SearchAsync(SearchQuery.DeliveredAfter(DateTime.Today.AddDays(-daysBack)).And(fromAny!), ct);
        var seen = LoadSeen(seenPath);
        IList<IMessageSummary> summaries = uids.Count == 0 ? [] : await inbox.FetchAsync(uids, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope, ct);
        var fresh = summaries.Where(m => m.Envelope?.MessageId is not { } id || !seen.Contains(Bare(id))).Select(m => m.UniqueId).ToList();
        log($"  Fandt {uids.Count} mails fra jobsider de seneste {daysBack} dage, {fresh.Count} ikke læst før");

        var parser = new HtmlParser();
        foreach (var uid in Enumerable.Reverse(fresh).Take(60)) // nyeste først, maks. 60 pr. kørsel
        {
            var msg = await inbox.GetMessageAsync(uid, ct);
            var from = msg.From.Mailboxes.FirstOrDefault()?.Address?.ToLowerInvariant() ?? "";
            var site = SiteFor(from);
            if (site is null) { MarkSeen(msg.MessageId); continue; } // FromContains matcher bredt; tjek præcist

            var text = ToText(msg.HtmlBody, msg.TextBody, parser);
            if (text.Length < 80) { MarkSeen(msg.MessageId); continue; }
            // null = kaldet fejlede (netværk, API), så mailen prøves igen næste gang
            if (await ExtractJobsAsync(site, msg.Subject ?? "", text, ct) is not { } jobs) continue;
            MarkSeen(msg.MessageId);
            int kept = 0;
            foreach (var j in jobs)
            {
                if (string.IsNullOrWhiteSpace(j.Company) || !Area.Matches(j.Location)) continue;
                var c = new Company
                {
                    Name = j.Company.Trim(),
                    City = j.Location,
                    Source = Name,
                    SourceUrl = j.Url,
                    HiringSignal = $"Søger aktuelt: \"{j.Title}\" ({site}-jobagent, {msg.Date.LocalDateTime:d. MMM})",
                };
                var kind = ItJobs.Classify(j.Title, j.IsApprenticeship);
                if (kind != PostingKind.None && !string.IsNullOrWhiteSpace(j.Url))
                {
                    c.JobAdUrl = j.Url;
                    c.JobAdText = ItJobs.AdText(j.Title, kind, j.Location, $"(Opslag fundet via {site}-jobagent. Søg via linket.)");
                }
                else if (j.IsApprenticeship)
                    c.HiringSignal = $"Tager elever: opslag \"{j.Title}\" ({site}-jobagent) – ikke en læreplads i programmering, men de uddanner elever";
                result.Add(c);
                kept++;
            }
            log($"  {site}: \"{Text.Truncate(msg.Subject, 60)}\" → {jobs.Count} job, {kept} i området");
        }
        await imap.DisconnectAsync(true, ct);
        log($"Jobagenter: {result.Count} job i området ({result.Count(c => c.JobAdUrl != null)} IT-opslag at søge)");
        return result;
    }

    /// <summary>Message-ID'er på jobagent-mails, der allerede er læst (én pr. linje).</summary>
    public static HashSet<string> LoadSeen(string? path) =>
        path is not null && File.Exists(path)
            ? File.ReadAllLines(path).Select(Bare).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

    private void MarkSeen(string? messageId)
    {
        if (seenPath is null || string.IsNullOrWhiteSpace(messageId)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(seenPath))!);
        File.AppendAllLines(seenPath, [Bare(messageId)]);
    }

    // IMAP-envelopen og MimeKit skriver Message-ID med og uden <>, så de sammenlignes uden
    private static string Bare(string messageId) => messageId.Trim().Trim('<', '>');

    /// <summary>Jobsiden for en afsenderadresse – kun præcise domæner (fx "x@linkedin.com" eller "x@mail.linkedin.com"), ellers null.</summary>
    public static string? SiteFor(string fromAddress)
    {
        var from = fromAddress.Trim().ToLowerInvariant();
        foreach (var (domain, site) in Senders)
            if (from.EndsWith("@" + domain) || from.EndsWith("." + domain)) return site;
        return null;
    }

    /// <summary>HTML → læsbar tekst + links (Claude skal kunne se job-URL'erne).</summary>
    public static string ToText(string? html, string? plain, HtmlParser parser)
    {
        if (string.IsNullOrWhiteSpace(html)) return Text.Truncate(plain ?? "", 20000);
        var doc = parser.ParseDocument(html);
        foreach (var junk in doc.QuerySelectorAll("script,style,head")) junk.Remove();
        var sb = new StringBuilder(Text.Squash(doc.Body?.TextContent ?? ""));
        var links = doc.QuerySelectorAll("a[href]").Select(a => a.GetAttribute("href")!)
            .Where(h => h.StartsWith("http") && (h.Contains("job") || h.Contains("opslag") || h.Contains("vacanc"))).Distinct().Take(40);
        sb.Append("\n\nLINKS:\n").AppendJoin('\n', links);
        return Text.Truncate(sb.ToString(), 20000);
    }

    public sealed record Job(string Title, string Company, string Location, string Url, bool IsApprenticeship);

    private async Task<List<Job>?> ExtractJobsAsync(string site, string subject, string text, CancellationToken ct)
    {
        var parameters = new MessageCreateParams
        {
            Model = claudeOpts.Model,
            MaxTokens = 8000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.Low,
                Format = new BetaJsonOutputFormat
                {
                    Schema = new Dictionary<string, JsonElement>
                    {
                        ["type"] = JsonSerializer.SerializeToElement("object"),
                        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
                        ["required"] = JsonSerializer.SerializeToElement(new[] { "jobs" }),
                        ["properties"] = JsonSerializer.SerializeToElement(new
                        {
                            jobs = new
                            {
                                type = "array",
                                items = new
                                {
                                    type = "object",
                                    additionalProperties = false,
                                    required = new[] { "title", "company", "location", "url", "is_apprenticeship" },
                                    properties = new
                                    {
                                        title = new { type = "string" },
                                        company = new { type = "string", description = "Arbejdsgiverens navn, ikke jobsiden" },
                                        location = new { type = "string" },
                                        url = new { type = "string", description = "Link til opslaget fra LINKS, ellers tom" },
                                        is_apprenticeship = new { type = "boolean", description = "Elev/lærling/læreplads/apprentice/trainee" },
                                    },
                                },
                            },
                        }),
                    },
                },
            },
            System = "Du udtrækker jobopslag fra en jobagent-mail. Returnér kun rigtige jobopslag, der står i mailen (titel, arbejdsgiver, by, link). Ingen gæt. Ignorer reklamer, kurser og 'personer du måske kender'.",
            Messages = [new BetaUserMessageParam { Content = $"Jobside: {site}\nEmne: {subject}\n\n{text}" }],
        };
        try
        {
            var resp = await claude!.Beta.Messages.Create(parameters, ct);
            if (resp.StopReason == "refusal" || resp.StopReason == "max_tokens") return [];
            var json = string.Concat(resp.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
            return ParseJobs(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    public static List<Job> ParseJobs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<Job>();
        foreach (var j in doc.RootElement.GetProperty("jobs").EnumerateArray())
        {
            string S(string p) => j.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            list.Add(new Job(S("title"), S("company"), S("location"), S("url"),
                j.TryGetProperty("is_apprenticeship", out var a) && a.ValueKind == JsonValueKind.True));
        }
        return list;
    }
}
