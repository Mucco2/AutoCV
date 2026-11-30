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
}
