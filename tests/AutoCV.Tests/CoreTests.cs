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

    [Fact]
    public void Web_form_application_needs_no_recipient_but_may_not_invent_one()
    {
        Assert.Null(ApplicationWriter.Validate(App(to: ""), []));
        Assert.NotNull(ApplicationWriter.Validate(App(to: "hr@acme.dk"), []));
        var msg = Prompts.BuildCompanyMessage(new Company { Name = "Firma", Source = "test", ApplyUrl = "https://job.example/elev" }, []);
        Assert.Contains("webformular (https://job.example/elev)", msg);
    }

    [Fact]
    public void Contact_given_on_laerepladsen_is_marked_as_the_right_one()
    {
        var c = new Company { Name = "Firma", Source = "laerepladsen", SourceContactEmail = "csr@acme.dk" };
        Assert.Contains("csr@acme.dk er den kontakt, virksomheden selv har opgivet", Prompts.BuildCompanyMessage(c, ["csr@acme.dk", "info@acme.dk"]));
        // fjernet som død adresse, eller fra en anden kilde (fx CVR's generelle e-mail): ingen markering
        Assert.DoesNotContain("selv har opgivet", Prompts.BuildCompanyMessage(c, ["info@acme.dk"]));
        var fromCvr = new Company { Name = "Firma", Source = "cvr", SourceContactEmail = "csr@acme.dk" };
        Assert.DoesNotContain("selv har opgivet", Prompts.BuildCompanyMessage(fromCvr, ["csr@acme.dk"]));
    }
}

public class WebFormTests
{
    [Fact]
    public async Task Web_form_company_without_email_stays_in_the_writing_queue()
    {
        var c = new Company { Name = "Acme", Source = "test", Status = CompanyStatus.Enriched, ApplyUrl = "https://job.example/elev" };
        Assert.True(await Pipeline.RemoveUndeliverableAsync(c, new MailDomainCheck((_, _) => Task.FromResult<bool?>(true)), default));
        Assert.Equal(CompanyStatus.Enriched, c.Status);
    }

    [Fact]
    public async Task Company_without_email_or_web_form_becomes_NoEmail_instead_of_an_error()
    {
        var c = new Company { Name = "Acme", Source = "test", Status = CompanyStatus.Enriched };
        Assert.False(await Pipeline.RemoveUndeliverableAsync(c, new MailDomainCheck((_, _) => Task.FromResult<bool?>(true)), default));
        Assert.Equal(CompanyStatus.NoEmail, c.Status);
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
    public void Places_that_trained_programming_apprentices_before_come_first()
    {
        const string sig = "lærepladsen.dk: godkendt lærested for datatekniker (programmering)";
        var never = new Company { Name = "A", Source = "laerepladsen", ApprovedTrainingPlace = true,
            HiringSignal = sig + ", 2 godkendte pladser, 2 lærling(e) i gang, ingen programmeringslærlinge de seneste 5 år" };
        var trained = new Company { Name = "B", Source = "laerepladsen", ApprovedTrainingPlace = true,
            HiringSignal = sig + ", 2 godkendte pladser, 2 lærling(e) i gang, har haft 2 programmeringslærling(e) de seneste år" };
        var trainedWithFreePlaces = new Company { Name = "C", Source = "laerepladsen", ApprovedTrainingPlace = true,
            HiringSignal = sig + ", 7 godkendte pladser, 0 lærling(e) i gang, har haft 3 programmeringslærling(e) de seneste år" };
        Assert.True(Pipeline.Priority(trained) > Pipeline.Priority(never));
        Assert.True(Pipeline.Priority(trainedWithFreePlaces) > Pipeline.Priority(trained));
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

    [Fact]
    public void Reply_lands_in_their_thread_with_cc()
    {
        var msg = MailSender.Build(new MailOptions { FromAddress = "me@gmail.com" },
            new OutgoingMail("dev@acme.dk", null, "Re: Emne", "Tekst", [], ["chef@acme.dk"], "<deres@acme.dk>", ["min@gmail.com", "<deres@acme.dk>"]));
        Assert.Equal("chef@acme.dk", msg.Cc.Mailboxes.Single().Address);
        Assert.Equal("deres@acme.dk", msg.InReplyTo);
        Assert.Equal(["min@gmail.com", "deres@acme.dk"], msg.References.ToArray());
    }

    [Fact]
    public void Test_mode_never_puts_real_people_on_cc()
    {
        var msg = MailSender.Build(new MailOptions { FromAddress = "me@gmail.com", TestRecipient = "me@gmail.com" },
            new OutgoingMail("dev@acme.dk", null, "Re: Emne", "Tekst", [], ["chef@acme.dk"]));
        Assert.Empty(msg.Cc);
        Assert.Equal("me@gmail.com", msg.To.Mailboxes.Single().Address);
    }

    [Fact]
    public void Only_undelivered_mails_are_sent_again_on_a_new_connection()
    {
        // Gmail efter ca. en time: "4.7.0 Connection expired, try reconnecting"
        Assert.True(MailSender.IsSafeToRetry(new MailKit.Net.Smtp.SmtpCommandException(
            MailKit.Net.Smtp.SmtpErrorCode.SenderNotAccepted, MailKit.Net.Smtp.SmtpStatusCode.ServiceNotAvailable, "4.7.0 Connection expired, try reconnecting.")));
        Assert.True(MailSender.IsSafeToRetry(new MailKit.ServiceNotConnectedException()));
        // 5xx er en endelig afvisning, og en forbindelse der dør midt i afsendelsen kan have leveret mailen
        Assert.False(MailSender.IsSafeToRetry(new MailKit.Net.Smtp.SmtpCommandException(
            MailKit.Net.Smtp.SmtpErrorCode.RecipientNotAccepted, MailKit.Net.Smtp.SmtpStatusCode.MailboxUnavailable, "5.1.1 No such user")));
        Assert.False(MailSender.IsSafeToRetry(new IOException("connection reset")));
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
    public void Read_job_alert_mails_are_remembered()
    {
        var path = Path.Combine(Path.GetTempPath(), $"autocv-seen-{Guid.NewGuid():N}.txt");
        try
        {
            Assert.Empty(JobAlertEmailSource.LoadSeen(path));
            Assert.Empty(JobAlertEmailSource.LoadSeen(null));
            File.WriteAllLines(path, ["<a@linkedin.com>", "", "  <b@jobnet.dk>  "]);
            var seen = JobAlertEmailSource.LoadSeen(path);
            Assert.Equal(2, seen.Count);
            Assert.Contains("b@jobnet.dk", seen);
        }
        finally { File.Delete(path); }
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

public class DbBackupTests
{
    [Fact]
    public async Task A_backup_includes_changes_that_are_still_in_the_wal_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"autocv-backup-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "autocv.db");
        Directory.CreateDirectory(dir);
        try
        {
            await using (var db = AppDb.Create(path))
            {
                db.Companies.Add(new Company { Name = "Ny ApS", Source = "test" });
                await db.SaveChangesAsync();
                // Forbindelsen er stadig åben, så ændringen ligger i autocv.db-wal og ikke i autocv.db
                var made = DbBackup.Create(path);
                await using var copy = AppDb.Create(made);
                Assert.Equal(1, copy.Companies.Count());
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            // Den daglige kopi laves kun én gang pr. dag
            Assert.Null(DbBackup.DailyIfMissing(path));
            Assert.Single(Directory.GetFiles(DbBackup.BackupDir(path), "*.db"));
            // To kopier i samme sekund overskriver ikke hinanden
            DbBackup.Create(path);
            DbBackup.Create(path);
            Assert.Equal(3, Directory.GetFiles(DbBackup.BackupDir(path), "*.db").Length);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_web_form_application_gets_no_recipients_to_choose_from()
    {
        var c = new Company { Name = "A", Source = "jobindex", Domain = "acme.dk", FoundEmails = "info@acme.dk" };
        Assert.Equal(["info@acme.dk"], Pipeline.EmailsForWriting(c));
        c.ApplyUrl = "https://www.jobindex.dk/vis-job/1";
        Assert.Empty(Pipeline.EmailsForWriting(c));
    }
}

public class ItJobsTests
{
    [Theory]
    [InlineData("Elev som datatekniker med speciale i programmering", PostingKind.ProgrammingApprentice)]
    [InlineData("IT-elev til vores udviklingsteam", PostingKind.ProgrammingApprentice)]
    [InlineData("Lærling – softwareudvikler", PostingKind.ProgrammingApprentice)]
    [InlineData("Bliv IT Supporter elev hos itm8", PostingKind.None)]   // andet speciale: han skifter ikke
    [InlineData("Datatekniker-elev med speciale i infrastruktur", PostingKind.None)]
    [InlineData("Junior .NET-udvikler", PostingKind.ItJob)]
    [InlineData("IT-supporter til vores servicedesk", PostingKind.ItJob)]
    [InlineData("Systemadministrator", PostingKind.ItJob)]
    [InlineData("Bliv salgselev hos Synoptik", PostingKind.None)]
    [InlineData("Administrativ kontorelev til Letbanen", PostingKind.None)]
    [InlineData("Finmekanikerlærling til DTU Construct", PostingKind.None)]
    [InlineData("Senior Backend Developer (C#)", PostingKind.None)]
    [InlineData("IT-projektleder", PostingKind.None)]
    [InlineData("Udviklingschef", PostingKind.None)]
    [InlineData("Cloud Architect", PostingKind.None)]
    [InlineData("Studentermedhjælper til IT-afdelingen", PostingKind.None)]
    [InlineData("Servicetekniker til elevatorer", PostingKind.None)]
    [InlineData("Make it happen – kundeservicemedarbejder", PostingKind.None)]
    [InlineData("IT-supportelev - IT Service", PostingKind.None)]
    [InlineData("Junior udvikler med relevant uddannelse", PostingKind.ItJob)]
    [InlineData("Erfaren Fullstack Udvikler", PostingKind.None)]
    [InlineData("Forretningsudvikler med fokus på IT", PostingKind.None)]
    [InlineData("Adjunkt eller Lektor i Cybersikkerhed", PostingKind.None)]
    [InlineData("Netværks Test Ingeniør", PostingKind.None)]
    [InlineData("Infrastrukturspecialist til storage", PostingKind.None)]
    [InlineData("Finance Assistant til IT-virksomhed", PostingKind.None)]
    public void Postings_are_sorted_by_title(string title, PostingKind expected) =>
        Assert.Equal(expected, ItJobs.Classify(title));

    [Fact]
    public void A_source_can_say_it_is_an_apprenticeship_even_if_the_title_does_not()
    {
        Assert.Equal(PostingKind.ProgrammingApprentice, ItJobs.Classify("Softwareudvikler", isApprenticeship: true));
        Assert.Equal(PostingKind.None, ItJobs.Classify("IT-supporter", isApprenticeship: true));
    }

    [Fact]
    public void The_kind_is_read_back_from_the_stored_ad_text()
    {
        var c = new Company { Name = "A", Source = "jobindex", JobAdText = ItJobs.AdText("IT-supporter", PostingKind.ItJob, "Ishøj", "Tekst") };
        Assert.Equal(PostingKind.ItJob, ItJobs.KindOf(c));
        Assert.Equal(PostingKind.None, ItJobs.KindOf(new Company { Name = "B", Source = "x", JobAdText = "Titel: IT-supporter elev\nOmråde: Køge" }));
        // Gamle opslag gemt som "elev i anden IT" læses ud fra titlen: de søges ikke længere
        Assert.Equal(PostingKind.None, ItJobs.KindOf(new Company { Name = "B2", Source = "x", JobAdText = "Titel: IT-supportelev\nType: Elev/lærling i IT (ikke programmering)" }));
        Assert.Equal(PostingKind.ProgrammingApprentice, ItJobs.KindOf(new Company { Name = "C", Source = "laerepladsen", JobAdText = "Elevplads i programmering" }));
        Assert.Equal(PostingKind.None, ItJobs.KindOf(new Company { Name = "D", Source = "manual", JobAdText = "Opslag sat op i hånden" }));
    }

    [Fact]
    public void Recruitment_systems_are_not_company_websites()
    {
        Assert.True(ItJobs.IsAtsHost("candidate.hr-manager.net"));
        Assert.True(ItJobs.IsAtsHost("acme.emply.net"));
        Assert.True(ItJobs.IsAtsHost("www.jobindex.dk"));
        Assert.False(ItJobs.IsAtsHost("www.acme.dk"));
        Assert.False(ItJobs.IsAtsHost("notemply.net"));
    }

    [Fact]
    public void A_posting_without_an_email_is_applied_for_via_the_posting()
    {
        Assert.True(ItJobs.ApplyViaPosting(new Company { Name = "A", Source = "jobindex", JobAdUrl = "https://www.jobindex.dk/vis-job/1" }));
        // Opslaget nævner selv adressen: send på mail
        Assert.False(ItJobs.ApplyViaPosting(new Company { Name = "B", Source = "jobindex", JobAdUrl = "https://www.jobindex.dk/vis-job/2",
            SourceContactEmail = "job@acme.dk", JobAdText = "Titel: IT-supporter\nSend ansøgning til job@acme.dk" }));
        // En gammel, generel kontakt fra en anden kilde (fx dtu@dtu.dk), som opslaget ikke nævner: søg via opslaget
        Assert.True(ItJobs.ApplyViaPosting(new Company { Name = "B2", Source = "laerepladsen+jobindex", JobAdUrl = "https://www.jobindex.dk/vis-job/3",
            SourceContactEmail = "info@acme.dk", JobAdText = "Titel: IT-supportelev\nSøg via knappen" }));
        Assert.False(ItJobs.ApplyViaPosting(new Company { Name = "C", Source = "laerepladsen", JobAdUrl = "https://www.laerepladsen.dk" }));
        Assert.False(ItJobs.ApplyViaPosting(new Company { Name = "D", Source = "cvr" }));
    }

    [Fact]
    public void Apprenticeships_in_the_own_speciale_come_before_other_postings()
    {
        Company With(string title, PostingKind k) => new() { Name = title, Source = "jobindex", JobAdUrl = "u", JobAdText = ItJobs.AdText(title, k, null, null) };
        var prog = Pipeline.Priority(With("Elev programmering", PostingKind.ProgrammingApprentice));
        var job = Pipeline.Priority(With("IT-supporter", PostingKind.ItJob));
        Assert.True(prog > job);
        Assert.True(job > Pipeline.Priority(new Company { Name = "Uopfordret", Source = "cvr" }));
    }

    [Fact]
    public void The_letter_is_angled_to_the_kind_of_posting()
    {
        var job = new Company { Name = "Acme", Source = "jobindex", JobAdUrl = "u", JobAdText = ItJobs.AdText("IT-supporter", PostingKind.ItJob, null, null) };
        Assert.Contains("ikke en elevplads", Prompts.BuildCompanyMessage(job, []));
        Assert.DoesNotContain("skift", Prompts.BuildCompanyMessage(job, []));
        var prog = new Company { Name = "Acme", Source = "jobindex", JobAdUrl = "u", JobAdText = ItJobs.AdText("Elev programmering", PostingKind.ProgrammingApprentice, null, null) };
        Assert.DoesNotContain("skifter speciale", Prompts.BuildCompanyMessage(prog, []));
    }

    [Fact]
    public async Task A_new_posting_revives_a_company_without_email_and_is_reported_for_one_already_applied_to()
    {
        var path = Path.Combine(Path.GetTempPath(), $"autocv-test-{Guid.NewGuid():N}.db");
        try
        {
            await using var db = AppDb.Create(path);
            db.Companies.AddRange(
                new Company { Name = "Uden Mail ApS", Source = "laerepladsen", Status = CompanyStatus.NoEmail },
                new Company { Name = "Søgt ApS", Source = "laerepladsen", Status = CompanyStatus.Sent },
                new Company { Name = "Nej Tak ApS", Source = "laerepladsen", Status = CompanyStatus.DoNotContact });
            await db.SaveChangesAsync();
            var notes = new List<string>();
            Company Ad(string name) => new() { Name = name, Source = "jobindex", JobAdUrl = "https://www.jobindex.dk/vis-job/" + name.Length,
                JobAdText = ItJobs.AdText("IT-supporter", PostingKind.ItJob, null, null) };
            await CompanyUpsert.UpsertAsync(db, [Ad("Uden Mail ApS"), Ad("Søgt ApS"), Ad("Nej Tak ApS")], default, notes.Add);

            Assert.Equal(CompanyStatus.New, db.Companies.Single(c => c.Name == "Uden Mail ApS").Status);
            Assert.Equal(CompanyStatus.Sent, db.Companies.Single(c => c.Name == "Søgt ApS").Status);
            Assert.Equal(CompanyStatus.DoNotContact, db.Companies.Single(c => c.Name == "Nej Tak ApS").Status);
            Assert.Contains(notes, n => n.Contains("Søgt ApS") && n.Contains("IT-supporter"));
            Assert.DoesNotContain(notes, n => n.Contains("Nej Tak") || n.Contains("Uden Mail"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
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

public class InboxTextTests
{
    [Fact]
    public void Cp1252_control_chars_become_real_quotes_and_dashes()
    {
        Assert.Equal("vælger du ”Job hos os” – €5", Text.FixCp1252("vælger du \u0094Job hos os\u0094 \u0096 \u00805"));
        Assert.Equal("Hej Alex, æøå", Text.FixCp1252("Hej Alex, æøå"));
    }

    [Fact]
    public void Later_reply_in_same_thread_keeps_the_earlier_one()
    {
        var first = InboxChecker.MergeReply("Vi tager desværre ikke elever.", new DateTime(2026, 12, 1, 10, 0, 0), null, null);
        Assert.Equal("Vi tager desværre ikke elever.", first);

        var merged = InboxChecker.MergeReply("Super fint. Vi holder kontakten", new DateTime(2026, 12, 1, 15, 28, 0),
            first, new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc));
        Assert.StartsWith("[01.12] Super fint", merged);
        Assert.Contains("Vi tager desværre ikke elever.", merged);
    }

    [Fact]
    public void Auto_reply_is_reported_only_once()
    {
        var app = new Application { ToEmail = "job@acme.dk", Subject = "s", Body = "b" };
        var received = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
        Assert.True(InboxChecker.RegisterAutoReply(app, received));
        Assert.False(InboxChecker.RegisterAutoReply(app, received));           // næste tjek: samme autosvar
        Assert.True(InboxChecker.RegisterAutoReply(app, received.AddDays(1))); // et nyt autosvar senere
    }

    [Fact]
    public async Task Dropped_connection_reconnects_and_retries_the_same_call()
    {
        int calls = 0, reconnects = 0;
        var result = await InboxChecker.RetryAsync(
            () => ++calls == 1 ? throw new IOException("10054") : Task.FromResult("mail"),
            () => { reconnects++; return Task.CompletedTask; }, TimeSpan.Zero, CancellationToken.None);
        Assert.Equal("mail", result);
        Assert.Equal((2, 1), (calls, reconnects));
    }

    [Fact]
    public async Task Retry_gives_up_after_three_attempts_and_never_retries_other_errors()
    {
        int calls = 0;
        await Assert.ThrowsAsync<IOException>(() => InboxChecker.RetryAsync<string>(
            () => { calls++; throw new IOException("død"); }, () => Task.CompletedTask, TimeSpan.Zero, CancellationToken.None));
        Assert.Equal(3, calls);

        calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => InboxChecker.RetryAsync<string>(
            () => { calls++; throw new InvalidOperationException("forkert adgangskode"); }, () => Task.CompletedTask, TimeSpan.Zero, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Signature_images_are_removed_but_links_in_the_text_stay()
    {
        var text = "Hold øje HER<https://example.com/ledige-stillinger> Hilsen hr@acme.dk<mailto:hr@acme.dk> "
                 + "[cid:image001.png@01DD8329.26F7E160] [cid:image002.png@01DD8329]<https://www.acme.dk/>";
        var clean = Text.Squash(InboxChecker.StripMailNoise(text));
        Assert.Equal("Hold øje HER<https://example.com/ledige-stillinger> Hilsen hr@acme.dk", clean);
    }

    private static MimeKit.MimeMessage Mail(string subject, params (string Name, string Value)[] headers)
    {
        var m = new MimeKit.MimeMessage { Subject = subject };
        foreach (var (n, v) in headers) m.Headers.Add(n, v);
        return m;
    }

    [Theory]
    [InlineData("Re: Datatekniker-elev", "Dette er en automatisk genereret besked. Vi har modtaget din henvendelse og oprettet sag #6222.")]
    [InlineData("Re: Datatekniker-elev", "THIS IS AN AUTO REPLY Thank you for your interest. We have received your application.")]
    [InlineData("Re: Datatekniker-elev", "This is an automatically generated message, please do not reply.")]
    [InlineData("Re: Datatekniker-elev", "Tak for din henvendelse. Vi har modtaget den og registreret den med sagsnummer CAS-141061-G3N7K3.")]
    [InlineData("Fraværende: Datatekniker-elev", "Jeg er tilbage mandag.")]
    [InlineData("Re: Datatekniker-elev", "Hej Alex, Jeg er Acmes AI-assistent og hjælper dig med det samme. Du kan altid bede om en supportmedarbejder.")]
    [InlineData("Re: Datatekniker-elev", "Hi Alex, I'm Fin, an AI assistant. Thanks for sharing your application.")]
    [InlineData("Re: Datatekniker-elev", "Dear Alex, Thank you for applying for the *Datatekniker Elev* position. We have received your application and will be in touch soon. Best regards, The Hiring Team")]
    public void Auto_replies_are_recognised_by_subject_or_first_lines(string subject, string body) =>
        Assert.True(InboxChecker.IsAutoReply(Mail(subject), body));

    [Fact]
    public void Support_bot_rating_requests_are_auto_replies()
    {
        Assert.True(InboxChecker.IsAutoReply(Mail("Re: Datatekniker-elev"), "Vurdér din samtale"));
        var fromBot = Mail("Re: Datatekniker-elev");
        fromBot.From.Add(new MimeKit.MailboxAddress("Acme AI Assistant from Acme", "support@acme.dk"));
        Assert.True(InboxChecker.IsAutoReply(fromBot, "Tak for din besked."));
        var aiFra = Mail("Re: Datatekniker-elev");
        aiFra.From.Add(new MimeKit.MailboxAddress("Acme AI fra Acme", "info@acme.dk"));
        Assert.True(InboxChecker.IsAutoReply(aiFra, "Hej Alex"));
        Assert.True(InboxChecker.IsAutoReply(Mail("Re: Datatekniker-elev"),
            "Hej Alex Tak fordi du skrev til os. Vi håber, du fik den hjælp, du havde brug for. Vil du give os din feedback?"));
        var person = Mail("Re: Datatekniker-elev");
        person.From.Add(new MimeKit.MailboxAddress("Aino Hansen", "ah@acme.dk"));
        Assert.False(InboxChecker.IsAutoReply(person, "Hej Alex, tak for din ansøgning."));
    }

    [Theory]
    [InlineData("Hi Alex I have forwarded your email onto our development department. /Kate")]
    [InlineData("Hej Alex, Din mail er videresendt til René i cc. Mvh Martin")]
    [InlineData("Hej Alex, jeg har sendt din ansøgning videre til vores udviklingschef. Mvh Sanne")]
    public void A_short_forward_notice_is_not_an_answer(string text) =>
        Assert.True(InboxChecker.IsForwardNotice(text));

    [Theory]
    [InlineData("Hej Alex, vi har desværre ingen lærepladser, men jeg har videresendt din mail til HR, så de kan gemme den.")]
    [InlineData("Hi Alex, I forwarded it, but we are not hiring apprentices this year.")]
    [InlineData("Hej Alex, tak for din ansøgning. Kan du komme til en samtale på torsdag kl. 10?")]
    public void A_real_answer_is_not_a_forward_notice(string text) =>
        Assert.False(InboxChecker.IsForwardNotice(text));

    [Fact]
    public void A_person_who_mentions_an_ai_assistant_is_not_a_bot() =>
        Assert.False(InboxChecker.IsAutoReply(Mail("Re: Datatekniker-elev"),
            "Hej Alex, jeg er udviklingschef her, og vi bygger en AI-assistent til vores kunder. Ring gerne."));

    [Fact]
    public void A_forward_without_own_text_is_not_a_reply()
    {
        var forward = "\nFra: Alex <alex@example.dk>\nSendt: 8. december 2026 09:03\nTil: Info <info@acme.dk>\nEmne: Datatekniker-elev\n\nHej Acme\nJeg søger læreplads.";
        Assert.True(InboxChecker.HasNoOwnText(forward));
        Assert.True(InboxChecker.HasNoOwnText("> Hej Acme\n> Jeg søger læreplads."));
        Assert.False(InboxChecker.HasNoOwnText("Til HR: se nedenfor.\n" + forward));
    }

    [Fact]
    public void A_forward_to_hr_becomes_the_follow_up_address()
    {
        var app = new Application { ToEmail = "info@acme.dk", Subject = "s", Body = "b" };
        MimeKit.MimeMessage Fwd(string from, string[] to, string[] cc)
        {
            var m = new MimeKit.MimeMessage();
            m.From.Add(MimeKit.MailboxAddress.Parse(from));
            foreach (var t in to) m.To.Add(MimeKit.MailboxAddress.Parse(t));
            foreach (var c in cc) m.Cc.Add(MimeKit.MailboxAddress.Parse(c));
            return m;
        }
        Assert.Equal("personale@acme.dk", InboxChecker.ForwardedTo(Fwd("kim@acme.dk", ["personale@acme.dk"], ["alex@gmail.com"]), app, "alex@gmail.com"));
        // to kolleger: uklart hvem, så ingen ændring
        Assert.Null(InboxChecker.ForwardedTo(Fwd("kim@acme.dk", ["hr@acme.dk", "dev@acme.dk"], ["alex@gmail.com"]), app, "alex@gmail.com"));
        // en adresse uden for firmaets domæne, afsenderen selv eller en "aldrig"-adresse bruges ikke
        Assert.Null(InboxChecker.ForwardedTo(Fwd("kim@acme.dk", ["alex@gmail.com", "x@partner.dk"], ["kim@acme.dk"]), app, "alex@gmail.com"));
        Assert.Null(InboxChecker.ForwardedTo(Fwd("kim@acme.dk", ["investor@acme.dk"], []), app, "alex@gmail.com"));
    }

    [Fact]
    public void A_helpdesk_update_yields_the_newest_comment_from_a_person()
    {
        var zendesk = "##- Please type your reply above this line -##\n\n(DK) Din forespørgsel (46431) er blevet opdateret.\n\n" +
            "----------------------------------------------\n\nService desk, Dec 7, 2026, 11:45 GMT+1\n\nKære Alex\n\nTak for din flotte ansøgning.\n" +
            "Vi ansætter desværre ikke elever i vinterhalvåret.\n\n----------------------------------------------\n\n" +
            "Alex Jensen, Dec 4, 2026, 10:24 GMT+1\n\nHej Acme\nJeg søger læreplads.";
        var comment = InboxChecker.HelpdeskComment(zendesk);
        Assert.NotNull(comment);
        Assert.StartsWith("Kære Alex", comment);
        Assert.Contains("desværre", comment);
        Assert.DoesNotContain("Jeg søger læreplads", comment);

        // Danske datoer, og stiplet linje lige under overskriften
        Assert.StartsWith("Hej Alex", InboxChecker.HelpdeskComment(
            "Din henvendelse 2025110 er blevet opdateret.\n\n----------------------------------------------\n\nKim, 4. dec. 2026 14.57 CET\n\nHej Alex\n\nVi søger ikke."));
        Assert.StartsWith("Hej Alex", InboxChecker.HelpdeskComment(
            "Your request (#7320) has been updated.\n----------------------------------------------\n\nSam Berg, Dec 3, 2026, 1:14 PM CST\n\nHej Alex,\nAnsøgninger via vores website."));

        // "Din henvendelse er modtaget" uden en kommentar fra en person er stadig et autosvar
        Assert.Null(InboxChecker.HelpdeskComment("#--please type your reply above this line--#\n\nKære Alex\n\nDin henvendelse er modtaget.\n\n" +
            "--------------------------------\nDenne e-mail er en service fra Acme A/S.\n\n[V1G755-6K9KZ]"));
        // En almindelig mail med en stiplet linje er ikke en helpdesk-mail
        Assert.Null(InboxChecker.HelpdeskComment("Hej Alex\n\nTak.\n\n----------------------------------------------\n\nKim, 4. dec. 2026 14.57 CET\n\nnoget"));
    }

    [Fact]
    public void A_delay_notice_is_not_a_bounce_but_the_final_failure_is()
    {
        Assert.True(InboxChecker.IsDelayNotice("Delivery Status Notification (Delay)",
            "** Delivery incomplete ** There was a temporary problem delivering your message to info@tt.dk. Gmail will retry for 45 more hours."));
        Assert.True(InboxChecker.IsDelayNotice("Warning: message 1abc delayed 24 hours", "This message has not yet been delivered."));
        Assert.False(InboxChecker.IsDelayNotice("Delivery Status Notification (Failure)",
            "** Message not delivered ** There was a problem delivering your message to info@tt.dk. [tt.dk 93.191.156.193: timed out]"));
        Assert.False(InboxChecker.IsDelayNotice("Mail delivery failed: returning message to sender", "550 5.1.1 User unknown"));
    }

    [Fact]
    public void Auto_reply_headers_count_but_auto_submitted_no_does_not()
    {
        Assert.True(InboxChecker.IsAutoReply(Mail("Re: x", ("Auto-Submitted", "auto-replied")), "Hej"));
        Assert.True(InboxChecker.IsAutoReply(Mail("Re: x", ("X-Autoreply", "yes")), "Hej"));
        Assert.True(InboxChecker.IsAutoReply(Mail("Re: x", ("Precedence", "auto_reply")), "Hej"));
        Assert.False(InboxChecker.IsAutoReply(Mail("Re: x", ("Auto-Submitted", "no")), "Hej"));
    }

    [Fact]
    public void Real_replies_are_not_auto_replies_even_if_they_mention_one_further_down()
    {
        Assert.False(InboxChecker.IsAutoReply(Mail("Re: Datatekniker-elev"),
            "Kære Alex Tak for din mail. Vi modtager desværre ikke ansøgninger via e-mail, men kun via vores karriereside."));
        var longReply = "Hej Alex, tak for din ansøgning. " + new string('x', 300) + " PS: du fik nok et automatisk svar fra vores system.";
        Assert.False(InboxChecker.IsAutoReply(Mail("Re: Datatekniker-elev"), longReply));
    }

    [Theory]
    [InlineData("Tak, vi vender tilbage.\n---- on Fri, 04 Dec 2026 10:08:00 +0100 \"Alex\"<alex@example.dk> wrote ----\nHej Ticketbutler")] // Zoho Desk
    [InlineData("Tak, vi vender tilbage.\nDen fre. 4. dec. 2026 kl. 10.08 skrev Alex <alex@example.dk>:\nHej")]
    [InlineData("Tak, vi vender tilbage.\nOn Fri, Dec 4, 2026 at 10:08 AM Alex <alex@example.dk> wrote:\nHej")]
    public void Quoted_thread_is_cut_off(string text) =>
        Assert.Equal("Tak, vi vender tilbage.", InboxChecker.StripQuoted(text).Trim());
}

public class FollowUpTests
{
    private static Application App(string companyName, string subject, string? contact = null) =>
        new() { Company = new Company { Name = companyName, Source = "test" }, ToEmail = "job@acme.dk", Subject = subject, Body = "b", ContactName = contact };

    [Fact]
    public void Greeting_uses_the_name_from_the_subject_not_the_registered_name()
    {
        Assert.Equal("Milestone Systems", Pipeline.GreetingName(App("MILESTONE SYSTEMS A/S", "Att.: udviklingschef – Datatekniker-elev (C#/.NET) søger læreplads hos Milestone Systems")));
        Assert.Equal("Caroline", Pipeline.GreetingName(App("MONSIDO ApS", "Datatekniker-elev søger læreplads hos Monsido", "Caroline Painter")));
        // emnet nævner ikke firmaet: det registrerede navn bruges
        Assert.Equal("ACME A/S", Pipeline.GreetingName(App("ACME A/S", "Uopfordret ansøgning: datatekniker-elev")));
    }
}

public class ReplyDraftTests
{
    [Fact]
    public void Reply_files_are_read_from_json_and_a_missing_file_is_reported()
    {
        var existing = Path.GetTempFileName();
        try
        {
            var json = $$"""[{"app": 7, "to": "a@b.dk", "body": "Hi", "files": [{{JsonSerializer.Serialize(existing)}}, "C:/findes/ikke.pdf"]}]""";
            var d = JsonSerializer.Deserialize<List<Pipeline.ReplyDraft>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))![0];
            Assert.Equal(2, d.Files!.Count);
            Assert.Equal(["C:/findes/ikke.pdf"], Pipeline.MissingFiles(d));
            Assert.Empty(Pipeline.MissingFiles(d with { Files = null }));
        }
        finally { File.Delete(existing); }
    }
}

public class StateEmployerTests
{
    [Theory]
    [InlineData("Eksempelstyrelsen")]
    [InlineData("Styrelsen for Eksempler")]
    [InlineData("Eksempelministeriet")]
    [InlineData("Statens Eksempelinstitut")]
    [InlineData("Forsvarets Eksempeltjeneste")]
    [InlineData("Flådestation Eksempel")]
    [InlineData("Rigspolitiet")]
    [InlineData("Eksempelby Politi")]
    [InlineData("Eksempel Universitet")]
    [InlineData("IT-Universitetet i Eksempelby")]
    [InlineData("Danmarks Statistik")]
    [InlineData("Arbejdstilsynet")]
    [InlineData("Skatteforvaltningen")]
    public void State_employers_get_no_unsolicited_application(string name)
    {
        var c = new Company { Name = name, Source = "test" };
        Assert.True(StateEmployer.SkipUnsolicited(c));
        c.JobAdUrl = "https://job.example/opslag";
        Assert.False(StateEmployer.SkipUnsolicited(c)); // et opslag kan stadig besvares
    }

    [Theory]
    [InlineData("Politikens Eksempel A/S")]
    [InlineData("Eksempel Bestyrelsesservice ApS")]
    [InlineData("Eksempel Kommune")]
    [InlineData("Region Eksempel")]
    [InlineData("Eksempel Universitetshospital")]
    [InlineData("Staten og Kommunernes Eksempel A/S")]
    [InlineData("Acme Software ApS")]
    [InlineData("Eksempel Tilsynsservice ApS")]
    public void Companies_municipalities_and_regions_are_not_state(string name) =>
        Assert.False(StateEmployer.IsMatch(new Company { Name = name, Source = "test" }));

    [Theory]
    [InlineData("Eksempel Kommune", null)]
    [InlineData("Eksempelby Kommune, By- og Miljøområdet", null)]
    [InlineData("Eksempelby Rådhus", null)]
    [InlineData("Region Eksempel", null)]
    [InlineData("Koncernservice", "koncernservice.kk.dk")]   // Københavns Kommunes forvaltning uden "kommune" i navnet
    public void Municipalities_and_regions_get_no_unsolicited_application(string name, string? domain)
    {
        var c = new Company { Name = name, Source = "test", Domain = domain };
        Assert.True(StateEmployer.SkipUnsolicited(c));
        Assert.Equal(StateEmployer.MunicipalNote, StateEmployer.NoteFor(c));
        Assert.True(StateEmployer.IsSkipNote(StateEmployer.NoteFor(c)));
        c.JobAdUrl = "https://job.example/opslag";
        Assert.False(StateEmployer.SkipUnsolicited(c)); // et opslag kan stadig besvares
    }

    [Theory]
    [InlineData("Staten og Kommunernes Eksempel A/S")]
    [InlineData("KommuneEksempel A/S")]
    [InlineData("Rådhuspladsens Eksempel ApS")]
    [InlineData("Eksempel Regionalservice ApS")]
    [InlineData("Acme Software ApS")]
    public void Companies_with_similar_names_are_not_municipal(string name) =>
        Assert.False(StateEmployer.SkipUnsolicited(new Company { Name = name, Source = "test" }));

    [Theory]
    [InlineData("Eksempel Station", "mil.dk")]
    [InlineData("XU - FA - Eksempelby", "ku.dk")]   // universitet med forkortet navn fra lærepladsen.dk
    [InlineData("DTU Eksempel", "eksempel.dtu.dk")]
    [InlineData("Eksempel Statistik", "dst.dk")]
    [InlineData("CITA", "royaldanishacademy.com")]   // forskningscenter på Det Kongelige Akademi
    public void State_domain_counts_even_with_a_plain_name(string name, string domain) =>
        Assert.True(StateEmployer.IsMatch(new Company { Name = name, Source = "test", Domain = domain }));

    [Fact]
    public void Similar_domains_are_not_state() =>
        Assert.False(StateEmployer.IsMatch(new Company { Name = "Eksempel ApS", Source = "test", Domain = "sku.dk" }));
}

public class NeverRecipientTests
{
    [Theory]
    [InlineData("investor@acme.dk")]
    [InlineData("regnskabsservice@acme.dk")]
    [InlineData("faktura@acme.dk")]
    [InlineData("okonomi@acme.dk")]
    [InlineData("finance@acme.dk")]
    [InlineData("GDPR@acme.dk")]
    [InlineData("noreply@acme.dk")]
    public void Never_used_as_recipient(string email)
    {
        Assert.True(EmailExtractor.IsNeverRecipient(email));
        Assert.True(EmailExtractor.Score(email, Domains.EmailDomain(email)) < 40);
        Assert.Empty(Pipeline.CandidateEmails(new Company { Name = "X", Source = "test", Domain = Domains.EmailDomain(email), SourceContactEmail = email, FoundEmails = email }));
    }

    [Theory]
    [InlineData("irene@acme.dk")]      // "ir" kun som hele ordet
    [InlineData("info@acme.dk")]
    [InlineData("payroll.hr@acme.dk")] // ikke "pay" som hele ordet
    public void Ordinary_addresses_are_not_blocked(string email) =>
        Assert.False(EmailExtractor.IsNeverRecipient(email));
}

public class MailDomainCheckTests
{
    private static MailDomainCheck Fake(params (string domain, bool? ok)[] answers) =>
        new((d, _) => Task.FromResult(answers.FirstOrDefault(a => a.domain == d).ok));

    [Fact]
    public async Task Company_with_only_a_dead_domain_becomes_NoEmail()
    {
        var c = new Company { Name = "Museet", Source = "laerepladsen", Status = CompanyStatus.Enriched,
            Domain = "musset.dk", SourceContactEmail = "post@musset.dk" };
        var ok = await Pipeline.RemoveUndeliverableAsync(c, Fake(("musset.dk", false)), default);
        Assert.False(ok);
        Assert.Equal(CompanyStatus.NoEmail, c.Status);
        Assert.Null(c.SourceContactEmail);
        Assert.Contains("post@musset.dk", c.StatusNote);
    }

    [Fact]
    public async Task Dead_source_contact_is_dropped_but_live_website_address_is_kept()
    {
        var c = new Company { Name = "Acme", Source = "laerepladsen", Status = CompanyStatus.Enriched,
            Domain = "acme.dk", SourceContactEmail = "hr@acme-gammel.dk", FoundEmails = "job@acme.dk" };
        var ok = await Pipeline.RemoveUndeliverableAsync(c, Fake(("acme-gammel.dk", false), ("acme.dk", true)), default);
        Assert.True(ok);
        Assert.Equal(CompanyStatus.Enriched, c.Status);
        Assert.Equal(["job@acme.dk"], Pipeline.CandidateEmails(c));
    }

    [Fact]
    public async Task Unknown_dns_answer_never_blocks()
    {
        var c = new Company { Name = "Acme", Source = "test", Status = CompanyStatus.Enriched, Domain = "acme.dk", FoundEmails = "job@acme.dk" };
        Assert.True(await Pipeline.RemoveUndeliverableAsync(c, Fake(("acme.dk", null)), default));
        Assert.Equal("job@acme.dk", c.FoundEmails);
    }

    [Fact]
    public async Task Real_dns_lookup_rejects_a_misspelled_domain()
    {
        // Rigtigt DNS-opslag (.invalid findes aldrig, RFC 2606). Uden netværk er svaret null (ukendt), og så fejler testen ikke.
        var dns = new MailDomainCheck();
        Assert.NotEqual(true, await dns.CanReceiveAsync("post@stavefejl.invalid"));
        Assert.NotEqual(false, await dns.CanReceiveAsync("someone@gmail.com"));
    }
}

public class PostingRouteTests
{
    [Fact]
    public void A_posting_goes_to_the_hand_written_list_and_an_unsolicited_lead_stays_in_the_writing_queue()
    {
        var posting = new Company
        {
            Name = "Acme", Source = "jobindex", Status = CompanyStatus.Enriched, JobAdUrl = "https://www.jobindex.dk/vis-job/h1",
            JobAdText = ItJobs.AdText("Elev som datatekniker, programmering", PostingKind.ProgrammingApprentice, "Køge", null),
        };
        Assert.True(Pipeline.RouteToPostings(posting));
        Assert.Equal(CompanyStatus.Posting, posting.Status);
        Assert.Equal("Elev som datatekniker, programmering", ItJobs.TitleOf(posting));

        var unsolicited = new Company { Name = "Beta", Source = "laerepladsen", Status = CompanyStatus.Enriched };
        Assert.False(Pipeline.RouteToPostings(unsolicited));
        Assert.Equal(CompanyStatus.Enriched, unsolicited.Status);
    }

    [Fact]
    public async Task Marking_a_posting_applied_counts_as_sent_with_no_follow_up_mail()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AutoCV.slnx"))) root = root.Parent!;
        var path = Path.Combine(Path.GetTempPath(), $"autocv-posting-{Guid.NewGuid():N}.db");
        try
        {
            int fresh, drafted;
            await using (var db = AppDb.Create(path))
            {
                var a = new Company { Name = "Acme", Source = "jobindex", Status = CompanyStatus.Posting, JobAdUrl = "https://x.example/1", JobAdText = "Titel: Elev i IT-support" };
                var b = new Company { Name = "Beta", Source = "jobindex", Status = CompanyStatus.Posting, JobAdUrl = "https://x.example/2", JobAdText = "Titel: IT-supporter" };
                db.Companies.AddRange(a, b);
                await db.SaveChangesAsync();
                db.Applications.Add(new Application { CompanyId = b.Id, ToEmail = "", Subject = "gammelt udkast", Body = "x" });
                await db.SaveChangesAsync();
                (fresh, drafted) = (a.Id, b.Id);
            }
            var opts = new AutoCvOptions { DatabasePath = path };
            var pipeline = new Pipeline(opts, new CvrOptions(), new Paths(root.FullName), new HttpClient());

            Assert.Contains("Søgt via opslaget", await pipeline.MarkAppliedAsync(fresh, null, default));
            Assert.Contains("Søgt via opslaget", await pipeline.MarkAppliedAsync(drafted, null, default));
            Assert.Contains("allerede søgt", await pipeline.MarkAppliedAsync(fresh, null, default));

            await using var check = AppDb.Create(path);
            Assert.All(check.Companies, c => Assert.Equal(CompanyStatus.Sent, c.Status));
            Assert.Equal(2, check.Applications.Count());
            Assert.All(check.Applications, x => { Assert.NotNull(x.SentAt); Assert.Null(x.FollowUpDue); Assert.True(x.IsJobAdReply || x.Subject == "gammelt udkast"); });
            Assert.Equal("Elev i IT-support", check.Applications.Single(x => x.CompanyId == fresh).Subject);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}

public class ExternalAdLinkTests
{
    private static AngleSharp.Dom.IDocument Doc(string html) => new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);

    [Fact]
    public void Finds_the_full_ad_behind_se_jobbet_and_skips_links_to_other_ads()
    {
        var page = new Uri("https://www.jobindex.dk/vis-job/h1718873");
        var doc = Doc("""
            <a href="/c?t=h1719741&amp;ctx=w">Se jobbet</a>
            <a href="https://acme.recruiting.example/vacancy/23" target="_blank"> Se jobbet </a>
            """);
        Assert.Equal("https://acme.recruiting.example/vacancy/23", JobindexRssSource.ExternalAdLink(doc, page));
        Assert.Null(JobindexRssSource.ExternalAdLink(Doc("""<a href="/c?t=h1&amp;ctx=w">Se jobbet</a><a href="https://x.example">Læs mere</a>"""), page));
    }

    [Fact]
    public void On_it_jobbank_the_full_ad_is_a_jobannonce_page_on_the_same_site()
    {
        var page = new Uri("https://www.it-jobbank.dk/vis-job/h1722333");
        var doc = Doc("""<a href="https://www.it-jobbank.dk/jobannonce/h1722333/elev">Se annonce</a>""");
        Assert.Equal("https://www.it-jobbank.dk/jobannonce/h1722333/elev", JobindexRssSource.ExternalAdLink(doc, page));
        Assert.True(ItJobs.IsAtsHost("techcollege.recruiting.mindkey-app.com"));
    }
}
