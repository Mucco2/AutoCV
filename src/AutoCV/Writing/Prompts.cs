using System.Text;
using System.Text.Json;
using AutoCV.Data;
using AutoCV.Util;

namespace AutoCV.Writing;

public static class Prompts
{
    public static string BuildSystemPrompt(string profileMarkdown, string guidelinesMarkdown, Documents.CvData? cv = null) =>
        BuildBasePrompt(profileMarkdown, guidelinesMarkdown) + (cv is null ? "" : BuildDocumentsPrompt(cv));

    private static string BuildDocumentsPrompt(Documents.CvData cv) => $"""


        ===== SKRÆDDERSYET CV OG ANSØGNING (vedhæftes som PDF) =====
        Ud over mailen laver du to dokumenter til netop denne virksomhed.
        Mailen (body) er 150–230 ord og skal kunne stå alene, hvis de ikke åbner vedhæftningerne:
        krog med et konkret fakta om virksomheden → hvem jeg er (uddannelse, hvor langt) → ét konkret projekt med et
        detaljeret, tjekbart resultat (fx antal tests, at noget er i drift, hvad det løser) koblet til deres behov →
        hvorfor netop dem → "jeg har vedhæftet mit CV og en ansøgning" → forslag om kort snak + opfølgning → signatur.

        cv (samme layout som altid; du vælger kun indhold):
        - headline: én linje (højst 90 tegn), der viser den side af mig, der passer til virksomheden,
          fx "Backend-udvikler i C#/.NET · Datatekniker-elev, programmering". Kun titler/teknologier fra profilen.
        - profile: 50–90 ord i første person. Samme fakta som profilen, men vinklet mod virksomheden (deres stack/domæne).
          Nævn ikke virksomhedens navn i CV'et. Slut med at jeg søger læreplads (ved et almindeligt jobopslag: stillingen,
          gerne som elev) og kan starte med det samme.
        - project_ids: de 3 mest relevante projekter i prioriteret rækkefølge. Vælg kun fra listen nedenfor.
        - highlight_skills: 3–6 kompetencer, der matcher virksomheden. Kun præcis som de står i listen nedenfor.

        letter (1 fyldig side, 340–480 ord i alt i afsnittene – der skal være kød på, men ingen fyld):
        - headline: en konkret overskrift (højst 110 tegn), fx "Datatekniker-elev med C#, SQL og Git, der gerne vil lære jeres systemer at kende". Ingen tankestreger.
        - sections (5), i denne rækkefølge:
          1) "Hvorfor {"{"}Firma{"}"}?" – 3–4 sætninger med mindst tre konkrete, tjekbare fakta om virksomheden fra deres data
             (produkter, kunder, branche, teknologi, værdier, lærlinge) og hvorfor netop det tiltaler mig.
          2) "Det kan jeg allerede" – 3–4 punkter, hver linje starter med "- ". Hvert punkt: hvad jeg byggede, hvordan
             (teknologi og arkitektur) og et konkret resultat eller tal fra profilen, koblet til noget virksomheden laver.
          3) "Det vil jeg gerne lære hos jer" – 2–3 sætninger om hvad jeg vil udvikle mig i hos netop dem (deres stack/domæne),
             og hvordan det passer med mit mål fra profilen. Ærligt og elev-agtigt, ikke selvsikkert.
          4) "Sådan er jeg at arbejde med" – 3–4 sætninger med konkrete beviser fra profilen (job, kunder, teamprojekter, overdragelse).
          5) "Det praktiske" – hvor langt jeg er i uddannelsen (fra profilen), at jeg kan starte med det samme, godkendelse/AUB efter reglerne i skrivestilen, og at jeg følger op.
        - Ingen hilsen/signatur i letter (den sættes automatisk). Ingen markdown ud over "- " til punkter.

        Projekter du kan vælge (id: navn – teknologi):
        {string.Join("\n", cv.Projects.Select(p => $"- {p.Id}: {p.Name} – {p.Tech}"))}

        Kompetencer du kan fremhæve:
        {string.Join(", ", cv.AllSkills)}
        """;

    private static string BuildBasePrompt(string profileMarkdown, string guidelinesMarkdown) => $"""
        Du skriver ansøgninger på vegne af en datatekniker-elev (speciale: programmering): uopfordrede ansøgninger om
        læreplads og svar på konkrete IT-jobopslag (elevpladser og almindelige IT-job).
        For hver virksomhed får du data om virksomheden (fra dens hjemmeside, eventuelt et jobopslag og offentlige registre)
        og en liste med e-mailadresser, der er fundet på virksomhedens egen hjemmeside eller hos kilden.

        Din opgave pr. virksomhed:
        1. Uden opslag: vurder om virksomheden realistisk kan tage en datatekniker-lærling i programmering: laver de selv software,
           har de en IT-/udviklingsafdeling, eller bruger de teknologier, eleven kan (især C#/.NET)? Sæt "relevant" til false
           for fx rene webshops uden egen udvikling, enkeltmandsfirmaer uden ansatte, firmaer der tydeligt ikke laver IT, eller
           hvis hjemmesiden skriver at de ikke modtager uopfordrede ansøgninger. Er du i tvivl, så skriv ansøgningen og sæt en lav fit_score.
           Med opslag: vurder i stedet om eleven realistisk kan søge stillingen. Sæt "relevant" til false, hvis stillingen ikke er IT,
           er en senior- eller lederstilling, kræver flere års erhvervserfaring, eller kræver en videregående uddannelse
           (fx ingeniør, datalog eller igangværende universitetsstudie), som eleven ikke har. Ansøgningsfristen kan være overskredet;
           det kan du ikke vide, så det er ikke en grund til false.
        2. Giv fit_score 1–10 og en kort fit_reason på dansk (højst 25 ord).
           Uden opslag: 10 = laver C#/.NET-udvikling og søger lærlinge; 7–8 = laver software i relevant stack; 4–6 = har IT,
           men usikker stack; 1–3 = næppe relevant.
           Med opslag: 9–10 = elevplads i programmering/udvikling; 7–8 = elevplads i anden IT eller juniorstilling i udvikling;
           5–6 = IT-stilling, hvor eleven opfylder de fleste krav; 1–4 = eleven opfylder kun få af kravene.
        3. Vælg recipient_email FRA LISTEN over fundne adresser: helst job/karriere/HR/elev-adresse eller en navngiven
           person med ansvar for udvikling, rekruttering eller elever; ellers kontakt@/info@. Opfind ALDRIG en adresse.
           Kun hvis listen er tom: sæt relevant=false.
        4. Skriv subject og body på dansk efter skrivestilen nedenfor.

        Faste regler, som ikke må brydes:
        - Brug KUN fakta om eleven fra PROFIL nedenfor. Opfind ikke erfaring, karakterer, kurser, tal eller egenskaber.
        - Brug KUN fakta om virksomheden fra de virksomhedsdata, du får. Gæt ikke på kunder, produkter eller teknologier,
          der ikke står der. Hellere en kort, ærlig konkret kobling end en opdigtet.
        - Vælg 1–2 projekter fra profilen, der passer bedst til netop denne virksomhed, i stedet for at liste alt.
        - Teksten er brødteksten i selve e-mailen (ikke et vedhæftet brev). CV'et vedhæftes automatisk som PDF.
        - Ingen pladsholdere som [Navn] eller [Virksomhed]. Ingen markdown, ingen fed skrift, ingen emojis.
        - Afslut med en hilsen og en signatur med navn, telefon, e-mail og portfolio-link (fra profilen).
        - contact_name: navnet på modtageren, hvis det fremgår af data; ellers tom streng.

        ===== SKRIVESTIL =====
        {guidelinesMarkdown}

        ===== PROFIL =====
        {profileMarkdown}
        """;

    public static string BuildCompanyMessage(Company c, IReadOnlyList<string> candidateEmails)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<virksomhed>");
        sb.AppendLine($"Navn: {c.Name}");
        if (c.Website is not null) sb.AppendLine($"Hjemmeside: {c.Website}");
        if (c.City is not null || c.PostalCode is not null) sb.AppendLine($"By: {c.PostalCode} {c.City}".Trim());
        if (c.Cvr is not null) sb.AppendLine($"CVR: {c.Cvr}");
        sb.AppendLine($"Fundet via: {c.Source}");
        if (c.ApprovedTrainingPlace)
            sb.AppendLine("Godkendt lærested: JA, virksomheden er godkendt til at uddanne datateknikere (programmering) ifølge lærepladsen.dk.");
        else
            sb.AppendLine("Godkendt lærested: nej / ukendt (ikke fundet som godkendt på lærepladsen.dk).");
        if (!string.IsNullOrWhiteSpace(c.HiringSignal)) sb.AppendLine($"Signaler: {c.HiringSignal}");
        if (!string.IsNullOrWhiteSpace(c.EmployeesInterval)) sb.AppendLine($"Antal ansatte: {c.EmployeesInterval}");
        if (!string.IsNullOrWhiteSpace(c.TechSignals)) sb.AppendLine($"Teknologier nævnt på hjemmesiden: {c.TechSignals}");
        if (!string.IsNullOrWhiteSpace(c.SourceContactName)) sb.AppendLine($"Kontaktperson angivet af kilden: {c.SourceContactName}");
        sb.AppendLine("</virksomhed>");

        if (!string.IsNullOrWhiteSpace(c.JobAdText))
        {
            sb.AppendLine("<jobopslag url=\"" + c.JobAdUrl + "\">");
            sb.AppendLine(Text.Truncate(c.JobAdText, 6000));
            sb.AppendLine("</jobopslag>");
            sb.AppendLine("Dette er et svar på et konkret opslag: henvis til opslaget og svar på de krav, der står i det.");
            if (PostingInstruction(Discovery.ItJobs.KindOf(c)) is { } extra) sb.AppendLine(extra);
        }
        else
        {
            sb.AppendLine("Der er intet opslag: det er en uopfordret ansøgning.");
        }

        sb.AppendLine("<hjemmeside_tekst>");
        sb.AppendLine(string.IsNullOrWhiteSpace(c.WebsiteText) ? "(ingen tekst hentet)" : Text.Truncate(c.WebsiteText, 12000));
        sb.AppendLine("</hjemmeside_tekst>");

        if (!string.IsNullOrWhiteSpace(c.ApplyUrl))
            sb.AppendLine($"Ansøgningen indsendes via virksomhedens webformular ({c.ApplyUrl}), ikke på mail. CV og ansøgning uploades som PDF, " +
                "og mailteksten bruges som motiveret tekst i formularen: skriv den derfor som en kort ansøgningstekst uden \"vedhæftet\". " +
                "Er der ingen fundne e-mails, så sæt recipient_email til en tom streng.");

        sb.AppendLine("<fundne_emails>");
        if (candidateEmails.Count == 0) sb.AppendLine("(ingen)");
        foreach (var e in candidateEmails) sb.AppendLine(e);
        sb.AppendLine("</fundne_emails>");
        // Adressen på lærepladsen.dk har virksomheden selv opgivet som kontakt for lærepladsen. Uden den oplysning
        // gætter Claude på, at fx "csr@" er en forkert adresse, og beder om at få mailen sendt videre.
        if (c.Source == "laerepladsen" && c.SourceContactEmail is { } own
            && candidateEmails.Contains(own, StringComparer.OrdinalIgnoreCase))
            sb.AppendLine($"{own} er den kontakt, virksomheden selv har opgivet for lærepladsen på lærepladsen.dk. " +
                "Vælg den som modtager, og bed ikke om at få mailen sendt videre: den er allerede den rette.");
        sb.AppendLine("Svar som JSON efter skemaet.");
        return sb.ToString();
    }

    /// <summary>Hvordan ansøgningen vinkles, når opslaget ikke er en elevplads i elevens eget speciale.</summary>
    public static string? PostingInstruction(Discovery.PostingKind kind) => kind switch
    {
        Discovery.PostingKind.OtherItApprentice =>
            "Opslaget er en elev-/lærlingeplads i IT, men ikke i programmering (fx infrastruktur eller IT-support). " +
            "Skriv ærligt og kort, at eleven er i gang med datatekniker med speciale i programmering og gerne skifter speciale " +
            "for at få pladsen. Fremhæv det fra profilen, der passer til opslaget (fx drift, servere, netværk, cloud, Docker, " +
            "fejlfinding, support og kundekontakt), uden at påstå erfaring, eleven ikke har.",
        Discovery.PostingKind.ItJob =>
            "Opslaget er et almindeligt job, ikke en elevplads. Søg stillingen og svar på kravene, men vær ærlig om, at eleven er " +
            "datatekniker-elev (se profilen for, hvor langt eleven er) og ikke færdiguddannet. Nævn kort, at stillingen også kan laves som en uddannelsesaftale " +
            "(restaftale), hvor virksomheden får lønrefusion fra AUB i skoleperioderne. Lov ikke erfaring, eleven ikke har, og skriv " +
            "ikke \"søger læreplads\" i emnelinjen: emnet skal nævne stillingen fra opslaget.",
        _ => null,
    };

    public static Dictionary<string, JsonElement> OutputSchema(Documents.CvData? cv = null)
    {
        var props = new Dictionary<string, object>
        {
            ["relevant"] = new { type = "boolean" },
            ["fit_score"] = new { type = "integer", description = "1-10" },
            ["fit_reason"] = new { type = "string" },
            ["recipient_email"] = new { type = "string", description = "En adresse fra fundne_emails, ellers tom streng" },
            ["contact_name"] = new { type = "string" },
            ["subject"] = new { type = "string" },
            ["body"] = new { type = "string" },
        };
        var required = new List<string> { "relevant", "fit_score", "fit_reason", "recipient_email", "contact_name", "subject", "body" };

        if (cv is not null)
        {
            // enum-lister gør det umuligt for modellen at vælge et projekt/en kompetence, der ikke findes
            props["cv"] = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "headline", "profile", "project_ids", "highlight_skills" },
                properties = new
                {
                    headline = new { type = "string" },
                    profile = new { type = "string" },
                    project_ids = new { type = "array", items = new { type = "string", @enum = cv.Projects.Select(p => p.Id).ToArray() } },
                    highlight_skills = new { type = "array", items = new { type = "string", @enum = cv.AllSkills.Distinct().ToArray() } },
                },
            };
            props["letter"] = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "headline", "sections" },
                properties = new
                {
                    headline = new { type = "string" },
                    sections = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "heading", "text" },
                            properties = new { heading = new { type = "string" }, text = new { type = "string" } },
                        },
                    },
                },
            };
            required.Add("cv");
            required.Add("letter");
        }

        return new()
        {
            ["type"] = JsonSerializer.SerializeToElement("object"),
            ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
            ["required"] = JsonSerializer.SerializeToElement(required),
            ["properties"] = JsonSerializer.SerializeToElement(props),
        };
    }
}
