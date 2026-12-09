using System.Text.RegularExpressions;
using AutoCV.Data;

namespace AutoCV.Discovery;

/// <summary>Hvilken slags jobopslag det er. Afgør om AutoCV søger det, og hvordan ansøgningen vinkles.</summary>
public enum PostingKind
{
    /// <summary>Ikke IT, en senior-/lederstilling eller en stilling for universitetsstuderende: søges ikke.</summary>
    None,
    /// <summary>Elev/lærling i programmering eller udvikling: elevens eget speciale.</summary>
    ProgrammingApprentice,
    /// <summary>Elev/lærling i anden IT (infrastruktur, IT-supporter …): eleven er åben for at skifte speciale.</summary>
    OtherItApprentice,
    /// <summary>Almindeligt IT-job, også fuldtid: eleven søger det ærligt som datatekniker-elev i 3. år.</summary>
    ItJob,
}

/// <summary>
/// Sorterer jobopslag ud fra titlen. Alt inden for IT søges (ikke kun programmering), men ikke stillinger,
/// eleven ikke kan få: senior/leder/arkitekt og stillinger, der kræver, at man læser på universitetet.
/// </summary>
public static partial class ItJobs
{
    // "IT-elev", "IT-supportelev", "Elevplads", "Lærlinge" ("salgselev" er også elev, men falder fra, fordi titlen ikke er IT).
    // Ikke "relevant": "elev" skal stå sidst i ordet eller følges af en elev-endelse.
    [GeneratedRegex(@"elev(er|en|erne|plads|pladser|stilling)?\b|lærling|laerling|apprentice", RegexOptions.IgnoreCase)]
    private static partial Regex ApprenticeRx();

    // Titler med et IT-ord, som ikke er IT-arbejde
    [GeneratedRegex(@"forretningsudvikl|business develop|\bsalg|\bsales|finance|økonomi|regnskab|bogholder|elektriker", RegexOptions.IgnoreCase)]
    private static partial Regex NotItRx();

    [GeneratedRegex(@"datatekniker|programm|udvikl|developer|software|\bkode", RegexOptions.IgnoreCase)]
    private static partial Regex ProgrammingRx();

    [GeneratedRegex(@"infrastruktur|supporter|support\b|netværk|network|helpdesk|service\s?desk|\bdrift", RegexOptions.IgnoreCase)]
    private static partial Regex OtherItRx();

    // "IT" skal stå med store bogstaver alene, så engelske titler med "it" ikke tæller. "it-supporter" tæller altid.
    [GeneratedRegex(@"(?-i:\bIT\b)|\bit-|\bikt\b|datatekniker|programm|udvikler|developer|software|helpdesk|service\s?desk|supporter|teknisk support|technical support|\b(1st|2nd|first|second)[- ]line\b|systemadministrat|sysadmin|netværk|network engineer|devops|\bcloud\b|azure|\baws\b|data\s?(analytiker|analyst|ingeniør|engineer|scientist)|database|\bsql\b|\btester\b|testautomat|\bqa\b|cyber|informationssikkerhed|information security|frontend|front-end|backend|back-end|full\s?stack|sharepoint|power\s?(bi|platform)|dynamics 365|\berp\b", RegexOptions.IgnoreCase)]
    private static partial Regex ItRx();

    // Kræver erfaring eller ekspertise, som en elev ikke har
    [GeneratedRegex(@"\bsenior|\blead\b|leder\b|chef\b|head of|direktør|director|\bmanager\b|arkitekt|architect|principal|ekspert|expert|specialist|erfar(en|ne)\b|experienced|\bCTO\b|\bCIO\b|\bCISO\b|\bpartner\b|staff engineer", RegexOptions.IgnoreCase)]
    private static partial Regex SeniorRx();

    // Kræver indskrivning på eller en grad fra en videregående uddannelse
    [GeneratedRegex(@"studentermedhjælp|studentermedarbejder|student assistant|student worker|\bph\.?\s?d|postdoc|praktikant|internship|\bintern\b|graduate|ingeniør|data scientist|adjunkt|lektor|professor", RegexOptions.IgnoreCase)]
    private static partial Regex UniversityRx();

    [GeneratedRegex(@"^Type:\s*(.+)$", RegexOptions.Multiline)]
    private static partial Regex TypeLineRx();

    [GeneratedRegex(@"^Titel:\s*(.+)$", RegexOptions.Multiline)]
    private static partial Regex TitleLineRx();

    /// <summary>Opslagets titel fra "Titel:"-linjen i JobAdText, eller null.</summary>
    public static string? TitleOf(Company c) =>
        c.JobAdText is { } t && TitleLineRx().Match(t) is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    /// <summary>
    /// Slags opslag ud fra titlen. isApprenticeship: kilden (fx Claude, der læser en jobagent-mail) ved, at det er en
    /// elevplads, selv om titlen ikke siger det.
    /// </summary>
    public static PostingKind Classify(string title, bool isApprenticeship = false)
    {
        if (string.IsNullOrWhiteSpace(title) || !ItRx().IsMatch(title) || NotItRx().IsMatch(title)) return PostingKind.None;
        if (SeniorRx().IsMatch(title) || UniversityRx().IsMatch(title)) return PostingKind.None;
        if (!isApprenticeship && !ApprenticeRx().IsMatch(title)) return PostingKind.ItJob;
        return ProgrammingRx().IsMatch(title) && !OtherItRx().IsMatch(title)
            ? PostingKind.ProgrammingApprentice
            : PostingKind.OtherItApprentice;
    }

    public static string Label(PostingKind kind) => kind switch
    {
        PostingKind.ProgrammingApprentice => "Elev/lærling i programmering",
        PostingKind.OtherItApprentice => "Elev/lærling i IT (ikke programmering)",
        PostingKind.ItJob => "IT-job (ikke en elevplads)",
        _ => "Andet",
    };

    /// <summary>Elevpladser i eget speciale først, så andre elevpladser, så almindelige job.</summary>
    public static int Rank(PostingKind kind) => kind switch
    {
        PostingKind.ProgrammingApprentice => 3,
        PostingKind.OtherItApprentice => 2,
        PostingKind.ItJob => 1,
        _ => 0,
    };

    /// <summary>Opslagets tekst, som den gemmes på virksomheden. Linjerne "Titel:" og "Type:" læses igen af <see cref="KindOf"/>.</summary>
    public static string AdText(string title, PostingKind kind, string? area, string? details) =>
        $"Titel: {title}\nType: {Label(kind)}\nOmråde: {area}\n{details}".TrimEnd();

    /// <summary>
    /// Slags opslag for en virksomhed: "Type:"-linjen fra opdagelsen, ellers titlen. Et opslag fra lærepladsen.dk er
    /// altid en elevplads i programmering. Ellers None (fx et opslag sat op i hånden med webform).
    /// </summary>
    public static PostingKind KindOf(Company c)
    {
        if (string.IsNullOrWhiteSpace(c.JobAdText)) return PostingKind.None;
        if (TypeLineRx().Match(c.JobAdText) is { Success: true } t)
            foreach (var kind in Enum.GetValues<PostingKind>())
                if (Label(kind) == t.Groups[1].Value.Trim()) return kind;
        if (TitleLineRx().Match(c.JobAdText) is { Success: true } title) return Classify(title.Groups[1].Value.Trim());
        return c.Source == "laerepladsen" ? PostingKind.ProgrammingApprentice : PostingKind.None;
    }

    /// <summary>
    /// Rekrutteringssystemer (ATS) og jobsider, som et opslag kan pege videre til. Deres domæne er ikke virksomhedens,
    /// så det må aldrig blive gemt som virksomhedens hjemmeside: så ville to firmaer på samme system ligne dubletter.
    /// </summary>
    private static readonly string[] AtsDomains =
    [
        "emply.com", "emply.net", "hr-manager.net", "talent-soft.com", "myworkdayjobs.com", "workday.com", "teamtailor.com",
        "recruitee.com", "breezy.hr", "bamboohr.com", "jobylon.com", "greenhouse.io", "lever.co", "smartrecruiters.com",
        "successfactors.com", "successfactors.eu", "varbi.com", "hr-on.com", "personio.com", "personio.de", "recman.no",
        "thehub.io", "linkedin.com", "jobnet.dk", "jobindex.dk", "it-jobbank.dk", "ofir.dk", "graduateland.com",
        "jobteaser.com", "indeed.com", "glassdoor.com", "candidate.hr-manager.net", "easycruit.com", "webcruiter.com",
        "jobs.dk", "stepstone.dk", "careers-page.com", "zohorecruit.com", "workable.com", "pinpointhq.com",
        "mindkey-app.com", "reqruiting.com", "oraclecloud.com", "taleo.net",
    ];

    public static bool IsAtsHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().ToLowerInvariant();
        return AtsDomains.Any(d => h == d || h.EndsWith("." + d));
    }

    /// <summary>
    /// Et opslag søges via opslagets egen side (knappen "Søg"), medmindre opslaget selv nævner en e-mail at sende til.
    /// At skrive til info@ eller en gammel kontakt (fx dtu@dtu.dk) giver ofte svaret "vi tager kun imod via vores system".
    /// lærepladsen.dk-opslag har en kontakt-e-mail og søges på mail.
    /// </summary>
    public static bool ApplyViaPosting(Company c) =>
        c.ApplyUrl is null
        && c.JobAdUrl is { } url && url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
        && !url.Contains("laerepladsen.dk", StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrWhiteSpace(c.SourceContactEmail)
            || c.JobAdText?.Contains(c.SourceContactEmail, StringComparison.OrdinalIgnoreCase) != true);
}
