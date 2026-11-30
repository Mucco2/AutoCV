using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoCV.Documents;

public sealed record SkillGroup(string Group, List<string> Items);
public sealed record CvEntry(string Title, string Org, string Period, List<string> Bullets);
public sealed record CvProject(string Id, string Name, string Tag, List<string> Bullets, string Tech);

/// <summary>Alle fakta til CV'et (profile/cv.json). AI'en må kun vælge og ordne herfra.</summary>
public sealed record CvData(
    string Name, string FirstName, string LastName,
    string DefaultHeadline, string DefaultProfile, string? Photo,
    List<string> Contact, List<SkillGroup> Skills, List<string> Languages, List<string> Certificates,
    List<CvEntry> Experience, List<CvProject> Projects, List<CvEntry> Education, string Footer)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };

    public static CvData Load(string path) =>
        JsonSerializer.Deserialize<CvData>(File.ReadAllText(path), Json) ?? throw new InvalidOperationException("Tom cv.json");

    [JsonIgnore] public IEnumerable<string> AllSkills => Skills.SelectMany(s => s.Items);
}

/// <summary>Det AI'en har valgt til netop denne virksomhed.</summary>
public sealed record CvTailoring(string Headline, string Profile, List<string> ProjectIds, List<string> HighlightSkills)
{
    public static CvTailoring Default(CvData cv) =>
        new(cv.DefaultHeadline, cv.DefaultProfile, cv.Projects.Take(3).Select(p => p.Id).ToList(), []);
}

/// <summary>
/// Ansøgningen som enkel tekst, så den kan rettes i dashboardet:
///   # Overskrift
///   ## Afsnitsoverskrift
///   Tekst … (linjer der starter med "- " bliver punkter)
/// </summary>
public sealed record LetterSection(string Heading, string Text);

public sealed record Letter(string Headline, List<LetterSection> Sections)
{
    public string ToText() =>
        $"# {Headline}\n\n" + string.Join("\n\n", Sections.Select(s => $"## {s.Heading}\n{s.Text.Trim()}"));

    public static Letter Parse(string text)
    {
        string headline = "";
        var sections = new List<LetterSection>();
        string? heading = null;
        var buf = new List<string>();
        void Flush()
        {
            if (heading is not null || buf.Any(l => l.Trim().Length > 0))
                sections.Add(new LetterSection(heading ?? "", string.Join("\n", buf).Trim()));
            buf.Clear();
        }
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.StartsWith("## ")) { Flush(); heading = raw[3..].Trim(); }
            else if (raw.StartsWith("# ")) headline = raw[2..].Trim();
            else buf.Add(raw);
        }
        Flush();
        return new Letter(headline, sections.Where(s => s.Heading.Length > 0 || s.Text.Length > 0).ToList());
    }

    public int WordCount => Sections.Sum(s => s.Text.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Length);
}
