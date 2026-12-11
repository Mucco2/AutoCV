using System.Text.RegularExpressions;
using AutoCV.Util;

namespace AutoCV.Enrichment;

/// <summary>Finder og rangerer e-mailadresser i HTML/tekst fra en virksomheds hjemmeside.</summary>
public static partial class EmailExtractor
{
    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,24}", RegexOptions.Compiled)]
    private static partial Regex EmailRx();

    // "navn [at] firma [dot] dk", "navn(at)firma.dk", "navn snabel-a firma.dk".
    // NB: ikke " at " uden klammer – "at" er et almindeligt dansk ord ("det at vide").
    [GeneratedRegex(@"([A-Za-z0-9._%+\-]+)\s*(?:\[at\]|\(at\)|\{at\}|\s+snabel-a\s+)\s*([A-Za-z0-9\-]+(?:(?:\.|\s*\[dot\]\s*|\s*\(dot\)\s*)[A-Za-z0-9\-]+)+)", RegexOptions.IgnoreCase)]
    private static partial Regex ObfuscatedRx();

    [GeneratedRegex(@"\s*(?:\[dot\]|\(dot\))\s*", RegexOptions.IgnoreCase)]
    private static partial Regex DotRx();

    private static readonly HashSet<string> FreeMail =
    [
        "gmail.com", "googlemail.com", "hotmail.com", "hotmail.dk", "outlook.com", "outlook.dk", "live.dk", "live.com", "msn.com",
        "yahoo.com", "yahoo.dk", "icloud.com", "me.com", "mail.dk", "jubii.dk", "sol.dk", "get2net.dk", "privat.dk", "stofanet.dk",
        "youmail.dk", "protonmail.com", "proton.me", "aol.com", "gmx.com", "webspeed.dk", "mail.tele.dk", "post.tele.dk", "tdcadsl.dk", "c.dk",
    ];

    /// <summary>Firma-domæne fra en e-mail (null for gmail, hotmail osv.).</summary>
    public static string? CompanyDomainOf(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var d = Domains.EmailDomain(email);
        return d is null || FreeMail.Contains(d) ? null : d;
    }

    private static readonly string[] JunkDomains =
    [
        "example.com", "example.dk", "domain.com", "domain.dk", "email.com", "sentry.io", "sentry-next.wixpress.com",
        "wixpress.com", "wix.com", "godaddy.com", "squarespace.com", "mysite.com", "yourdomain.com", "firma.dk",
        "dinmail.dk", "ditdomaene.dk", "test.com", "cookiebot.com", "googlemail.com", "w3.org", "schema.org",
    ];

    private static readonly string[] JunkLocalParts = ["noreply", "no-reply", "donotreply", "do-not-reply", "privacy", "gdpr", "dpo", "abuse", "postmaster", "webmaster", "unsubscribe", "faktura", "invoice", "regnskab", "bogholderi", "kreditor", "accounting", "support", "servicedesk", "helpdesk"];

    private static readonly string[] FileExt = [".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp", ".css", ".js", ".ico", ".avif"];

    public static HashSet<string> Extract(string htmlOrText)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var decoded = System.Net.WebUtility.HtmlDecode(htmlOrText).Replace("%40", "@");

        foreach (Match m in EmailRx().Matches(decoded))
            Add(found, m.Value);

        foreach (Match m in ObfuscatedRx().Matches(decoded))
            Add(found, m.Groups[1].Value + "@" + DotRx().Replace(m.Groups[2].Value, "."));

        return found;
    }

    private static void Add(HashSet<string> set, string raw)
    {
        var e = raw.Trim().Trim('.', ',', ';', ':', ')', '(', '"', '\'').ToLowerInvariant();
        if (e.StartsWith("mailto:")) e = e[7..];
        if (!IsPlausible(e)) return;
        set.Add(e);
    }

    public static bool IsPlausible(string e)
    {
        var at = e.IndexOf('@');
        if (at <= 0 || at != e.LastIndexOf('@')) return false;
        var local = e[..at];
        var domain = e[(at + 1)..];
        if (FileExt.Any(x => e.EndsWith(x))) return false;          // logo@2x.png
        if (JunkDomains.Any(d => domain == d || domain.EndsWith("." + d))) return false;
        if (JunkLocalParts.Any(j => local == j || local.StartsWith(j + "."))) return false;
        if (local.Length > 40 || Regex.IsMatch(local, @"^[0-9a-f]{16,}$")) return false; // hash-agtige id'er
        return true;
    }

    // Højere = bedre at sende en ansøgning til
    private static readonly (string prefix, int score)[] LocalScores =
    [
        ("job", 100), ("jobs", 100), ("karriere", 100), ("career", 100), ("careers", 100),
        ("rekruttering", 95), ("recruitment", 95), ("recruiting", 95), ("elev", 95), ("laerling", 95), ("lærling", 95), ("talent", 90),
        ("hr", 90), ("people", 85), ("ansoegning", 95), ("ansogning", 95),
        ("kontakt", 50), ("contact", 50), ("info", 45), ("mail", 40), ("hello", 45), ("hej", 45), ("post", 40), ("office", 35), ("kontor", 35),
        ("salg", 10), ("sales", 10), ("marketing", 10), ("presse", 5), ("press", 5), ("ordre", 5), ("booking", 5),
        // kundevendte adresser: kun som sidste udvej til en ansøgning
        ("kundeservice", 15), ("service", 15), ("erhverv", 15), ("csr", 5), ("shop", 5), ("webshop", 5), ("forening", 5), ("bestilling", 5),
    ];

    // Adresser, en ansøgning aldrig må sendes til, selv hvis det er den eneste på hjemmesiden
    // (fx investor@firma.dk: investor relations læser ikke ansøgninger, og det ser useriøst ud).
    private static readonly string[] NeverRecipient =
    [
        "investor", "investors", "ir", "faktura", "fakturering", "invoice", "invoices", "billing", "regnskab", "bogholderi",
        "okonomi", "oekonomi", "økonomi", "finance",   // økonomiafdelingen (DR's eneste fælles adresse var okonomi@dr.dk)
        "accounting", "kreditor", "debitor", "pay", "payment", "gdpr", "privacy", "dpo", "persondata", "databeskyttelse",
        "whistleblower", "abuse", "noreply", "no-reply", "donotreply", "unsubscribe", "nyhedsbrev", "newsletter",
    ];

    public static bool IsNeverRecipient(string email)
    {
        var at = email.IndexOf('@');
        var local = (at > 0 ? email[..at] : email).ToLowerInvariant();
        return NeverRecipient.Any(p => local == p || local.StartsWith(p + ".") || local.StartsWith(p + "-") || local.StartsWith(p + "_")
                                       || (p.Length >= 5 && local.StartsWith(p)));   // lange ord også som præfiks: regnskabsservice@, investorrelations@
    }

    public static int Score(string email, string? companyDomain)
    {
        if (IsNeverRecipient(email)) return -100;
        var local = email[..email.IndexOf('@')].ToLowerInvariant();
        int score = 30; // ukendt lokal-del, typisk en person (fx "mads@firma.dk")
        foreach (var (prefix, s) in LocalScores)
        {
            if (local == prefix || local.StartsWith(prefix + ".") || local.StartsWith(prefix + "-") || local.StartsWith(prefix + "_"))
            { score = s; break; }
        }
        if (Domains.BelongsTo(email, companyDomain)) score += 50;
        else if (email.EndsWith("@gmail.com") || email.EndsWith("@hotmail.com") || email.EndsWith("@outlook.com")) score -= 10;
        else score -= 40; // e-mail til et helt andet firma (fx webbureau i footeren)
        return score;
    }

    public static List<string> Rank(IEnumerable<string> emails, string? companyDomain) =>
        emails.Distinct(StringComparer.OrdinalIgnoreCase)
              .OrderByDescending(e => Score(e, companyDomain))
              .ThenBy(e => e.Length)
              .ToList();

    /// <summary>Bedste adresse, eller null hvis ingen hører til virksomheden.</summary>
    public static string? Best(IEnumerable<string> emails, string? companyDomain)
    {
        var ranked = Rank(emails, companyDomain);
        return ranked.FirstOrDefault(e => Score(e, companyDomain) >= 40);
    }
}
