using AutoCV.Data;
using AutoCV.Documents;

namespace AutoCV;

/// <summary>
/// Demo-database med opdigtede virksomheder (.example-domæner), så dashboardet kan prøves uden opsætning
/// og bruges til skærmbilleder. Bruger eksempel-eleven fra profile/cv.example.json.
/// </summary>
public static class Demo
{
    public const string DatabasePath = "data/demo.db";
    public const string CvDataPath = "profile/cv.example.json";

    public static void Seed(string dbPath)
    {
        if (File.Exists(dbPath))
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
        using var db = AppDb.Create(dbPath);
        var now = DateTime.UtcNow;

        Company C(string name, string city, string pc, string domain, CompanyStatus status, int? score, string? reason, bool approved, string? tech, string? signal) => new()
        {
            Name = name, City = city, PostalCode = pc, Website = $"https://{domain}", Domain = domain, Phone = "+45 00 00 00 00",
            Source = approved ? "laerepladsen" : "jobindex", ApprovedTrainingPlace = approved, Status = status,
            FitScore = score, FitReason = reason, TechSignals = tech, HiringSignal = signal,
            FoundEmails = $"job@{domain},kontakt@{domain}",
        };

        var nordlys = C("Nordlys Software ApS", "Roskilde", "4000", "nordlys-software.example", CompanyStatus.Drafted, 9,
            "Laver SaaS i .NET og Azure og er godkendt lærested med ledige pladser", true, "C#, .NET, Azure, nævner elever/lærlinge",
            "lærepladsen.dk: godkendt lærested for datatekniker (programmering), 2 godkendte pladser, 0 lærling(e) i gang");
        var havn = C("Havnegade Data A/S", "København K", "1058", "havnegade-data.example", CompanyStatus.Drafted, 8,
            "Konsulenthus med .NET-team og interne kurser; søger aktuelt .NET-udviklere", false, "C#, .NET, Docker/Kubernetes",
            "Søger aktuelt: \"Backend-udvikler (.NET)\" (opslag på www.jobindex.dk)");
        var fjord = C("Fjordsoft ApS", "Holbæk", "4300", "fjordsoft.example", CompanyStatus.Drafted, 7,
            "Lille produktfirma med ASP.NET Core-platform til landbruget", true, "C#, .NET, SQL Server",
            "lærepladsen.dk: godkendt lærested for datatekniker (programmering), 1 godkendte pladser, har haft 2 programmeringslærling(e) de seneste år");
        var bro = C("Brostræde Consulting", "Køge", "4600", "brostraede.example", CompanyStatus.Approved, 7,
            "Microsoft-partner med Dynamics- og .NET-udvikling", true, "Dynamics 365, Azure", null);
        var kyst = C("Kystlinjen IT A/S", "Greve", "2670", "kystlinjen-it.example", CompanyStatus.Sent, 8,
            "Intern udviklingsafdeling i C# til logistiksystemer", true, "C#, .NET", null);
        var lyng = C("Lyngbakken Systems", "Kgs. Lyngby", "2800", "lyngbakken.example", CompanyStatus.Replied, 9,
            "Softwarehus med .NET og Angular, har haft lærlinge før", true, "C#, .NET, Angular", null);
        var webshop = C("Strandvejens Blomster", "Hellerup", "2900", "strandvejens-blomster.example", CompanyStatus.Skipped, 2,
            "Webshop uden egen udviklingsafdeling", false, null, null);
        var cvrOnly = C("Østerled Hosting ApS", "Glostrup", "2600", "osterled.example", CompanyStatus.Enriched, null, null, true, "Azure, DevOps", null);
        db.Companies.AddRange(nordlys, havn, fjord, bro, kyst, lyng, webshop, cvrOnly);
        db.SaveChanges();

        db.Applications.AddRange(
            new Application
            {
                CompanyId = nordlys.Id, ToEmail = "job@nordlys-software.example",
                Subject = "Datatekniker-elev (C#/.NET) søger læreplads hos Nordlys Software",
                Body = """
                    Hej Nordlys Software

                    Jeg så, at I bygger jeres bookingplatform til sportsklubber i .NET og kører den i Azure, og på lærepladsen.dk kan jeg se, at I er godkendt til at uddanne datateknikere i programmering. Det er præcis den slags backend, jeg gerne vil blive dygtig til.

                    Jeg er datatekniker-elev med speciale i programmering og har bl.a. bygget et booking-API med EF Core og Azure SQL, hvor GitHub Actions deployer ved hvert push.

                    Jeg har vedhæftet mit CV og en kort ansøgning. Har I 15 minutter til en snak i næste uge? Jeg følger op med et opkald om en uges tid.

                    Venlig hilsen
                    Alex Eksempel
                    +45 00 00 00 00 · alex-eksempel.dk
                    """,
                CvHeadline = "Backend-udvikler i C#/.NET og Azure · Datatekniker-elev, programmering",
                CvProfile = "Datatekniker-elev med speciale i programmering. Jeg bygger web-API'er i C#/.NET med EF Core og SQL, og jeg har deployet mit eget booking-API til Azure med GitHub Actions. Jeg arbejder struktureret, tager ansvar og trives i teams. Jeg søger læreplads og kan starte med det samme.",
                CvProjectIds = "cloudapi,chatapp,prisberegner",
                CvHighlightSkills = "C#,ASP.NET Core,Azure,GitHub Actions",
                LetterText = """
                    # Datatekniker-elev med C#, Azure og tests – klar til at bygge videre på jeres platform
                    ## Hvorfor Nordlys Software?
                    I udvikler jeres egen bookingplatform til sportsklubber i .NET og kører den i Azure, og I er godkendt til at uddanne datateknikere i programmering. Jeg kan godt lide, at jeres produkt bruges af frivillige hver dag – det er den slags software, jeg gerne vil være med til at bygge.
                    ## Det kan jeg allerede
                    - Web-API'er i C#: et booking-API med EF Core og Azure SQL, hvor GitHub Actions deployer ved hvert push.
                    - Realtid og sikkerhed: en chatapp med SignalR, JWT-login med roller og rate limiting, leveret som Docker-image.
                    - Test: en prisberegner, hvor xUnit-tests låser de officielle priser fast, så en forkert regel får buildet til at fejle.
                    ## Sådan er jeg at arbejde med
                    I skolepraktikken bygger jeg fullstack-systemer i teams og bruger Git, code reviews og dokumentation hver dag. Ved siden af har jeg haft fritidsjob, hvor jeg havde ansvar for den månedlige lageropgørelse.
                    ## Det praktiske
                    Jeg kan starte med det samme. I skoleperioderne får I lønrefusion fra AUB. Jeg ringer i næste uge for at høre, om vi kan tage en kort snak.
                    """,
            },
            new Application
            {
                CompanyId = havn.Id, ToEmail = "job@havnegade-data.example",
                Subject = "Lærling i .NET-backend hos Havnegade Data? – datatekniker-elev",
                Body = "Hej Havnegade Data\n\nJeg kan se, at I søger en backend-udvikler til jeres .NET-team. Jeg er ikke færdiguddannet endnu, men jeg søger læreplads som datatekniker med speciale i programmering, og jeres kombination af kundeprojekter og interne kurser er præcis det, jeg leder efter.\n\nJeg har bygget en chatapp i realtid med SignalR og JWT og et booking-API i Azure. Mit CV og en kort ansøgning er vedhæftet.\n\nHvis I ikke har haft en datatekniker-lærling før, er det nemt at blive godkendt som lærested, og skolen hjælper med papirarbejdet. Må jeg ringe til jer i næste uge?\n\nVenlig hilsen\nAlex Eksempel\n+45 00 00 00 00 · alex-eksempel.dk",
                CvHeadline = "Backend-udvikler i C#/.NET · Datatekniker-elev, programmering",
                CvProfile = "Datatekniker-elev med speciale i programmering. Jeg bygger web-API'er i C#/.NET med realtid, sikkerhed og tests, og jeg kan lide at se det, jeg laver, blive brugt. Jeg arbejder struktureret og trives i teams. Jeg søger læreplads og kan starte med det samme.",
                CvProjectIds = "chatapp,cloudapi,prisberegner", CvHighlightSkills = "C#,ASP.NET Core,Docker",
                LetterText = "# Datatekniker-elev med C# og Docker – klar til jeres .NET-team\n## Hvorfor Havnegade Data?\nI søger backend-udviklere til jeres .NET-team og har interne kurser for nye medarbejdere.\n## Det kan jeg allerede\n- Chatapp med SignalR og JWT\n- Booking-API i Azure\n- Prisberegner med xUnit\n## Det praktiske\nJeg kan starte med det samme.",
            },
            new Application
            {
                CompanyId = fjord.Id, ToEmail = "kontakt@fjordsoft.example",
                Subject = "Att.: udviklingschef – datatekniker-elev søger læreplads hos Fjordsoft",
                Body = "Hej Fjordsoft\n\nJeres platform til planlægning på landbrug er bygget i ASP.NET Core, og I har haft programmeringslærlinge før. Jeg vil gerne være den næste.\n\nJeg har vedhæftet mit CV og en kort ansøgning.\n\nVenlig hilsen\nAlex Eksempel",
                CvHeadline = "Fullstack-udvikler i C#/.NET · Datatekniker-elev", CvProfile = "Datatekniker-elev med speciale i programmering.",
                CvProjectIds = "prisberegner,chatapp,webshop", CvHighlightSkills = "C#,SQL Server",
                LetterText = "# Datatekniker-elev til jeres ASP.NET Core-platform\n## Hvorfor Fjordsoft?\nI laver software til landbruget.\n## Det kan jeg allerede\n- Prisberegner\n- Chatapp\n- Webshop\n## Det praktiske\nKan starte nu.",
            },
            new Application { CompanyId = bro.Id, ToEmail = "job@brostraede.example", Subject = "Datatekniker-elev søger læreplads hos Brostræde Consulting", Body = "…", ApprovedAt = now.AddHours(-2) },
            new Application { CompanyId = kyst.Id, ToEmail = "job@kystlinjen-it.example", Subject = "Datatekniker-elev (C#/.NET) søger læreplads hos Kystlinjen IT", Body = "…", ApprovedAt = now.AddDays(-9), SentAt = now.AddDays(-8), MessageId = "demo-1@example", FollowUpDue = now.AddDays(-1) },
            new Application
            {
                CompanyId = lyng.Id, ToEmail = "job@lyngbakken.example", Subject = "Datatekniker-elev søger læreplads hos Lyngbakken Systems", Body = "…",
                ApprovedAt = now.AddDays(-6), SentAt = now.AddDays(-5), MessageId = "demo-2@example", RepliedAt = now.AddDays(-1),
                ReplySnippet = "Hej Alex, tak for din ansøgning – vi vil gerne invitere dig til en snak på torsdag kl. 10.",
            });
        db.SaveChanges();
    }

    /// <summary>Billeder til README: eksempel-CV og -ansøgning som PNG.</summary>
    public static void RenderReadmeImages(Paths paths, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var cv = CvData.Load(paths.Resolve(CvDataPath));
        Seed(paths.Resolve("data/readme-tmp.db"));
        using var db = AppDb.Create(paths.Resolve("data/readme-tmp.db"));
        var app = db.Applications.Where(a => a.LetterText != null).OrderBy(a => a.Id).Select(a => new { a.CvHeadline, a.CvProfile, a.CvProjectIds, a.CvHighlightSkills, a.LetterText, a.Company.Name }).First();
        var t = new CvTailoring(app.CvHeadline!, app.CvProfile!, app.CvProjectIds!.Split(',').ToList(), app.CvHighlightSkills!.Split(',').ToList());
        File.WriteAllBytes(Path.Combine(outDir, "eksempel-cv.png"), PdfRenderer.RenderCvImage(cv, t, null));
        File.WriteAllBytes(Path.Combine(outDir, "eksempel-ansoegning.png"), PdfRenderer.RenderLetterImage(cv, Letter.Parse(app.LetterText!), app.Name, null, new DateTime(2026, 12, 1)));
    }
}
