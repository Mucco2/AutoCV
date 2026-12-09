using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AngleSharp.Html.Parser;
using AutoCV.Data;
using AutoCV.Util;

namespace AutoCV.Discovery;

/// <summary>
/// Jobindex og IT-Jobbank RSS (tilladt ifølge robots.txt; pagineret HTML-søgning er ikke).
/// - IT-opslag (elevpladser i al IT og almindelige IT-job, se <see cref="ItJobs"/>) → svar på opslaget (vi henter opslagsteksten).
/// - Senior-opslag i C#/.NET/udvikling → virksomheden har et udviklingsteam → signal til en uopfordret ansøgning.
/// </summary>
public sealed partial class JobindexRssSource(HttpClient http) : ILeadSource
{
    public string Name => "jobindex";
    public string Description => "Jobindex + IT-Jobbank RSS: ledige IT-stillinger og elevpladser, og virksomheder der søger udviklere";

    private static readonly string[] ApprenticeQueries =
    [
        "datatekniker", "datatekniker programmering", "elev programmering", "lærling programmering", "it-elev",
        "it lærling", "elev datatekniker", "programmør elev", "it-lærling", "lærling udvikler",
        // anden IT: eleven er åben for at skifte speciale
        "datatekniker infrastruktur", "it-supporter elev", "elev it-support", "it-supporter lærling",
    ];

    // Almindelige IT-job, som eleven kan søge (også uden for programmering)
    private static readonly string[] ItJobQueries =
    [
        "it-supporter", "helpdesk", "servicedesk", "systemadministrator", "it-tekniker", "netværkstekniker", "it-medarbejder",
        "junior udvikler", "junior developer", "junior it", "it-konsulent", "it-support",
    ];

    private static readonly string[] HiringQueries =
    [
        "C#", ".NET udvikler", "C# udvikler", "backend udvikler .NET", "ASP.NET", "Blazor", "fullstack .NET", "Azure udvikler", ".NET developer",
        // bredt: alle der søger udviklere har et udviklingsteam og kan tage en lærling
        "softwareudvikler", "systemudvikler", "fullstack udvikler", "backend udvikler", "softwareingeniør", "software developer",
        "webudvikler", "it-udvikler", "devops", "programmør",
    ];

    private static readonly string[] Hosts = ["https://www.jobindex.dk", "https://www.it-jobbank.dk"];

    // NB: \b virker ikke omkring "#" og "." – derfor lookarounds
    [GeneratedRegex(@"(?<![A-Za-z0-9])C#(?![A-Za-z0-9])|(?<![A-Za-z0-9])\.NET(?![A-Za-z])|\bdotnet\b|\bBlazor\b", RegexOptions.IgnoreCase)]
    private static partial Regex DotnetRx();

    [GeneratedRegex(@"\b(udvikler|developer|programmør|software\s*engineer|softwareingeniør|systemudvikler|devops)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DevTitleRx();

    static JobindexRssSource() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public async Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct)
    {
        var byKey = new Dictionary<string, Company>();
        var kindOf = new Dictionary<string, PostingKind>();
        var seenLinks = new HashSet<string>();
        var parser = new HtmlParser();

        foreach (var host in Hosts)
        {
            foreach (var q in ApprenticeQueries.Concat(ItJobQueries).Concat(HiringQueries).Distinct())
            {
                var url = $"{host}/jobsoegning.rss?q={Uri.EscapeDataString(q)}";
                List<RssItem> items;
                try { items = await FetchFeedAsync(url, ct); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
                {
                    log($"  ! {url}: {ex.Message}");
                    continue;
                }

                int kept = 0;
                foreach (var it in items)
                {
                    if (!seenLinks.Add(it.Link)) continue;
                    var (title, company) = SplitTitle(it.Title);
                    if (company is null) continue;

                    var doc = parser.ParseDocument(it.DescriptionHtml);
                    var area = doc.QuerySelector(".jix_robotjob--area")?.TextContent?.Trim();
                    if (!Area.Matches(area)) continue;
                    var snippet = Text.Squash(doc.Body?.TextContent ?? "");

                    var kind = ItJobs.Classify(title);
                    bool dotnet = DotnetRx().IsMatch(title + " " + snippet);
                    bool dev = DevTitleRx().IsMatch(title);
                    if (kind == PostingKind.None && !dotnet && !dev) continue;   // fx "Projektingeniør" der matchede løst

                    var key = Names.Key(company);
                    if (!byKey.TryGetValue(key, out var c))
                    {
                        c = new Company { Name = company, Source = Name, SourceUrl = it.Link, City = area };
                        byKey[key] = c;
                    }

                    // Ét opslag pr. virksomhed (én ansøgning pr. virksomhed): elevplads i programmering før anden IT før job
                    if (ItJobs.Rank(kind) > ItJobs.Rank(kindOf.GetValueOrDefault(key)))
                    {
                        if (ItJobs.TitleOf(c) is { } replaced) AddSignal(c, replaced, host);
                        kindOf[key] = kind;
                        c.JobAdUrl = it.Link;
                        c.JobAdText = ItJobs.AdText(title, kind, area, snippet);
                    }
                    else AddSignal(c, title, host);   // senior-opslag m.fl.: viser, at de har et udviklingsteam
                    kept++;
                }
                log($"  {new Uri(host).Host} \"{q}\": {items.Count} opslag, {kept} relevante");
                await Task.Delay(2000, ct); // høflig pause
            }
        }

        // Hent opslagets fulde tekst, så ansøgningen kan svare på kravene. En e-mail i opslaget bliver modtageren;
        // uden e-mail søges opslaget via sin egen side (se ItJobs.ApplyViaPosting).
        var withAd = byKey.Values.Where(c => c.JobAdUrl is not null).ToList();
        log($"  Henter teksten til {withAd.Count} opslag …");
        foreach (var c in withAd)
        {
            try
            {
                var full = await FetchAdTextAsync(c.JobAdUrl!, parser, ct);
                if (full is not null)
                {
                    c.JobAdText = Text.Truncate(c.JobAdText + "\n\n" + full.Value.text, 7000);
                    foreach (var e in Enrichment.EmailExtractor.Extract(full.Value.text))
                        if (!ItJobs.IsAtsHost(Domains.EmailDomain(e))) c.SourceContactEmail ??= e;
                    // Et rekrutteringssystem (Emply, HR-Manager …) er ikke virksomhedens hjemmeside
                    if (full.Value.finalHost is { } h && !ItJobs.IsAtsHost(h))
                        c.Website ??= "https://" + h;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            await Task.Delay(1500, ct);
        }

        var kinds = byKey.Keys.Select(k => kindOf.GetValueOrDefault(k)).Where(k => k != PostingKind.None).ToList();
        log($"Jobindex: {byKey.Count} virksomheder i området, {kinds.Count} med et opslag at søge " +
            $"({kinds.Count(k => k == PostingKind.ProgrammingApprentice)} elev i programmering, " +
            $"{kinds.Count(k => k == PostingKind.OtherItApprentice)} elev i anden IT, {kinds.Count(k => k == PostingKind.ItJob)} IT-job)");
        return byKey.Values.ToList();
    }

    private static void AddSignal(Company c, string title, string host)
    {
        var signal = $"Søger aktuelt: \"{title}\" (opslag på {new Uri(host).Host})";
        if (c.HiringSignal?.Contains(signal) == true) return;
        c.HiringSignal = c.HiringSignal is null ? signal : Text.Truncate(c.HiringSignal + "; " + signal, 400);
    }

    private sealed record RssItem(string Title, string Link, string DescriptionHtml);

    private async Task<List<RssItem>> FetchFeedAsync(string url, CancellationToken ct)
    {
        var bytes = await http.GetByteArrayAsync(url, ct);
        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(200, bytes.Length));
        var m = Regex.Match(head, "encoding=\"([^\"]+)\"");
        var enc = m.Success ? Encoding.GetEncoding(m.Groups[1].Value) : Encoding.UTF8;
        var xml = XDocument.Parse(enc.GetString(bytes));
        return xml.Descendants("item").Select(i => new RssItem(
            WebUtility.HtmlDecode(i.Element("title")?.Value ?? ""),
            i.Element("link")?.Value?.Trim() ?? "",
            i.Element("description")?.Value ?? "")).Where(i => i.Link.Length > 0).ToList();
    }

    /// <summary>"Elev som datatekniker, Firma A/S" → ("Elev som datatekniker", "Firma A/S")</summary>
    public static (string title, string? company) SplitTitle(string raw)
    {
        var idx = raw.LastIndexOf(", ", StringComparison.Ordinal);
        if (idx <= 0) return (raw, null);
        var company = raw[(idx + 2)..].Trim();
        return company.Length < 2 ? (raw, null) : (raw[..idx].Trim(), company);
    }

    /// <summary>
    /// Jobindex og IT-Jobbank viser tit kun en teaser. Selve opslaget (krav, frist, kontakt) ligger bag knappen
    /// "Se jobbet" eller "Se annonce": på virksomhedens egen side, i et rekrutteringssystem eller på IT-Jobbanks
    /// /jobannonce/-side. Links til andre opslag på samme side (Jobindex' "/c?t=…") tæller ikke.
    /// </summary>
    public static string? ExternalAdLink(AngleSharp.Dom.IDocument doc, Uri page)
    {
        foreach (var a in doc.QuerySelectorAll("a[href]"))
        {
            if (!Regex.IsMatch(Text.Squash(a.TextContent), @"^Se (jobbet|annoncen?)$", RegexOptions.IgnoreCase)) continue;
            if (!Uri.TryCreate(page, a.GetAttribute("href"), out var u) || u.Scheme is not ("http" or "https")) continue;
            if (u.Host == page.Host && !u.AbsolutePath.StartsWith("/jobannonce/")) continue;
            return u.ToString();
        }
        return null;
    }

    private async Task<(string text, string? finalHost)?> FetchAdTextAsync(string url, HtmlParser parser, CancellationToken ct)
    {
        var page = await FetchMainTextAsync(url, parser, ct);
        if (page is null) return null;
        // Den fulde annonce bag "Se jobbet", hvis den kan læses uden JavaScript; ellers jobportalens tekst. Værten
        // bag knappen er tit et rekrutteringssystem, så den bliver aldrig virksomhedens hjemmeside.
        if (page.Value.external is { } ext && await FetchMainTextAsync(ext, parser, ct) is { text.Length: >= 400 } full)
            return (full.text, page.Value.host);
        return (page.Value.text, page.Value.host);
    }

    private async Task<(string text, string? host, string? external)?> FetchMainTextAsync(string url, HtmlParser parser, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode || !(resp.Content.Headers.ContentType?.MediaType ?? "").Contains("html")) return null;
        var html = await resp.Content.ReadAsStringAsync(ct);
        var doc = await parser.ParseDocumentAsync(html, ct);
        var final = resp.RequestMessage?.RequestUri ?? new Uri(url);
        var external = ExternalAdLink(doc, final);
        foreach (var junk in doc.QuerySelectorAll("script,style,noscript,nav,header,footer")) junk.Remove();
        var main = doc.QuerySelector("main, article, .jobad, #jobad, .job-description") ?? doc.Body;
        return (Text.Truncate(Text.Squash(main?.TextContent ?? ""), 5000), final.Host, external);
    }
}
