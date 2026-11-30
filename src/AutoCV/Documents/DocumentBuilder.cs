using AutoCV.Data;

namespace AutoCV.Documents;

public sealed record Attachment(string FileName, byte[] Content);

/// <summary>Bygger de vedhæftede filer til én ansøgning: skræddersyet CV + ansøgning, eller det faste CV som fallback.</summary>
public sealed class DocumentBuilder(AutoCvOptions opts, Paths paths)
{
    private CvData? _cv;

    public CvData? Cv => _cv ??= opts.TailorDocuments && File.Exists(paths.Resolve(opts.CvDataPath)) ? CvData.Load(paths.Resolve(opts.CvDataPath)) : null;

    public static CvTailoring TailoringOf(Application a, CvData cv) => new(
        a.CvHeadline ?? cv.DefaultHeadline,
        a.CvProfile ?? cv.DefaultProfile,
        Split(a.CvProjectIds) is { Count: > 0 } ids ? ids : cv.Projects.Take(3).Select(p => p.Id).ToList(),
        Split(a.CvHighlightSkills));

    public byte[]? RenderCv(Application a)
    {
        if (Cv is not { } cv || a.CvProfile is null) return null;
        return PdfRenderer.RenderCv(cv, TailoringOf(a, cv), cv.Photo is null ? null : paths.Resolve(cv.Photo));
    }

    public byte[]? RenderLetter(Application a)
    {
        if (Cv is not { } cv || string.IsNullOrWhiteSpace(a.LetterText)) return null;
        return PdfRenderer.RenderLetter(cv, Letter.Parse(a.LetterText), a.Company.Name, a.ContactName, (a.SentAt ?? DateTime.UtcNow).ToLocalTime());
    }

    /// <summary>Filerne der vedhæftes mailen.</summary>
    public List<Attachment> AttachmentsFor(Application a)
    {
        var list = new List<Attachment>();
        var name = Cv?.Name ?? "CV";
        if (RenderCv(a) is { } cvPdf) list.Add(new($"{name} - CV.pdf", cvPdf));
        else list.Add(new(Path.GetFileName(opts.CvPath), File.ReadAllBytes(paths.Resolve(opts.CvPath))));
        if (RenderLetter(a) is { } letterPdf) list.Add(new($"{name} - Ansøgning til {SafeFileName(a.Company.Name)}.pdf", letterPdf));
        return list;
    }

    public static string SafeFileName(string s) =>
        string.Concat(s.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '-' : ch)).Trim();

    private static List<string> Split(string? s) =>
        string.IsNullOrWhiteSpace(s) ? [] : s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
