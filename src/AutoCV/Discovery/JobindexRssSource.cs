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
/// - Elev/lærling-opslag → direkte svar på opslag (vi henter opslagsteksten).
/// - C#/.NET-opslag → virksomheden har et .NET-team → uopfordret ansøgning med krog.
/// </summary>
public sealed partial class JobindexRssSource(HttpClient http) : ILeadSource
{
    public string Name => "jobindex";
    public string Description => "Jobindex + IT-Jobbank RSS: elev/lærling-opslag og virksomheder der søger C#/.NET-folk";

    private static readonly string[] ApprenticeQueries =
    [
        "datatekniker", "datatekniker programmering", "elev programmering", "lærling programmering", "it-elev",
        "it lærling", "elev datatekniker", "programmør elev", "it-lærling", "lærling udvikler",
    ];

    private static readonly string[] HiringQueries =
    [
        "C#", ".NET udvikler", "C# udvikler", "backend udvikler .NET", "ASP.NET", "Blazor", "fullstack .NET", "Azure udvikler", ".NET developer",
        // bredt: alle der søger udviklere har et udviklingsteam og kan tage en lærling
        "softwareudvikler", "systemudvikler", "fullstack udvikler", "backend udvikler", "softwareingeniør", "software developer",
        "webudvikler", "it-udvikler", "devops", "programmør",
    ];

    private static readonly string[] Hosts = ["https://www.jobindex.dk", "https://www.it-jobbank.dk"];

    [GeneratedRegex(@"\b(elev|lærling|laerling|datatekniker|apprentice|trainee|praktikant)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ApprenticeTitleRx();

    // NB: \b virker ikke omkring "#" og "." – derfor lookarounds
    [GeneratedRegex(@"(?<![A-Za-z0-9])C#(?![A-Za-z0-9])|(?<![A-Za-z0-9])\.NET(?![A-Za-z])|\bdotnet\b|\bBlazor\b", RegexOptions.IgnoreCase)]
    private static partial Regex DotnetRx();

    [GeneratedRegex(@"\b(udvikler|developer|programmør|software\s*engineer|softwareingeniør|systemudvikler|devops)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DevTitleRx();

    [GeneratedRegex(@"(student|studiejob|studentermedhjælper|ph\.?d|praktik i \d)", RegexOptions.IgnoreCase)]
    private static partial Regex NotApprenticeRx();

    static JobindexRssSource() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public async Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct)
    {
        var byKey = new Dictionary<string, Company>();
        var seenLinks = new HashSet<string>();
        var parser = new HtmlParser();

        foreach (var host in Hosts)
        {
            foreach (var (q, isApprenticeQuery) in ApprenticeQueries.Select(q => (q, true)).Concat(HiringQueries.Select(q => (q, false))))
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

                    bool apprentice = ApprenticeTitleRx().IsMatch(title) && !NotApprenticeRx().IsMatch(title);
                    bool dotnet = DotnetRx().IsMatch(title + " " + snippet);
                    bool dev = DevTitleRx().IsMatch(title);
                    if (!apprentice && !dotnet && !dev) continue;          // fx "Projektingeniør" der matchede løst
                    if (isApprenticeQuery && !apprentice && !dotnet) continue;

                    var key = Names.Key(company);
                    if (!byKey.TryGetValue(key, out var c))
                    {
                        c = new Company { Name = company, Source = Name, SourceUrl = it.Link, City = area };
                        byKey[key] = c;
                    }

                    if (apprentice && c.JobAdUrl is null)
                    {
                        c.JobAdUrl = it.Link;
                        c.JobAdText = $"Titel: {title}\nOmråde: {area}\n{snippet}";
                    }
                    else if (dotnet || dev)
                    {
                        var signal = $"Søger aktuelt: \"{title}\" (opslag på {new Uri(host).Host})";
                        c.HiringSignal = c.HiringSignal is null ? signal : Text.Truncate(c.HiringSignal + "; " + signal, 400);
                    }
                    kept++;
                }
                log($"  {new Uri(host).Host} \"{q}\": {items.Count} opslag, {kept} relevante");
                await Task.Delay(2000, ct); // høflig pause
            }
        }

        // Hent fuld tekst for elev/lærling-opslag (få stk.), så ansøgningen kan svare på kravene
        foreach (var c in byKey.Values.Where(c => c.JobAdUrl is not null))
        {
            try
            {
                var full = await FetchAdTextAsync(c.JobAdUrl!, parser, ct);
                if (full is not null)
                {
                    c.JobAdText = Text.Truncate(c.JobAdText + "\n\n" + full.Value.text, 7000);
                    foreach (var e in Enrichment.EmailExtractor.Extract(full.Value.text))
                    { c.SourceContactEmail ??= e; }
                    if (full.Value.finalHost is { } h && !h.Contains("jobindex") && !h.Contains("it-jobbank"))
                        c.Website ??= "https://" + h;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            await Task.Delay(1500, ct);
        }

        log($"Jobindex: {byKey.Count} virksomheder i området ({byKey.Values.Count(c => c.JobAdUrl != null)} med elev/lærling-opslag)");
        return byKey.Values.ToList();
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

    private async Task<(string text, string? finalHost)?> FetchAdTextAsync(string url, HtmlParser parser, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var html = await resp.Content.ReadAsStringAsync(ct);
        var doc = await parser.ParseDocumentAsync(html, ct);
        foreach (var junk in doc.QuerySelectorAll("script,style,noscript,nav,header,footer")) junk.Remove();
        var main = doc.QuerySelector("main, article, .jobad, #jobad, .job-description") ?? doc.Body;
        return (Text.Truncate(Text.Squash(main?.TextContent ?? ""), 5000), resp.RequestMessage?.RequestUri?.Host);
    }
}
