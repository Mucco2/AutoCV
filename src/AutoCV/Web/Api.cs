using AutoCV.Data;
using Microsoft.EntityFrameworkCore;

namespace AutoCV.Web;

public sealed record EditDto(string? ToEmail, string? Subject, string? Body, string? CvHeadline = null, string? CvProfile = null, string? CvProjectIds = null, string? LetterText = null);
public sealed record ApproveManyDto(int MinFitScore, List<int>? Ids);
public sealed record IdsDto(List<int> Ids);
public sealed record DiscoverDto(List<string> Sources, List<string>? Municipalities);
public sealed record ApplyUrlDto(string Url, bool JobAd, string? Website);

public static class Api
{
    public static void Map(WebApplication app, Pipeline pipeline, JobRunner jobs)
    {
        object Dto(Application a) => ToDto(a, pipeline.Signature);
        var api = app.MapGroup("/api");

        api.MapGet("/stats", async () => Results.Ok(new
        {
            stats = await pipeline.StatsAsync(),
            job = jobs.Current,
            running = jobs.IsRunning,
            claudeReady = pipeline.TryCreateClaude() is not null,
            mailProblem = pipeline.SendReadinessProblem(),
            demo = pipeline.DemoMode,
            testMode = pipeline.TestMode,
            testRecipient = pipeline.TestRecipient,
        }));

        api.MapGet("/log", () => Results.Ok(jobs.Log.TakeLast(300)));

        api.MapGet("/applications", async (string? status) =>
        {
            await using var db = pipeline.OpenDb();
            var st = Enum.TryParse<CompanyStatus>(status, out var s) ? s : CompanyStatus.Drafted;
            var list = await db.Applications.Include(a => a.Company)
                .Where(a => a.Company.Status == st)
                .ToListAsync();
            return Results.Ok(list.OrderByDescending(a => a.Company.FitScore).ThenBy(a => a.Company.Name).Select(Dto));
        });

        api.MapPut("/applications/{id:int}", async (int id, EditDto dto) =>
        {
            await using var db = pipeline.OpenDb();
            var a = await db.Applications.Include(x => x.Company).FirstOrDefaultAsync(x => x.Id == id);
            if (a is null) return Results.NotFound();
            if (a.SentAt is not null) return Results.BadRequest("Allerede sendt");
            if (!string.IsNullOrWhiteSpace(dto.ToEmail)) a.ToEmail = dto.ToEmail.Trim();
            if (!string.IsNullOrWhiteSpace(dto.Subject)) a.Subject = dto.Subject.Trim();
            if (!string.IsNullOrWhiteSpace(dto.Body)) a.Body = dto.Body.Replace("\r\n", "\n").Trim();
            if (!string.IsNullOrWhiteSpace(dto.CvHeadline)) a.CvHeadline = dto.CvHeadline.Trim();
            if (!string.IsNullOrWhiteSpace(dto.CvProfile)) a.CvProfile = dto.CvProfile.Replace("\r\n", "\n").Trim();
            if (!string.IsNullOrWhiteSpace(dto.CvProjectIds)) a.CvProjectIds = dto.CvProjectIds.Replace(" ", "");
            if (!string.IsNullOrWhiteSpace(dto.LetterText)) a.LetterText = dto.LetterText.Replace("\r\n", "\n").Trim();
            await db.SaveChangesAsync();
            return Results.Ok(Dto(a));
        });

        // PDF-forhåndsvisning af præcis det, der vedhæftes
        api.MapGet("/applications/{id:int}/cv.pdf", async (int id) =>
        {
            await using var db = pipeline.OpenDb();
            var a = await db.Applications.Include(x => x.Company).FirstOrDefaultAsync(x => x.Id == id);
            if (a is null) return Results.NotFound();
            var pdf = pipeline.Docs.RenderCv(a);
            return pdf is null ? Results.NotFound("Ingen skræddersyet CV til denne ansøgning") : Results.File(pdf, "application/pdf");
        });
        api.MapGet("/applications/{id:int}/letter.pdf", async (int id) =>
        {
            await using var db = pipeline.OpenDb();
            var a = await db.Applications.Include(x => x.Company).FirstOrDefaultAsync(x => x.Id == id);
            if (a is null) return Results.NotFound();
            var pdf = pipeline.Docs.RenderLetter(a);
            return pdf is null ? Results.NotFound("Ingen ansøgning til denne ansøgning") : Results.File(pdf, "application/pdf");
        });
        api.MapGet("/cvdata", () => Results.Ok(new
        {
            enabled = pipeline.Docs.Cv is not null,
            projects = pipeline.Docs.Cv?.Projects.Select(p => new { p.Id, p.Name }).ToList() ?? [],
        }));

        api.MapPost("/applications/{id:int}/{action}", async (int id, string action) =>
        {
            await using var db = pipeline.OpenDb();
            var a = await db.Applications.Include(x => x.Company).FirstOrDefaultAsync(x => x.Id == id);
            if (a is null) return Results.NotFound();
            if (a.SentAt is not null && action != "donotcontact") return Results.BadRequest("Allerede sendt");
            switch (action)
            {
                case "approve": a.Company.Status = CompanyStatus.Approved; a.ApprovedAt = DateTime.UtcNow; break;
                case "reject": a.Company.Status = CompanyStatus.Rejected; break;
                case "unapprove": a.Company.Status = CompanyStatus.Drafted; a.ApprovedAt = null; break;
                case "donotcontact": a.Company.Status = CompanyStatus.DoNotContact; break;
                case "applied":
                    // Søgt via webformularen: tæller som sendt, men der er ingen mailtråd at følge op i.
                    // At indsende formularen er også en godkendelse, selv om udkastet aldrig blev godkendt i Review.
                    a.ApprovedAt ??= DateTime.UtcNow;
                    a.SentAt = DateTime.UtcNow;
                    a.FollowUpDue = null;
                    a.Company.Status = CompanyStatus.Sent;
                    a.Company.StatusNote = $"Søgt via {(a.Company.JobAdUrl is not null ? "opslagets" : "hjemmesidens")} formular {DateTime.Now:dd.MM.yyyy}";
                    break;
                case "rewrite":
                    // slet udkastet og send virksomheden tilbage i skrive-køen
                    db.Applications.Remove(a);
                    a.Company.Status = CompanyStatus.Enriched;
                    break;
                default: return Results.BadRequest("Ukendt handling");
            }
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        api.MapPost("/approve-many", async (ApproveManyDto dto) =>
        {
            await using var db = pipeline.OpenDb();
            var q = db.Applications.Include(a => a.Company).Where(a => a.Company.Status == CompanyStatus.Drafted);
            var list = await q.ToListAsync();
            var chosen = list.Where(a => dto.Ids is { Count: > 0 } ? dto.Ids.Contains(a.Id) : (a.Company.FitScore ?? 0) >= dto.MinFitScore).ToList();
            foreach (var a in chosen) { a.Company.Status = CompanyStatus.Approved; a.ApprovedAt = DateTime.UtcNow; }
            await db.SaveChangesAsync();
            return Results.Ok(new { approved = chosen.Count });
        });

        api.MapGet("/companies", async (string? status, int? take) =>
        {
            await using var db = pipeline.OpenDb();
            var q = db.Companies.AsQueryable();
            if (Enum.TryParse<CompanyStatus>(status, out var s)) q = q.Where(c => c.Status == s);
            var list = await q.OrderByDescending(c => c.UpdatedAt).Take(take ?? 300).ToListAsync();
            return Results.Ok(list.Select(c => new
            {
                c.Id, c.Name, c.Website, c.City, c.PostalCode, c.Phone, c.Source, c.ApprovedTrainingPlace, c.JobAdUrl, c.ApplyUrl,
                Status = c.Status.ToString(), c.StatusNote, c.FitScore, c.FitReason, c.TechSignals, c.HiringSignal,
                Emails = Pipeline.CandidateEmails(c),
            }));
        });

        // Jobopslag: CV og ansøgning laves i hånden til opslaget; her ses listen, og de markeres som søgt
        api.MapGet("/postings", async () =>
        {
            await using var db = pipeline.OpenDb();
            var list = await db.Companies.Where(c => c.Status == CompanyStatus.Posting).ToListAsync();
            return Results.Ok(list.OrderByDescending(c => Discovery.ItJobs.Rank(Discovery.ItJobs.KindOf(c))).ThenByDescending(c => c.FitScore ?? 0)
                .ThenBy(c => c.Name).Select(c => new
                {
                    c.Id, c.Name, c.City, c.Website, c.JobAdUrl, c.ApplyUrl, c.FitScore, c.FitReason, c.StatusNote,
                    Title = Discovery.ItJobs.TitleOf(c),
                    Kind = Discovery.ItJobs.Label(Discovery.ItJobs.KindOf(c)),
                    Emails = Pipeline.CandidateEmails(c),
                }));
        });
        api.MapPost("/companies/{id:int}/applied", async (int id) =>
            Results.Ok(new { message = await pipeline.MarkAppliedAsync(id, null, default) }));
        api.MapPost("/companies/{id:int}/skip", async (int id) =>
        {
            await using var db = pipeline.OpenDb();
            var c = await db.Companies.FindAsync(id);
            if (c is null) return Results.NotFound();
            c.Status = CompanyStatus.Skipped;
            c.StatusNote = "Opslaget sprunget over af dig";
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        // Søg via webformular (opslag eller "uopfordret ansøgning"-side): AutoCV skriver, du uploader
        api.MapPut("/companies/{id:int}/applyurl", async (int id, ApplyUrlDto dto) =>
            Results.Ok(new { message = await pipeline.SetApplyUrlAsync(id, dto.Url, dto.JobAd, dto.Website, default) }));

        api.MapPost("/companies/{id:int}/requeue", async (int id) =>
        {
            await using var db = pipeline.OpenDb();
            var c = await db.Companies.FindAsync(id);
            if (c is null) return Results.NotFound();
            c.Status = CompanyStatus.New;
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        api.MapGet("/followups", async () =>
        {
            await using var db = pipeline.OpenDb();
            var list = await db.Applications.Include(a => a.Company)
                .Where(a => a.SentAt != null && a.RepliedAt == null && a.FollowUpSentAt == null && a.FollowUpDue <= DateTime.UtcNow
                            && a.Company.Status == CompanyStatus.Sent)
                .OrderBy(a => a.SentAt).ToListAsync();
            return Results.Ok(list.Select(Dto));
        });

        api.MapGet("/replies", async () =>
        {
            await using var db = pipeline.OpenDb();
            var list = await db.Applications.Include(a => a.Company).Where(a => a.RepliedAt != null).OrderByDescending(a => a.RepliedAt).ToListAsync();
            return Results.Ok(list.Select(Dto));
        });

        // ---- jobs
        api.MapPost("/jobs/discover", (DiscoverDto dto) => Start(jobs, "Find virksomheder", (log, ct) => pipeline.DiscoverAsync(dto.Sources, log, ct, dto.Municipalities)));
        api.MapPost("/jobs/enrich", (int? limit) => Start(jobs, "Berig", (log, ct) => pipeline.EnrichAsync(limit ?? 200, log, ct)));
        api.MapPost("/jobs/write", (int? limit) => Start(jobs, "Skriv ansøgninger", (log, ct) => pipeline.WriteAsync(limit ?? 20, log, ct)));
        api.MapPost("/jobs/send", (int? max, bool? now) => Start(jobs, "Send godkendte", async (log, ct) => { await pipeline.SendApprovedAsync(max ?? 1000, now ?? false, log, ct); }));
        api.MapPost("/jobs/inbox", () => Start(jobs, "Tjek indbakke", (log, ct) => pipeline.InboxAsync(log, ct)));
        api.MapPost("/jobs/followups", (IdsDto dto) => Start(jobs, "Send opfølgninger", async (log, ct) => { await pipeline.SendFollowUpsAsync(dto.Ids, log, ct); }));
        api.MapPost("/jobs/cancel", () => { jobs.Cancel(); return Results.Ok(); });
        api.MapPost("/testmode/{enabled:bool}", (bool enabled) =>
        {
            if (pipeline.DemoMode) return Results.BadRequest("Ikke i demo-tilstand");
            if (jobs.IsRunning) return Results.Conflict(new { error = "Vent til jobbet er færdigt" });
            pipeline.SetTestMode(enabled);
            return Results.Ok(new { testMode = pipeline.TestMode });
        });

        api.MapGet("/export", async () =>
        {
            var file = await pipeline.ExportLogAsync(default);
            return Results.File(file, "text/csv", Path.GetFileName(file));
        });
    }

    private static IResult Start(JobRunner jobs, string name, Func<Action<string>, CancellationToken, Task> work) =>
        jobs.TryStart(name, work) ? Results.Ok(new { started = name }) : Results.Conflict(new { error = $"Et andet job kører: {jobs.Current}" });

    private static object ToDto(Application a, string signature) => new
    {
        a.Id,
        a.ToEmail,
        a.ContactName,
        a.Subject,
        a.Body,
        a.IsJobAdReply,
        a.SentAt,
        a.RepliedAt,
        a.ReplySnippet,
        a.FollowUpDue,
        a.Error,
        a.TestSends,
        a.CvHeadline,
        a.CvProfile,
        a.CvProjectIds,
        a.LetterText,
        HasDocs = a.CvProfile != null,
        FollowUpPreview = a.SentAt is null ? null : Pipeline.FollowUpBody(a, signature),
        Company = new
        {
            a.Company.Id, a.Company.Name, a.Company.Website, a.Company.City, a.Company.Phone, a.Company.Source,
            a.Company.ApprovedTrainingPlace, a.Company.JobAdUrl, a.Company.ApplyUrl, a.Company.FitScore, a.Company.FitReason,
            a.Company.TechSignals, a.Company.HiringSignal, Status = a.Company.Status.ToString(),
            Emails = Pipeline.CandidateEmails(a.Company),
        },
    };
}
