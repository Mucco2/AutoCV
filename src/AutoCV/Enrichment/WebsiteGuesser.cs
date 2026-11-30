using System.Text.RegularExpressions;
using AutoCV.Util;

namespace AutoCV.Enrichment;

/// <summary>
/// Finder en virksomheds hjemmeside ud fra navnet, når kilden ikke har én:
/// prøver navn.dk / navn.com osv. og godtager kun siden, hvis firmanavnet faktisk står på den.
/// </summary>
public sealed class WebsiteGuesser(HttpClient http)
{
    public static IEnumerable<string> Candidates(string companyName)
    {
        var name = companyName.ToLowerInvariant();
        name = Regex.Replace(name, @"\b(a/s|aps|ivs|i/s|k/s|p/s|a\.m\.b\.a\.|amba|holding|danmark|denmark|group|gruppen)\b", " ");
        name = name.Replace("æ", "ae").Replace("ø", "oe").Replace("å", "aa").Replace("&", " og ");
        var words = Regex.Matches(name, "[a-z0-9]+").Select(m => m.Value).Where(w => w.Length > 0).ToList();
        if (words.Count == 0) yield break;

        var joined = string.Concat(words);
        var dashed = string.Join("-", words);
        var seen = new HashSet<string>();
        foreach (var stem in new[] { joined, dashed, words[0] }.Where(s => s.Length >= 3))
            foreach (var tld in new[] { ".dk", ".com", ".io", ".net" })
            {
                // ét ord alene kun med .dk (ellers alt for mange falske træffere)
                if (stem == words[0] && words.Count > 1 && tld != ".dk") continue;
                var d = stem + tld;
                if (seen.Add(d)) yield return d;
            }
    }

    public async Task<string?> GuessAsync(string companyName, CancellationToken ct)
    {
        var key = Names.Key(companyName);
        if (key.Length < 3) return null;
        foreach (var domain in Candidates(companyName))
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                using var resp = await http.GetAsync("https://" + domain, cts.Token);
                if (!resp.IsSuccessStatusCode) continue;
                var html = await resp.Content.ReadAsStringAsync(cts.Token);
                var head = html.Length > 200_000 ? html[..200_000] : html;
                var finalHost = resp.RequestMessage?.RequestUri?.Host ?? domain;
                // Navnet skal stå på siden, og en ikke-.dk-side skal ligne en dansk virksomhed (ellers er det tit et andet firma)
                var pageKey = Names.Key(head);
                var stem = domain.Split('.')[0];
                bool nameOnPage = pageKey.Contains(key)
                    // "HARIBO PRODUKTION A/S" på haribo.dk: første ord er langt og unikt nok
                    || (stem.Length >= 5 && !stem.Contains('-') && key.StartsWith(stem) && pageKey.Contains(stem));
                if (nameOnPage && (finalHost.EndsWith(".dk") || LooksDanish(head)))
                    return resp.RequestMessage?.RequestUri?.GetLeftPart(UriPartial.Authority) ?? "https://" + domain;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { /* næste kandidat */ }
        }
        return null;
    }

    public static bool LooksDanish(string html) =>
        Regex.IsMatch(html, @"lang=[""']da|\bCVR\b|\bDanmark\b|\bDenmark\b|\bKøbenhavn\b|\bCopenhagen\b|\bApS\b|\bA/S\b|\+45\s?\d", RegexOptions.IgnoreCase);
}
