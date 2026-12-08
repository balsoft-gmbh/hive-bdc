using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Balsoft.Hive.BDC.Documents.Word;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>An image of the letterhead (logo, badges): its id for replacing it, where it sits and its size.</summary>
public sealed record LayoutImage(string Id, string Part, string ContentType, int Bytes);

/// <summary>
/// A fixed text of the letterhead (no placeholder): sender line, labels, one footer line. Id "part/paragraph/segment": a
/// segment is the text between line breaks and tabs, so changing it keeps the paragraph's layout.
/// </summary>
public sealed record LayoutText(string Id, string Part, string Text);

public sealed record LayoutInfo(IReadOnlyList<LayoutImage> Images, IReadOnlyList<LayoutText> Texts, IReadOnlyList<string> Placeholders,
    IReadOnlyList<string> Unsupported);

/// <summary>
/// The Layout page's view of a letterhead file and the changes it may make: replace an image, change fixed texts,
/// upload a new file. Every change writes the previous file to {name}.{yyyyMMdd-HHmmss}.bak.docx first.
/// </summary>
public static class LayoutFile
{
    public const int MaxImageBytes = 2 * 1024 * 1024;
    public const int MaxLayoutBytes = 20 * 1024 * 1024;

    public static LayoutInfo Info(byte[] docx)
    {
        using var ms = new MemoryStream(docx);
        using var doc = WordprocessingDocument.Open(ms, false);
        var images = new List<LayoutImage>();
        var texts = new List<LayoutText>();
        foreach (var (name, part, root) in Parts(doc.MainDocumentPart!))
        {
            foreach (var image in part.Parts.Select(x => x.OpenXmlPart).OfType<ImagePart>())
                images.Add(new LayoutImage(name + "/" + part.GetIdOfPart(image), name, image.ContentType, (int)Length(image)));
            int index = 0;
            foreach (var p in root.Descendants<Paragraph>())
            {
                foreach (var (k, nodes) in Segments(p))
                    texts.Add(new LayoutText($"{name}/{index}/{k}", name, string.Concat(nodes.Select(t => t.Text))));
                index++;
            }
        }
        IReadOnlyList<string> unsupported;
        using (var check = new MemoryStream(docx)) unsupported = DocxPdfRenderer.FindUnsupported(check);
        return new LayoutInfo(images, texts, LayoutTemplate.Names(docx), unsupported);
    }

    /// <summary>The picture types a layout image is served as; anything else could carry script.</summary>
    public static bool ServableImage(string contentType)
        => contentType.ToLowerInvariant() is "image/png" or "image/jpeg" or "image/gif";

    public static byte[]? Image(byte[] docx, string id, out string contentType)
    {
        contentType = "";
        using var ms = new MemoryStream(docx);
        using var doc = WordprocessingDocument.Open(ms, false);
        if (Find(doc, id) is not { } image) return null;
        contentType = image.ContentType;
        using var s = image.GetStream();
        using var copy = new MemoryStream();
        s.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>The layout with one image replaced; the drawing keeps its size on the page. Null with a reason when refused.</summary>
    public static byte[]? ReplaceImage(byte[] docx, string id, byte[] image, out string? problem)
    {
        problem = null;
        string? type = ImageType(image);
        if (type is null) problem = "The file is not a PNG or JPEG image.";
        else if (image.Length > MaxImageBytes) problem = $"The image is larger than {MaxImageBytes / 1024 / 1024} MB.";
        if (problem is not null) return null;
        using var ms = new MemoryStream();
        ms.Write(docx);
        ms.Position = 0;
        using (var doc = WordprocessingDocument.Open(ms, true))
        {
            if (Find(doc, id) is not { } part)
            {
                problem = $"The layout has no image {id}.";
                return null;
            }
            var owner = Parts(doc.MainDocumentPart!).First(x => x.Part.Parts.Any(pp => pp.OpenXmlPart == part)).Part;
            string rel = owner.GetIdOfPart(part);
            owner.DeletePart(part);
            ImagePart replacement = owner switch
            {
                MainDocumentPart m => m.AddImagePart(type!, rel),
                HeaderPart hp => hp.AddImagePart(type!, rel),
                FooterPart fp => fp.AddImagePart(type!, rel),
                _ => throw new InvalidOperationException("Images sit in the body, a header or a footer."),
            };
            using var data = new MemoryStream(image);
            replacement.FeedData(data);
        }
        return ms.ToArray();
    }

    /// <summary>The layout with fixed texts changed (id from <see cref="Info"/>); the text goes into the paragraph's first run.</summary>
    public static byte[]? SetTexts(byte[] docx, IReadOnlyDictionary<string, string> changes, out string? problem)
    {
        problem = null;
        using var ms = new MemoryStream();
        ms.Write(docx);
        ms.Position = 0;
        using (var doc = WordprocessingDocument.Open(ms, true))
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, _, root) in Parts(doc.MainDocumentPart!))
            {
                var paragraphs = root.Descendants<Paragraph>().ToList();
                for (int i = 0; i < paragraphs.Count; i++)
                    foreach (var (k, nodes) in Segments(paragraphs[i]))
                    {
                        string id = $"{name}/{i}/{k}";
                        if (!changes.TryGetValue(id, out var value)) continue;
                        if (value.Contains("{{", StringComparison.Ordinal) || value.IndexOfAny(['\n', '\r', '\t']) >= 0)
                        {
                            problem = $"Text {id}: a fixed text is one piece of one line, without placeholder or tab.";
                            return null;
                        }
                        nodes[0].Text = value;
                        nodes[0].Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve;
                        foreach (var t in nodes.Skip(1)) t.Text = "";
                        known.Add(id);
                    }
                root.Save();
            }
            var unknown = changes.Keys.Where(k => !known.Contains(k)).ToList();
            if (unknown.Count > 0)
            {
                problem = "Unknown or not fixed texts: " + string.Join(", ", unknown) + ".";
                return null;
            }
        }
        return ms.ToArray();
    }

    /// <summary>A new layout file must open, and the renderer must draw everything in it.</summary>
    public static List<EditorMessage> CheckUpload(byte[] docx)
    {
        if (docx.Length > MaxLayoutBytes)
            return [new("layoutTooBig", $"The file is larger than {MaxLayoutBytes / 1024 / 1024} MB.", ("mb", $"{MaxLayoutBytes / 1024 / 1024}"))];
        try
        {
            using var ms = new MemoryStream(docx);
            return DocxPdfRenderer.FindUnsupported(ms).Select(u => new EditorMessage("layoutCannotDraw", "The PDF cannot draw: " + u, ("what", u))).ToList();
        }
        catch (Exception ex) when (ex is DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or InvalidDataException or FileFormatException or System.Xml.XmlException)
        {
            return [new("layoutNotDocx", "The file is not a Word document (.docx).")];
        }
    }

    /// <summary>Writes the layout, keeping the previous file as a backup next to it; returns the backup's path.</summary>
    public static string? Write(string path, byte[] docx, TimeProvider clock)
    {
        string? backup = null;
        if (File.Exists(path))
        {
            string stamp = clock.GetLocalNow().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            backup = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "." + stamp + ".bak.docx");
            File.Copy(path, backup, overwrite: true);
        }
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, docx);
        File.Move(temp, path, overwrite: true);
        return backup;
    }

    /// <summary>
    /// The editable pieces of a paragraph by position: the text between line breaks and tabs, without field results
    /// (page numbers) and without text of paragraphs nested in it. A paragraph with a placeholder has none.
    /// </summary>
    internal static List<(int Index, List<Text> Nodes)> Segments(Paragraph p)
    {
        if (LayoutTemplate.TextOf(p).Contains("{{", StringComparison.Ordinal)) return [];
        var segments = new List<List<Text>> { new() };
        int field = 0;
        foreach (var e in p.Descendants())
        {
            if (e is not (FieldChar or Break or TabChar or CarriageReturn or Text) || e.Ancestors<Paragraph>().First() != p) continue;
            switch (e)
            {
                case FieldChar fc when fc.FieldCharType?.Value == FieldCharValues.Begin: field++; break;
                case FieldChar fc when fc.FieldCharType?.Value == FieldCharValues.End: field = Math.Max(0, field - 1); break;
                case Break or TabChar or CarriageReturn: segments.Add([]); break;
                case Text t when field == 0 && !t.Ancestors<SimpleField>().Any(): segments[^1].Add(t); break;
            }
        }
        return segments.Select((nodes, i) => (i, nodes)).Where(x => string.Concat(x.nodes.Select(t => t.Text)).Trim().Length > 0).ToList();
    }

    internal static string? ImageType(byte[] data)
    {
        if (data.Length > 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return "image/png";
        if (data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "image/jpeg";
        return null;
    }

    private static IEnumerable<(string Name, OpenXmlPart Part, DocumentFormat.OpenXml.OpenXmlPartRootElement Root)> Parts(MainDocumentPart main)
    {
        if (main.Document is { } d) yield return ("body", main, d);
        int h = 0, f = 0;
        foreach (var header in main.HeaderParts) if (header.Header is { } root) yield return ("header" + ++h, header, root);
        foreach (var footer in main.FooterParts) if (footer.Footer is { } root) yield return ("footer" + ++f, footer, root);
    }

    private static ImagePart? Find(WordprocessingDocument doc, string id)
    {
        int slash = id.IndexOf('/');
        if (slash < 0) return null;
        var owner = Parts(doc.MainDocumentPart!).FirstOrDefault(x => x.Name == id[..slash]).Part;
        if (owner is null) return null;
        try
        {
            return owner.GetPartById(id[(slash + 1)..]) as ImagePart;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static long Length(OpenXmlPart part)
    {
        using var s = part.GetStream();
        return s.Length;
    }
}