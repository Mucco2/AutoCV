using System.Text.RegularExpressions;
using Anthropic;
using AutoCV.Data;
using AutoCV.Discovery;
using AutoCV.Enrichment;
using AutoCV.Sending;
using AutoCV.Util;
using AutoCV.Writing;
using Microsoft.EntityFrameworkCore;

namespace AutoCV;

/// <summary>Kernen: find → berig → skriv → (du godkender) → send → tjek svar → følg op.</summary>
public sealed class Pipeline(AutoCvOptions opts, CvrOptions cvr, Paths paths, HttpClient http)
{
    public AppDb OpenDb() => AppDb.Create(paths.Resolve(opts.DatabasePath));

    /// <summary>Demo: opdigtede data, intet sendes, ingen AI-kald.</summary>
    public bool DemoMode { get; set; }

    public Documents.DocumentBuilder Docs { get; } = new(opts, paths);
    private Documents.DocumentBuilder docs => Docs;

    // ---------------------------------------------------------------- kilder

    public List<ILeadSource> AllSources(IEnumerable<string>? aiMunicipalities = null)
    {
        var list = new List<ILeadSource>
        {
            new LaerepladsenSource(http),
            new JobindexRssSource(http),
            new CvrElasticSource(http, cvr),
            new GitHubOrgSource(http, Environment.GetEnvironmentVariable("GITHUB_TOKEN") is { Length: > 0 } t ? t : opts.GitHubToken),
            new ManualCsvSource(paths.Resolve(opts.ManualLeadsPath)),
            new JobAlertEmailSource(opts.Mail, TryCreateClaude(), opts.Claude, seenPath: paths.Resolve("data/jobalerts-seen.txt")),
        };
        if (TryCreateClaude() is { } claude)
            list.Add(new AiSearchSource(claude, opts.Claude, opts.Discovery, aiMunicipalities));
        return list;
    }

    /// <summary>Nøgle fra miljøvariablen ANTHROPIC_API_KEY, ellers fra AutoCV:Claude:ApiKey i appsettings.Local.json.</summary>
    public AnthropicClient? TryCreateClaude()
    {
        if (DemoMode) return null;
        var key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (string.IsNullOrWhiteSpace(key)) key = opts.Claude.ApiKey;
        return string.IsNullOrWhiteSpace(key) ? null : new AnthropicClient { ApiKey = key.Trim() };
    }

    public async Task DiscoverAsync(IEnumerable<string> sourceNames, Action<string> log, CancellationToken ct, IEnumerable<string>? aiMunicipalities = null)
    {
        if (DemoMode) { log("Demo-tilstand: søgning er slået fra (opdigtede data)."); return ; }
        var wanted = sourceNames.Select(s => s.ToLowerInvariant()).ToHashSet();
        var sources = AllSources(aiMunicipalities).Where(s => wanted.Contains("all") ? s.Name != "ai-search" : wanted.Contains(s.Name)).ToList();
        if (wanted.Contains("ai-search") && sources.All(s => s.Name != "ai-search"))
            log("AI-søgning kræver ANTHROPIC_API_KEY (se README).");

        await using var db = OpenDb();
        foreach (var source in sources)
        {
            log($"▶ {source.Description}");
            List<Company> leads;
            try { leads = await source.FindAsync(log, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"  ! {source.Name} fejlede: {ex.Message}");
                continue;
            }
            var inArea = leads.Where(l => opts.Discovery.InArea(l.PostalCode)).ToList();
            var (added, merged) = await CompanyUpsert.UpsertAsync(db, inArea, ct, log);
            log($"  ✓ {source.Name}: {added} nye, {merged} kendte opdateret");
        }
        log($"I alt i databasen: {await db.Companies.CountAsync(ct)} virksomheder");
    }

    // ---------------------------------------------------------------- berigelse

    public async Task EnrichAsync(int limit, Action<string> log, CancellationToken ct)
    {
        await using var db = OpenDb();
        var todo = await db.Companies.Where(c => c.Status == CompanyStatus.New).ToListAsync(ct);
        todo = todo.OrderByDescending(Priority).Take(limit).ToList();
        log($"Beriger {todo.Count} virksomheder (hjemmeside, e-mails, teknologier) …");

        var crawler = new WebsiteCrawler(http, opts.Crawl.MaxPagesPerSite, opts.Crawl.DelayMsBetweenPages);
        var guesser = new WebsiteGuesser(http);
        int done = 0, withEmail = 0, postings = 0;

        // Løbende kø: N virksomheder crawles samtidig; resultater gemmes én ad gangen (DbContext er ikke trådsikker).
        using var gate = new SemaphoreSlim(Math.Max(1, opts.Crawl.Concurrency));
        using var dbLock = new SemaphoreSlim(1);

        async Task<(Company c, string? site, CrawlResult? crawl)> CrawlOne(Company c)
        {
            string? site = c.Website;
            try
            {
                // 1) domænet fra kildens e-mail (fx info@firma.dk → firma.dk), 2) gæt ud fra navnet
                if (string.IsNullOrWhiteSpace(site) && EmailExtractor.CompanyDomainOf(c.SourceContactEmail) is { } emailDomain)
                    site = "https://" + emailDomain;
                if (string.IsNullOrWhiteSpace(site))
                    site = await guesser.GuessAsync(c.Name, ct);
                CrawlResult? crawl = site is null ? null : await crawler.CrawlAsync(site, ct);
                return (c, site, crawl);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // én dårlig hjemmeside må aldrig vælte hele batchen
                return (c, site, new CrawlResult(site, [], "", [], false, false, [], $"{ex.GetType().Name}: {ex.Message}"));
            }
        }

        await Task.WhenAll(todo.Select(async company =>
        {
            await gate.WaitAsync(ct);
            (Company c, string? site, CrawlResult? crawl) r;
            try { r = await CrawlOne(company); }
            finally { gate.Release(); }

            await dbLock.WaitAsync(ct);
            try
            {
                var (c, site, crawl) = r;
                if (site is not null && c.Website is null) c.Website = site;
                c.Domain ??= Domains.Normalize(crawl?.FinalUrl ?? c.Website);
                if (crawl is not null)
                {
                    c.WebsiteText = crawl.Text;
                    c.TechSignals = string.Join(", ", crawl.TechSignals);
                    c.FoundEmails = string.Join(",", crawl.Emails);
                    if (crawl.NoUnsolicited) c.NoUnsolicited = true;
                    if (crawl.MentionsApprentices) c.TechSignals = (c.TechSignals + ", nævner elever/lærlinge").Trim(',', ' ');
                }

                // dublet: samme domæne som en virksomhed der allerede er i gang
                var dup = c.Domain is null ? null : await db.Companies.FirstOrDefaultAsync(o => o.Id != c.Id && o.Domain == c.Domain && o.Status != CompanyStatus.New, ct);
                var candidates = CandidateEmails(c);

                if (dup is not null) { c.Status = CompanyStatus.Skipped; c.StatusNote = $"Dublet af {dup.Name}"; }
                else if (c.NoUnsolicited && c.JobAdUrl is null) { c.Status = CompanyStatus.DoNotContact; c.StatusNote = "Frabeder sig uopfordrede ansøgninger"; }
                else if (RouteToPostings(c)) postings++;
                else if (ItJobs.ApplyViaPosting(c))
                {
                    // Opslag uden e-mail: søges via opslagets egen side. Du godkender udkastet og uploader CV og ansøgning.
                    c.ApplyUrl = c.JobAdUrl;
                    c.Status = CompanyStatus.Enriched;
                    c.StatusNote = "Søges via opslaget (ingen e-mail i opslaget): du uploader selv";
                    withEmail++;
                }
                else if (candidates.Count == 0) { c.Status = CompanyStatus.NoEmail; c.StatusNote = crawl?.Error ?? (site is null ? "Ingen hjemmeside fundet" : "Ingen e-mail på hjemmesiden"); }
                else { c.Status = CompanyStatus.Enriched; withEmail++; }
                done++;
                await db.SaveChangesAsync(ct);
                if (done % 10 == 0 || done == todo.Count) log($"  {done}/{todo.Count} beriget ({withEmail} med e-mail, {postings} jobopslag til Opslag)");
            }
            finally { dbLock.Release(); }
        }));
    }

    /// <summary>
    /// Adresserne Claude får at vælge imellem, når ansøgningen skrives. En webformular-ansøgning sendes aldrig på mail,
    /// så den får ingen: ellers kræver valideringen en modtager, som Claude med rette lader stå tom.
    /// </summary>
    public static IReadOnlyList<string> EmailsForWriting(Company c) => c.ApplyUrl is not null ? [] : CandidateEmails(c);

    public const string PostingNote = "Jobopslag: CV og ansøgning laves i hånden til opslaget (ikke af AutoCV)";

    /// <summary>
    /// Et jobopslag får sit eget CV og sin egen ansøgning, skrevet i hånden til netop det opslag, og bliver ikke
    /// skrevet af AutoCV. AutoCV skriver kun de uopfordrede. Sætter status Posting og returnerer true for et opslag.
    /// </summary>
    public static bool RouteToPostings(Company c)
    {
        if (string.IsNullOrWhiteSpace(c.JobAdText)) return false;
        c.Status = CompanyStatus.Posting;
        c.StatusNote = PostingNote;
        return true;
    }

    /// <summary>
    /// Markerer en virksomhed som søgt uden for AutoCV (et opslag, du selv har sendt, eller en formular).
    /// Tæller som sendt, så den aldrig får en uopfordret mail, men der er ingen mailtråd at følge op i.
    /// </summary>
    public async Task<string> MarkAppliedAsync(int companyId, string? how, CancellationToken ct)
    {
        await using var db = OpenDb();
        var c = await db.Companies.Include(x => x.Application).FirstOrDefaultAsync(x => x.Id == companyId, ct);
        if (c is null) return $"Virksomhed {companyId} findes ikke";
        if (c.Application?.SentAt is not null) return $"{c.Name} er allerede søgt ({c.Application.SentAt.Value.ToLocalTime():dd.MM.yyyy})";
        var a = c.Application ??= new Application
        {
            CompanyId = c.Id, ToEmail = "", Subject = ItJobs.TitleOf(c) ?? "Ansøgning", Body = "", IsJobAdReply = c.JobAdUrl is not null,
        };
        a.ApprovedAt ??= DateTime.UtcNow;
        a.SentAt = DateTime.UtcNow;
        a.FollowUpDue = null;
        c.Status = CompanyStatus.Sent;
        c.StatusNote = $"Søgt {how ?? (c.JobAdUrl is not null ? "via opslaget" : "via formularen")} {DateTime.Now:dd.MM.yyyy}";
        await db.SaveChangesAsync(ct);
        return $"{c.Name}: {c.StatusNote}";
    }

    /// <summary>Adresser AI'en må vælge imellem: kildens egen kontakt + e-mails fra hjemmesiden på virksomhedens domæne.</summary>
    public static List<string> CandidateEmails(Company c)
    {
        var list = new List<string>();
        if (c.SourceContactEmail is { } src && EmailExtractor.IsPlausible(src) && !EmailExtractor.IsNeverRecipient(src)) list.Add(src);
        if (!string.IsNullOrWhiteSpace(c.FoundEmails))
        {
            var found = c.FoundEmails.Split(',', StringSplitOptions.RemoveEmptyEntries);
            list.AddRange(EmailExtractor.Rank(found, c.Domain).Where(e => EmailExtractor.IsPlausible(e) && EmailExtractor.Score(e, c.Domain) >= 40));
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
    }

    /// <summary>
    /// Fjerner kandidat-adresser på domæner, der ikke kan modtage mail (fx en stavefejl i lærepladsen.dk's kontaktdata).
    /// Returnerer false og sætter status NoEmail, hvis der ikke er nogen brugbar adresse tilbage
    /// (medmindre ansøgningen skal ind via en webformular, som ikke kræver en e-mail).
    /// </summary>
    public static async Task<bool> RemoveUndeliverableAsync(Company c, MailDomainCheck dns, CancellationToken ct)
    {
        var dead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in CandidateEmails(c))
            if (await dns.CanReceiveAsync(e, ct) == false) dead.Add(e);

        if (dead.Count > 0)
        {
            if (c.SourceContactEmail is { } src && dead.Contains(src)) c.SourceContactEmail = null;
            if (!string.IsNullOrWhiteSpace(c.FoundEmails))
                c.FoundEmails = string.Join(",", c.FoundEmails.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(e => !dead.Contains(e.Trim())));
            c.StatusNote = $"Domænet kan ikke modtage mail (findes ikke eller har ingen mailserver): {string.Join(", ", dead)}";
        }
        if (CandidateEmails(c).Count > 0 || c.ApplyUrl is not null) return true;
        c.Status = CompanyStatus.NoEmail;
        c.StatusNote ??= "Ingen brugbar e-mail";
        return false;
    }

    /// <summary>
    /// Sætter en virksomhed op til at søge via en webformular. Er det et opslag (jobAd), hentes opslagets tekst,
    /// så ansøgningen svarer på kravene. Ellers er det en side til uopfordrede ansøgninger. Mangler hjemmesidens
    /// tekst, hentes den også. Virksomheden kommer derefter i skrive-køen. Et udkast, der ikke er sendt, skrives om.
    /// </summary>
    public async Task<string> SetApplyUrlAsync(int companyId, string url, bool jobAd, string? website, CancellationToken ct)
    {
        // Hele adressen (med sti) bevares: Domains.ToUrl ville skære den ned til forsiden
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            return "Ugyldig adresse (skal starte med https://): " + url;
        var applyUrl = parsed.ToString();
        await using var db = OpenDb();
        var c = await db.Companies.Include(x => x.Application).FirstOrDefaultAsync(x => x.Id == companyId, ct);
        if (c is null) return $"Virksomhed {companyId} findes ikke";
        if (c.Application?.SentAt is not null) return $"{c.Name} er allerede søgt";
        if (c.Status == CompanyStatus.DoNotContact) return $"{c.Name} er markeret \"kontakt aldrig\"";

        var crawler = new WebsiteCrawler(http, opts.Crawl.MaxPagesPerSite, opts.Crawl.DelayMsBetweenPages);
        c.ApplyUrl = applyUrl;
        if (!string.IsNullOrWhiteSpace(website)) { c.Website = Domains.ToUrl(website) ?? website; c.Domain = Domains.Normalize(c.Website); }
        string result = $"{c.Name}: søges via {applyUrl}";
        if (jobAd)
        {
            c.JobAdUrl = applyUrl;
            var adText = await crawler.FetchPageTextAsync(applyUrl, ct);
            if (adText is not null) { c.JobAdText = adText; result += $" (opslagets tekst hentet: {adText.Length} tegn)"; }
            else result += " (opslagets tekst kunne ikke hentes; AI'en skriver ud fra hjemmesiden)";
        }
        if (string.IsNullOrWhiteSpace(c.WebsiteText) && c.Website is not null)
        {
            var crawl = await crawler.CrawlAsync(c.Website, ct);
            if (crawl.Text.Length > 0)
            {
                c.WebsiteText = crawl.Text;
                c.TechSignals = string.Join(", ", crawl.TechSignals);
                if (string.IsNullOrWhiteSpace(c.FoundEmails)) c.FoundEmails = string.Join(",", crawl.Emails);
            }
        }
        if (c.Application is { SentAt: null } draft) db.Applications.Remove(draft);
        c.Status = CompanyStatus.Enriched;
        c.StatusNote = jobAd ? "Søges via opslagets webformular" : "Søges via hjemmesidens formular";
        await db.SaveChangesAsync(ct);
        return result;
    }

    /// <summary>Hvem skal have en ansøgning først.</summary>
    public static int Priority(Company c)
    {
        int p = 0;
        if (c.JobAdUrl is not null) p += 60;
        // Elevplads i eget speciale før et almindeligt job
        if (ItJobs.KindOf(c) == PostingKind.ProgrammingApprentice) p += 30;
        if (c.ApprovedTrainingPlace) p += 40;
        // Har uddannet programmeringslærlinge før (lærepladsen.dk): de ved, hvad en elev kræver, og er de bedste bud
        var hs = c.HiringSignal ?? "";
        if (Regex.IsMatch(hs, @"har haft [1-9]\d* programmeringslærling")) p += 25;
        // Godkendt til flere pladser, end der er lærlinge i gang
        if (Regex.Match(hs, @"(\d+) godkendte pladser, (\d+) lærling") is { Success: true } free
            && int.Parse(free.Groups[1].Value) > int.Parse(free.Groups[2].Value)) p += 10;
        var signals = (c.TechSignals ?? "") + " " + hs;
        if (signals.Contains("C#") || signals.Contains(".NET")) p += 20;
        if (signals.Contains("Azure") || signals.Contains("DevOps") || signals.Contains("Docker")) p += 5;
        if (signals.Contains("nævner elever")) p += 10;
        if (c.Source.Contains("jobindex")) p += 10;
        return p;
    }

    // ---------------------------------------------------------------- skrivning

    public async Task WriteAsync(int limit, Action<string> log, CancellationToken ct, IReadOnlySet<int>? onlyIds = null)
    {
        if (DemoMode) { log("Demo-tilstand: AI-skrivning er slået fra (opdigtede data)."); return ; }
        var claude = TryCreateClaude();
        if (claude is null) { log("Mangler ANTHROPIC_API_KEY (se README)."); return; }

        foreach (var required in new[] { opts.ProfilePath, opts.GuidelinesPath })
            if (!File.Exists(paths.Resolve(required)))
            {
                log($"Mangler {required}. Kopiér eksempel-filen ({required.Replace(".md", ".example.md")}) og skriv dine egne oplysninger (se README).");
                return;
            }
        var profile = await File.ReadAllTextAsync(paths.Resolve(opts.ProfilePath), ct);
        var guidelines = await File.ReadAllTextAsync(paths.Resolve(opts.GuidelinesPath), ct);
        var writer = new ApplicationWriter(claude, opts.Claude, profile, guidelines, Docs.Cv);
        log(Docs.Cv is null ? "Skræddersyede dokumenter er slået fra – det faste CV vedhæftes." : "Laver også skræddersyet CV + ansøgning (PDF) til hver virksomhed.");

        await using var db = OpenDb();
        long inTok = 0, outTok = 0, cacheTok = 0;
        int drafted = 0, skipped = 0, failed = 0;

        void Apply(Company c, WriteOutcome outcome)
        {
            inTok += outcome.InputTokens; outTok += outcome.OutputTokens; cacheTok += outcome.CacheReadTokens;
            if (outcome.Result is null)
            {
                c.Status = CompanyStatus.Error; c.StatusNote = outcome.Error; failed++;
                log($"  ! {c.Name}: {outcome.Error}");
            }
            else if (!outcome.Result.Relevant || outcome.Result.FitScore < opts.Claude.MinFitScore)
            {
                c.Status = CompanyStatus.Skipped; c.FitScore = outcome.Result.FitScore; c.FitReason = outcome.Result.FitReason;
                c.StatusNote = "AI: passer ikke"; skipped++;
                log($"  – {c.Name} ({outcome.Result.FitScore}/10): {outcome.Result.FitReason}");
            }
            else
            {
                var r = outcome.Result;
                c.FitScore = r.FitScore; c.FitReason = r.FitReason; c.Status = CompanyStatus.Drafted;
                db.Applications.Add(new Application
                {
                    CompanyId = c.Id,
                    ToEmail = r.RecipientEmail,
                    ContactName = string.IsNullOrWhiteSpace(r.ContactName) ? null : r.ContactName,
                    Subject = r.Subject,
                    Body = r.Body,
                    IsJobAdReply = c.JobAdUrl is not null,
                    CvHeadline = r.Cv?.Headline,
                    CvProfile = r.Cv?.Profile,
                    CvProjectIds = r.Cv is null ? null : string.Join(",", r.Cv.ProjectIds),
                    CvHighlightSkills = r.Cv is null ? null : string.Join(",", r.Cv.HighlightSkills),
                    LetterText = r.ToLetter()?.ToText(),
                    InputTokens = outcome.InputTokens,
                    OutputTokens = outcome.OutputTokens,
                });
                drafted++;
                log($"  ✓ {c.Name} ({r.FitScore}/10) → {(c.ApplyUrl is not null ? "webformular (du uploader selv)" : r.RecipientEmail)}");
            }
        }

        // Virksomheder, hvis mail-domæne ikke findes, springes over, før der betales for en ansøgning.
        var mailDns = new MailDomainCheck();
        async Task<List<Company>> PickTodoAsync()
        {
            var ordered = (await db.Companies.Where(c => c.Status == CompanyStatus.Enriched).ToListAsync(ct))
                .Where(c => onlyIds is not { Count: > 0 } || onlyIds.Contains(c.Id)).OrderByDescending(Priority);
            var picked = new List<Company>();
            foreach (var c in ordered)
            {
                if (picked.Count >= limit) break;
                if (RouteToPostings(c)) { log($"  → {c.Name}: jobopslag, laves i hånden (se Opslag)"); continue; }
                // Styrelser, kommuner m.fl. ansætter kun via opslag (flere har svaret netop det), så spar ansøgningen
                if (StateEmployer.SkipUnsolicited(c))
                {
                    c.Status = CompanyStatus.Skipped;
                    c.StatusNote = StateEmployer.NoteFor(c);
                    log($"  – {c.Name}: {c.StatusNote}");
                    continue;
                }
                if (await RemoveUndeliverableAsync(c, mailDns, ct)) picked.Add(c);
                else log($"  – {c.Name}: {c.StatusNote}");
            }
            await db.SaveChangesAsync(ct);
            return picked;
        }

        if (opts.Claude.UseBatch)
        {
            // Batch-id'et gemmes, så svarene (som er betalt) kan hentes næste gang, hvis programmet lukkes undervejs.
            var pendingFile = paths.Resolve(Path.Combine(Path.GetDirectoryName(opts.DatabasePath) ?? "data", "pending-batch.txt"));
            string batchId;
            List<Company> batch;
            if (File.Exists(pendingFile))
            {
                var lines = await File.ReadAllLinesAsync(pendingFile, ct);
                batchId = lines[0].Trim();
                var ids = lines.Length > 1
                    ? lines[1].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet()
                    : new HashSet<int>();
                batch = await db.Companies.Where(c => ids.Contains(c.Id) && c.Status == CompanyStatus.Enriched).ToListAsync(ct);
                log($"Henter først svarene fra sidste batch ({batch.Count} virksomheder). Tryk Skriv igen bagefter for nye.");
            }
            else
            {
                batch = await PickTodoAsync();
                if (batch.Count == 0) { log("Ingen virksomheder er klar til at få skrevet en ansøgning."); return; }
                log($"Skriver ansøgninger til {batch.Count} virksomheder med {opts.Claude.Model} via Batch API (halv pris) …");
                batchId = await writer.SubmitBatchAsync(batch.Select(c => (c, EmailsForWriting(c))).ToList(), ct);
                await File.WriteAllLinesAsync(pendingFile, [batchId, string.Join(",", batch.Select(c => c.Id))], ct);
                log($"Batch sendt ({batchId}). Det tager typisk et par minutter …");
            }

            await writer.WaitForBatchAsync(batchId, log, ct);
            var outcomes = await writer.ReadBatchResultsAsync(batchId,
                batch.ToDictionary(ApplicationWriter.BatchId, EmailsForWriting), ct);
            foreach (var c in batch)
                Apply(c, outcomes.GetValueOrDefault(ApplicationWriter.BatchId(c)) ?? new(null, "Intet svar i batchen", 0, 0, 0));
            await db.SaveChangesAsync(ct);
            File.Delete(pendingFile);
        }
        else
        {
            var todo = await PickTodoAsync();
            log($"Skriver ansøgninger til {todo.Count} virksomheder med {opts.Claude.Model} …");
            using var gate = new SemaphoreSlim(Math.Max(1, opts.Claude.Concurrency));
            var dbLock = new SemaphoreSlim(1);

            await Task.WhenAll(todo.Select(async c =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var outcome = await writer.WriteAsync(c, EmailsForWriting(c), ct);
                    await dbLock.WaitAsync(ct);
                    try
                    {
                        Apply(c, outcome);
                        await db.SaveChangesAsync(ct);
                    }
                    finally { dbLock.Release(); }
                }
                finally { gate.Release(); }
            }));
        }

        // Opus 5.5: $4/MTok input, $20/MTok output, cache-læsning $0.20/MTok (cache-skrivning ~1,25x input). Batch: halv pris.
        var usd = (inTok * 4.0 + cacheTok * 0.20 + outTok * 20.0) / 1_000_000 * (opts.Claude.UseBatch ? 0.5 : 1.0);
        log($"Færdig: {drafted} udkast klar til review, {skipped} sprunget over, {failed} fejl. Ca. pris: ${usd:F2} (≈ {usd * 6.9:F0} kr).");
    }

    // ---------------------------------------------------------------- afsendelse

    public bool TestMode => !string.IsNullOrWhiteSpace(opts.Mail.TestRecipient);
    public string TestRecipient => opts.Mail.TestRecipient;

    /// <summary>Slår testtilstand til/fra med det samme og gemmer det i appsettings.Local.json.</summary>
    public void SetTestMode(bool enabled)
    {
        opts.Mail.TestRecipient = enabled ? opts.Mail.FromAddress : "";
        var file = paths.Resolve("appsettings.Local.json");
        var root = File.Exists(file)
            ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject()
            : new System.Text.Json.Nodes.JsonObject();
        var autoCv = root["AutoCV"] as System.Text.Json.Nodes.JsonObject ?? new();
        root["AutoCV"] = autoCv;
        var mail = autoCv["Mail"] as System.Text.Json.Nodes.JsonObject ?? new();
        autoCv["Mail"] = mail;
        mail["TestRecipient"] = opts.Mail.TestRecipient;
        File.WriteAllText(file, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    public string? SendReadinessProblem()
    {
        if (string.IsNullOrWhiteSpace(opts.Mail.FromAddress)) return "Mail:FromAddress mangler i appsettings.Local.json";
        if (string.IsNullOrWhiteSpace(opts.Mail.AppPassword)) return "Mail:AppPassword mangler (Google App Password, se README)";
        if (!File.Exists(paths.Resolve(opts.CvPath))) return $"CV ikke fundet: {opts.CvPath}";
        return null;
    }

    public async Task<int> SendApprovedAsync(int max, bool ignoreWindow, Action<string> log, CancellationToken ct)
    {
        if (DemoMode) { log("Demo-tilstand: afsendelse er slået fra (opdigtede data)."); return 0; }
        if (SendReadinessProblem() is { } problem) { log("Kan ikke sende: " + problem); return 0; }
        var m = opts.Mail;
        bool testMode = !string.IsNullOrWhiteSpace(m.TestRecipient);
        var now = DateTime.Now;

        if (!ignoreWindow && !testMode)
        {
            if (m.SkipWeekends && now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) { log("Weekend: ansøgninger sendes på hverdage (brug --now for at tvinge)."); return 0; }
            if (now.Hour < m.SendWindowStartHour || now.Hour >= m.SendWindowEndHour) { log($"Uden for sendevinduet {m.SendWindowStartHour}-{m.SendWindowEndHour} (brug --now for at tvinge)."); return 0; }
        }

        await using var db = OpenDb();
        var todayUtc = DateTime.Today.ToUniversalTime();
        // Kun mails tæller mod Gmail-grænsen; ansøgninger via webformular går ikke gennem Gmail
        int sentToday = await db.Applications.CountAsync(a => (a.SentAt >= todayUtc && a.Company.ApplyUrl == null) || a.FollowUpSentAt >= todayUtc, ct);
        int budget = testMode ? Math.Min(max, 3) : Math.Min(max, m.DailyLimit - sentToday);
        if (budget <= 0) { log($"Dagens grænse på {m.DailyLimit} er nået ({sentToday} sendt i dag)."); return 0; }

        // Lidt ekstra i køen, så en ansøgning, der springes over, bliver erstattet af den næste.
        // Ansøgninger til en webformular sendes aldrig på mail: dem uploader du selv
        var queue = await db.Applications.Include(a => a.Company)
            .Where(a => a.Company.Status == CompanyStatus.Approved && a.SentAt == null && a.Company.ApplyUrl == null)
            .OrderBy(a => a.ApprovedAt).Take(testMode ? budget : budget + 10).ToListAsync(ct);
        if (queue.Count == 0) { log("Ingen godkendte ansøgninger i køen."); return 0; }
        int planned = Math.Min(budget, queue.Count);

        log(testMode
            ? $"TESTTILSTAND: sender {planned} mails til {m.TestRecipient} (virksomhederne får intet)."
            : $"Sender {planned} ansøgninger (i dag: {sentToday}/{m.DailyLimit}) …");

        int sent = 0;
        var mailDns = new MailDomainCheck();
        await using var sender = new MailSender(m);
        foreach (var app in queue)
        {
            if (sent >= budget) break;

            // sidste sikkerhedstjek mod dobbelt-afsendelse
            if (!testMode)
            {
                var domain = Domains.EmailDomain(app.ToEmail);
                bool already = await db.Applications.AnyAsync(o => o.Id != app.Id && o.SentAt != null &&
                    (o.ToEmail == app.ToEmail || (domain != null && o.ToEmail.EndsWith("@" + domain))), ct);
                if (already) { app.Company.Status = CompanyStatus.Skipped; app.Company.StatusNote = "Allerede sendt til samme domæne"; await db.SaveChangesAsync(ct); continue; }

                // et domæne, der ikke findes, giver en sikker bounce, og bounces skader Gmail-kontoens omdømme
                if (await mailDns.CanReceiveAsync(app.ToEmail, ct) == false)
                {
                    app.Error = $"Ikke sendt: domænet {domain} kan ikke modtage mail (findes ikke eller har ingen mailserver). Ret adressen og godkend igen.";
                    app.Company.Status = CompanyStatus.NoEmail;
                    app.Company.StatusNote = app.Error;
                    await db.SaveChangesAsync(ct);
                    log($"  – {app.Company.Name} <{app.ToEmail}>: domænet kan ikke modtage mail, springes over");
                    continue;
                }
            }

            try
            {
                var attachments = docs.AttachmentsFor(app);
                var id = await sender.SendAsync(new OutgoingMail(app.ToEmail, app.ContactName, app.Subject, app.Body, attachments), ct);
                if (testMode) app.TestSends++;
                else
                {
                    app.SentAt = DateTime.UtcNow;
                    app.MessageId = id;
                    app.FollowUpDue = DateTime.UtcNow.AddDays(m.FollowUpAfterDays);
                    app.Company.Status = CompanyStatus.Sent;
                }
                await db.SaveChangesAsync(ct);
                sent++;
                log($"  ✓ {(testMode ? "[test] " : "")}{app.Company.Name} <{app.ToEmail}>");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                app.Error = ex.Message;
                await db.SaveChangesAsync(ct);
                log($"  ! Stopper: {app.Company.Name}: {ex.GetType().Name}: {ex.Message}");
                break; // stop ved første fejl (Gmail-grænse, login osv.)
            }

            if (sent < planned)
            {
                var delay = Random.Shared.Next(m.MinDelaySeconds, m.MaxDelaySeconds + 1);
                if (testMode) delay = 3;
                log($"    venter {delay} s …");
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }
        log($"Sendt: {sent}");
        return sent;
    }

    // ---------------------------------------------------------------- opfølgning

    /// <summary>Signatur fra din lokale cv.json (navn + telefon + hjemmeside), så intet personligt står i koden.</summary>
    public string Signature => Docs.Cv is { } cv
        ? cv.Name + "\n" + string.Join(" · ", cv.Contact.Where(c => c.StartsWith('+') || (c.Contains('.') && !c.Contains('@') && !c.Contains("linkedin") && !c.Contains("github.com"))).Take(2))
        : opts.Mail.FromName;

    /// <summary>
    /// Navnet, som ansøgningens emne brugte ("… søger læreplads hos Milestone Systems"), i stedet for det
    /// registrerede navn ("MILESTONE SYSTEMS A/S"), så opfølgningen ikke starter med "Hej MILESTONE SYSTEMS A/S".
    /// </summary>
    public static string GreetingName(Application a)
    {
        if (a.ContactName?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { } first) return first;
        var m = Regex.Match(a.Subject, @"\shos\s+(.+?)\s*$");
        return m.Success && m.Groups[1].Value.Length <= 40 ? m.Groups[1].Value : a.Company.Name;
    }

    public static string FollowUpBody(Application a, string signature) =>
        $"""
        Hej {GreetingName(a)}

        Jeg skrev til jer d. {a.SentAt!.Value.ToLocalTime():d. MMMM} om en læreplads som datatekniker med speciale i programmering. Jeg er stadig meget interesseret og vil gerne høre, om I har tid til en kort snak. Jeg viser også gerne noget af min kode.

        Venlig hilsen
        {signature}
        """;

    public async Task<int> SendFollowUpsAsync(IEnumerable<int> applicationIds, Action<string> log, CancellationToken ct)
    {
        if (DemoMode) { log("Demo-tilstand: afsendelse er slået fra (opdigtede data)."); return 0; }
        if (SendReadinessProblem() is { } problem) { log("Kan ikke sende: " + problem); return 0; }
        var ids = applicationIds.ToHashSet();
        await using var db = OpenDb();
        var due = await db.Applications.Include(a => a.Company)
            .Where(a => ids.Contains(a.Id) && a.SentAt != null && a.RepliedAt == null && a.FollowUpSentAt == null)
            .ToListAsync(ct);
        int sent = 0;
        await using var sender = new MailSender(opts.Mail);
        foreach (var a in due)
        {
            if (a.Company.Status is CompanyStatus.Replied or CompanyStatus.Bounced or CompanyStatus.DoNotContact) continue;
            try
            {
                var to = a.FollowUpTo ?? a.ToEmail;
                var id = await sender.SendReplyAsync(to, a.FollowUpTo is null ? a.ContactName : null, "Re: " + a.Subject, FollowUpBody(a, Signature), a.MessageId!, ct);
                if (string.IsNullOrWhiteSpace(opts.Mail.TestRecipient)) { a.FollowUpSentAt = DateTime.UtcNow; a.FollowUpMessageId = id; }
                await db.SaveChangesAsync(ct);
                sent++;
                log($"  ✓ opfølgning: {a.Company.Name}{(a.FollowUpTo is null ? "" : $" <{to}>")}");
                await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(opts.Mail.MinDelaySeconds, opts.Mail.MaxDelaySeconds + 1)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"  ! Stopper: {a.Company.Name}: {ex.Message}");
                break;
            }
        }
        return sent;
    }

    // ---------------------------------------------------------------- svar på virksomhedernes svar

    /// <summary>
    /// Et svar på en virksomheds svar. App = ansøgningens id. InReplyTo = Message-ID på deres mail (så svaret
    /// lander i samme tråd; ellers svares på din egen ansøgning). Attach = vedhæft CV og ansøgning igen,
    /// fx når de beder dig sende den til en anden adresse. Quote = deres mail, citeret under signaturen,
    /// så en ny modtager kan se, hvem der sendte dig videre. Files = egne filer at vedhæfte (fx et engelsk CV og
    /// en ansøgning, du har lavet uden for AutoCV), i stedet for eller sammen med AutoCV's egne PDF'er.
    /// </summary>
    public sealed record ReplyDraft(int App, string To, string Body, string? InReplyTo = null, string? Subject = null,
        List<string>? Cc = null, bool Attach = false, string? Quote = null, List<string>? Files = null);

    /// <summary>Filerne i et svar, der ikke findes. Mangler én, sendes svaret ikke, hellere end uden bilaget.</summary>
    public static List<string> MissingFiles(ReplyDraft d) => d.Files?.Where(f => !File.Exists(f)).ToList() ?? [];

    /// <summary>
    /// Sender dine svar fra en JSON-fil (ligger i data/, så teksterne bliver på din computer). Signaturen fra
    /// cv.json sættes under hvert svar. Med dryRun vises svarene kun.
    /// </summary>
    public async Task<int> SendRepliesAsync(string file, bool dryRun, Action<string> log, CancellationToken ct)
    {
        if (DemoMode) { log("Demo-tilstand: afsendelse er slået fra (opdigtede data)."); return 0; }
        if (SendReadinessProblem() is { } problem) { log("Kan ikke sende: " + problem); return 0; }
        if (!File.Exists(file)) { log("Filen findes ikke: " + file); return 0; }
        var drafts = System.Text.Json.JsonSerializer.Deserialize<List<ReplyDraft>>(await File.ReadAllTextAsync(file, ct),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) ?? [];
        bool testMode = !string.IsNullOrWhiteSpace(opts.Mail.TestRecipient);
        if (testMode && !dryRun) log($"TESTTILSTAND: svarene går til {opts.Mail.TestRecipient}, ikke til virksomhederne.");

        await using var db = OpenDb();
        await using var sender = new MailSender(opts.Mail);
        int sent = 0;
        for (int i = 0; i < drafts.Count; i++)
        {
            var d = drafts[i];
            var app = await db.Applications.Include(a => a.Company).FirstOrDefaultAsync(a => a.Id == d.App, ct);
            if (app?.SentAt is null) { log($"  ! Ansøgning {d.App} findes ikke eller er ikke sendt: springes over"); continue; }

            var subject = d.Subject ?? (app.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? app.Subject : "Re: " + app.Subject);
            var refs = new[] { app.MessageId, d.InReplyTo }.Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r!.Trim('<', '>')).Distinct().ToList();
            var body = d.Body.Replace("\r\n", "\n").TrimEnd() + "\n" + Signature;
            if (!string.IsNullOrWhiteSpace(d.Quote))
            {
                var q = d.Quote.Replace("\r\n", "\n").Trim().Split('\n');
                body += "\n\n" + q[0] + "\n" + string.Join("\n", q.Skip(1).Select(l => "> " + l));
            }
            if (MissingFiles(d) is { Count: > 0 } missing) { log($"  ! {app.Company.Name}: filen findes ikke: {string.Join(", ", missing)}: springes over"); continue; }
            var attachments = d.Attach ? docs.AttachmentsFor(app) : [];
            foreach (var f in d.Files ?? []) attachments.Add(new AutoCV.Documents.Attachment(Path.GetFileName(f), await File.ReadAllBytesAsync(f, ct)));
            log($"--- {app.Company.Name} → {d.To}{(d.Cc is { Count: > 0 } ? " (cc " + string.Join(", ", d.Cc) + ")" : "")}" +
                $"{(attachments.Count > 0 ? $" + vedhæftet: {string.Join(", ", attachments.Select(x => x.FileName))}" : "")}\n    Emne: {subject}");
            if (dryRun) { log("    " + body.Replace("\n", "\n    ")); continue; }

            try
            {
                await sender.SendAsync(new OutgoingMail(d.To, null, subject, body, attachments, d.Cc, refs.LastOrDefault(), refs), ct);
                if (!testMode)
                {
                    var note = $"Du svarede {DateTime.Now:dd.MM}";
                    app.Company.StatusNote = string.IsNullOrWhiteSpace(app.Company.StatusNote) ? note : app.Company.StatusNote + "; " + note;
                }
                await db.SaveChangesAsync(ct);
                sent++;
                log($"  ✓ sendt{(testMode ? " [test]" : "")}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"  ! Stopper: {app.Company.Name}: {ex.GetType().Name}: {ex.Message}");
                break; // stop ved første fejl (Gmail-grænse, login osv.)
            }

            if (i < drafts.Count - 1)
            {
                var delay = testMode ? 3 : Random.Shared.Next(opts.Mail.MinDelaySeconds, opts.Mail.MaxDelaySeconds + 1);
                log($"    venter {delay} s …");
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }
        log($"Svar sendt: {sent}");
        return sent;
    }

    // ---------------------------------------------------------------- indbakke + log

    public async Task InboxAsync(Action<string> log, CancellationToken ct)
    {
        if (DemoMode) { log("Demo-tilstand: indbakke-tjek er slået fra (opdigtede data)."); return ; }
        if (SendReadinessProblem() is { } problem) { log("Kan ikke tjekke indbakke: " + problem); return; }
        await using var db = OpenDb();
        var report = await new InboxChecker(opts.Mail).CheckAsync(db, 45, ct);
        foreach (var l in report.Lines) log("  " + l);
        log($"Indbakke: {report.Replies} nye svar, {report.Bounces} bounces, {report.AutoReplies} autosvar");
    }

    /// <summary>CSV til din egen log og til ansøgningsloggen på lærepladsen.dk (P-nummer, dato, status).</summary>
    public async Task<string> ExportLogAsync(CancellationToken ct)
    {
        await using var db = OpenDb();
        var apps = await db.Applications.Include(a => a.Company).Where(a => a.SentAt != null).OrderBy(a => a.SentAt).ToListAsync(ct);
        var dir = paths.Resolve(opts.ExportDir);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"ansoegningslog-{DateTime.Now:yyyy-MM-dd}.csv");
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        // Note: fx "Søgt via hjemmesidens formular", når firmaet bad om det i stedet for e-mail
        var lines = new List<string> { "Dato;Virksomhed;CVR;P-nummer;Telefon;E-mail;Emne;Type;Status;Svar;Opfølgning;Note" };
        lines.AddRange(apps.Select(a => string.Join(";",
            a.SentAt!.Value.ToLocalTime().ToString("yyyy-MM-dd"), Q(a.Company.Name), Q(a.Company.Cvr), Q(a.Company.Pnr), Q(a.Company.Phone),
            Q(a.ToEmail), Q(a.Subject), a.IsJobAdReply ? "Opslag" : "Uopfordret", a.Company.Status.ToString(),
            Q(a.ReplySnippet), a.FollowUpSentAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "", Q(a.Company.StatusNote))));
        await File.WriteAllLinesAsync(file, lines, new System.Text.UTF8Encoding(true), ct);
        return file;
    }

    public async Task<Dictionary<string, int>> StatsAsync(CancellationToken ct = default)
    {
        await using var db = OpenDb();
        var byStatus = await db.Companies.GroupBy(c => c.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var d = byStatus.ToDictionary(x => x.Key.ToString(), x => x.N);
        d["Total"] = byStatus.Sum(x => x.N);
        var todayUtc = DateTime.Today.ToUniversalTime();
        d["SentToday"] = await db.Applications.CountAsync(a => a.SentAt >= todayUtc || a.FollowUpSentAt >= todayUtc, ct);
        d["DailyLimit"] = opts.Mail.DailyLimit;
        // Samme betingelse som listen i Opfølgning: en bounce eller et nej tæller ikke som en forfalden opfølgning
        d["FollowUpsDue"] = await db.Applications.CountAsync(a => a.SentAt != null && a.RepliedAt == null && a.FollowUpSentAt == null && a.FollowUpDue <= DateTime.UtcNow
                                                                  && a.Company.Status == CompanyStatus.Sent, ct);
        d["Approved"] = d.GetValueOrDefault("Approved");
        return d;
    }
}

/// <summary>Løser relative stier mod projektroden (mappen med AutoCV.slnx).</summary>
public sealed class Paths(string root)
{
    public string Root { get; } = root;
    public string Resolve(string p) => Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(Root, p));

    public static Paths Discover()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        for (var d = dir; d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "AutoCV.slnx"))) return new Paths(d.FullName);
        var exeDir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var d = exeDir; d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "AutoCV.slnx"))) return new Paths(d.FullName);
        return new Paths(Directory.GetCurrentDirectory());
    }
}
