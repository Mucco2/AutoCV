using System.Globalization;
using AutoCV;
using AutoCV.Discovery;
using AutoCV.Enrichment;
using AutoCV.Web;
using Microsoft.EntityFrameworkCore;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = new CultureInfo("da-DK");
Console.OutputEncoding = System.Text.Encoding.UTF8;

var paths = Paths.Discover();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});
builder.Configuration
    .AddJsonFile(Path.Combine(paths.Root, "appsettings.json"), optional: true)
    .AddJsonFile(Path.Combine(paths.Root, "appsettings.Local.json"), optional: true)
    .AddEnvironmentVariables("AUTOCV_");

var opts = builder.Configuration.GetSection("AutoCV").Get<AutoCvOptions>() ?? new AutoCvOptions();
var cvr = builder.Configuration.GetSection("Cvr").Get<CvrOptions>() ?? new CvrOptions();
var http = WebsiteCrawler.CreateHttpClient();
var command = args.FirstOrDefault(a => !a.StartsWith("--"))?.ToLowerInvariant() ?? "dashboard";

// Demo: opdigtede virksomheder + eksempel-eleven, så dashboardet kan prøves uden opsætning (sender aldrig noget)
if (command == "demo")
{
    opts.DatabasePath = Demo.DatabasePath;
    opts.CvDataPath = Demo.CvDataPath;
    opts.Mail.TestRecipient = "demo@example.invalid";
    Demo.Seed(paths.Resolve(Demo.DatabasePath));
    Console.WriteLine("Demo-data oprettet i " + Demo.DatabasePath);
}

var pipeline = new Pipeline(opts, cvr, paths, http) { DemoMode = command == "demo" };
if (string.IsNullOrWhiteSpace(opts.Mail.FromName)) opts.Mail.FromName = pipeline.Docs.Cv?.Name ?? "";
int Arg(string name, int fallback) =>
    args.SkipWhile(a => a != "--" + name).Skip(1).FirstOrDefault() is { } v && int.TryParse(v, out var n) ? n : fallback;
string? ArgStr(string name) => args.SkipWhile(a => a != "--" + name).Skip(1).FirstOrDefault();
bool Flag(string name) => args.Contains("--" + name);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
void Log(string s) => Console.WriteLine(s);

// Én sikkerhedskopi om dagen i data/backups (se DbBackup: en almindelig filkopi mangler de nyeste ændringer)
if (command is not ("demo" or "backup"))
{
    try { if (AutoCV.Data.DbBackup.DailyIfMissing(paths.Resolve(opts.DatabasePath)) is { } made) Log("Sikkerhedskopi: " + made); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { Log("! Sikkerhedskopi fejlede: " + e.Message); }
}

switch (command)
{
    case "backup":
        Log("Sikkerhedskopi gemt: " + AutoCV.Data.DbBackup.Create(paths.Resolve(opts.DatabasePath), ArgStr("to")));
        return;
    case "discover":
        var sources = (ArgStr("sources") ?? "all").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var kommuner = ArgStr("kommuner")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await pipeline.DiscoverAsync(sources, Log, cts.Token, kommuner);
        return;
    case "enrich":
        await pipeline.EnrichAsync(Arg("limit", 200), Log, cts.Token);
        return;
    case "write":
        // --ids 12,34: skriv kun til bestemte virksomheder (fx efter en rettet adresse), uanset prioritet
        var onlyIds = ArgStr("ids")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var id) ? id : -1).Where(id => id > 0).ToHashSet();
        await pipeline.WriteAsync(Arg("limit", 20), Log, cts.Token, onlyIds);
        return;
    case "send":
        await pipeline.SendApprovedAsync(Arg("max", 1000), Flag("now"), Log, cts.Token);
        return;
    case "inbox":
        await pipeline.InboxAsync(Log, cts.Token);
        return;
    case "webform":
        // Søg via en webformular i stedet for mail: --id 12 --url https://... [--job] [--website firma.dk]
        Log(await pipeline.SetApplyUrlAsync(Arg("id", 0), ArgStr("url") ?? "", Flag("job"), ArgStr("website"), cts.Token));
        return;
    case "reply":
        // Svar på virksomhedernes svar i samme tråd, fra en JSON-fil i data/ (--dry viser svarene uden at sende)
        await pipeline.SendRepliesAsync(paths.Resolve(ArgStr("file") ?? "data/replies.json"), Flag("dry"), Log, cts.Token);
        return;
    case "export":
        Log("Gemt: " + await pipeline.ExportLogAsync(cts.Token));
        return;
    case "status":
        foreach (var (k, v) in await pipeline.StatsAsync(cts.Token)) Log($"{k,-14} {v}");
        return;
    case "postings":
        // Jobopslag, der venter på et CV og en ansøgning skrevet i hånden (elevpladser i eget speciale først)
        await using (var db = pipeline.OpenDb())
        {
            var postings = (await db.Companies.Where(c => c.Status == AutoCV.Data.CompanyStatus.Posting).ToListAsync(cts.Token))
                .OrderByDescending(c => ItJobs.Rank(ItJobs.KindOf(c))).ThenBy(c => c.Name).ToList();
            foreach (var c in postings)
                Log($"{c.Id,5}  {c.Name}: {ItJobs.TitleOf(c) ?? "(opslag)"}  [{ItJobs.Label(ItJobs.KindOf(c))}, {c.City}]  {c.JobAdUrl}");
            Log($"{postings.Count} jobopslag venter.");
        }
        return;
    case "applied":
        // Markér som søgt uden for AutoCV: --id 12 [--how "via opslaget"]
        Log(await pipeline.MarkAppliedAsync(Arg("id", 0), ArgStr("how"), cts.Token));
        return;
    case "test-mail":
        // Sender én prøve-mail med CV til dig selv, så du kan se hvordan det ser ud
        if (pipeline.SendReadinessProblem() is { } p) { Log(p); return; }
        await using (var s = new AutoCV.Sending.MailSender(opts.Mail))
        {
            var to = ArgStr("to") ?? opts.Mail.FromAddress;
            // Samme vedhæftninger som en rigtig ansøgning får (skræddersyet CV + ansøgning med standardtekst)
            var sampleCv = pipeline.Docs.Cv;
            var sample = new AutoCV.Data.Application
            {
                ToEmail = to, Subject = "test", Body = "test",
                Company = new AutoCV.Data.Company { Name = "Eksempel ApS", Source = "test" },
                CvHeadline = sampleCv?.DefaultHeadline, CvProfile = sampleCv?.DefaultProfile,
                LetterText = "# Eksempel på en ansøgning\n## Hvorfor Eksempel ApS?\nHer står 2-3 sætninger med konkrete fakta om virksomheden.\n## Det kan jeg allerede\n- Punkt bundet til et projekt\n- Punkt bundet til et projekt\n- Punkt bundet til et projekt\n## Det praktiske\nJeg er i 3. år på TEC og kan starte med det samme.",
            };
            await s.SendAsync(new AutoCV.Sending.OutgoingMail(to, null, "AutoCV test: sådan ser en ansøgning ud",
                "Hej\n\nDette er en testmail fra AutoCV. Vedhæftet er et skræddersyet CV og en ansøgning, som virksomhederne vil modtage dem.\n\nVenlig hilsen\nAutoCV",
                pipeline.Docs.AttachmentsFor(sample)), cts.Token);
            Log($"Testmail sendt til {to}");
        }
        return;
    case "preview-docs":
        {
            // Renderer standard-CV + en prøveansøgning til data/preview, så du kan se layoutet
            // Din egen cv.json hvis den findes, ellers eksempel-filen
            var cvPath = File.Exists(paths.Resolve(opts.CvDataPath)) ? paths.Resolve(opts.CvDataPath) : paths.Resolve("profile/cv.example.json");
            var cvData = AutoCV.Documents.CvData.Load(cvPath);
            var outDir = paths.Resolve("data/preview");
            Directory.CreateDirectory(outDir);
            var tailoring = AutoCV.Documents.CvTailoring.Default(cvData) with { HighlightSkills = cvData.AllSkills.Take(3).ToList() };
            File.WriteAllBytes(Path.Combine(outDir, "cv.pdf"), AutoCV.Documents.PdfRenderer.RenderCv(cvData, tailoring, cvData.Photo is null ? null : paths.Resolve(cvData.Photo)));
            var bullets = string.Join("\n", cvData.Projects.Take(3).Select(p => $"- {p.Name}: {p.Bullets.FirstOrDefault()}"));
            var sample = AutoCV.Documents.Letter.Parse(
                "# Eksempel: motiveret datatekniker-elev – klar til at lære jeres systemer at kende\n" +
                "## Hvorfor Eksempel ApS?\nHer skriver AI'en 2–3 sætninger med konkrete fakta fra virksomhedens hjemmeside.\n" +
                "## Det kan jeg allerede\n" + bullets + "\n" +
                "## Sådan er jeg at arbejde med\nHer står konkrete beviser fra din profil (job, kunder, teamprojekter).\n" +
                "## Det praktiske\nHvor langt du er i uddannelsen, at du kan starte med det samme, og at du følger op.");
            File.WriteAllBytes(Path.Combine(outDir, "ansoegning.pdf"), AutoCV.Documents.PdfRenderer.RenderLetter(cvData, sample, "Eksempel ApS", "Mads Hansen", DateTime.Today));
            Log("Gemt i " + outDir);
        }
        return;
    case "check":
        {
            // Tjekker opsætningen uden at sende noget eller bruge penge
            var claudeClient = pipeline.TryCreateClaude();
            if (claudeClient is null) Log("✗ Claude: ingen API-nøgle (AutoCV:Claude:ApiKey i appsettings.Local.json)");
            else
            {
                try
                {
                    Log("… tjekker Claude");
                    var retrieve = claudeClient.Models.Retrieve(opts.Claude.Model);
                    if (await Task.WhenAny(retrieve, Task.Delay(TimeSpan.FromSeconds(30))) != retrieve) Log("✗ Claude: intet svar efter 30 s");
                    else Log($"✓ Claude: nøglen virker ({(await retrieve).ID})");
                }
                catch (Exception ex) { Log($"✗ Claude: {ex.GetType().Name}: {ex.Message}"); }
            }

            if (pipeline.SendReadinessProblem() is { } mailProblem) Log("✗ Gmail: " + mailProblem);
            else
            {
                try
                {
                    Log("… tjekker Gmail-login");
                    await using var s = new AutoCV.Sending.MailSender(opts.Mail);
                    using var mailTimeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    mailTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    await s.VerifyAsync(mailTimeout.Token);
                    Log($"✓ Gmail: login som {opts.Mail.FromAddress} virker (intet sendt)");
                }
                catch (Exception ex) { Log($"✗ Gmail: {ex.GetType().Name}: {ex.Message}"); }
            }
            Log(string.IsNullOrWhiteSpace(opts.Mail.TestRecipient)
                ? "⚠ TestRecipient er TOM: godkendte ansøgninger sendes til de RIGTIGE virksomheder"
                : $"✓ Testtilstand: alle mails går til {opts.Mail.TestRecipient}");
            Log($"✓ Skræddersyede dokumenter: {(pipeline.Docs.Cv is { } c ? $"til ({c.Name}, {c.Projects.Count} projekter)" : "fra (fast CV vedhæftes)")}");
        }
        return;
    case "readme-images":
        Demo.RenderReadmeImages(paths, paths.Resolve("docs/images"));
        Log("Gemt i docs/images");
        return;
    case "help":
    case "--help":
        Log("""
            AutoCV – find virksomheder og send lærepladsansøgninger

              dotnet run --project src/AutoCV                 start dashboard (http://localhost:5080)
              ... -- discover [--sources all|laerepladsen,jobindex,github,jobalerts,cvr,manual,ai-search] [--kommuner Ishøj,Greve]
              ... -- enrich   [--limit 200]                 hent hjemmesider og e-mails
              ... -- write    [--limit 20]                  skriv ansøgninger med Claude
              ... -- send     [--max 20] [--now]            send GODKENDTE ansøgninger
              ... -- inbox                                  tjek svar og bounces
              ... -- reply    [--file data/replies.json] [--dry]  svar virksomhederne i samme tråd
              ... -- webform  --id 12 --url https://... [--job]   søg via webformular (AutoCV skriver, du uploader)
              ... -- postings                               jobopslag, der laves i hånden (skrives ikke af AutoCV)
              ... -- applied  --id 12 [--how "via opslaget"]   markér som søgt uden for AutoCV
              ... -- export                                 CSV-log (til lærepladsen.dk)
              ... -- status
              ... -- demo                                   prøv dashboardet med opdigtede data (sender intet)
              ... -- preview-docs                           eksempel-CV + ansøgning i data/preview
              ... -- test-mail [--to adresse]               send en prøve-mail med CV
            """);
        return;
}

// ---------------------------------------------------------------- dashboard
builder.WebHost.UseUrls(ArgStr("urls") ?? "http://localhost:5080");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();
var jobs = new JobRunner();
app.UseDefaultFiles();
app.UseStaticFiles();
Api.Map(app, pipeline, jobs);

Log($"AutoCV dashboard: http://localhost:5080  (projektmappe: {paths.Root})");
if (!Flag("no-browser"))
{
    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("http://localhost:5080") { UseShellExecute = true }); } catch { }
}
await app.RunAsync(cts.Token);
