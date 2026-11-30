using System.Text.RegularExpressions;
using AutoCV.Data;
using AutoCV.Documents;
using AutoCV.Writing;

namespace AutoCV.Tests;

public class DocumentTests
{
    private static string RepoFile(string rel)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "AutoCV.slnx"))) return Path.Combine(d.FullName, rel);
        throw new FileNotFoundException(rel);
    }

    private static CvData Cv() => CvData.Load(RepoFile("profile/cv.example.json"));

    private static int PageCount(byte[] pdf) =>
        Regex.Matches(System.Text.Encoding.Latin1.GetString(pdf), @"/Type\s*/Page(?![s\w])").Count;

    [Fact]
    public void Cv_json_loads_with_projects_and_skills()
    {
        var cv = Cv();
        Assert.Equal("Alex Eksempel", cv.Name);
        Assert.Contains(cv.Projects, p => p.Id == "chatapp");
        Assert.Contains("C#", cv.AllSkills);
        Assert.Equal(cv.Projects.Count, cv.Projects.Select(p => p.Id).Distinct().Count()); // unikke id'er
    }

    [Fact]
    public void Tailored_cv_is_exactly_one_page_even_with_long_projects()
    {
        var cv = Cv();
        var longest = cv.Projects.OrderByDescending(p => p.Bullets.Sum(b => b.Length)).Take(3).Select(p => p.Id).ToList();
        var t = new CvTailoring(cv.DefaultHeadline, cv.DefaultProfile + " " + cv.DefaultProfile[..200], longest, ["C#", "Azure"]);
        var photo = RepoFile("profile/photo-round.png");
        var pdf = PdfRenderer.RenderCv(cv, t, File.Exists(photo) ? photo : null);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal(1, PageCount(pdf));
    }

    [Fact]
    public void Letter_renders_one_page()
    {
        var letter = Letter.Parse("# Overskrift\n## Hvorfor Acme?\nFordi.\n## Det kan jeg allerede\n- A\n- B\n- C\n## Det praktiske\nKan starte nu.");
        var pdf = PdfRenderer.RenderLetter(Cv(), letter, "Acme ApS", "Mads", new DateTime(2026, 12, 1));
        Assert.Equal(1, PageCount(pdf));
    }

    [Fact]
    public void Letter_text_round_trips()
    {
        var l = new Letter("Overskrift", [new("Hvorfor Acme?", "To fakta."), new("Det kan jeg allerede", "- SOPChat\n- TaxaPris\n- Nabolys")]);
        var back = Letter.Parse(l.ToText());
        Assert.Equal(l.Headline, back.Headline);
        Assert.Equal(2, back.Sections.Count);
        Assert.Equal("- SOPChat\n- TaxaPris\n- Nabolys", back.Sections[1].Text);
    }

    [Fact]
    public void Builder_attaches_tailored_cv_and_letter_or_falls_back_to_static_cv()
    {
        var root = RepoFile("");
        var staticCv = Path.Combine(Path.GetTempPath(), "fast-cv.pdf");
        File.WriteAllText(staticCv, "%PDF-1.4");
        var docs = new DocumentBuilder(new AutoCvOptions { CvDataPath = "profile/cv.example.json", CvPath = staticCv }, new AutoCV.Paths(root));
        var company = new Company { Name = "Acme/Danmark ApS", Source = "x" };
        var tailored = new Application { ToEmail = "a@b.dk", Subject = "s", Body = "b", Company = company, CvProfile = "Profil", CvProjectIds = "prisberegner,chatapp", LetterText = "# H\n## A\nTekst" };
        var files = docs.AttachmentsFor(tailored);
        Assert.Equal(["Alex Eksempel - CV.pdf", "Alex Eksempel - Ansøgning til Acme-Danmark ApS.pdf"], files.Select(f => f.FileName).ToList());

        var plain = new Application { ToEmail = "a@b.dk", Subject = "s", Body = "b", Company = company };
        Assert.Equal(["fast-cv.pdf"], docs.AttachmentsFor(plain).Select(f => f.FileName).ToList());
    }
}

public class TailoringValidationTests
{
    private static readonly CvData Cv = CvData.Load(Path.Combine(FindRoot(), "profile/cv.example.json"));
    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "AutoCV.slnx"))) return d.FullName;
        throw new DirectoryNotFoundException();
    }

    private static string Words(int n) => string.Join(" ", Enumerable.Repeat("ord", n));

    private static WrittenApplication Good() => new(true, 8, "ok", "job@acme.dk", "", "Datatekniker-elev søger læreplads hos Acme", Words(120),
        new CvChoice("Backend-udvikler i C#/.NET · Datatekniker-elev", Words(70), ["chatapp", "prisberegner", "cloudapi"], ["C#", "Azure"]),
        new LetterChoice("Motiveret datatekniker-elev", [new("Hvorfor Acme?", Words(60)), new("Det kan jeg allerede", Words(110)), new("Det praktiske", Words(60))]));

    [Fact] public void Good_package_passes() => Assert.Null(ApplicationWriter.Validate(Good(), ["job@acme.dk"], Cv));
    [Fact] public void Unknown_project_fails() => Assert.Contains("Ukendt projekt", ApplicationWriter.Validate(Good() with { Cv = Good().Cv! with { ProjectIds = ["chatapp", "rumraket"] } }, ["job@acme.dk"], Cv));
    [Fact] public void Unknown_skill_fails() => Assert.Contains("Ukendt kompetence", ApplicationWriter.Validate(Good() with { Cv = Good().Cv! with { HighlightSkills = ["COBOL"] } }, ["job@acme.dk"], Cv));
    [Fact] public void Missing_letter_fails() => Assert.NotNull(ApplicationWriter.Validate(Good() with { Letter = null }, ["job@acme.dk"], Cv));
    [Fact] public void Too_short_letter_fails() => Assert.NotNull(ApplicationWriter.Validate(Good() with { Letter = new("H", [new("a", "kort"), new("b", "kort"), new("c", "kort")]) }, ["job@acme.dk"], Cv));

    [Fact]
    public void Schema_limits_projects_and_skills_to_cv_json()
    {
        var schema = System.Text.Json.JsonSerializer.Serialize(Prompts.OutputSchema(Cv));
        Assert.Contains("\"enum\":[\"chatapp\"", schema);
        Assert.Contains("\"letter\"", schema);
    }
}

public class SchemaUpgradeTests
{
    [Fact]
    public void Old_database_gets_new_columns_without_losing_data()
    {
        var path = Path.Combine(Path.GetTempPath(), $"autocv-old-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                // gammel version af tabellen uden de nye kolonner
                cmd.CommandText = """
                    CREATE TABLE "Companies" ("Id" INTEGER PRIMARY KEY AUTOINCREMENT, "Name" TEXT NOT NULL, "Source" TEXT NOT NULL, "Status" TEXT NOT NULL,
                      "ApprovedTrainingPlace" INTEGER NOT NULL, "NoUnsolicited" INTEGER NOT NULL, "CreatedAt" TEXT NOT NULL, "UpdatedAt" TEXT NOT NULL);
                    CREATE TABLE "Applications" ("Id" INTEGER PRIMARY KEY AUTOINCREMENT, "CompanyId" INTEGER NOT NULL, "ToEmail" TEXT NOT NULL, "Subject" TEXT NOT NULL,
                      "Body" TEXT NOT NULL, "IsJobAdReply" INTEGER NOT NULL, "CreatedAt" TEXT NOT NULL, "InputTokens" INTEGER NOT NULL, "OutputTokens" INTEGER NOT NULL);
                    INSERT INTO "Companies" ("Name","Source","Status","ApprovedTrainingPlace","NoUnsolicited","CreatedAt","UpdatedAt") VALUES ('Gammel ApS','cvr','New',0,0,'2026-01-01','2026-01-01');
                    """;
                cmd.ExecuteNonQuery();
            }
            using var db = AppDb.Create(path);
            var c = db.Companies.Single();
            Assert.Equal("Gammel ApS", c.Name);
            Assert.Null(c.HiringSignal);
            db.Applications.Add(new Application { CompanyId = c.Id, ToEmail = "a@b.dk", Subject = "s", Body = "b", LetterText = "# x", CvProfile = "p" });
            db.SaveChanges();
            Assert.Equal("# x", db.Applications.Single().LetterText);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}

public class DemoTests
{
    [Fact]
    public async Task Demo_mode_seeds_fictional_data_and_never_sends_or_calls_ai()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AutoCV.slnx"))) root = root.Parent!;
        var db = Path.Combine(Path.GetTempPath(), $"autocv-demo-{Guid.NewGuid():N}.db");
        try
        {
            AutoCV.Demo.Seed(db);
            var opts = new AutoCvOptions { DatabasePath = db, CvDataPath = AutoCV.Demo.CvDataPath };
            opts.Mail.FromAddress = "x@example.com"; opts.Mail.AppPassword = "x"; // selv med "rigtige" nøgler…
            var pipeline = new AutoCV.Pipeline(opts, new AutoCV.Discovery.CvrOptions(), new AutoCV.Paths(root.FullName), new HttpClient()) { DemoMode = true };
            var log = new List<string>();

            Assert.Equal(0, await pipeline.SendApprovedAsync(100, true, log.Add, default));
            await pipeline.WriteAsync(10, log.Add, default);
            Assert.All(log, l => Assert.Contains("Demo-tilstand", l));

            await using var ctx = pipeline.OpenDb();
            Assert.All(ctx.Companies, c => Assert.EndsWith(".example", c.Domain));
            Assert.Equal(3, ctx.Applications.Count(a => a.LetterText != null));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(db);
        }
    }
}
