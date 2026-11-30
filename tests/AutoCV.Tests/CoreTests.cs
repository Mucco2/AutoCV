using System.Text.Json;
using AutoCV;
using AutoCV.Data;
using AutoCV.Discovery;
using AutoCV.Enrichment;
using AutoCV.Sending;
using AutoCV.Util;
using AutoCV.Writing;

namespace AutoCV.Tests;

public class EmailExtractorTests
{
    [Fact]
    public void Finds_plain_mailto_and_obfuscated_addresses()
    {
        var html = """
            <a href="mailto:Job@Acme.dk?subject=Hej">Skriv</a>
            Kontakt: info [at] acme [dot] dk eller mads(at)acme.dk
            <img src="logo@2x.png"> sentry: abc123@sentry.io
            """;
        var found = EmailExtractor.Extract(html);
        Assert.Contains("job@acme.dk", found);
        Assert.Contains("info@acme.dk", found);
        Assert.Contains("mads@acme.dk", found);
        Assert.DoesNotContain(found, e => e.EndsWith(".png"));
        Assert.DoesNotContain(found, e => e.Contains("sentry"));
    }

    [Fact]
    public void Ranks_job_address_on_own_domain_first_and_rejects_foreign_domains()
    {
        var ranked = EmailExtractor.Rank(["info@acme.dk", "hej@webbureau.dk", "job@acme.dk", "mads@acme.dk"], "acme.dk");
        Assert.Equal("job@acme.dk", ranked[0]);
        Assert.Equal("hej@webbureau.dk", ranked[^1]);
        Assert.Null(EmailExtractor.Best(["hej@webbureau.dk"], "acme.dk"));
    }

    [Theory]
    [InlineData("noreply@acme.dk", false)]
    [InlineData("faktura@acme.dk", false)]
    [InlineData("a1b2c3d4e5f6a7b8c9d0@acme.dk", false)]
    [InlineData("karriere@acme.dk", true)]
    public void Filters_useless_addresses(string email, bool ok) => Assert.Equal(ok, EmailExtractor.IsPlausible(email));
}

public class RobotsTests
{
    [Fact]
    public void Respects_disallow_and_longest_match()
    {
        var r = Robots.Parse("User-agent: *\nDisallow: /private\nAllow: /private/job\n\nUser-agent: OtherBot\nDisallow: /", WebsiteCrawler.BotName);
        Assert.True(r.IsAllowed("/"));
        Assert.False(r.IsAllowed("/private/x"));
        Assert.True(r.IsAllowed("/private/job"));
    }

    [Fact]
    public void Own_group_overrides_star()
    {
        var r = Robots.Parse($"User-agent: *\nDisallow: /\n\nUser-agent: {WebsiteCrawler.BotName}\nDisallow: /admin", WebsiteCrawler.BotName);
        Assert.True(r.IsAllowed("/kontakt"));
        Assert.False(r.IsAllowed("/admin/x"));
    }

    [Fact]
    public void Wildcards_work()
    {
        var r = Robots.Parse("User-agent: *\nDisallow: /jobsoegning*q=", "x");
        Assert.False(r.IsAllowed("/jobsoegning?page=2&q=c"));
        Assert.True(r.IsAllowed("/jobsoegning.rss"));
    }
}

public class HelperTests
{
    [Theory]
    [InlineData("https://www.Acme.dk/om-os", "acme.dk")]
    [InlineData("acme.dk", "acme.dk")]
    [InlineData("", null)]
    public void Normalizes_domains(string input, string? expected) => Assert.Equal(expected, Domains.Normalize(input));

    [Fact]
    public void Name_keys_ignore_company_form() => Assert.Equal(Names.Key("Netcompany A/S"), Names.Key("NETCOMPANY"));

    [Fact]
    public void Splits_jobindex_titles()
    {
        var (title, company) = JobindexRssSource.SplitTitle("Elev som datatekniker, programmering, Firma A/S");
        Assert.Equal("Elev som datatekniker, programmering", title);
        Assert.Equal("Firma A/S", company);
    }

    [Theory]
    [InlineData("2635", true)]   // Ishøj
    [InlineData("4000", true)]   // Roskilde
    [InlineData("3700", false)]  // Bornholm
    [InlineData("8000", false)]  // Aarhus
    [InlineData(null, true)]     // ukendt = behold
    public void Postal_filter(string? pc, bool inArea) => Assert.Equal(inArea, new DiscoveryOptions().InArea(pc));

    [Theory]
    [InlineData("Nordhavn, Skovlunde, Herning, Viby eller Aalborg", true)]
    [InlineData("Galten", false)]
    [InlineData("Roskilde", true)]
    public void Area_filter(string area, bool ok) => Assert.Equal(ok, Area.Matches(area));

    [Fact]
    public void Website_candidates_from_name()
    {
        var c = WebsiteGuesser.Candidates("Byens Software ApS").ToList();
        Assert.Contains("byenssoftware.dk", c);
        Assert.Contains("byens-software.dk", c);
        Assert.DoesNotContain("byens.com", c);
    }
}

public class SourceMappingTests
{
    [Fact]
    public void Maps_laerepladsen_record()
    {
        var json = """
            {"adresse":"Vej 1\n2635 Ishøj","antalAnsatte":"12","brancher":[{"kode":"621000","tekst":"x"}],"cvr":"12345678","pnr":"1000000001",
             "kommune":"Ishøj","navn":"Test Software ApS","postnummer":"2635","region":"Region Hovedstaden","email":"Job@Test.dk","telefon":"12345678",
             "godkendelser":[
               {"aktiv":true,"antalEleverIgang":0,"antalEleverHistorisk":2,"antalPladser":3,"speciale":{"navn":"Datatekniker med speciale i infrastruktur"}},
               {"aktiv":true,"antalEleverIgang":1,"antalEleverHistorisk":4,"antalPladser":2,"naesteUdloeb":"2027-01-31","oenskerIkkeEleverDato":"2020-01-01",
                "speciale":{"navn":"Datatekniker med speciale i programmering"}}]}
            """;
        var c = LaerepladsenSource.Map(JsonDocument.Parse(json).RootElement)!;
        Assert.Equal("Test Software ApS", c.Name);
        Assert.Equal("job@test.dk", c.SourceContactEmail);
        Assert.Equal("1000000001", c.Pnr);
        Assert.True(c.ApprovedTrainingPlace);
        Assert.False(c.NoUnsolicited); // datoen er udløbet
        Assert.Contains("2 godkendte pladser", c.HiringSignal);
        Assert.Contains("har haft 4", c.HiringSignal);
    }

    [Fact]
    public void Maps_cvr_record_and_skips_secret_contacts()
    {
        var json = """
            {"cvrNummer":12345678,"reklamebeskyttet":true,
             "elektroniskPost":[{"kontaktoplysning":"hemmelig@acme.dk","hemmelig":true},{"kontaktoplysning":"info@acme.dk","hemmelig":false,"periode":{"gyldigTil":null}}],
             "hjemmeside":[{"kontaktoplysning":"www.acme.dk","hemmelig":false}],
             "virksomhedMetadata":{"nyesteNavn":{"navn":"Firma ApS"},"nyesteHovedbranche":{"branchekode":"621000"},
               "nyesteBeliggenhedsadresse":{"vejnavn":"Vej","husnummerFra":3,"postnummer":2635,"postdistrikt":"Ishøj"},
               "nyesteErstMaanedsbeskaeftigelse":{"intervalKodeAntalAnsatte":"ANTAL_5_9"}}}
            """;
        var c = CvrElasticSource.Map(JsonDocument.Parse(json).RootElement)!;
        Assert.Equal("Firma ApS", c.Name);
        Assert.Equal("12345678", c.Cvr);
        Assert.Equal("info@acme.dk", c.SourceContactEmail);
        Assert.Equal("www.acme.dk", c.Website);
        Assert.Equal("2635", c.PostalCode);
        Assert.True(c.AdProtected);
        Assert.Equal(5, CvrElasticSource.MinEmployeesFromInterval(c.EmployeesInterval));
    }
}

public class WriterValidationTests
{
    private static WrittenApplication App(string to = "job@acme.dk", string? body = null) =>
        new(true, 8, "Laver .NET", to, "", "Datatekniker-elev (C#/.NET) søger læreplads hos Firma",
            body ?? string.Join(" ", Enumerable.Repeat("ord", 150)));

    [Fact] public void Accepts_good_application() => Assert.Null(ApplicationWriter.Validate(App(), ["job@acme.dk"]));
    [Fact] public void Rejects_invented_email() => Assert.NotNull(ApplicationWriter.Validate(App("ceo@acme.dk"), ["job@acme.dk"]));
    [Fact] public void Rejects_placeholders() => Assert.NotNull(ApplicationWriter.Validate(App(body: "Hej [Navn] " + string.Join(" ", Enumerable.Repeat("ord", 150))), ["job@acme.dk"]));
    [Fact] public void Rejects_too_short() => Assert.NotNull(ApplicationWriter.Validate(App(body: "Hej, ansæt mig."), ["job@acme.dk"]));
    [Fact] public void Irrelevant_is_fine() => Assert.Null(ApplicationWriter.Validate(App() with { Relevant = false }, []));

    [Fact]
    public void Prompt_contains_company_facts_and_only_found_emails()
    {
        var c = new Company { Name = "Firma", Source = "laerepladsen", ApprovedTrainingPlace = true, WebsiteText = "Vi bygger SaaS i .NET", HiringSignal = "x" };
        var msg = Prompts.BuildCompanyMessage(c, ["job@acme.dk"]);
        Assert.Contains("Godkendt lærested: JA", msg);
        Assert.Contains("Vi bygger SaaS i .NET", msg);
        Assert.Contains("job@acme.dk", msg);
        Assert.Contains("uopfordret", msg);
    }
}

public class PipelineTests
{
    [Fact]
    public void Candidate_emails_prefer_source_and_own_domain()
    {
        var c = new Company { Name = "F", Source = "x", Domain = "acme.dk", SourceContactEmail = "kontakt@acme.dk", FoundEmails = "hej@bureau.dk,job@acme.dk,noreply@acme.dk" };
        var list = Pipeline.CandidateEmails(c);
        Assert.Equal(["kontakt@acme.dk", "job@acme.dk"], list);
    }

    [Fact]
    public void Approved_training_places_with_dotnet_come_first()
    {
        var a = new Company { Name = "A", Source = "cvr" };
        var b = new Company { Name = "B", Source = "laerepladsen", ApprovedTrainingPlace = true, TechSignals = "C#, .NET" };
        Assert.True(Pipeline.Priority(b) > Pipeline.Priority(a));
    }

    [Fact]
    public async Task Upsert_merges_duplicates_by_cvr_domain_and_name()
    {
        var path = Path.Combine(Path.GetTempPath(), $"autocv-test-{Guid.NewGuid():N}.db");
        try
        {
            await using var db = AppDb.Create(path);
            var (added, merged) = await CompanyUpsert.UpsertAsync(db,
            [
                new Company { Name = "Firma ApS", Cvr = "1", Source = "laerepladsen", ApprovedTrainingPlace = true },
                new Company { Name = "FIRMA", Website = "https://www.acme.dk", Source = "jobindex", JobAdUrl = "u" },
                new Company { Name = "Andet A/S", Website = "andet.dk", Source = "ai-search" },
                new Company { Name = "Andet Danmark", Website = "https://andet.dk/kontakt", Source = "cvr", Cvr = "2" },
            ]);
            Assert.Equal(2, added);
            Assert.Equal(2, merged);
            var f = db.Companies.Single(c => c.Cvr == "1");
            Assert.True(f.ApprovedTrainingPlace);
            Assert.Equal("u", f.JobAdUrl);
            Assert.Equal("laerepladsen+jobindex", f.Source);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}

public class MailTests
{
    [Fact]
    public void Test_mode_redirects_to_test_recipient_with_attachment()
    {
        byte[] pdf = "%PDF-1.4 test"u8.ToArray();
        var opts = new MailOptions { FromAddress = "me@gmail.com", FromName = "Mig", TestRecipient = "me@gmail.com" };
        var msg = MailSender.Build(opts, new OutgoingMail("job@acme.dk", "Mads", "Emne", "Hej\n\nTekst",
            [new AutoCV.Documents.Attachment("Mirsad Köse - CV.pdf", pdf), new AutoCV.Documents.Attachment("Mirsad Köse - Ansøgning til Acme.pdf", pdf)]));
        Assert.Equal("me@gmail.com", msg.To.Mailboxes.Single().Address);
        Assert.StartsWith("[TEST → job@acme.dk]", msg.Subject);
        Assert.Equal(2, msg.Attachments.Count());
        Assert.Contains(msg.Attachments, x => x.ContentDisposition.FileName == "Mirsad Köse - Ansøgning til Acme.pdf");
        Assert.NotNull(msg.MessageId);
    }

    [Fact]
    public void Real_mode_sends_to_company()
    {
        var msg = MailSender.Build(new MailOptions { FromAddress = "me@gmail.com" },
            new OutgoingMail("job@acme.dk", null, "Emne", "Tekst", [new AutoCV.Documents.Attachment("cv.pdf", [1, 2, 3])]));
        Assert.Equal("job@acme.dk", msg.To.Mailboxes.Single().Address);
        Assert.Equal("Emne", msg.Subject);
    }
}

public class RegressionTests
{
    [Fact]
    public void Danish_word_at_is_not_an_email()
    {
        var found = EmailExtractor.Extract("Det er rart at vide. Ros til jer, og vi glæder os til at vente. Derfor skriv: job [at] acme [dot] dk");
        Assert.Equal(["job@acme.dk"], found.ToList());
    }

    [Theory]
    [InlineData("info@eucsj.dk", "eucsj.dk")]
    [InlineData("lundbergjensen@gmail.com", null)]
    [InlineData(null, null)]
    public void Company_domain_from_source_email(string? email, string? expected) => Assert.Equal(expected, EmailExtractor.CompanyDomainOf(email));

    [Theory]
    [InlineData("<html lang=\"en\"><body>Captivate Inc, New York</body></html>", false)]
    [InlineData("<html lang=\"da\"><body>Velkommen</body></html>", true)]
    [InlineData("<body>Acme ApS · CVR 12345678</body>", true)]
    public void Guessed_site_must_look_danish(string html, bool ok) => Assert.Equal(ok, WebsiteGuesser.LooksDanish(html));
}

public class JobAlertTests
{
    [Theory]
    [InlineData("jobalerts-noreply@linkedin.com", "LinkedIn")]
    [InlineData("jobs@mail.thehub.io", "The Hub")]
    [InlineData("noreply@jobnet.dk", "Jobnet")]
    [InlineData("ven@gmail.com", null)]                 // private mails læses aldrig
    [InlineData("phish@linkedin.com.evil.io", null)]    // ligner, men er ikke linkedin.com
    [InlineData("hr@notlinkedin.com", null)]
    public void Only_known_job_sites_are_read(string from, string? site) => Assert.Equal(site, JobAlertEmailSource.SiteFor(from));

    [Fact]
    public void Html_mail_becomes_text_with_job_links_only()
    {
        var html = """
            <html><body><h2>Elev, datatekniker</h2><p>Acme ApS · København</p>
            <a href="https://www.linkedin.com/comm/jobs/view/123">Se job</a><a href="https://www.linkedin.com/settings">Indstillinger</a></body></html>
            """;
        var text = JobAlertEmailSource.ToText(html, null, new AngleSharp.Html.Parser.HtmlParser());
        Assert.Contains("Elev, datatekniker", text);
        Assert.Contains("jobs/view/123", text);
        Assert.DoesNotContain("settings", text);
    }

    [Fact]
    public void Parses_extracted_jobs()
    {
        var jobs = JobAlertEmailSource.ParseJobs("""{"jobs":[{"title":"Elev i IT","company":"Acme ApS","location":"Roskilde","url":"u","is_apprenticeship":true},{"title":"C#-udvikler","company":"Beta","location":"Aarhus","url":"","is_apprenticeship":false}]}""");
        Assert.Equal(2, jobs.Count);
        Assert.True(jobs[0].IsApprenticeship);
        Assert.Equal("Beta", jobs[1].Company);
    }

    [Fact]
    public void Laerepladsen_posting_becomes_job_ad()
    {
        var json = """{"navn":"Acme ApS","region":"Region Hovedstaden","godkendelser":[],"opslag":[{"id":"6f1c0f2e-1111-2222-3333-444455556666","titel":"Elev som datatekniker – programmering","beskrivelse":"Vi søger en elev til vores .NET-team"}]}""";
        var c = LaerepladsenSource.Map(JsonDocument.Parse(json).RootElement)!;
        Assert.NotNull(c.JobAdUrl);
        Assert.Contains("Elev som datatekniker", c.JobAdText);
        Assert.DoesNotContain("6f1c0f2e", c.JobAdText); // id'er filtreres fra
    }
}

public class ItApprenticeshipFilterTests
{
    [Theory]
    [InlineData("Elev som datatekniker med speciale i programmering", true)]
    [InlineData("IT-elev til vores udviklingsteam", true)]
    [InlineData("Lærling – softwareudvikler", true)]
    [InlineData("Bliv salgselev hos Synoptik", false)]
    [InlineData("Administrativ kontorelev til Letbanen", false)]
    [InlineData("Bliv IT Supporter elev hos itm8", false)]   // anden uddannelse
    [InlineData("Finmekanikerlærling til DTU Construct", false)]
    public void Only_programming_apprenticeships_count_as_job_ads(string title, bool expected) =>
        Assert.Equal(expected, JobAlertEmailSource.IsItApprenticeship(title));
}

public class TestModeToggleTests
{
    [Fact]
    public void Toggling_test_mode_keeps_api_key_and_app_password()
    {
        var dir = Directory.CreateTempSubdirectory("autocv-toggle").FullName;
        var file = Path.Combine(dir, "appsettings.Local.json");
        File.WriteAllText(file, """{ "AutoCV": { "Claude": { "ApiKey": "sk-ant-hemmelig" }, "Mail": { "FromAddress": "mig@gmail.com", "AppPassword": "abcd efgh", "TestRecipient": "mig@gmail.com" } } }""");
        var opts = new AutoCvOptions();
        opts.Mail.FromAddress = "mig@gmail.com"; opts.Mail.TestRecipient = "mig@gmail.com";
        var pipeline = new AutoCV.Pipeline(opts, new AutoCV.Discovery.CvrOptions(), new AutoCV.Paths(dir), new HttpClient());

        pipeline.SetTestMode(false);
        Assert.False(pipeline.TestMode);
        var json = File.ReadAllText(file);
        Assert.Contains("sk-ant-hemmelig", json);
        Assert.Contains("abcd efgh", json);
        Assert.Contains("\"TestRecipient\": \"\"", json);

        pipeline.SetTestMode(true);
        Assert.True(pipeline.TestMode);
        Assert.Contains("\"TestRecipient\": \"mig@gmail.com\"", File.ReadAllText(file));
        Directory.Delete(dir, true);
    }
}

public class RecipientRankingTests
{
    [Fact]
    public void Customer_service_addresses_rank_below_info_and_hr()
    {
        var ranked = EmailExtractor.Rank(["kundeservice@acme.dk", "erhverv@acme.dk", "info@acme.dk", "hr@acme.dk"], "acme.dk");
        Assert.Equal(["hr@acme.dk", "info@acme.dk"], ranked.Take(2).ToList());
        Assert.True(EmailExtractor.Score("kundeservice@acme.dk", "acme.dk") < EmailExtractor.Score("info@acme.dk", "acme.dk"));
    }
}
