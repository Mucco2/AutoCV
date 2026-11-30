using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using AutoCV.Data;

namespace AutoCV.Discovery;

/// <summary>
/// Bred AI-research: Claude søger på nettet (web search) kommune for kommune efter virksomheder,
/// der udvikler software i C#/.NET eller har en intern udviklingsafdeling, og rapporterer dem via et værktøj.
/// Koster tokens + websøgninger, så den kører kun når du vælger den.
/// </summary>
public sealed class AiSearchSource(AnthropicClient client, ClaudeOptions claude, DiscoveryOptions opts, IEnumerable<string>? onlyMunicipalities = null) : ILeadSource
{
    public string Name => "ai-search";
    public string Description => "AI-websøgning kommune for kommune (Claude + web search). Koster ca. 1-3 kr. pr. søgning";

    private const string ToolName = "save_companies";

    // Forbrug til prisvisning (Opus 5.5: $4/$20 pr. MTok; websøgning $10 pr. 1000)
    private long _in, _out, _searches;
    public double CostUsd => (_in * 4.0 + _out * 20.0) / 1_000_000 + _searches * 0.01;

    public async Task<List<Company>> FindAsync(Action<string> log, CancellationToken ct)
    {
        var municipalities = (onlyMunicipalities ?? (opts.Municipalities.Count > 0 ? opts.Municipalities : Municipalities.All)).ToList();
        var all = new List<Company>();
        foreach (var kommune in municipalities)
        {
            foreach (var task in Tasks(kommune))
            {
                try
                {
                    var found = await RunAsync(task, ct);
                    log($"  {kommune}: {found.Count} virksomheder ({Util.Text.Truncate(task, 60)}) · forbrug indtil nu ${CostUsd:F2}");
                    all.AddRange(found);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log($"  ! {kommune}: {ex.GetType().Name}: {Util.Text.Truncate(ex.Message, 200)}");
                }
            }
        }
        log($"AI-søgning: {all.Count} fund i alt (dubletter fjernes ved import). Pris: ca. ${CostUsd:F2} (≈ {CostUsd * 6.9:F0} kr)");
        return all;
    }

    private static IEnumerable<string> Tasks(string kommune)
    {
        yield return $"Find virksomheder med adresse i {kommune} Kommune, der selv udvikler software i C#/.NET: softwarehuse, IT-konsulenthuse, SaaS- og produktvirksomheder.";
        if (Municipalities.Large.Contains(kommune))
        {
            yield return $"Find virksomheder med adresse i {kommune} Kommune, som ikke er IT-firmaer, men har en intern IT-/udviklingsafdeling, der bruger Microsoft-teknologi (.NET, Azure, Dynamics 365), fx inden for industri, logistik, finans, energi, medico eller detail.";
            yield return $"Find virksomheder i {kommune} Kommune, der har eller har haft lærlinge/elever som datatekniker, IT-supporter eller programmør, eller som skriver at de uddanner elever inden for IT.";
        }
    }

    private async Task<List<Company>> RunAsync(string task, CancellationToken ct)
    {
        var saveTool = new BetaTool
        {
            Name = ToolName,
            Description = "Gem de virksomheder du har fundet. Kald værktøjet én gang til sidst med hele listen.",
            Strict = true,
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["companies"] = JsonSerializer.SerializeToElement(new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "name", "website", "city", "evidence" },
                            properties = new
                            {
                                name = new { type = "string" },
                                website = new { type = "string", description = "Virksomhedens egen hjemmeside (domæne), ikke en artikel" },
                                city = new { type = "string" },
                                evidence = new { type = "string", description = "Kort: hvorfor de passer (fx 'jobopslag nævner C#')" },
                            },
                        },
                    }),
                },
                Required = ["companies"],
            },
        };

        var parameters = new MessageCreateParams
        {
            Model = claude.Model,
            MaxTokens = 16000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            OutputConfig = new BetaOutputConfig { Effort = Effort.Low },
            System = $"""
                Du hjælper en datatekniker-elev (programmering, C#/.NET) med at finde virksomheder at søge læreplads hos.
                Brug websøgning til at finde rigtige virksomheder. Kun virksomheder med adresse i det angivne område.
                Medtag ikke rekrutteringsbureauer, vikarbureauer, jobportaler, offentlige myndigheder uden egen udvikling eller enkeltmandsfirmaer.
                Find op til {opts.AiSearchMaxPerQuery} virksomheder. Gæt aldrig en hjemmeside: kun domæner du har set i søgeresultaterne.
                Når du er færdig, kald værktøjet {ToolName} med listen.
                """,
            Tools =
            [
                new BetaWebSearchTool20260209 { MaxUses = 8, UserLocation = new() { Country = "DK", City = "København" } },
                saveTool,
            ],
            Messages = [new BetaUserMessageParam { Content = task }],
        };

        // web search kan returnere pause_turn; så fortsætter vi samtalen
        for (int turn = 0; turn < 4; turn++)
        {
            BetaMessage resp = await client.Beta.Messages.Create(parameters, ct);
            _in += resp.Usage.InputTokens + (resp.Usage.CacheCreationInputTokens ?? 0);
            _out += resp.Usage.OutputTokens;
            _searches += resp.Usage.ServerToolUse?.WebSearchRequests ?? 0;
            foreach (var block in resp.Content)
            {
                if (block.TryPickToolUse(out var tu) && tu.Name == ToolName && tu.Input.TryGetValue("companies", out var arr))
                    return Parse(arr);
            }
            if (resp.StopReason != "pause_turn") break;
            parameters = parameters with
            {
                Messages = [.. parameters.Messages, new BetaAssistantMessageParam { Content = ToParams(resp.Content) }],
            };
        }
        return [];
    }

    private static List<BetaContentBlockParam> ToParams(IReadOnlyList<BetaContentBlock> blocks)
    {
        var list = new List<BetaContentBlockParam>();
        foreach (var b in blocks)
        {
            // Server-tool-blokke (web search) sendes uændret tilbage via deres rå JSON (pass-through).
            list.Add(new BetaContentBlockParam(b.Json));
        }
        return list;
    }

    private static List<Company> Parse(JsonElement arr)
    {
        var list = new List<Company>();
        if (arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            var name = e.TryGetProperty("name", out var n) ? n.GetString() : null;
            var web = e.TryGetProperty("website", out var w) ? w.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(web)) continue;
            list.Add(new Company
            {
                Name = name.Trim(),
                Website = web.Trim(),
                City = e.TryGetProperty("city", out var c) ? c.GetString() : null,
                HiringSignal = e.TryGetProperty("evidence", out var ev) ? "AI-research: " + ev.GetString() : null,
                Source = "ai-search",
            });
        }
        return list;
    }
}
