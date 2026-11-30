using System.Globalization;
using System.Text.Json;
using AutoCV.Data;

namespace AutoCV.Discovery;

/// <summary>
/// lærepladsen.dk (STIL): alle virksomheder, der er GODKENDT som lærested for
/// "Datatekniker med speciale i programmering", via sitets offentlige søge-API (samme data som den offentlige Excel-eksport).
/// Det er førsteprioritet: de må tage dig, og de fleste har ledige godkendte pladser.
/// </summary>
public sealed class LaerepladsenSource(HttpClient http) : ILeadSource
{
    public string Name => "laerepladsen";
    public string Description => "lærepladsen.dk: godkendte læresteder for datatekniker (programmering) i Hovedstaden og Sjælland";

    public const string Uddannelse = "Data- og kommunikationsuddannelsen";
    public const string Speciale = "Datatekniker med speciale i programmering";

    // Én cirkel på 120 km omkring Ringsted dækker hele Sjælland + øerne; regionsfeltet filtrerer resten fra.
    private const double Lat = 55.4393, Lng = 11.7898;
    private const int RadiusKm = 120;

    private static readonly HashSet<string> Regions = ["Region Hovedstaden", "Region Sjælland"];

    public async Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct)
    {
        var result = new List<Company>();
        int page = 1, totalPages = 1, outside = 0;
        do
        {
            var url = $"https://sr.laerepladsen.dk/api/soeg-opslag/{page}/{Uri.EscapeDataString(Uddannelse)}/{Uri.EscapeDataString(Speciale)}" +
                      $"?fritekst=&aftaleFilter=alle&medarbejdereFilter=alle&latitude={Lat.ToString(CultureInfo.InvariantCulture)}&longitude={Lng.ToString(CultureInfo.InvariantCulture)}&afstand={RadiusKm}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Clear();
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                log($"  ! lærepladsen.dk side {page}: HTTP {(int)resp.StatusCode}");
                break;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (!root.TryGetProperty("laeresteder", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                log("  ! lærepladsen.dk har ændret format (feltet 'laeresteder' mangler). Brug Excel-eksporten og manual_leads.csv i stedet.");
                break;
            }
            if (page == 1 && root.TryGetProperty("antalSider", out var ts)) totalPages = ts.GetInt32();

            foreach (var item in list.EnumerateArray())
            {
                var c = Map(item);
                if (c is null) continue;
                if (!Regions.Contains(Str(item, "region") ?? "") || (Str(item, "kommune") ?? "").Contains("Bornholm")) { outside++; continue; }
                result.Add(c);
            }
            if (page % 5 == 0) log($"  lærepladsen.dk: side {page}/{totalPages} ({result.Count} i området indtil nu)");
            page++;
            await Task.Delay(1200, ct); // høflig over for en offentlig tjeneste
        } while (page <= totalPages);

        log($"lærepladsen.dk: {result.Count} godkendte læresteder i Hovedstaden/Sjælland ({outside} uden for området sprunget over). " +
            $"{result.Count(c => c.NoUnsolicited)} frabeder sig uopfordrede ansøgninger.");
        return result;
    }

    public static Company? Map(JsonElement item)
    {
        var name = Str(item, "navn");
        if (string.IsNullOrWhiteSpace(name)) return null;

        // Find godkendelsen for netop programmering
        JsonElement? godk = null;
        if (item.TryGetProperty("godkendelser", out var gs) && gs.ValueKind == JsonValueKind.Array)
            foreach (var g in gs.EnumerateArray())
                if (g.TryGetProperty("speciale", out var sp) && Str(sp, "navn") == Speciale && (!g.TryGetProperty("aktiv", out var akt) || akt.ValueKind != JsonValueKind.False))
                { godk = g; break; }

        int places = 0, inProgress = 0, historic = 0;
        string? nextExpiry = null;
        bool declines = false;
        if (godk is { } gg)
        {
            places = Int(gg, "antalPladser");
            inProgress = Int(gg, "antalEleverIgang");
            historic = Int(gg, "antalEleverHistorisk");
            nextExpiry = Str(gg, "naesteUdloeb");
            if (Str(gg, "oenskerIkkeEleverDato") is { } until && DateOnly.TryParse(until, CultureInfo.InvariantCulture, out var d))
                declines = d >= DateOnly.FromDateTime(DateTime.Today);
        }

        var signal = $"lærepladsen.dk: godkendt lærested for datatekniker (programmering)";
        if (places > 0) signal += $", {places} godkendte pladser";
        signal += $", {inProgress} lærling(e) i gang";
        signal += historic > 0 ? $", har haft {historic} programmeringslærling(e) de seneste år" : ", ingen programmeringslærlinge de seneste 5 år";
        if (nextExpiry is not null) signal += $", næste aftale udløber {nextExpiry}";

        var adresse = Str(item, "adresse")?.Split('\n').FirstOrDefault();
        var email = Str(item, "email")?.Trim().ToLowerInvariant();

        // Opslag (læreplads-stillinger): formatet er udokumenteret, så al tekst i opslaget samles generisk
        string? adText = null;
        if (item.TryGetProperty("opslag", out var opslag) && opslag.ValueKind == JsonValueKind.Array && opslag.GetArrayLength() > 0)
            adText = "Opslag på lærepladsen.dk:\n" + string.Join("\n", opslag.EnumerateArray().SelectMany(Flatten).Distinct().Take(80));

        return new Company
        {
            Name = name.Trim(),
            Cvr = Str(item, "cvr"),
            Pnr = Str(item, "pnr"),
            Address = adresse,
            PostalCode = Str(item, "postnummer"),
            City = Str(item, "kommune"),
            Phone = Str(item, "telefon"),
            SourceContactEmail = string.IsNullOrWhiteSpace(email) ? null : email,
            EmployeesInterval = Str(item, "antalAnsatte"),
            IndustryCode = item.TryGetProperty("brancher", out var br) && br.ValueKind == JsonValueKind.Array && br.GetArrayLength() > 0 ? Str(br[0], "kode") : null,
            ApprovedTrainingPlace = godk is not null,
            NoUnsolicited = declines,
            HiringSignal = signal,
            Source = "laerepladsen",
            SourceUrl = "https://www.laerepladsen.dk",
            JobAdUrl = adText is null ? null : "https://www.laerepladsen.dk",
            JobAdText = adText is null ? null : Util.Text.Truncate(adText, 6000),
        };
    }

    /// <summary>Alle tekstværdier i et JSON-objekt (længere end et par tegn), til opslag med ukendt format.</summary>
    public static IEnumerable<string> Flatten(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().SelectMany(p => Flatten(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().SelectMany(Flatten),
        JsonValueKind.String when e.GetString() is { Length: > 3 } s && !Guid.TryParse(s, out _) => [s.Trim()],
        _ => [],
    };

    private static string? Str(JsonElement e, string prop) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.ToString(), _ => null }
            : null;

    private static int Int(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
}
