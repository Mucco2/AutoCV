using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoCV.Util;

public static class Domains
{
    /// <summary>"https://www.Firma.dk/om-os" → "firma.dk"</summary>
    public static string? Normalize(string? urlOrDomain)
    {
        if (string.IsNullOrWhiteSpace(urlOrDomain)) return null;
        var s = urlOrDomain.Trim();
        if (!s.Contains("://")) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        return host.Contains('.') ? host : null;
    }

    public static string? ToUrl(string? website)
    {
        if (string.IsNullOrWhiteSpace(website)) return null;
        var s = website.Trim();
        if (!s.StartsWith("http", StringComparison.OrdinalIgnoreCase)) s = "https://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) + "/" : null;
    }

    public static string? EmailDomain(string email)
    {
        var at = email.LastIndexOf('@');
        return at < 0 ? null : Normalize(email[(at + 1)..]);
    }

    /// <summary>Sand hvis e-mailens domæne hører til virksomhedens domæne (inkl. subdomæner).</summary>
    public static bool BelongsTo(string email, string? companyDomain)
    {
        if (companyDomain is null) return false;
        var d = EmailDomain(email);
        if (d is null) return false;
        return d == companyDomain || d.EndsWith("." + companyDomain) || companyDomain.EndsWith("." + d);
    }
}

public static partial class Names
{
    private static readonly string[] Suffixes = ["a/s", "aps", "a.s.", "ivs", "i/s", "k/s", "p/s", "as", "holding", "danmark", "denmark", "ltd", "inc", "gmbh"];

    /// <summary>Nøgle til dublet-match: små bogstaver, uden selskabsform og tegn.</summary>
    public static string Key(string name)
    {
        var s = name.ToLowerInvariant().Trim();
        foreach (var suf in Suffixes)
            if (s.EndsWith(" " + suf)) s = s[..^(suf.Length + 1)].Trim();
        s = s.Replace("æ", "ae").Replace("ø", "oe").Replace("å", "aa");
        var norm = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in norm)
            if (char.IsLetterOrDigit(ch) && CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        return sb.ToString();
    }
}

public static partial class Text
{
    [GeneratedRegex(@"\s+")] private static partial Regex Ws();

    public static string Squash(string s) => Ws().Replace(s, " ").Trim();

    public static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + " …";

    /// <summary>
    /// Mails, der siger iso-8859-1 men faktisk er Windows-1252 (typisk Outlook), giver kontroltegn som U+0094
    /// i stedet for ”. Her oversættes de tegn i området U+0080–U+009F, som Windows-1252 bruger.
    /// </summary>
    public static string FixCp1252(string s)
    {
        if (!s.Any(ch => ch is >= '\u0080' and <= '\u009F')) return s;
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (chars[i] is >= '\u0080' and <= '\u009F' && Cp1252[chars[i] - 0x80] is var m && m != '\0')
                chars[i] = m;
        return new string(chars);
    }

    private static readonly char[] Cp1252 =
    [
        '€', '\0', '‚', 'ƒ', '„', '…', '†', '‡', 'ˆ', '‰', 'Š', '‹', 'Œ', '\0', 'Ž', '\0',
        '\0', '‘', '’', '“', '”', '•', '–', '—', '˜', '™', 'š', '›', 'œ', '\0', 'ž', 'Ÿ',
    ];
}
