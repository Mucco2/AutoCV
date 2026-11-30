using AutoCV.Data;

namespace AutoCV.Discovery;

public interface ILeadSource
{
    /// <summary>Kort navn, fx "laerepladsen", "cvr", "jobindex", "ai-search", "manual".</summary>
    string Name { get; }

    /// <summary>Kort beskrivelse til dashboardet.</summary>
    string Description { get; }

    Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct);
}

public static class Municipalities
{
    public static readonly string[] RegionHovedstaden =
    [
        "København", "Frederiksberg", "Albertslund", "Ballerup", "Brøndby", "Dragør", "Gentofte", "Gladsaxe", "Glostrup",
        "Herlev", "Hvidovre", "Høje-Taastrup", "Ishøj", "Lyngby-Taarbæk", "Rødovre", "Tårnby", "Vallensbæk", "Allerød",
        "Egedal", "Fredensborg", "Frederikssund", "Furesø", "Gribskov", "Halsnæs", "Helsingør", "Hillerød", "Hørsholm", "Rudersdal",
    ];

    public static readonly string[] RegionSjaelland =
    [
        "Greve", "Køge", "Lejre", "Roskilde", "Solrød", "Faxe", "Guldborgsund", "Holbæk", "Kalundborg", "Lolland",
        "Næstved", "Odsherred", "Ringsted", "Slagelse", "Sorø", "Stevns", "Vordingborg",
    ];

    /// <summary>Store kommuner får flere søgninger, fordi der er langt flere virksomheder.</summary>
    public static readonly HashSet<string> Large = ["København", "Frederiksberg", "Gentofte", "Gladsaxe", "Lyngby-Taarbæk", "Ballerup", "Roskilde", "Høje-Taastrup", "Rudersdal", "Hillerød", "Køge", "Glostrup"];

    public static IEnumerable<string> All => RegionHovedstaden.Concat(RegionSjaelland);
}
