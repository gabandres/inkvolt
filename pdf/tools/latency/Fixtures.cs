using System.Text;
using InkvoltPdf.Bench;

namespace InkvoltPdf.Latency;

/// <summary>
/// The scenarios' PDFs, small and made the same way every time (no dates, a seeded word picker), so a run's numbers
/// always come from the same files. Field boxes here are what the scenario files click (points, top-left origin).
/// </summary>
public static class Fixtures
{
    public const double PageW = 612, PageH = 792;

    /// <summary>form.pdf's 7 one-line fields: x, top, width, height.</summary>
    public static readonly (double X, double Y, double W, double H) ShortField = (200, 120, 300, 20);
    public const double ShortFieldStep = 36;
    /// <summary>form.pdf's multiline field.</summary>
    public static readonly (double X, double Y, double W, double H) LongField = (72, 400, 468, 200);

    /// <summary>About 120 words of Spanish (the multiline field's value: a form's paragraph).</summary>
    public const string Spanish =
        "Por medio de la presente se certifica que el solicitante ha cumplido con todos los requisitos establecidos en el " +
        "reglamento vigente para la obtención del permiso de construcción. La documentación presentada incluye los planos " +
        "aprobados por el ingeniero responsable, el estudio de suelos realizado durante el mes anterior y la certificación " +
        "ambiental emitida por la agencia correspondiente. Se recomienda que la inspección final se lleve a cabo antes de la " +
        "ocupación del edificio, con el propósito de verificar que las instalaciones eléctricas y sanitarias cumplen con las " +
        "normas de seguridad vigentes. Cualquier modificación posterior al diseño original deberá ser notificada por escrito " +
        "a esta oficina dentro de un plazo no mayor de treinta días laborables, acompañada de los documentos que justifiquen " +
        "el cambio y de la firma del profesional autorizado.";

    private static readonly string[] Labels = ["Nombre", "Apellidos", "Dirección", "Municipio", "Código postal", "Teléfono", "Correo electrónico"];

    public static void MakeAll(string dir)
    {
        Directory.CreateDirectory(dir);
        Write(Path.Combine(dir, "form.pdf"), Form);
        Write(Path.Combine(dir, "check.pdf"), Check);
        Write(Path.Combine(dir, "page1.pdf"), w => Text(w, 1, "page1"));
        Write(Path.Combine(dir, "long.pdf"), w => Text(w, 200, "long"));
        Write(Path.Combine(dir, "comments500.pdf"), Comments);
    }

    private static void Write(string path, Action<PdfFileWriter> make)
    {
        using var w = new PdfFileWriter(File.Create(path));
        make(w);
    }

    private static string Catalog(int pagesId, string extra = "") => $"<< /Type /Catalog /Pages {pagesId} 0 R {extra}>>";

    private static int Helvetica(PdfFileWriter w) => w.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");

    private static void Finish(PdfFileWriter w, int catalog, string title)
    {
        var info = w.Add($"<< /Title {PdfFileWriter.Str(title)} /Producer (Inkvolt latency fixtures) >>");
        w.Finish(catalog, info, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(title)))[..32]);
    }

    /// <summary>Lines of text on a page, the first one's top <paramref name="top"/> points from the page's top.</summary>
    private static string PageText(IEnumerable<string> lines, double x, double top, double size, double leading) =>
        TextLines(lines, x, PageH - top, size, leading);

    /// <summary>Lines of text drawn down from <paramref name="top"/> (PDF space: y grows upward).</summary>
    private static string TextLines(IEnumerable<string> lines, double x, double top, double size, double leading)
    {
        var sb = new StringBuilder($"BT /F1 {size} Tf {leading} TL {x} {top - size} Td\n");
        foreach (var line in lines) sb.Append(PdfFileWriter.Str(line)).Append(" Tj T*\n");
        return sb.Append("ET\n").ToString();
    }

    /// <summary>Breaks text into lines of at most <paramref name="chars"/> characters (Helvetica is about half an em wide).</summary>
    private static List<string> Wrap(string text, int chars)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > chars)
            {
                lines.Add(line.ToString());
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) lines.Add(line.ToString());
        return lines;
    }

    private static string Rect(double x, double top, double w, double h) => $"[{x} {PageH - top - h} {x + w} {PageH - top}]";

    /// <summary>
    /// A one-page form like the ones people fill in from government offices: 7 one-line text fields and a multiline one
    /// holding the Spanish paragraph, each a widget with its own appearance, none listed in the form's /Fields (orphan
    /// widgets, as many generated forms have them).
    /// </summary>
    private static void Form(PdfFileWriter w)
    {
        var font = Helvetica(w);
        var pages = w.Reserve();
        var page = w.Reserve();
        var widgets = new List<int>();
        for (var i = 0; i < 8; i++)
        {
            var multiline = i == 7;
            var (x, y, fw, fh) = multiline ? LongField : (ShortField.X, ShortField.Y + i * ShortFieldStep, ShortField.W, ShortField.H);
            var value = multiline ? Spanish : i % 2 == 1 ? $"Valor {i}" : "";
            var lines = multiline ? Wrap(value, 92) : value.Length > 0 ? [value] : [];
            var ap = w.AddStream($"/Type /XObject /Subtype /Form /BBox [0 0 {fw} {fh}] /Resources << /Font << /F1 {font} 0 R >> >>",
                Encoding.Latin1.GetBytes("/Tx BMC q 1 1 " + (fw - 2) + " " + (fh - 2) + " re W n\n" +
                                         TextLines(lines, 2, multiline ? fh - 2 : fh - 4, 10, 12) + "Q EMC\n"), null);
            widgets.Add(w.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T {PdfFileWriter.Str(multiline ? "observaciones" : $"campo{i + 1}")} " +
                              $"/V {PdfFileWriter.Str(value)} /DA (/Helv 10 Tf 0 g) /F 4 /P {page} 0 R /Rect {Rect(x, y, fw, fh)} " +
                              $"{(multiline ? "/Ff 4096 " : "")}/MK << /BC [0 0 0] >> /AP << /N {ap} 0 R >> >>"));
        }
        var body = new StringBuilder();
        body.Append(PageText(["SOLICITUD DE PERMISO (formulario de prueba)"], 72, 72, 16, 18));
        for (var i = 0; i < 7; i++) body.Append(PageText([Labels[i] + ":"], 72, ShortField.Y + i * ShortFieldStep + 4, 11, 13));
        body.Append(PageText(["Observaciones:"], 72, LongField.Y - 18, 11, 13));
        var content = w.AddStream("", Encoding.Latin1.GetBytes(body.ToString()));
        w.Put(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {PageW} {PageH}] /Resources << /Font << /F1 {font} 0 R >> >> " +
                    $"/Contents {content} 0 R /Annots [{string.Join(' ', widgets.Select(id => $"{id} 0 R"))}] >>");
        w.Put(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        var helv = w.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var catalog = w.Add(Catalog(pages, $"/AcroForm << /Fields [] /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {helv} 0 R >> >> >> "));
        Finish(w, catalog, "latency form");
    }

    /// <summary>check.pdf's check box (points, top-left origin).</summary>
    public static readonly (double X, double Y, double W, double H) CheckBox = (72, 120, 16, 16);

    /// <summary>One page with one check box field (listed in /Fields, appearances for on and off).</summary>
    private static void Check(PdfFileWriter w)
    {
        var font = Helvetica(w);
        var zapf = w.Add("<< /Type /Font /Subtype /Type1 /BaseFont /ZapfDingbats >>");
        var pages = w.Reserve();
        var page = w.Reserve();
        var (x, y, cw, ch) = CheckBox;
        var res = $"/Resources << /Font << /ZaDb {zapf} 0 R >> >>";
        var on = w.AddStream($"/Type /XObject /Subtype /Form /BBox [0 0 {cw} {ch}] {res}",
            Encoding.Latin1.GetBytes($"0 g 0.5 0.5 {cw - 1} {ch - 1} re S BT /ZaDb 12 Tf 2.5 3 Td (4) Tj ET\n"), null);
        var off = w.AddStream($"/Type /XObject /Subtype /Form /BBox [0 0 {cw} {ch}]", Encoding.Latin1.GetBytes($"0 g 0.5 0.5 {cw - 1} {ch - 1} re S\n"), null);
        var field = w.Add($"<< /Type /Annot /Subtype /Widget /FT /Btn /T (acepto) /V /Off /AS /Off /F 4 /P {page} 0 R /Rect {Rect(x, y, cw, ch)} " +
                          $"/MK << /CA (4) >> /DA (/ZaDb 0 Tf 0 g) /AP << /N << /Yes {on} 0 R /Off {off} 0 R >> >> >>");
        var content = w.AddStream("", Encoding.Latin1.GetBytes(PageText(["Acepto las condiciones del servicio"], x + 24, y + 3, 11, 13)));
        w.Put(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {PageW} {PageH}] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R /Annots [{field} 0 R] >>");
        w.Put(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        var catalog = w.Add(Catalog(pages, $"/AcroForm << /Fields [{field} 0 R] /DA (/ZaDb 0 Tf 0 g) /DR << /Font << /ZaDb {zapf} 0 R >> >> >> "));
        Finish(w, catalog, "latency check box");
    }

    private static readonly string[] Words =
    [
        "the", "a", "and", "of", "to", "in", "with", "for", "on", "from", "river", "lantern", "harbor", "window", "meadow",
        "ledger", "engine", "bridge", "garden", "letter", "market", "valley", "signal", "copper", "orchard", "compass",
        "granite", "candle", "willow", "anchor", "beacon", "canvas", "falcon", "harvest", "island", "kettle", "marble",
        "mirror", "needle", "parcel", "ribbon", "shadow", "silver", "summit", "tunnel", "velvet", "walnut", "winter",
        "walks", "turns", "carries", "builds", "finds", "holds", "keeps", "opens", "reads", "sends", "waits", "writes",
        "quiet", "early", "narrow", "steady", "bright", "distant", "patient", "simple", "gentle", "careful", "honest",
    ];

    /// <summary>A sentence-like line of words, the same for the same seed.</summary>
    private static string Prose(ref uint seed, int chars)
    {
        var sb = new StringBuilder();
        while (true)
        {
            seed = seed * 1664525 + 1013904223;
            var word = Words[(seed >> 8) % (uint)Words.Length];
            if (sb.Length + word.Length + 1 > chars) return sb.ToString();
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(word);
        }
    }

    /// <summary>Pages of prose: 6 paragraphs of 5 lines each per page (Helvetica 11 pt), Flate content.</summary>
    private static void Text(PdfFileWriter w, int count, string title)
    {
        var font = Helvetica(w);
        var tree = new PageTree(w, count);
        uint seed = 7;
        for (var p = 0; p < count; p++)
        {
            var sb = new StringBuilder();
            sb.Append(PageText([$"Chapter {p + 1}"], 72, 60, 16, 18));
            var top = 96.0;
            for (var para = 0; para < 6; para++)
            {
                var lines = Enumerable.Range(0, 5).Select(_ => Prose(ref seed, 86)).ToList();
                sb.Append(PageText(lines, 72, top, 11, 14));
                top += 5 * 14 + 14;
            }
            sb.Append(PageText([$"Page {p + 1} of {count}"], 290, 750, 9, 11));
            var content = w.AddStream("", Encoding.Latin1.GetBytes(sb.ToString()));
            var page = w.Add($"<< /Type /Page /Parent {tree.ParentOf(p)} 0 R /MediaBox [0 0 {PageW} {PageH}] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R >>");
            tree.Add(page);
        }
        tree.Write();
        Finish(w, w.Add(Catalog(tree.RootId)), "latency " + title);
    }

    /// <summary>50 pages of prose with 10 sticky notes each (500 comments), for when the benchmark's comments.pdf isn't made.</summary>
    private static void Comments(PdfFileWriter w)
    {
        const int count = 50;
        var font = Helvetica(w);
        var tree = new PageTree(w, count);
        uint seed = 11;
        for (var p = 0; p < count; p++)
        {
            var pageId = w.Reserve();
            var lines = Enumerable.Range(0, 40).Select(_ => Prose(ref seed, 86)).ToList();
            var content = w.AddStream("", Encoding.Latin1.GetBytes(PageText(lines, 72, 72, 11, 15)));
            var notes = new List<int>();
            for (var n = 0; n < 10; n++)
            {
                var text = $"Comment {p * 10 + n + 1}: {Prose(ref seed, 60)}";
                notes.Add(w.Add($"<< /Type /Annot /Subtype /Text /Rect {Rect(540, 80 + n * 60, 20, 20)} /Contents {PdfFileWriter.Str(text)} " +
                                $"/T (Reviewer {n % 3 + 1}) /M (D:20260101000000Z) /Name /Comment /F 4 /C [1 0.8 0] /P {pageId} 0 R >>"));
            }
            w.Put(pageId, $"<< /Type /Page /Parent {tree.ParentOf(p)} 0 R /MediaBox [0 0 {PageW} {PageH}] /Resources << /Font << /F1 {font} 0 R >> >> " +
                          $"/Contents {content} 0 R /Annots [{string.Join(' ', notes.Select(id => $"{id} 0 R"))}] >>");
            tree.Add(pageId);
        }
        tree.Write();
        Finish(w, w.Add(Catalog(tree.RootId)), "latency comments");
    }
}
