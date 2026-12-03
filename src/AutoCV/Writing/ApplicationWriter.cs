using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Anthropic.Models.Beta.Messages.Batches;
using AutoCV.Data;
using AutoCV.Documents;
using AutoCV.Util;

namespace AutoCV.Writing;

public sealed record CvChoice(
    [property: JsonPropertyName("headline")] string Headline,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("project_ids")] List<string> ProjectIds,
    [property: JsonPropertyName("highlight_skills")] List<string> HighlightSkills);

public sealed record LetterChoice(
    [property: JsonPropertyName("headline")] string Headline,
    [property: JsonPropertyName("sections")] List<LetterSectionChoice> Sections);

public sealed record LetterSectionChoice(
    [property: JsonPropertyName("heading")] string Heading,
    [property: JsonPropertyName("text")] string Text);

public sealed record WrittenApplication(
    [property: JsonPropertyName("relevant")] bool Relevant,
    [property: JsonPropertyName("fit_score")] int FitScore,
    [property: JsonPropertyName("fit_reason")] string FitReason,
    [property: JsonPropertyName("recipient_email")] string RecipientEmail,
    [property: JsonPropertyName("contact_name")] string ContactName,
    [property: JsonPropertyName("subject")] string Subject,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("cv")] CvChoice? Cv = null,
    [property: JsonPropertyName("letter")] LetterChoice? Letter = null)
{
    public Letter? ToLetter() => Letter is null ? null : new Letter(Letter.Headline.Trim(), Letter.Sections.Select(s => new LetterSection(s.Heading.Trim(), s.Text.Trim())).ToList());
}

public sealed record WriteOutcome(WrittenApplication? Result, string? Error, long InputTokens, long OutputTokens, long CacheReadTokens);

/// <summary>
/// Skriver én personlig pakke pr. virksomhed med Claude i ét kald:
/// mail + valg til skræddersyet CV + 1-sides ansøgning.
/// System-prompten (regler + skrivestil + profil + CV-fakta) er stabil og caches; kun virksomhedsdata varierer.
/// </summary>
public sealed class ApplicationWriter
{
    private readonly AnthropicClient _client;
    private readonly ClaudeOptions _opts;
    private readonly string _systemPrompt;
    private readonly CvData? _cv;

    public ApplicationWriter(AnthropicClient client, ClaudeOptions opts, string profileMarkdown, string guidelinesMarkdown, CvData? cv = null)
    {
        _client = client;
        _opts = opts;
        _cv = cv;
        _systemPrompt = Prompts.BuildSystemPrompt(profileMarkdown, guidelinesMarkdown, cv);
    }

    private const int MaxTokens = 16000;
    private const string FallbackBeta = "server-side-fallback-2026-07-01";

    private BetaOutputConfig BuildOutputConfig() => new()
    {
        Effort = _opts.Effort.ToLowerInvariant() switch
        {
            "low" => Effort.Low,
            "high" => Effort.High,
            _ => Effort.Medium,
        },
        Format = new BetaJsonOutputFormat { Schema = Prompts.OutputSchema(_cv) },
    };

    // Samme system-prompt (byte for byte) i hvert kald, så den kan læses fra cachen.
    private List<BetaTextBlockParam> BuildSystem() =>
        [new() { Text = _systemPrompt, CacheControl = new BetaCacheControlEphemeral() }];

    public async Task<WriteOutcome> WriteAsync(Company c, IReadOnlyList<string> candidateEmails, CancellationToken ct = default)
    {
        var parameters = new MessageCreateParams
        {
            Model = _opts.Model,
            MaxTokens = MaxTokens,
            Betas = [FallbackBeta],
            Fallbacks = new Default(),
            OutputConfig = BuildOutputConfig(),
            System = BuildSystem(),
            Messages = [new BetaUserMessageParam { Content = Prompts.BuildCompanyMessage(c, candidateEmails) }],
        };

        try
        {
            return ParseResponse(await _client.Beta.Messages.Create(parameters, ct), candidateEmails);
        }
        catch (AnthropicRateLimitException ex)
        {
            return new(null, "Rate limit: " + ex.Message, 0, 0, 0);
        }
        catch (AnthropicApiException ex)
        {
            return new(null, "API-fejl: " + ex.Message, 0, 0, 0);
        }
    }

    // ------------------------------------------------------------ Message Batches (halv pris)

    /// <summary>
    /// Sender alle virksomheder som én batch. Batches koster det halve af almindelige kald og bliver typisk
    /// færdige på få minutter (højst 24 timer). Returnerer batch-id'et; custom_id er "c{CompanyId}".
    /// Batch API'et understøtter ikke server-side fallback (`fallbacks` giver 400), så en sjælden refusal
    /// ender som fejl på den virksomhed i stedet for at blive skrevet af en anden model.
    /// </summary>
    public async Task<string> SubmitBatchAsync(IReadOnlyList<(Company Company, IReadOnlyList<string> Emails)> items, CancellationToken ct = default)
    {
        var requests = items.Select(i => new Request
        {
            CustomID = BatchId(i.Company),
            Params = new Params
            {
                Model = _opts.Model,
                MaxTokens = MaxTokens,
                OutputConfig = BuildOutputConfig(),
                System = BuildSystem(),
                Messages = [new BetaUserMessageParam { Content = Prompts.BuildCompanyMessage(i.Company, i.Emails) }],
            },
        }).ToList();

        BetaMessageBatch batch = await _client.Beta.Messages.Batches.Create(new BatchCreateParams
        {
            Requests = requests,
        }, ct);
        return batch.ID;
    }

    /// <summary>Venter, til batchen er færdig, og skriver status undervejs.</summary>
    public async Task WaitForBatchAsync(string batchId, Action<string> log, CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        long lastDone = -1;
        while (true)
        {
            BetaMessageBatch batch = await _client.Beta.Messages.Batches.Retrieve(batchId, cancellationToken: ct);
            var n = batch.RequestCounts;
            if (batch.ProcessingStatus == ProcessingStatus.Ended) return;
            long done = n.Succeeded + n.Errored + n.Canceled + n.Expired;
            if (done != lastDone)
            {
                log($"  … {done}/{done + n.Processing} færdige ({(DateTime.UtcNow - started).TotalMinutes:F0} min)");
                lastDone = done;
            }
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
        }
    }

    /// <summary>Henter resultaterne fra en færdig batch og validerer hvert svar som ved almindelige kald.</summary>
    public async Task<Dictionary<string, WriteOutcome>> ReadBatchResultsAsync(
        string batchId, IReadOnlyDictionary<string, IReadOnlyList<string>> emailsByCustomId, CancellationToken ct = default)
    {
        var outcomes = new Dictionary<string, WriteOutcome>();
        await foreach (var item in _client.Beta.Messages.Batches.ResultsStreaming(batchId, cancellationToken: ct))
        {
            if (!emailsByCustomId.TryGetValue(item.CustomID, out var emails)) continue;
            if (item.Result.TryPickSucceeded(out var ok))
                outcomes[item.CustomID] = ParseResponse(ok.Message, emails);
            else if (item.Result.TryPickErrored(out var err))
                outcomes[item.CustomID] = new(null, "API-fejl i batch: " + Text.Truncate(err.Error.ToString(), 300), 0, 0, 0);
            else
                outcomes[item.CustomID] = new(null, "Batch-kaldet blev annulleret eller udløb", 0, 0, 0);
        }
        return outcomes;
    }

    public static string BatchId(Company c) => "c" + c.Id;

    private WriteOutcome ParseResponse(BetaMessage resp, IReadOnlyList<string> candidateEmails)
    {
        long inTok = resp.Usage.InputTokens, outTok = resp.Usage.OutputTokens;
        long cacheRead = resp.Usage.CacheReadInputTokens ?? 0;

        if (resp.StopReason == "refusal")
            return new(null, "Claude afviste opgaven (refusal)", inTok, outTok, cacheRead);
        if (resp.StopReason == "max_tokens")
            return new(null, "Svaret blev afskåret (max_tokens)", inTok, outTok, cacheRead);

        var json = new StringBuilder();
        foreach (var block in resp.Content)
            if (block.TryPickText(out var text)) json.Append(text.Text);

        try
        {
            var result = JsonSerializer.Deserialize<WrittenApplication>(json.ToString());
            if (result is null) return new(null, "Tomt svar fra Claude", inTok, outTok, cacheRead);

            var problem = Validate(result, candidateEmails, _cv);
            return problem is null
                ? new(Clean(result), null, inTok, outTok, cacheRead)
                : new(null, problem, inTok, outTok, cacheRead);
        }
        catch (JsonException ex)
        {
            return new(null, "Kunne ikke læse JSON fra Claude: " + ex.Message, inTok, outTok, cacheRead);
        }
    }

    private static int Words(string s) => s.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Sikkerhedsnet: modtager skal være fundet af os, teksterne skal have fornuftig længde, CV-valg skal findes i cv.json.</summary>
    public static string? Validate(WrittenApplication r, IReadOnlyList<string> candidateEmails, CvData? cv = null)
    {
        if (!r.Relevant) return null; // ok: virksomheden springes over
        // Ingen fundne e-mails betyder webformular (Company.ApplyUrl): så er der ingen modtager at vælge
        if (candidateEmails.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(r.RecipientEmail)) return "Ingen modtager valgt";
            if (!candidateEmails.Contains(r.RecipientEmail.Trim(), StringComparer.OrdinalIgnoreCase))
                return $"Claude valgte en e-mail vi ikke har fundet: {r.RecipientEmail}";
        }
        else if (!string.IsNullOrWhiteSpace(r.RecipientEmail))
            return $"Claude valgte en e-mail vi ikke har fundet: {r.RecipientEmail}";
        if (r.Subject.Length is < 10 or > 120) return "Emnelinjen har en mærkelig længde";
        var words = Words(r.Body);
        if (words is < 60 or > 420) return $"Mailteksten har {words} ord (forventet 150-230)";
        var placeholder = new System.Text.RegularExpressions.Regex(@"\[(navn|virksomhed|firma|indsæt|name|company)[^\]]*\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (placeholder.IsMatch(r.Body)) return "Mailen indeholder en ikke-udfyldt pladsholder";

        if (cv is not null)
        {
            if (r.Cv is null) return "Mangler CV-valg";
            if (r.Cv.Headline.Length is < 15 or > 120) return "CV-overskriften har en mærkelig længde";
            var pw = Words(r.Cv.Profile);
            if (pw is < 30 or > 120) return $"CV-profilen har {pw} ord (forventet 50-90)";
            var ids = r.Cv.ProjectIds.Distinct().ToList();
            if (ids.Count is < 2 or > 4) return "CV'et skal have 2-3 projekter";
            var unknown = ids.FirstOrDefault(id => cv.Projects.All(p => p.Id != id));
            if (unknown is not null) return $"Ukendt projekt i CV: {unknown}";
            var badSkill = r.Cv.HighlightSkills.FirstOrDefault(s => !cv.AllSkills.Contains(s, StringComparer.OrdinalIgnoreCase));
            if (badSkill is not null) return $"Ukendt kompetence i CV: {badSkill}";

            if (r.Letter is null) return "Mangler ansøgning";
            if (r.Letter.Sections.Count is < 3 or > 6) return "Ansøgningen skal have 3-6 afsnit";
            var lw = r.Letter.Sections.Sum(s => Words(s.Text));
            if (lw is < 200 or > 560) return $"Ansøgningen har {lw} ord (forventet 340-480)";
            if (r.Letter.Sections.Any(s => placeholder.IsMatch(s.Text)) || placeholder.IsMatch(r.Letter.Headline))
                return "Ansøgningen indeholder en ikke-udfyldt pladsholder";
        }
        return null;
    }

    private static WrittenApplication Clean(WrittenApplication r) => r with
    {
        RecipientEmail = (r.RecipientEmail ?? "").Trim().ToLowerInvariant(),
        Subject = r.Subject.Trim(),
        Body = r.Body.Replace("\r\n", "\n").Trim(),
        FitScore = Math.Clamp(r.FitScore, 1, 10),
        Cv = r.Cv is null ? null : r.Cv with { ProjectIds = r.Cv.ProjectIds.Distinct().Take(3).ToList(), Profile = r.Cv.Profile.Trim(), Headline = r.Cv.Headline.Trim() },
    };
}
