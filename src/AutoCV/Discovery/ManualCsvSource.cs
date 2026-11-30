using AutoCV.Data;

namespace AutoCV.Discovery;

/// <summary>
/// Dine egne virksomheder: én pr. linje i data/manual_leads.csv
/// Format (semikolon): navn;hjemmeside;email(valgfri);postnr(valgfri);by(valgfri)
/// </summary>
public sealed class ManualCsvSource(string path) : ILeadSource
{
    public string Name => "manual";
    public string Description => $"Egne virksomheder fra {Path.GetFileName(path)}";

    public async Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "# navn;hjemmeside;email;postnr;by\n# Eksempel: Firma ApS;firma.dk;job@firma.dk;2635;Ishøj\n", ct);
            log($"Oprettede {path}. Tilføj dine egne virksomheder der.");
            return [];
        }

        var list = new List<Company>();
        foreach (var raw in await File.ReadAllLinesAsync(path, ct))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var p = line.Split(';').Select(s => s.Trim()).ToArray();
            if (p.Length < 2 || p[0].Length == 0) continue;
            list.Add(new Company
            {
                Name = p[0],
                Website = p[1].Length > 0 ? p[1] : null,
                SourceContactEmail = p.Length > 2 && p[2].Contains('@') ? p[2].ToLowerInvariant() : null,
                PostalCode = p.Length > 3 && p[3].Length > 0 ? p[3] : null,
                City = p.Length > 4 && p[4].Length > 0 ? p[4] : null,
                Source = Name,
            });
        }
        log($"Læste {list.Count} virksomheder fra {Path.GetFileName(path)}");
        return list;
    }
}
