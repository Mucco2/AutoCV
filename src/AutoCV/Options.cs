namespace AutoCV;

public sealed class AutoCvOptions
{
    public string DatabasePath { get; set; } = "data/autocv.db";
    public string ProfilePath { get; set; } = "profile/profile.md";
    public string GuidelinesPath { get; set; } = "profile/guidelines.md";
    public string CvPath { get; set; } = "Mirsad-Kose-CV.pdf";
    /// <summary>Struktureret CV (fakta) som det skræddersyede CV bygges ud fra.</summary>
    public string CvDataPath { get; set; } = "profile/cv.json";
    /// <summary>Skræddersy CV + vedhæft ansøgning som PDF pr. firma. Ellers vedhæftes det faste CV.</summary>
    public bool TailorDocuments { get; set; } = true;
    public string ManualLeadsPath { get; set; } = "data/manual_leads.csv";
    public string ExportDir { get; set; } = "data/export";
    /// <summary>GitHub-token til GitHub-kilden (eller miljøvariablen GITHUB_TOKEN). Kun læseadgang til offentlige data er nødvendig.</summary>
    public string GitHubToken { get; set; } = "";
    public ClaudeOptions Claude { get; set; } = new();
    public MailOptions Mail { get; set; } = new();
    public CrawlOptions Crawl { get; set; } = new();
    public DiscoveryOptions Discovery { get; set; } = new();
}

public sealed class ClaudeOptions
{
    /// <summary>Claude API-nøgle. Sættes i appsettings.Local.json (aldrig i appsettings.json) eller som miljøvariablen ANTHROPIC_API_KEY.</summary>
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "claude-opus-5-5";
    public string Effort { get; set; } = "medium";
    public int Concurrency { get; set; } = 4;
    /// <summary>Skriv via Message Batches API: halv pris, men svarene kommer først efter et par minutter (højst 24 timer).</summary>
    public bool UseBatch { get; set; } = true;
    /// <summary>Udkast med lavere score markeres som "Skipped" i stedet for at komme i review-køen.</summary>
    public int MinFitScore { get; set; } = 4;
}

public sealed class MailOptions
{
    /// <summary>Afsendernavn. Tom = navnet fra profile/cv.json.</summary>
    public string FromName { get; set; } = "";
    public string FromAddress { get; set; } = "";
    /// <summary>Google App Password (16 tegn). Sættes i appsettings.Local.json eller miljøvariablen AUTOCV_Mail__AppPassword.</summary>
    public string AppPassword { get; set; } = "";
    public string SmtpHost { get; set; } = "smtp.gmail.com";
    public int SmtpPort { get; set; } = 587;
    public string ImapHost { get; set; } = "imap.gmail.com";
    public int ImapPort { get; set; } = 993;

    /// <summary>Maks. antal ansøgninger pr. dag. Start lavt (15-25) og skru op over et par uger.</summary>
    public int DailyLimit { get; set; } = 20;
    public int MinDelaySeconds { get; set; } = 60;
    public int MaxDelaySeconds { get; set; } = 240;
    public int SendWindowStartHour { get; set; } = 8;
    public int SendWindowEndHour { get; set; } = 16;
    public bool SkipWeekends { get; set; } = true;

    /// <summary>Hvis udfyldt, sendes ALLE mails hertil i stedet for til virksomheden (til test).</summary>
    public string TestRecipient { get; set; } = "";

    public int FollowUpAfterDays { get; set; } = 7;
}

public sealed class CrawlOptions
{
    public int MaxPagesPerSite { get; set; } = 6;
    public int Concurrency { get; set; } = 6;
    public int DelayMsBetweenPages { get; set; } = 700;
}

public sealed class DiscoveryOptions
{
    /// <summary>Postnumre der tæller som "i området". Standard: Storkøbenhavn + Nordsjælland (1000-3699) og Region Sjælland (4000-4999).</summary>
    public List<string> PostalRanges { get; set; } = ["1000-3699", "4000-4999"];

    /// <summary>Kommuner AI-søgningen gennemgår én for én.</summary>
    public List<string> Municipalities { get; set; } = [];

    public int AiSearchMaxPerQuery { get; set; } = 25;

    public bool InArea(string? postalCode)
    {
        if (string.IsNullOrWhiteSpace(postalCode) || !int.TryParse(postalCode.Trim()[..Math.Min(4, postalCode.Trim().Length)], out var pc)) return true; // ukendt = behold
        foreach (var range in PostalRanges)
        {
            var parts = range.Split('-');
            if (parts.Length == 2 && int.TryParse(parts[0], out var lo) && int.TryParse(parts[1], out var hi) && pc >= lo && pc <= hi) return true;
        }
        return false;
    }
}
