namespace AutoCV.Discovery;

/// <summary>Byer og bydele i Region Hovedstaden (uden Bornholm) og Region Sjælland, til at filtrere jobopslag på område.</summary>
public static class Area
{
    private static readonly string[] Places =
    [
        // København + bydele
        "københavn", "kobenhavn", "copenhagen", "storkøbenhavn", "hovedstaden", "sjælland", "indre by", "østerbro", "nørrebro", "vesterbro",
        "amager", "ørestad", "sydhavn", "nordhavn", "valby", "vanløse", "brønshøj", "bispebjerg", "nordvest", "islands brygge", "christianshavn",
        "frederiksberg", "kastrup", "tårnby", "dragør", "hellerup", "gentofte", "charlottenlund", "klampenborg", "ordrup", "søborg", "gladsaxe",
        "bagsværd", "buddinge", "herlev", "lyngby", "kgs. lyngby", "kongens lyngby", "virum", "holte", "nærum", "rudersdal", "birkerød",
        "ballerup", "skovlunde", "måløv", "smørum", "glostrup", "brøndby", "hvidovre", "rødovre", "albertslund", "taastrup", "høje-taastrup",
        "hedehusene", "ishøj", "vallensbæk", "farum", "værløse", "furesø", "allerød", "lillerød", "hørsholm", "rungsted", "kokkedal",
        "fredensborg", "nivå", "humlebæk", "espergærde", "helsingør", "hillerød", "frederikssund", "frederiksværk", "halsnæs", "hundested",
        "gilleleje", "græsted", "helsinge", "gribskov", "egedal", "ølstykke", "stenløse", "slangerup",
        // Region Sjælland
        "roskilde", "køge", "greve", "hundige", "karlslunde", "solrød", "lejre", "hvalsø", "jyllinge", "holbæk", "ringsted", "sorø",
        "slagelse", "korsør", "skælskør", "næstved", "kalundborg", "vordingborg", "præstø", "stege", "faxe", "haslev", "stevns", "store heddinge",
        "odsherred", "nykøbing sj", "asnæs", "guldborgsund", "nykøbing f", "lolland", "nakskov", "maribo", "glumsø", "borup", "viby sj",
    ];

    /// <summary>Sand hvis områdeteksten nævner et sted i Hovedstaden/Sjælland. Tom tekst = ukendt = sand.</summary>
    public static bool Matches(string? areaText)
    {
        if (string.IsNullOrWhiteSpace(areaText)) return true;
        var a = areaText.ToLowerInvariant();
        return Places.Any(p => a.Contains(p));
    }
}
