using System.Text.RegularExpressions;
using AutoCV.Data;

namespace AutoCV.Enrichment;

/// <summary>
/// Statslige arbejdsgivere (styrelser, ministerier, Forsvaret, politiet, domstolene, universiteter) må som regel kun
/// ansætte via et stillingsopslag. En uopfordret ansøgning bliver derfor afvist, uanset hvor god den er,
/// og pengene til at skrive den er spildt. Svar på et opslag (JobAdUrl) er stadig fint.
/// Kommuner og regioner gør det samme i praksis: Albertslund ("forpligtet til at slå alle vores ledige stillinger op"),
/// Vallensbæk og Københavns Kommune har alle afvist uopfordrede ansøgninger. De springes derfor også over.
/// </summary>
public static partial class StateEmployer
{
    public const string Note = "Statslig arbejdsgiver: ansætter kun via stillingsopslag, så der skrives ingen uopfordret ansøgning";
    public const string MunicipalNote = "Kommune eller region: ansætter kun via stillingsopslag, så der skrives ingen uopfordret ansøgning";

    /// <summary>Den note, en virksomhed får, når den springes over her (null, hvis den ikke springes over).</summary>
    public static string? NoteFor(Company c) => IsMatch(c) ? Note : IsMunicipal(c) ? MunicipalNote : null;

    /// <summary>Sprunget over her alene fordi den kun ansætter via opslag, så et nyt opslag giver den en chance igen.</summary>
    public static bool IsSkipNote(string? note) => note is Note or MunicipalNote;

    // "Kommunernes" (KL, SKI) og "KommuneKredit" er ikke en kommune; "Rådhuspladsens" er ikke et rådhus.
    [GeneratedRegex(@"\bkommune(n|s)?\b|\brådhus(et)?\b|^region\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MunicipalRx();

    // Københavns Kommunes forvaltninger hedder ikke "kommune" på lærepladsen.dk (fx "Koncernservice")
    private static readonly string[] MunicipalDomains = ["kk.dk", "regionh.dk", "regionsjaelland.dk"];

    public static bool IsMunicipal(Company c) =>
        MunicipalRx().IsMatch(c.Name)
        || (c.Domain is { } d && MunicipalDomains.Any(s => d.Equals(s, StringComparison.OrdinalIgnoreCase) || d.EndsWith("." + s, StringComparison.OrdinalIgnoreCase)));

    // "bestyrelse" er ikke en styrelse, "Politikens" er ikke politiet, og et universitetshospital hører under regionen.
    [GeneratedRegex(@"(?<!be)styrelse|ministeri|\bstatens\b|\bforsvar(et|ets|s)|flådestation|flyvestation|kaserne|hjemmeværn|\b(rigs)?politi(et|ets)?\b|domstol|rigsarkiv|universitet(et)?\b|danmarks statistik|skatteforvaltning|rigsrevision|\b(data|arbejds|finans)tilsyn(et)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NameRx();

    // Universiteterne står tit med forkortede navne på lærepladsen.dk (forkortelse, afdeling og by), så domænet er det sikre tegn
    private static readonly string[] StateDomains = ["mil.dk", "forsvaret.dk", "politi.dk", "domstol.dk", "ft.dk",
        "ku.dk", "dtu.dk", "au.dk", "sdu.dk", "aau.dk", "ruc.dk", "cbs.dk", "itu.dk",
        // statslige myndigheder uden "styrelse" i navnet
        "dst.dk", "dmi.dk", "skat.dk", "sktst.dk", "ufst.dk",
        // Det Kongelige Akademi (statslig uddannelsesinstitution, fx forskningscentret CITA)
        "kglakademi.dk", "kadk.dk", "royaldanishacademy.com"];

    public static bool IsMatch(Company c) =>
        NameRx().IsMatch(c.Name)
        || (c.Domain is { } d && StateDomains.Any(s => d.Equals(s, StringComparison.OrdinalIgnoreCase) || d.EndsWith("." + s, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Kun uopfordrede ansøgninger springes over. Et opslag hos en styrelse eller kommune kan stadig besvares.</summary>
    public static bool SkipUnsolicited(Company c) => c.JobAdUrl is null && NoteFor(c) is not null;
}
