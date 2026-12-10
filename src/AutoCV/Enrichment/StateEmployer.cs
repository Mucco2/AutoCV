using System.Text.RegularExpressions;
using AutoCV.Data;

namespace AutoCV.Enrichment;

/// <summary>
/// Statslige arbejdsgivere (styrelser, ministerier, Forsvaret, politiet, domstolene, universiteter) må som regel kun
/// ansætte via et stillingsopslag. En uopfordret ansøgning bliver derfor afvist, uanset hvor god den er,
/// og pengene til at skrive den er spildt. Svar på et opslag (JobAdUrl) er stadig fint.
/// Kommuner og regioner er ikke omfattet af statens regler for stillingsopslag og tæller ikke med her.
/// </summary>
public static partial class StateEmployer
{
    public const string Note = "Statslig arbejdsgiver: ansætter kun via stillingsopslag, så der skrives ingen uopfordret ansøgning";

    // "bestyrelse" er ikke en styrelse, "Politikens" er ikke politiet, og et universitetshospital hører under regionen.
    [GeneratedRegex(@"(?<!be)styrelse|ministeri|\bstatens\b|\bforsvar(et|ets|s)|flådestation|flyvestation|kaserne|hjemmeværn|\b(rigs)?politi(et|ets)?\b|domstol|rigsarkiv|universitet(et)?\b|danmarks statistik|skatteforvaltning|rigsrevision|\b(data|arbejds|finans)tilsyn(et)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NameRx();

    // Universiteterne står tit med forkortede navne på lærepladsen.dk (forkortelse, afdeling og by), så domænet er det sikre tegn
    private static readonly string[] StateDomains = ["mil.dk", "forsvaret.dk", "politi.dk", "domstol.dk", "ft.dk",
        "ku.dk", "dtu.dk", "au.dk", "sdu.dk", "aau.dk", "ruc.dk", "cbs.dk", "itu.dk",
        // statslige myndigheder uden "styrelse" i navnet
        "dst.dk", "dmi.dk", "skat.dk", "sktst.dk", "ufst.dk"];

    public static bool IsMatch(Company c) =>
        NameRx().IsMatch(c.Name)
        || (c.Domain is { } d && StateDomains.Any(s => d.Equals(s, StringComparison.OrdinalIgnoreCase) || d.EndsWith("." + s, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Kun uopfordrede ansøgninger springes over. Et opslag hos en styrelse kan stadig besvares.</summary>
    public static bool SkipUnsolicited(Company c) => c.JobAdUrl is null && IsMatch(c);
}
