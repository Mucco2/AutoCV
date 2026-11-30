namespace AutoCV.Enrichment;

/// <summary>
/// Minimal robots.txt-fortolker: finder den gruppe der gælder vores bot (eget navn, ellers "*")
/// og bruger Allow/Disallow-præfikser med "længste match vinder".
/// </summary>
public sealed class Robots
{
    private readonly List<(bool allow, string path)> _rules;

    private Robots(List<(bool, string)> rules) => _rules = rules;

    public static Robots AllowAll { get; } = new([]);

    public static Robots Parse(string content, string agentName)
    {
        var groups = new List<(List<string> agents, List<(bool, string)> rules)>();
        (List<string> agents, List<(bool, string)> rules)? cur = null;
        bool lastWasAgent = false;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Split('#')[0].Trim();
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            var key = line[..idx].Trim().ToLowerInvariant();
            var val = line[(idx + 1)..].Trim();

            if (key == "user-agent")
            {
                if (cur is null || !lastWasAgent)
                {
                    cur = ([], []);
                    groups.Add(cur.Value);
                }
                cur.Value.agents.Add(val.ToLowerInvariant());
                lastWasAgent = true;
            }
            else
            {
                lastWasAgent = false;
                if (cur is not null && key is "allow" or "disallow" && val.Length > 0)
                    cur.Value.rules.Add((key == "allow", val));
            }
        }

        var me = agentName.ToLowerInvariant();
        var own = groups.Where(g => g.agents.Any(a => a != "*" && me.StartsWith(a))).ToList();
        var chosen = own.Count > 0 ? own : groups.Where(g => g.agents.Contains("*")).ToList();
        return new Robots(chosen.SelectMany(g => g.rules).ToList());
    }

    public bool IsAllowed(string path)
    {
        (bool allow, int len) best = (true, -1);
        foreach (var (allow, rule) in _rules)
        {
            bool exact = rule.EndsWith('$');
            var r = rule.TrimEnd('$');
            bool match;
            if (r.Contains('*'))
            {
                var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(r).Replace("\\*", ".*") + (exact ? "$" : "");
                match = System.Text.RegularExpressions.Regex.IsMatch(path, pattern);
            }
            else match = exact ? path == r : path.StartsWith(r, StringComparison.Ordinal);

            if (match && (r.Length > best.len || (r.Length == best.len && allow)))
                best = (allow, r.Length);
        }
        return best.allow;
    }
}
