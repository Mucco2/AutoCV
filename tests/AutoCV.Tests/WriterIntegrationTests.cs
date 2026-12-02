using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Anthropic;
using AutoCV.Data;
using AutoCV.Writing;

namespace AutoCV.Tests;

/// <summary>
/// Kører ApplicationWriter mod en lokal falsk Claude-API, så vi kan se præcis hvad der sendes
/// (model, beta-header, fallback, JSON-skema, cache) og at svaret bliver læst rigtigt – uden API-nøgle.
/// </summary>
public class WriterIntegrationTests
{
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "AutoCV.slnx"))) return d.FullName;
        throw new DirectoryNotFoundException();
    }

    private static object SampleAnswer() => new
    {
        relevant = true, fit_score = 8, fit_reason = "Laver .NET-løsninger og er godkendt lærested",
        recipient_email = "job@acme.dk", contact_name = "",
        cv = new
        {
            headline = "Backend-udvikler i C#/.NET · Datatekniker-elev, programmering",
            profile = string.Join(" ", Enumerable.Repeat("profil", 70)),
            project_ids = new[] { "cloudapi", "chatapp", "prisberegner" },
            highlight_skills = new[] { "C#", "Azure", "Docker" },
        },
        letter = new
        {
            headline = "Motiveret datatekniker-elev med C# og Azure",
            sections = new[]
            {
                new { heading = "Hvorfor Acme?", text = string.Join(" ", Enumerable.Repeat("fakta", 60)) },
                new { heading = "Det kan jeg allerede", text = string.Join("\n", Enumerable.Range(1, 3).Select(_ => "- " + string.Join(" ", Enumerable.Repeat("punkt", 40)))) },
                new { heading = "Det praktiske", text = string.Join(" ", Enumerable.Repeat("praktisk", 50)) },
            },
        },
        subject = "Datatekniker-elev (C#/.NET) søger læreplads hos Acme",
        body = "Hej Acme\n\n" + string.Join(" ", Enumerable.Repeat("tekst", 150)) + "\n\nVenlig hilsen\nMirsad Köse",
    };

    private static object FakeMessage(object answer) => new
    {
        id = "msg_test", type = "message", role = "assistant", model = "claude-opus-5-5",
        content = new object[] { new { type = "text", text = JsonSerializer.Serialize(answer) } },
        stop_reason = "end_turn", stop_sequence = (string?)null,
        usage = new { input_tokens = 1200, output_tokens = 400, cache_read_input_tokens = 3000, cache_creation_input_tokens = 0 },
    };

    private static async Task Reply(HttpListenerContext ctx, string body, string contentType = "application/json")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    [Fact]
    public async Task Sends_expected_request_and_parses_structured_answer()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        string? capturedBody = null, capturedBeta = null, capturedPath = null;
        var answer = SampleAnswer();
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            capturedPath = ctx.Request.Url!.AbsolutePath;
            capturedBeta = ctx.Request.Headers["anthropic-beta"];
            using (var r = new StreamReader(ctx.Request.InputStream)) capturedBody = await r.ReadToEndAsync();
            await Reply(ctx, JsonSerializer.Serialize(FakeMessage(answer)));
        });

        var client = new AnthropicClient { ApiKey = "test-key", BaseUrl = $"http://localhost:{port}", MaxRetries = 0 };
        var cvData = AutoCV.Documents.CvData.Load(Path.Combine(FindRoot(), "profile", "cv.example.json"));
        var writer = new ApplicationWriter(client, new AutoCV.ClaudeOptions(), "# Profil\nMirsad", "# Stil\nKort", cvData);
        var company = new Company { Name = "Acme ApS", Source = "laerepladsen", ApprovedTrainingPlace = true, WebsiteText = "Vi bygger SaaS i .NET" };

        var outcome = await writer.WriteAsync(company, ["job@acme.dk"]);
        await server;

        // svaret er læst og valideret
        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.Result);
        Assert.Equal(8, outcome.Result!.FitScore);
        Assert.Equal("job@acme.dk", outcome.Result.RecipientEmail);
        Assert.Equal(3000, outcome.CacheReadTokens);
        Assert.Equal(["cloudapi", "chatapp", "prisberegner"], outcome.Result.Cv!.ProjectIds);
        var letter = outcome.Result.ToLetter()!;
        Assert.Equal(3, letter.Sections.Count);
        Assert.StartsWith("# Motiveret", letter.ToText());

        // requesten har den forventede form
        Assert.Equal("/v1/messages", capturedPath);
        Assert.Contains("server-side-fallback-2026-07-01", capturedBeta);
        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("claude-opus-5-5", root.GetProperty("model").GetString());
        Assert.Equal("default", root.GetProperty("fallbacks").GetString());
        Assert.Equal("medium", root.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("json_schema", root.GetProperty("output_config").GetProperty("format").GetProperty("type").GetString());
        var sys = root.GetProperty("system")[0];
        Assert.Equal("ephemeral", sys.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Contains("Mirsad", sys.GetProperty("text").GetString());
        Assert.Contains("Vi bygger SaaS i .NET", root.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.False(root.TryGetProperty("thinking", out _)); // Opus 5.5: thinking styres med effort
        // skemaet tvinger projekter/kompetencer til at komme fra cv.json, og projektlisten står i system-prompten
        var cvSchema = root.GetProperty("output_config").GetProperty("format").GetProperty("schema").GetProperty("properties").GetProperty("cv");
        var projectEnum = cvSchema.GetProperty("properties").GetProperty("project_ids").GetProperty("items").GetProperty("enum");
        Assert.Contains(projectEnum.EnumerateArray(), e => e.GetString() == "chatapp");
        Assert.Contains("cloudapi:", sys.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Batch_submits_polls_and_parses_results()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        var requests = new List<string>();
        string? createBody = null, createBeta = null;
        object Batch(bool ended) => new
        {
            id = "msgbatch_test", type = "message_batch", processing_status = ended ? "ended" : "in_progress",
            request_counts = new { processing = ended ? 0 : 2, succeeded = ended ? 1 : 0, errored = 0, canceled = 0, expired = ended ? 1 : 0 },
            created_at = "2026-12-01T08:00:00Z", expires_at = "2026-12-02T08:00:00Z",
            ended_at = ended ? "2026-12-01T08:02:00Z" : null, archived_at = (string?)null, cancel_initiated_at = (string?)null,
            results_url = ended ? $"http://localhost:{port}/v1/messages/batches/msgbatch_test/results" : null,
        };
        var server = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                var path = ctx.Request.Url!.AbsolutePath;
                requests.Add(ctx.Request.HttpMethod + " " + path);
                if (ctx.Request.HttpMethod == "POST")
                {
                    createBeta = ctx.Request.Headers["anthropic-beta"];
                    using (var r = new StreamReader(ctx.Request.InputStream)) createBody = await r.ReadToEndAsync();
                    await Reply(ctx, JsonSerializer.Serialize(Batch(ended: false)));
                }
                else if (path.EndsWith("/results"))
                {
                    var lines = JsonSerializer.Serialize(new { custom_id = "c7", result = new { type = "succeeded", message = FakeMessage(SampleAnswer()) } })
                        + "\n" + JsonSerializer.Serialize(new { custom_id = "c8", result = new { type = "expired" } }) + "\n";
                    await Reply(ctx, lines, "application/binary");
                }
                else
                    await Reply(ctx, JsonSerializer.Serialize(Batch(ended: true)));
            }
        });

        var client = new AnthropicClient { ApiKey = "test-key", BaseUrl = $"http://localhost:{port}", MaxRetries = 0 };
        var cvData = AutoCV.Documents.CvData.Load(Path.Combine(FindRoot(), "profile", "cv.example.json"));
        var writer = new ApplicationWriter(client, new AutoCV.ClaudeOptions(), "# Profil\nMirsad", "# Stil\nKort", cvData);
        var acme = new Company { Id = 7, Name = "Acme ApS", Source = "laerepladsen", WebsiteText = "Vi bygger SaaS i .NET" };
        var other = new Company { Id = 8, Name = "Other ApS", Source = "laerepladsen", WebsiteText = "Noget helt andet" };
        IReadOnlyList<string> emails = ["job@acme.dk"];

        var batchId = await writer.SubmitBatchAsync([(acme, emails), (other, emails)]);
        await writer.WaitForBatchAsync(batchId, _ => { });
        var outcomes = await writer.ReadBatchResultsAsync(batchId,
            new Dictionary<string, IReadOnlyList<string>> { ["c7"] = emails, ["c8"] = emails });
        listener.Stop();

        Assert.Equal("msgbatch_test", batchId);
        Assert.Null(outcomes["c7"].Error);
        Assert.Equal(8, outcomes["c7"].Result!.FitScore);
        Assert.Equal(3000, outcomes["c7"].CacheReadTokens);
        Assert.Null(outcomes["c8"].Result);
        Assert.Contains("udløb", outcomes["c8"].Error);

        // én request pr. virksomhed med den samme cachebare system-prompt.
        // Uden fallbacks: Batch API'et afviser dem med 400 ("not supported for batch requests").
        Assert.Contains("POST /v1/messages/batches", requests);
        Assert.DoesNotContain("server-side-fallback", createBeta ?? "");
        using var doc = JsonDocument.Parse(createBody!);
        var reqs = doc.RootElement.GetProperty("requests");
        Assert.Equal(2, reqs.GetArrayLength());
        Assert.Equal("c7", reqs[0].GetProperty("custom_id").GetString());
        var p0 = reqs[0].GetProperty("params");
        var p1 = reqs[1].GetProperty("params");
        Assert.False(p0.TryGetProperty("fallbacks", out _));
        Assert.False(p1.TryGetProperty("fallbacks", out _));
        Assert.Equal("ephemeral", p0.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal(p0.GetProperty("system")[0].GetProperty("text").GetString(), p1.GetProperty("system")[0].GetProperty("text").GetString());
        Assert.Contains("Noget helt andet", p1.GetProperty("messages")[0].GetProperty("content").GetString());
    }
}
