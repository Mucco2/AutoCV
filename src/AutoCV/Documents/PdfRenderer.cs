using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace AutoCV.Documents;

/// <summary>
/// Genererer skræddersyet CV og ansøgning som PDF (QuestPDF, Community-licens).
/// Designet følger Mirsads eget CV: mørkegrøn sidebar med rundt foto, grønne overskrifter.
/// </summary>
public static class PdfRenderer
{
    private const string Dark = "#0b2a26";
    private const string Green = "#0d7a6c";
    private const string Accent = "#3fd1b6";
    private const string Ink = "#16211f";
    private const string Muted = "#5b6b67";
    private const string Rule = "#cfe3de";
    private const float SidebarWidth = 185;

    static PdfRenderer() => QuestPDF.Settings.License = LicenseType.Community;

    // ------------------------------------------------------------------ CV

    public static byte[] RenderCv(CvData cv, CvTailoring t, string? photoPath) => CvDocument(cv, t, photoPath).GeneratePdf();
    public static byte[] RenderCvImage(CvData cv, CvTailoring t, string? photoPath) => Png(CvDocument(cv, t, photoPath));

    private static IDocument CvDocument(CvData cv, CvTailoring t, string? photoPath)
    {
        var projects = t.ProjectIds.Select(id => cv.Projects.FirstOrDefault(p => p.Id == id)).Where(p => p is not null).Cast<CvProject>().ToList();
        if (projects.Count == 0) projects = cv.Projects.Take(3).ToList();
        var highlight = new HashSet<string>(t.HighlightSkills, StringComparer.OrdinalIgnoreCase);

        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(0);
            page.DefaultTextStyle(x => x.FontSize(9).FontColor(Ink).FontFamily("Lato").LineHeight(1.22f));

            // sidebar-baggrund over hele sidens højde
            page.Background().Row(r => { r.ConstantItem(SidebarWidth).Background(Dark); r.RelativeItem(); });

            page.Content().Row(row =>
            {
                // ---------- sidebar
                row.ConstantItem(SidebarWidth).PaddingVertical(26).PaddingHorizontal(18).Column(col =>
                {
                    col.Spacing(4);
                    if (photoPath is not null && File.Exists(photoPath))
                        col.Item().AlignCenter().Width(112).Height(112).Image(photoPath).FitArea();
                    col.Item().Height(10);

                    SideHeading(col, "KONTAKT");
                    foreach (var c in cv.Contact) col.Item().Text(c).FontColor("#e3f1ee").FontSize(8.5f);

                    SideHeading(col, "KOMPETENCER");
                    foreach (var g in cv.Skills)
                    {
                        col.Item().PaddingTop(3).Text(g.Group).Bold().FontColor("#ffffff").FontSize(8.8f);
                        col.Item().Text(txt =>
                        {
                            for (int i = 0; i < g.Items.Count; i++)
                            {
                                var s = txt.Span(g.Items[i]).FontSize(8.3f);
                                if (highlight.Contains(g.Items[i])) s.FontColor(Accent).SemiBold(); else s.FontColor("#cfe3de");
                                if (i < g.Items.Count - 1) txt.Span(" · ").FontColor("#7fa59c").FontSize(8.3f);
                            }
                        });
                    }

                    SideHeading(col, "SPROG");
                    foreach (var l in cv.Languages) col.Item().Text(l).FontColor("#e3f1ee").FontSize(8.5f);

                    SideHeading(col, "CERTIFIKATER");
                    foreach (var c in cv.Certificates) col.Item().Text(c).FontColor("#e3f1ee").FontSize(8.3f);
                });

                // ---------- hovedkolonne
                // ScaleToFit: hovedkolonnen skaleres en smule ned i stedet for at flyde over på side 2
                row.RelativeItem().PaddingTop(26).PaddingBottom(16).PaddingHorizontal(26).ScaleToFit().Column(col =>
                {
                    col.Spacing(3);
                    col.Item().Text(txt =>
                    {
                        txt.Span(cv.FirstName + " ").FontSize(26).Bold();
                        txt.Span(cv.LastName).FontSize(26).Bold().FontColor(Green).Italic();
                    });
                    col.Item().Text(t.Headline).FontSize(11).SemiBold().FontColor(Green);

                    MainHeading(col, "PROFIL");
                    col.Item().Text(t.Profile).FontSize(9f);

                    MainHeading(col, "ERFARING");
                    foreach (var e in cv.Experience) Entry(col, e.Title, e.Org, e.Period, e.Bullets);

                    MainHeading(col, "UDVALGTE PROJEKTER");
                    foreach (var p in projects)
                    {
                        Entry(col, p.Name, null, p.Tag, p.Bullets);
                        col.Item().PaddingLeft(10).Text(p.Tech).FontSize(7.8f).FontColor(Muted).Italic();
                    }

                    MainHeading(col, "UDDANNELSE");
                    foreach (var e in cv.Education) Entry(col, e.Title, e.Org, e.Period, e.Bullets);

                    col.Item().PaddingTop(8).Text(cv.Footer).FontSize(8).FontColor(Muted);
                });
            });
        }));
    }

    private static void SideHeading(ColumnDescriptor col, string text) =>
        col.Item().PaddingTop(12).Text(text).FontSize(8.5f).Bold().FontColor(Accent).LetterSpacing(0.12f);

    private static void MainHeading(ColumnDescriptor col, string text)
    {
        col.Item().PaddingTop(8).Text(text).FontSize(9).Bold().FontColor(Green).LetterSpacing(0.12f);
        col.Item().PaddingBottom(2).LineHorizontal(0.7f).LineColor(Rule);
    }

    private static void Entry(ColumnDescriptor col, string title, string? org, string right, List<string> bullets)
    {
        col.Item().PaddingTop(3).Row(r =>
        {
            r.RelativeItem().Text(title).Bold().FontSize(9.6f);
            r.AutoItem().AlignRight().Text(right).FontSize(8).FontColor(Muted);
        });
        if (org is not null) col.Item().Text(org).SemiBold().FontColor(Green).FontSize(8.8f);
        foreach (var b in bullets) Bullet(col, b, 8.8f);
    }

    private static void Bullet(ColumnDescriptor col, string text, float size) =>
        col.Item().PaddingLeft(4).Row(r =>
        {
            r.ConstantItem(9).Text("•").FontColor(Green).FontSize(size);
            r.RelativeItem().Text(text).FontSize(size);
        });

    // ------------------------------------------------------------------ Ansøgning

    public static byte[] RenderLetter(CvData cv, Letter letter, string companyName, string? contactName, DateTime date) =>
        LetterDocument(cv, letter, companyName, contactName, date).GeneratePdf();
    public static byte[] RenderLetterImage(CvData cv, Letter letter, string companyName, string? contactName, DateTime date) =>
        Png(LetterDocument(cv, letter, companyName, contactName, date));

    private static byte[] Png(IDocument doc) =>
        doc.GenerateImages(new ImageGenerationSettings { ImageFormat = ImageFormat.Png, RasterDpi = 110 }).First();

    private static IDocument LetterDocument(CvData cv, Letter letter, string companyName, string? contactName, DateTime date)
    {
        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.MarginVertical(40);
            page.MarginHorizontal(52);
            page.DefaultTextStyle(x => x.FontSize(10).FontColor(Ink).FontFamily("Lato").LineHeight(1.4f));

            page.Header().Column(h =>
            {
                h.Item().Row(r =>
                {
                    r.RelativeItem().Text(txt =>
                    {
                        txt.Span(cv.FirstName + " ").FontSize(20).Bold();
                        txt.Span(cv.LastName).FontSize(20).Bold().FontColor(Green).Italic();
                    });
                    r.AutoItem().AlignRight().AlignMiddle().Text(date.ToString("d. MMMM yyyy", new System.Globalization.CultureInfo("da-DK"))).FontColor(Muted).FontSize(9);
                });
                h.Item().Text(string.Join("  ·  ", cv.Contact.Skip(1).Take(4))).FontSize(8.5f).FontColor(Muted);
                h.Item().PaddingTop(6).LineHorizontal(1).LineColor(Green);
            });

            // ScaleToFit: en fyldig ansøgning skaleres en smule ned i stedet for at gå over på side 2
            page.Content().PaddingTop(14).ScaleToFit().Column(col =>
            {
                col.Spacing(4);
                col.Item().Text($"Til: {companyName}" + (string.IsNullOrWhiteSpace(contactName) ? "" : $", att. {contactName}")).FontColor(Muted).FontSize(9);
                col.Item().PaddingTop(6).Text(letter.Headline).FontSize(15).Bold().FontColor(Green);

                foreach (var s in letter.Sections)
                {
                    if (s.Heading.Length > 0)
                        col.Item().PaddingTop(10).Text(s.Heading).FontSize(10.5f).Bold();
                    foreach (var para in s.Text.Split("\n\n"))
                    {
                        var lines = para.Split('\n');
                        foreach (var l in lines)
                        {
                            if (l.TrimStart().StartsWith("- ")) Bullet(col, l.TrimStart()[2..], 10);
                            else if (l.Trim().Length > 0) col.Item().Text(l.Trim());
                        }
                    }
                }

                col.Item().PaddingTop(16).Text("Venlig hilsen");
                col.Item().Text(cv.Name).Bold();
                col.Item().Text(string.Join(" · ", cv.Contact.Skip(2).Take(2))).FontColor(Muted).FontSize(9);
            });

            page.Footer().AlignCenter().Text("CV vedhæftet · " + string.Join(" · ", cv.Contact.Where(c => c.Contains('.') && !c.Contains('@') && !c.StartsWith('+')))).FontSize(8).FontColor(Muted);
        }));
    }
}
