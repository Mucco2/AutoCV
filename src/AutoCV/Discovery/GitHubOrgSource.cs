using System.Net.Http.Headers;
using System.Text.Json;
using AutoCV.Data;

namespace AutoCV.Discovery;

/// <summary>
/// GitHub-organisationer med lokation i Storkøbenhavn/Sjælland via GitHubs officielle API.
/// Det er virksomheder der beviseligt koder; vi tæller C#-repos som signal og bruger deres hjemmeside (blog-feltet).
/// Kræver et GitHub-token (GITHUB_TOKEN eller GitHub:Token), fordi API'et ellers kun tillader 60 kald i timen.
/// </summary>
public sealed class GitHubOrgSource(HttpClient http, string? token) : ILeadSource
{
    public string Name => "github";
    public string Description => "GitHub-organisationer i København og på Sjælland (officielt API, tæller C#-repos)";

    private static readonly string[] Locations =
    [
        "Copenhagen", "København", "Kobenhavn", "Frederiksberg", "Lyngby", "Hellerup", "Ballerup", "Glostrup", "Herlev",
        "Taastrup", "Roskilde", "Køge", "Hillerød", "Holbæk", "Næstved", "Slagelse", "Ringsted", "Helsingør", "Birkerød", "Søborg",
    ];

    private static readonly string[] NotCompanies = ["university", "universitet", "dtu", "meetup", "community", "student", "hackathon", "school", "skole", "gymnasium", "club", "klub", "foundation"];

    public async Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            log("GitHub-kilden kræver et token (miljøvariabel GITHUB_TOKEN). Springer over.");
            return [];
        }

        var logins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var loc in Locations)
        {
            for (int page = 1; page <= 3; page++)
            {
                var q = Uri.EscapeDataString($"type:org location:\"{loc}\" repos:>1");
                using var doc = await GetJsonAsync($"https://api.github.com/search/users?q={q}&per_page=100&page={page}", ct);
                if (doc is null) break;
                var items = doc.RootElement.GetProperty("items");
                foreach (var it in items.EnumerateArray()) logins.Add(it.GetProperty("login").GetString()!);
                if (items.GetArrayLength() < 100) break;
                await Task.Delay(2200, ct); // søge-API: maks. 30 kald/minut
            }
            await Task.Delay(2200, ct);
        }
        log($"  GitHub: {logins.Count} organisationer fundet – henter detaljer …");

        var result = new List<Company>();
        foreach (var login in logins)
        {
            using var org = await GetJsonAsync($"https://api.github.com/users/{login}", ct);
            if (org is null) continue;
            var o = org.RootElement;
            var name = Str(o, "name") ?? login;
            var blog = Str(o, "blog");
            var location = Str(o, "location");
            if (string.IsNullOrWhiteSpace(blog) || blog.Contains("github.io") || blog.Contains("github.com")) continue; // ingen firma-hjemmeside
            if (!Area.Matches(location)) continue;
            var lower = (name + " " + Str(o, "description")).ToLowerInvariant();
            if (NotCompanies.Any(lower.Contains)) continue;

            // Sprog i de seneste repos
            int csharp = 0, total = 0;
            using (var repos = await GetJsonAsync($"https://api.github.com/orgs/{login}/repos?sort=pushed&per_page=30", ct))
            {
                if (repos is not null)
                    foreach (var r in repos.RootElement.EnumerateArray())
                    {
                        total++;
                        if (Str(r, "language") is "C#") csharp++;
                    }
            }

            result.Add(new Company
            {
                Name = name.Trim(),
                Website = blog.StartsWith("http") ? blog : "https://" + blog,
                City = location,
                SourceContactEmail = Str(o, "email"),
                HiringSignal = csharp > 0
                    ? $"GitHub: organisationen {login} har {csharp} C#-repos blandt de {total} senest opdaterede"
                    : $"GitHub: organisationen {login} har {total} offentlige repos",
                Source = Name,
                SourceUrl = $"https://github.com/{login}",
            });
            await Task.Delay(250, ct);
        }
        log($"GitHub: {result.Count} virksomheder med hjemmeside i området ({result.Count(c => c.HiringSignal!.Contains("C#"))} med C#-repos)");
        return result;
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Clear();
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
    }

    private static string? Str(JsonElement e, string p) =>
        e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
}
