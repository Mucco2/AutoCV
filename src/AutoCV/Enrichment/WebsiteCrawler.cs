using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using AutoCV.Util;

namespace AutoCV.Enrichment;

public record CrawlResult(
    string? FinalUrl,
    List<string> Emails,
    string Text,
    List<string> TechSignals,
    bool MentionsApprentices,
    bool NoUnsolicited,
    List<string> PagesVisited,
    string? Error);

/// <summary>
/// Høflig crawler: forside + få relevante undersider (kontakt, job, karriere, om os).
/// Respekterer robots.txt, maks. N sider pr. domæne, og venter mellem kald.
/// </summary>
public sealed partial class WebsiteCrawler(HttpClient http, int maxPages = 6, int delayMs = 700)
{
    public const string BotName = "AutoCV-LaerepladsBot";

    private static readonly string[] InterestingLink =
    [
        "kontakt", "contact", "job", "karriere", "career", "ledige", "stilling", "elev", "laerling", "lærling", "praktik",
        "om-os", "omos", "about", "hvem-er-vi", "team", "medarbejdere", "people", "folk", "join", "work-with-us", "arbejd",
    ];

    private static readonly (string label, Regex rx)[] Tech =
    [
        ("C#", new(@"\bC#|\bC-sharp\b|\bcsharp\b", RegexOptions.IgnoreCase)),
        // ".NET" er case-sensitiv, så domæner som "firma.net" ikke tæller
        (".NET", new(@"(?-i:\.NET)(?![A-Za-z])|\bdotnet\b|\.NET Core\b", RegexOptions.IgnoreCase)),
        ("Azure", new(@"\bAzure\b", RegexOptions.IgnoreCase)),
        ("Blazor", new(@"\bBlazor\b", RegexOptions.IgnoreCase)),
        ("Umbraco", new(@"\bUmbraco\b", RegexOptions.IgnoreCase)),
        ("Sitecore", new(@"\bSitecore\b", RegexOptions.IgnoreCase)),
        ("Optimizely/Episerver", new(@"\bOptimizely\b|\bEpiserver\b", RegexOptions.IgnoreCase)),
        ("Dynamics 365", new(@"\bDynamics\s*365\b|\bBusiness Central\b|\bNavision\b", RegexOptions.IgnoreCase)),
        ("Angular", new(@"\bAngular\b", RegexOptions.IgnoreCase)),
        ("SQL Server", new(@"\bSQL Server\b|\bMSSQL\b", RegexOptions.IgnoreCase)),
        ("Docker/Kubernetes", new(@"\bDocker\b|\bKubernetes\b|\bk8s\b", RegexOptions.IgnoreCase)),
        ("DevOps", new(@"\bDevOps\b|\bCI/CD\b", RegexOptions.IgnoreCase)),
        ("Java", new(@"\bJava\b(?!Script)", RegexOptions.IgnoreCase)),
        ("Python", new(@"\bPython\b", RegexOptions.IgnoreCase)),
        ("PHP", new(@"\bPHP\b|\bLaravel\b", RegexOptions.IgnoreCase)),
    ];

    [GeneratedRegex(@"\b(l(æ|ae)rling(e)?|elev(er|plads)?|l(æ|ae)replads(er)?|praktikplads|datatekniker|apprentice)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ApprenticeRx();

    [GeneratedRegex(@"(modtager\s+ikke|ingen|vi\s+tager\s+ikke\s+imod|undlad\s+venligst|frabeder\s+os)\s+(venligst\s+)?(uopfordrede|uopfordret)|(no|not\s+accept(ing)?)\s+unsolicited\s+applications", RegexOptions.IgnoreCase)]
    private static partial Regex NoUnsolicitedRx();

    private readonly ConcurrentDictionary<string, Robots> _robotsCache = new();
    private readonly HtmlParser _parser = new();

    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Mozilla/5.0 (compatible; {BotName}/1.0; personlig laerepladssoegning)");
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("da-DK,da;q=0.9,en;q=0.7");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
        return http;
    }

    /// <summary>
    /// Teksten fra én side, fx et jobopslag (titel + brødtekst), så ansøgningen kan svare på kravene.
    /// Respekterer robots.txt. null, hvis siden ikke kan hentes eller kun indlæses med JavaScript.
    /// </summary>
    public async Task<string?> FetchPageTextAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        if (!(await GetRobotsAsync(uri, ct)).IsAllowed(uri.PathAndQuery)) return null;
        try
        {
            using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode || !(resp.Content.Headers.ContentType?.MediaType ?? "").Contains("html")) return null;
            var doc = await _parser.ParseDocumentAsync(await ReadLimitedAsync(resp, 1_500_000, ct), ct);
            foreach (var junk in doc.QuerySelectorAll("script,style,noscript,svg,iframe,nav,footer,header")) junk.Remove();
            var text = Text.Squash(doc.Body?.TextContent ?? "");
            return text.Length < 200 ? null : Text.Truncate($"{doc.Title}. {text}", 8000);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<CrawlResult> CrawlAsync(string website, CancellationToken ct = default)
    {
        var start = Domains.ToUrl(website);
        if (start is null) return new(null, [], "", [], false, false, [], "Ugyldig URL");

        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var texts = new List<string>();
        var visited = new List<string>();
        var queue = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? finalUrl = null;
        string? firstError = null;

        queue.Enqueue(start);
        seen.Add(start);

        while (queue.Count > 0 && visited.Count < maxPages)
        {
            var url = queue.Dequeue();
            var uri = new Uri(url);
            var robots = await GetRobotsAsync(uri, ct);
            if (!robots.IsAllowed(uri.PathAndQuery)) continue;

            string html;
            try
            {
                using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) { firstError ??= $"HTTP {(int)resp.StatusCode} på {url}"; continue; }
                var media = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (!media.Contains("html")) continue;
                html = await ReadLimitedAsync(resp, 1_500_000, ct);
                finalUrl ??= resp.RequestMessage?.RequestUri?.ToString();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                firstError ??= $"{ex.GetType().Name}: {ex.Message}";
                continue;
            }

            visited.Add(url);
            var doc = await _parser.ParseDocumentAsync(html, ct);

            // e-mails fra mailto-links + tekst
            foreach (var a in doc.QuerySelectorAll("a[href^='mailto:' i]"))
            {
                var href = a.GetAttribute("href")![7..].Split('?')[0];
                foreach (var e in EmailExtractor.Extract(Uri.UnescapeDataString(href))) emails.Add(e);
            }
            foreach (var e in EmailExtractor.Extract(html)) emails.Add(e);

            foreach (var junk in doc.QuerySelectorAll("script,style,noscript,svg,iframe")) junk.Remove();
            var bodyText = Text.Squash(doc.Body?.TextContent ?? "");
            var title = doc.Title ?? "";
            var meta = doc.QuerySelector("meta[name='description' i]")?.GetAttribute("content") ?? "";
            texts.Add($"[{uri.AbsolutePath}] {title}. {meta} {Text.Truncate(bodyText, 3500)}");

            // find relevante undersider på samme domæne (kun fra de første sider)
            if (visited.Count <= 2)
            {
                var baseHost = Domains.Normalize(finalUrl ?? start);
                var links = doc.QuerySelectorAll("a[href]")
                    .Select(a => (href: a.GetAttribute("href")!, text: (a.TextContent ?? "").Trim().ToLowerInvariant()))
                    .Select(l => (abs: Absolutize(uri, l.href), l.text))
                    .Where(l => l.abs is not null && Domains.Normalize(l.abs) == baseHost)
                    .Select(l => (abs: l.abs!, score: LinkScore(l.abs!, l.text)))
                    .Where(l => l.score > 0)
                    .OrderByDescending(l => l.score)
                    .Select(l => l.abs.Split('#')[0])
                    .Distinct()
                    .Take(10);
                foreach (var l in links)
                    if (seen.Add(l)) queue.Enqueue(l);
            }

            await Task.Delay(delayMs, ct);
        }

        var allText = string.Join("\n", texts);
        var tech = Tech.Where(t => t.rx.IsMatch(allText)).Select(t => t.label).ToList();
        var domain = Domains.Normalize(finalUrl ?? start);
        return new(
            finalUrl ?? start,
            EmailExtractor.Rank(emails, domain),
            Text.Truncate(allText, 12000),
            tech,
            ApprenticeRx().IsMatch(allText),
            NoUnsolicitedRx().IsMatch(allText),
            visited,
            visited.Count == 0 ? firstError ?? "Ingen sider kunne hentes" : null);
    }

    private static int LinkScore(string url, string linkText)
    {
        var u = url.ToLowerInvariant();
        if (Regex.IsMatch(u, @"\.(pdf|jpg|png|zip|docx?)($|\?)")) return 0;
        int s = 0;
        foreach (var k in InterestingLink)
        {
            if (u.Contains(k)) s += 2;
            if (linkText.Contains(k)) s += 1;
        }
        if (u.Contains("job") || u.Contains("karriere") || u.Contains("career") || u.Contains("elev")) s += 3;
        return s;
    }

    private static string? Absolutize(Uri baseUri, string href)
    {
        if (href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("tel:") || href.StartsWith("javascript:")) return null;
        return Uri.TryCreate(baseUri, href, out var abs) && abs.Scheme.StartsWith("http") ? abs.ToString() : null;
    }

    private async Task<Robots> GetRobotsAsync(Uri uri, CancellationToken ct)
    {
        var key = uri.GetLeftPart(UriPartial.Authority);
        if (_robotsCache.TryGetValue(key, out var cached)) return cached;
        Robots robots = Robots.AllowAll;
        try
        {
            using var resp = await http.GetAsync(key + "/robots.txt", ct);
            if (resp.IsSuccessStatusCode)
                robots = Robots.Parse(await resp.Content.ReadAsStringAsync(ct), BotName);
        }
        catch { /* ingen robots.txt = alt tilladt */ }
        _robotsCache[key] = robots;
        return robots;
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buf, ct)) > 0 && ms.Length < maxBytes)
            ms.Write(buf, 0, read);
        var charset = resp.Content.Headers.ContentType?.CharSet;
        var enc = System.Text.Encoding.UTF8;
        try { if (!string.IsNullOrEmpty(charset)) enc = System.Text.Encoding.GetEncoding(charset.Trim('"')); } catch { }
        return enc.GetString(ms.ToArray());
    }
}
