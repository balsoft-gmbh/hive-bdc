using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>A tab stop of a printed line, in twips from the text column (Word's w:tab).</summary>
public sealed record LineTab(int Position, string Kind);

/// <summary>How one line of a long text is set: alignment (left, center, right, both) and its own tab stops.</summary>
public sealed record LineFormat(string Align, IReadOnlyList<LineTab> Tabs);

/// <summary>
/// The values one layout is filled with: single fields, lists for repeat blocks (each item is a scope of its own that
/// falls back to its parent) and line formats for fields printed as paragraphs.
/// </summary>
public sealed class LayoutScope(LayoutScope? parent = null)
{
    public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<LayoutScope>> Lists { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, IReadOnlyList<LineFormat?>> Formats { get; } = new(StringComparer.Ordinal);

    public LayoutScope? Parent { get; } = parent;

    public string this[string name] { set => Fields[name] = value; }

    public LayoutScope Add(string list)
    {
        var item = new LayoutScope(this);
        if (!Lists.TryGetValue(list, out var items)) Lists[list] = items = [];
        items.Add(item);
        return item;
    }

    public bool TryField(string name, out string value)
    {
        for (var s = this; s is not null; s = s.Parent)
            if (s.Fields.TryGetValue(name, out value!)) return true;
        value = "";
        return false;
    }

    public List<LayoutScope>? List(string name)
    {
        for (var s = this; s is not null; s = s.Parent)
            if (s.Lists.TryGetValue(name, out var items)) return items;
        return null;
    }

    public IReadOnlyList<LineFormat?>? FormatsOf(string name)
    {
        for (var s = this; s is not null; s = s.Parent)
            if (s.Formats.TryGetValue(name, out var f)) return f;
        return null;
    }
}

/// <summary>The filled document and what did not fit: problems stop the print, warnings are shown.</summary>
public sealed record LayoutFillResult(byte[] Docx, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings);

/// <summary>
/// Fills a customer's Word letterhead (.docx) with an invoice. Placeholders in body, header and footer:
/// <c>{{Name}}</c> a value (line breaks become Word line breaks, tabs Word tabs), <c>{{Name:paragraphs}}</c> one
/// paragraph per line with the line's own format, <c>{{Name:spaced}}</c> letters set apart ("S C H L U S S"),
/// <c>{{Name:upper}}</c>, <c>{{Name:rich}}</c> the text between two ** in bold. Blocks are marked by a paragraph or a table row holding only the marker:
/// <c>{{#List}}</c> ... <c>{{/List}}</c> repeats per item (inside it <c>List.Index</c>, <c>List.First</c>,
/// <c>List.Last</c> and <c>List.NotLast</c> are set, e.g. for a separator row), <c>{{?Name}}</c> ... <c>{{/Name}}</c> keeps its content
/// when the value or list is not empty, <c>{{^Name}}</c> ... <c>{{/Name}}</c> when it is. Everything else in the
/// template (logo, footer, fixed texts) prints as it is.
/// </summary>
public static partial class LayoutTemplate
{
    [GeneratedRegex(@"\{\{\s*([#?^/]?)\s*([A-Za-z][A-Za-z0-9_.]*)\s*(?::\s*([a-z]+))?\s*\}\}")]
    private static partial Regex Placeholder();

    private static readonly string[] Modifiers = ["paragraphs", "spaced", "upper", "rich"];

    [GeneratedRegex(@"\*\*(?=\S)((?:(?!\*\*).)+)(?<=\S)\*\*", RegexOptions.Singleline)]
    private static partial Regex Bold();

    /// <summary>A text for <c>{{Name:rich}}</c> without its marks, as a place without formats has it.</summary>
    public static string Plain(string rich) => Bold().Replace(rich, "$1");

    public static LayoutFillResult Fill(byte[] template, LayoutScope data)
    {
        var problems = new List<string>();
        var warnings = new SortedSet<string>(StringComparer.Ordinal);
        using var ms = new MemoryStream();
        ms.Write(template);
        ms.Position = 0;
        try
        {
            using (var doc = WordprocessingDocument.Open(ms, true))
            {
                var main = doc.MainDocumentPart ?? throw new InvalidDataException("The layout has no main document part.");
                var filler = new Filler(problems, warnings);
                foreach (var root in Roots(main))
                {
                    filler.Sequence(root.ChildElements.ToList(), data);
                    root.Save();
                }
            }
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or FileFormatException or System.Xml.XmlException)
        {
            return new LayoutFillResult([], [$"The layout cannot be read as a Word document: {ex.Message}"], []);
        }
        return new LayoutFillResult(ms.ToArray(), problems, warnings.ToList());
    }

    /// <summary>The placeholder names a template uses (fields and blocks), for the Layout page and checks.</summary>
    public static IReadOnlyList<string> Names(byte[] template)
    {
        using var ms = new MemoryStream(template);
        using var doc = WordprocessingDocument.Open(ms, false);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var root in Roots(doc.MainDocumentPart!))
            foreach (var p in root.Descendants<Paragraph>())
                foreach (Match m in Placeholder().Matches(TextOf(p)))
                    if (m.Groups[1].Value != "/") names.Add(m.Groups[1].Value + m.Groups[2].Value);
        return names.ToList();
    }

    internal static IEnumerable<OpenXmlPartRootElement> Roots(MainDocumentPart main)
    {
        if (main.Document is { } d) yield return d;
        foreach (var h in main.HeaderParts) if (h.Header is { } header) yield return header;
        foreach (var f in main.FooterParts) if (f.Footer is { } footer) yield return footer;
    }

    internal static string TextOf(OpenXmlElement e) => string.Concat(e.Descendants<Text>().Select(t => t.Text));

    private sealed class Filler(List<string> problems, SortedSet<string> warnings)
    {
        private sealed record Marker(char Kind, string Name);

        private static Marker? MarkerOf(OpenXmlElement e)
        {
            if (e is not (Paragraph or TableRow)) return null;
            string text = TextOf(e).Trim();
            if (text.Length < 5) return null;
            var m = Placeholder().Match(text);
            if (!m.Success || m.Index != 0 || m.Length != text.Length || m.Groups[1].Value.Length == 0) return null;
            return new Marker(m.Groups[1].Value[0], m.Groups[2].Value);
        }

        /// <summary>Processes siblings: blocks between markers are expanded, everything else is filled in place.</summary>
        public void Sequence(List<OpenXmlElement> siblings, LayoutScope scope)
        {
            for (int i = 0; i < siblings.Count; i++)
            {
                var marker = MarkerOf(siblings[i]);
                if (marker is null)
                {
                    Element(siblings[i], scope);
                    continue;
                }
                if (marker.Kind == '/')
                {
                    problems.Add($"The layout closes {{{{/{marker.Name}}}}} without opening it.");
                    siblings[i].Remove();
                    continue;
                }
                int close = Close(siblings, i, marker.Name);
                if (close < 0)
                {
                    problems.Add($"The layout opens {{{{{marker.Kind}{marker.Name}}}}} without {{{{/{marker.Name}}}}}.");
                    siblings[i].Remove();
                    continue;
                }
                var inner = siblings.GetRange(i + 1, close - i - 1);
                var anchor = siblings[close];
                var parent = anchor.Parent;
                foreach (var itemScope in Repeats(marker, scope))
                {
                    var clones = inner.Select(e => e.CloneNode(true)).ToList();
                    foreach (var clone in clones) anchor.InsertBeforeSelf(clone);
                    Sequence(clones, itemScope);
                }
                foreach (var e in inner) e.Remove();
                siblings[i].Remove();
                anchor.Remove();
                if (parent is TableCell cell && !cell.Elements<Paragraph>().Any() && !cell.Elements<Table>().Any())
                    cell.AppendChild(new Paragraph());
                i = close;
            }
        }

        private static int Close(List<OpenXmlElement> siblings, int open, string name)
        {
            int depth = 0;
            for (int j = open + 1; j < siblings.Count; j++)
            {
                if (MarkerOf(siblings[j]) is not { } m || m.Name != name) continue;
                if (m.Kind == '/')
                {
                    if (depth == 0) return j;
                    depth--;
                }
                else depth++;
            }
            return -1;
        }

        private IEnumerable<LayoutScope> Repeats(Marker marker, LayoutScope scope)
        {
            var list = scope.List(marker.Name);
            bool known = list is not null || scope.TryField(marker.Name, out _);
            bool filled = list is { Count: > 0 } || (scope.TryField(marker.Name, out var v) && v.Trim().Length > 0);
            if (!known) warnings.Add($"The layout uses {{{{{marker.Kind}{marker.Name}}}}}, which the invoice does not have; the block is left out.");
            switch (marker.Kind)
            {
                case '#' when list is not null:
                    for (int i = 0; i < list.Count; i++)
                    {
                        var item = new LayoutScope(list[i]);
                        item[marker.Name + ".Index"] = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        item[marker.Name + ".First"] = i == 0 ? "1" : "";
                        item[marker.Name + ".Last"] = i == list.Count - 1 ? "1" : "";
                        item[marker.Name + ".NotLast"] = i < list.Count - 1 ? "1" : "";
                        yield return item;
                    }
                    break;
                case '#' or '?' when filled:
                    yield return scope;
                    break;
                case '^' when !filled:
                    yield return scope;
                    break;
            }
        }

        private void Element(OpenXmlElement e, LayoutScope scope)
        {
            switch (e)
            {
                case Paragraph p:
                    FillParagraph(p, scope);
                    break;
                case Body or Table or TableRow or TableCell or SdtBlock or SdtContentBlock or SdtRow or SdtContentRow or SdtCell or SdtContentCell:
                    Sequence(e.ChildElements.ToList(), scope);
                    break;
            }
        }

        private void FillParagraph(Paragraph p, LayoutScope scope)
        {
            if (!TextOf(p).Contains("{{", StringComparison.Ordinal)) return;
            JoinSplitPlaceholders(p);
            var paragraphs = p.Descendants<Text>().Select(t => Placeholder().Matches(t.Text).FirstOrDefault(m => m.Groups[3].Value == "paragraphs"))
                .FirstOrDefault(m => m is not null);
            if (paragraphs is not null)
            {
                Lines(p, paragraphs.Groups[2].Value, scope);
                return;
            }
            foreach (var text in p.Descendants<Text>().ToList())
            {
                if (!text.Text.Contains("{{", StringComparison.Ordinal)) continue;
                bool rich = Placeholder().Matches(text.Text).Any(m => m.Groups[3].Value == "rich");
                string filled = Placeholder().Replace(text.Text, m => Value(m, scope));
                if (rich && text.Parent is Run run) PutRich(run, text, filled);
                else Put(text, filled);
            }
        }

        /// <summary>Writes the text as runs of its own behind the placeholder's run, in its format, the marked parts bold.</summary>
        private static void PutRich(Run run, Text text, string value)
        {
            var parts = new List<(string Text, bool Bold)>();
            int pos = 0;
            foreach (Match m in Bold().Matches(value))
            {
                if (m.Index > pos) parts.Add((value[pos..m.Index], false));
                parts.Add((m.Groups[1].Value, true));
                pos = m.Index + m.Length;
            }
            if (pos < value.Length) parts.Add((value[pos..], false));

            var after = text.ElementsAfter().ToList();
            var last = run;
            foreach (var (part, bold) in parts)
            {
                var next = Behind(last);
                if (bold) (next.RunProperties ??= new RunProperties()).Bold = new Bold();
                Put(next.AppendChild(new Text()), part);
                last = next;
            }
            text.Remove();
            if (after.Count == 0) return;
            var rest = Behind(last);
            foreach (var e in after)
            {
                e.Remove();
                rest.AppendChild(e);
            }

            Run Behind(Run previous)
            {
                var r = new Run();
                if (run.RunProperties is { } format) r.RunProperties = (RunProperties)format.CloneNode(true);
                return previous.InsertAfterSelf(r);
            }
        }

        private string Value(Match m, LayoutScope scope)
        {
            string name = m.Groups[2].Value, modifier = m.Groups[3].Value;
            if (m.Groups[1].Value.Length > 0)
            {
                warnings.Add($"The block marker {m.Value} must stand alone in its paragraph or table row; it is printed empty.");
                return "";
            }
            if (modifier.Length > 0 && !Modifiers.Contains(modifier))
                warnings.Add($"The layout uses an unknown format {m.Value}; the value is printed as it is.");
            if (!scope.TryField(name, out var value))
            {
                warnings.Add($"The layout uses {{{{{name}}}}}, which the invoice does not have; it is printed empty.");
                return "";
            }
            return modifier switch
            {
                "spaced" => Spaced(value),
                "upper" => value.ToUpperInvariant(),
                _ => value,
            };
        }

        /// <summary>"Schlussrechnung" as "S C H L U S S R E C H N U N G"; words are three spaces apart.</summary>
        internal static string Spaced(string value)
            => string.Join("   ", value.Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => string.Join(" ", w.ToCharArray())));

        /// <summary>One copy of the paragraph per line of the value, each with the line's format; none for an empty value.</summary>
        private void Lines(Paragraph p, string name, LayoutScope scope)
        {
            if (!scope.TryField(name, out var value))
                warnings.Add($"The layout uses {{{{{name}}}}}, which the invoice does not have; it is printed empty.");
            var formats = scope.FormatsOf(name);
            var lines = value.Replace("\r\n", "\n").Split('\n');
            if (value.Length == 0)
            {
                if (p.Parent is TableCell cell && cell.Elements<Paragraph>().Count() == 1 && !cell.Elements<Table>().Any())
                    foreach (var t in p.Descendants<Text>()) t.Text = "";
                else p.Remove();
                return;
            }
            for (int i = 0; i < lines.Length; i++)
            {
                var copy = (Paragraph)p.CloneNode(true);
                foreach (var text in copy.Descendants<Text>().ToList())
                {
                    if (!text.Text.Contains("{{", StringComparison.Ordinal)) continue;
                    string line = lines[i];
                    string filled = Placeholder().Replace(text.Text, m => m.Groups[2].Value == name && m.Groups[3].Value == "paragraphs" ? line : Value(m, scope));
                    Put(text, filled);
                }
                if (formats is not null && i < formats.Count && formats[i] is { } format) Apply(copy, format);
                p.InsertBeforeSelf(copy);
            }
            p.Remove();
        }

        private static void Apply(Paragraph p, LineFormat format)
        {
            var pPr = p.ParagraphProperties ??= new ParagraphProperties();
            pPr.Justification = format.Align switch
            {
                "center" => new Justification { Val = JustificationValues.Center },
                "right" => new Justification { Val = JustificationValues.Right },
                "both" => new Justification { Val = JustificationValues.Both },
                _ => null,
            };
            pPr.Tabs = format.Tabs.Count == 0 ? null : new Tabs(format.Tabs.Select(t => new TabStop
            {
                Position = t.Position,
                Val = t.Kind switch
                {
                    "right" => TabStopValues.Right,
                    "center" => TabStopValues.Center,
                    "decimal" => TabStopValues.Decimal,
                    _ => TabStopValues.Left,
                },
            }));
        }

        /// <summary>Writes text into a w:t, turning line breaks into w:br and tabs into w:tab inside the same run.</summary>
        private static void Put(Text text, string value)
        {
            if (value.IndexOfAny(['\n', '\t', '\r']) < 0)
            {
                text.Text = value;
                text.Space = SpaceProcessingModeValues.Preserve;
                return;
            }
            var parts = Regex.Split(value.Replace("\r\n", "\n").Replace('\r', '\n'), "([\n\t])");
            OpenXmlElement last = text;
            bool first = true;
            foreach (var part in parts)
            {
                OpenXmlElement node = part switch
                {
                    "\n" => new Break(),
                    "\t" => new TabChar(),
                    _ => new Text(part) { Space = SpaceProcessingModeValues.Preserve },
                };
                if (part.Length == 0) continue;
                if (first && node is Text t0)
                {
                    text.Text = t0.Text;
                    text.Space = SpaceProcessingModeValues.Preserve;
                    first = false;
                    continue;
                }
                if (first)
                {
                    text.Text = "";
                    first = false;
                }
                last.InsertAfterSelf(node);
                last = node;
            }
        }

        /// <summary>
        /// Word splits typed text into several runs ("{{Num" "ber}}"); a placeholder that spans text nodes is moved
        /// whole into its first node, so it keeps that run's formatting.
        /// </summary>
        private static void JoinSplitPlaceholders(Paragraph p)
        {
            for (int guard = 0; guard < 200; guard++)
            {
                var texts = p.Descendants<Text>().ToList();
                var starts = new List<int>();
                int pos = 0;
                foreach (var t in texts)
                {
                    starts.Add(pos);
                    pos += t.Text.Length;
                }
                string all = string.Concat(texts.Select(t => t.Text));
                Match? split = null;
                int first = 0, last = 0;
                foreach (Match m in Placeholder().Matches(all))
                {
                    first = Node(starts, m.Index);
                    last = Node(starts, m.Index + m.Length - 1);
                    if (first != last)
                    {
                        split = m;
                        break;
                    }
                }
                if (split is null) return;
                int end = split.Index + split.Length;
                var head = texts[first];
                head.Text = head.Text[..(split.Index - starts[first])] + split.Value;
                head.Space = SpaceProcessingModeValues.Preserve;
                for (int k = first + 1; k <= last; k++)
                {
                    int from = starts[k], to = from + texts[k].Text.Length;
                    texts[k].Text = k == last ? all[end..to] : "";
                    texts[k].Space = SpaceProcessingModeValues.Preserve;
                }
                if (head.Parent is Run r && texts[last].Parent is Run lr && lr != r && texts[last].Text.Length == 0
                    && !lr.ChildElements.Any(c => c is not Text and not RunProperties))
                    lr.Remove();
            }
        }

        private static int Node(List<int> starts, int index)
        {
            int n = 0;
            for (int i = 0; i < starts.Count; i++)
                if (starts[i] <= index) n = i;
            return n;
        }
    }
}