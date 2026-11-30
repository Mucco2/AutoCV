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

    [Fact]
    public async Task Sends_expected_request_and_parses_structured_answer()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        string? capturedBody = null, capturedBeta = null, capturedPath = null;
        var answer = new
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
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            capturedPath = ctx.Request.Url!.AbsolutePath;
            capturedBeta = ctx.Request.Headers["anthropic-beta"];
            using (var r = new StreamReader(ctx.Request.InputStream)) capturedBody = await r.ReadToEndAsync();
            var resp = JsonSerializer.Serialize(new
            {
                id = "msg_test", type = "message", role = "assistant", model = "claude-opus-5-5",
                content = new object[] { new { type = "text", text = JsonSerializer.Serialize(answer) } },
                stop_reason = "end_turn", stop_sequence = (string?)null,
                usage = new { input_tokens = 1200, output_tokens = 400, cache_read_input_tokens = 3000, cache_creation_input_tokens = 0 },
            });
            var bytes = Encoding.UTF8.GetBytes(resp);
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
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
}
