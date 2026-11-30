using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AutoCV.Data;

namespace AutoCV.Discovery;

public sealed class CvrOptions
{
    /// <summary>Brugernavn/kodeord til CVR system-til-system (gratis: skriv til cvrselvbetjening@erst.dk).</summary>
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string Endpoint { get; set; } = "http://distribution.virk.dk/cvr-permanent/virksomhed/_search";

    /// <summary>
    /// Branchekoder (uden punktum). DB25 (fra 2025): 621000 Computerprogrammering, 622000 IT-konsulentbistand,
    /// 629000 Andre IT-serviceaktiviteter, 631000 IT-infrastruktur/hosting, 582900 Anden udgivelse af software.
    /// DB07-koderne er med for en sikkerheds skyld.
    /// </summary>
    public List<string> IndustryCodes { get; set; } = ["621000", "622000", "629000", "631000", "582900", "620100", "620200", "620900", "631100", "582900"];

    /// <summary>Kommunekoder: Region Hovedstaden (uden Bornholm) + Region Sjælland.</summary>
    public List<int> MunicipalityCodes { get; set; } =
    [
        101, 147, 151, 153, 155, 157, 159, 161, 163, 165, 167, 169, 173, 175, 183, 185, 187, 190, 201, 210, 217, 219, 223, 230, 240, 250, 260, 270,
        253, 259, 265, 269, 306, 316, 320, 326, 329, 330, 336, 340, 350, 360, 370, 376, 390,
    ];

    /// <summary>Mindste antal ansatte. Enkeltmandsfirmaer kan sjældent tage en lærling.</summary>
    public int MinEmployees { get; set; } = 3;

    public bool SkipAdProtected { get; set; } = false;
}

/// <summary>
/// CVR via Erhvervsstyrelsens Elasticsearch-distribution: alle aktive IT-virksomheder i området,
/// med e-mail/hjemmeside/telefon når de ikke er hemmelige.
/// </summary>
public sealed class CvrElasticSource(HttpClient http, CvrOptions opts) : ILeadSource
{
    public string Name => "cvr";
    public string Description => "CVR-registret: aktive IT-virksomheder (branchekode) i Hovedstaden og Sjælland";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(opts.Username) && !string.IsNullOrWhiteSpace(opts.Password);

    public async Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct)
    {
        if (!IsConfigured)
        {
            log("CVR er ikke sat op endnu: skriv til cvrselvbetjening@erst.dk og bed om gratis adgang til 'CVR system-til-system' (se README).");
            return [];
        }

        var result = new List<Company>();
        var auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{opts.Username}:{opts.Password}")));
        object[]? searchAfter = null;
        int page = 0, skippedSmall = 0, skippedProtected = 0;

        while (true)
        {
            var body = BuildQuery(searchAfter);
            using var req = new HttpRequestMessage(HttpMethod.Post, opts.Endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = auth;
            using var resp = await http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                log($"CVR-fejl HTTP {(int)resp.StatusCode}: {Util.Text.Truncate(json, 300)}");
                break;
            }

            using var doc = JsonDocument.Parse(json);
            var hits = doc.RootElement.GetProperty("hits").GetProperty("hits");
            if (hits.GetArrayLength() == 0) break;

            foreach (var hit in hits.EnumerateArray())
            {
                if (!hit.TryGetProperty("_source", out var src) || !src.TryGetProperty("Vrvirksomhed", out var v)) continue;
                var c = Map(v);
                if (c is null) continue;
                if (opts.SkipAdProtected && c.AdProtected) { skippedProtected++; continue; }
                if (MinEmployeesFromInterval(c.EmployeesInterval) is int min && min < opts.MinEmployees) { skippedSmall++; continue; }
                if (c.EmployeesInterval is null && opts.MinEmployees > 1) { skippedSmall++; continue; }
                result.Add(c);
            }

            var last = hits[hits.GetArrayLength() - 1];
            searchAfter = last.TryGetProperty("sort", out var sort) ? sort.EnumerateArray().Select(s => (object)s.ToString()).ToArray() : null;
            page++;
            log($"  CVR side {page}: {hits.GetArrayLength()} virksomheder (beholdt i alt {result.Count})");
            if (searchAfter is null || hits.GetArrayLength() < 500) break;
            await Task.Delay(1000, ct);
        }

        log($"CVR: {result.Count} virksomheder (sprunget over: {skippedSmall} for små/ukendt antal ansatte, {skippedProtected} reklamebeskyttede)");
        return result;
    }

    private object BuildQuery(object[]? searchAfter)
    {
        var branchFields = new[] { "nyesteHovedbranche", "nyesteBibranche1", "nyesteBibranche2", "nyesteBibranche3" };
        var q = new Dictionary<string, object>
        {
            ["size"] = 500,
            ["sort"] = new object[] { new Dictionary<string, string> { ["Vrvirksomhed.cvrNummer"] = "asc" } },
            ["_source"] = new[]
            {
                "Vrvirksomhed.cvrNummer", "Vrvirksomhed.reklamebeskyttet", "Vrvirksomhed.elektroniskPost", "Vrvirksomhed.hjemmeside",
                "Vrvirksomhed.telefonNummer", "Vrvirksomhed.virksomhedMetadata",
            },
            ["query"] = new Dictionary<string, object>
            {
                ["bool"] = new Dictionary<string, object>
                {
                    ["filter"] = new object[]
                    {
                        new { terms = new Dictionary<string, object> { ["Vrvirksomhed.virksomhedMetadata.nyesteBeliggenhedsadresse.kommune.kommuneKode"] = opts.MunicipalityCodes } },
                        new { terms = new Dictionary<string, object> { ["Vrvirksomhed.virksomhedMetadata.sammensatStatus"] = new[] { "Aktiv", "NORMAL" } } },
                    },
                    ["should"] = branchFields.Select(f => (object)new { terms = new Dictionary<string, object> { [$"Vrvirksomhed.virksomhedMetadata.{f}.branchekode"] = opts.IndustryCodes } }).ToArray(),
                    ["minimum_should_match"] = 1,
                },
            },
        };
        if (searchAfter is not null) q["search_after"] = searchAfter;
        return q;
    }

    public static Company? Map(JsonElement v)
    {
        var meta = v.TryGetProperty("virksomhedMetadata", out var m) ? m : default;
        var name = Str(meta, "nyesteNavn", "navn");
        if (string.IsNullOrWhiteSpace(name)) return null;

        var addr = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("nyesteBeliggenhedsadresse", out var a) ? a : default;
        var street = addr.ValueKind == JsonValueKind.Object ? $"{Str(addr, "vejnavn")} {Str(addr, "husnummerFra")}".Trim() : null;

        var employees = Str(meta, "nyesteErstMaanedsbeskaeftigelse", "intervalKodeAntalAnsatte")
                        ?? Str(meta, "nyesteKvartalsbeskaeftigelse", "intervalKodeAntalAnsatte")
                        ?? Str(meta, "nyesteAarsbeskaeftigelse", "intervalKodeAntalAnsatte");

        return new Company
        {
            Name = name!,
            Cvr = v.TryGetProperty("cvrNummer", out var cvr) ? cvr.ToString() : null,
            Address = street,
            PostalCode = Str(addr, "postnummer"),
            City = Str(addr, "postdistrikt"),
            Website = CurrentContact(v, "hjemmeside"),
            SourceContactEmail = CurrentContact(v, "elektroniskPost")?.ToLowerInvariant(),
            Phone = CurrentContact(v, "telefonNummer"),
            AdProtected = v.TryGetProperty("reklamebeskyttet", out var rb) && rb.ValueKind == JsonValueKind.True,
            EmployeesInterval = employees,
            IndustryCode = Str(meta, "nyesteHovedbranche", "branchekode"),
            Source = "cvr",
        };
    }

    /// <summary>"ANTAL_5_9" → 5</summary>
    public static int? MinEmployeesFromInterval(string? interval)
    {
        if (string.IsNullOrWhiteSpace(interval)) return null;
        var parts = interval.Split('_');
        return parts.Length >= 2 && int.TryParse(parts[1], out var n) ? n : null;
    }

    private static string? CurrentContact(JsonElement v, string field)
    {
        if (!v.TryGetProperty(field, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        string? best = null;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.TryGetProperty("hemmelig", out var h) && h.ValueKind == JsonValueKind.True) continue;
            var val = e.TryGetProperty("kontaktoplysning", out var k) ? k.GetString() : null;
            if (string.IsNullOrWhiteSpace(val)) continue;
            var open = !e.TryGetProperty("periode", out var p) || !p.TryGetProperty("gyldigTil", out var til) || til.ValueKind == JsonValueKind.Null;
            if (open) return val;
            best = val;
        }
        return best;
    }

    private static string? Str(JsonElement e, params string[] path)
    {
        var cur = e;
        foreach (var p in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(p, out var next)) return null;
            cur = next;
        }
        return cur.ValueKind switch
        {
            JsonValueKind.String => cur.GetString(),
            JsonValueKind.Number => cur.ToString(),
            _ => null,
        };
    }
}
