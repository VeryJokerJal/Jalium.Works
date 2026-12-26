using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    // Only the base contributes document offsets. Run siblings can appear before or after a ruby in the same w:r.
    private static IEnumerable<(XElement Element, WordInlineEvent Event)> WordBodyInlines(XElement paragraph, XNamespace ns)
    {
        foreach (var (element, kind) in WordInlines(paragraph, ns, revisions: true))
        {
            if (kind != WordInlineEvent.Leaf || element.Name != ns + "r" || element.Element(ns + "ruby") is null)
            {
                yield return (element, kind);
                continue;
            }

            XElement? fragment = null;
            foreach (var item in element.Elements())
            {
                if (item.Name == ns + "rPr") continue;
                if (item.Name != ns + "ruby")
                {
                    if (fragment is null)
                    {
                        fragment = new XElement(ns + "r", element.Element(ns + "rPr"));
                        fragment.AddAnnotation(element);
                    }
                    fragment.Add(item);
                    continue;
                }
                if (fragment is not null) yield return (fragment, WordInlineEvent.Leaf);
                fragment = null;
                yield return (item, WordInlineEvent.GuideBegin);
                if (item.Element(ns + "rubyBase") is { } basis)
                    foreach (var inner in WordInlines(basis, ns, revisions: true)) yield return inner;
                yield return (item, WordInlineEvent.GuideEnd);
            }
            if (fragment is not null) yield return (fragment, WordInlineEvent.Leaf);
        }
    }

    private static TextPhoneticGuide? ReadWordGuide(XElement ruby, int start, int count, Action loss)
    {
        var ns = ruby.Name.Namespace;
        var properties = ruby.Element(ns + "rubyPr");
        if (properties is null || ruby.Element(ns + "rt") is not { } text || count is < 1 or > TextPhoneticGuides.MaximumBaseLength)
        {
            loss();
            return null;
        }
        var alignment = Value("rubyAlign") switch
        {
            "center" => TextPhoneticAlignment.Center,
            "left" => TextPhoneticAlignment.Left,
            "right" => TextPhoneticAlignment.Right,
            "distributeLetter" => TextPhoneticAlignment.DistributeLetter,
            "distributeSpace" => TextPhoneticAlignment.DistributeSpace,
            _ => Approximate()
        };
        string? language = Value("lid");
        if (!TextProofing.ValidLanguage(language))
        {
            loss();
            language = "und";
        }
        if (properties.Element(ns + "dirty") is not null ||
            text.Elements().Any(node => node.Name != ns + "r" ||
                node.Elements().Any(item => item.Name != ns + "t" && item.Name != ns + "rPr") ||
                node.Element(ns + "rPr")?.Elements().Any(property => property.Name.LocalName is not ("sz" or "szCs" or "lang")) == true))
            loss();
        var reading = new System.Text.StringBuilder();
        foreach (var literal in text.Elements(ns + "r").Elements(ns + "t"))
        {
            string part = literal.Value;
            if (part.Length > TextPhoneticGuides.MaximumReadingLength - reading.Length)
            {
                loss();
                return null;
            }
            reading.Append(part);
        }
        return new(start, count, reading.ToString(), language!, Points("hps", 1, 200) ?? 6, alignment)
        {
            Raise = Points("hpsRaise", 0, 400),
            BasePointSize = Points("hpsBaseText", 1, 400)
        };

        string? Value(string name) => (string?)properties.Element(ns + name)?.Attribute(ns + "val");
        double? Points(string name, int low, int high)
        {
            if (int.TryParse(Value(name), NumberStyles.None, CultureInfo.InvariantCulture, out int size) &&
                size >= low * 2 && size <= high * 2) return size / 2d;
            loss();
            return null;
        }
        TextPhoneticAlignment Approximate()
        {
            loss();
            return TextPhoneticAlignment.Center;
        }
    }

    private static XElement WordGuide(TextPhoneticGuide guide, double? runSize, XElement basis)
    {
        string alignment = guide.Alignment switch
        {
            TextPhoneticAlignment.Left => "left",
            TextPhoneticAlignment.Right => "right",
            TextPhoneticAlignment.DistributeLetter => "distributeLetter",
            TextPhoneticAlignment.DistributeSpace => "distributeSpace",
            _ => "center"
        };
        double size = guide.BasePointSize ?? runSize ?? 11;
        return new XElement(W + "r", new XElement(W + "ruby",
            new XElement(W + "rubyPr", StyleProperty("rubyAlign", alignment), HalfPoints("hps", guide.PointSize),
                HalfPoints("hpsRaise", guide.Raise ?? size), HalfPoints("hpsBaseText", size), StyleProperty("lid", guide.Language)),
            new XElement(W + "rt", new XElement(W + "r", new XElement(W + "rPr", HalfPoints("sz", guide.PointSize)),
                new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), guide.Reading))),
            basis));

        static XElement HalfPoints(string name, double value) =>
            StyleProperty(name, Math.Round(value * 2, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture));
    }

    private sealed class WordGuideWriter(ImmutableArray<TextPhoneticGuide> guides)
    {
        private int _next;
        private XElement? _basis;
        private int _end;

        internal XElement? Inside(int offset) => offset < _end ? _basis : null;

        internal XElement Destination(XElement parent, int offset, TextRun run)
        {
            if (run.Picture is not null) return parent;
            if (_next < guides.Length && guides[_next].Start == offset)
            {
                var guide = guides[_next++];
                _end = guide.Start + guide.Length;
                _basis = new XElement(W + "rubyBase");
                parent.Add(WordGuide(guide, run.Format.PointSize, _basis));
            }
            return Inside(offset) ?? parent;
        }
    }

    private static IEnumerable<XElement> WriteWordSimpleRuns(TextParagraph paragraph, XNamespace ns)
    {
        if (paragraph.PhoneticGuides.IsEmpty)
            return paragraph.Runs.Select(run => InWordNamespace(WriteProofedRun(run, paragraph.Proofing), ns));
        var parent = new XElement(W + "p");
        var writer = new WordGuideWriter(paragraph.PhoneticGuides);
        foreach (var item in TextNavigation.Segments(paragraph))
            writer.Destination(parent, item.Offset, item.Run).Add(WriteProofedRun(item.Run, paragraph.Proofing));
        return parent.Elements().Select(run => InWordNamespace(run, ns));
    }

    private static bool CanRewriteWordGuide(XElement ruby)
    {
        var ns = ruby.Name.Namespace;
        if (ruby.Element(ns + "rubyBase") is not { } basis ||
            !basis.Elements().All(run => run.Name == ns + "r" &&
                run.Elements().All(item => item.Name == ns + "t" || item.Name == ns + "rPr" && CanRewriteWordRunProperties(item))) ||
            !CanRewriteWordRuns(basis)) return false;
        bool loss = false;
        var text = string.Concat(basis.Elements(ns + "r").Elements(ns + "t").Select(node => node.Value));
        var guide = ReadWordGuide(ruby, 0, text.Length, () => loss = true);
        if (guide is null || loss || !TextPhoneticGuides.Valid(guide, text, StringInfo.ParseCombiningCharacters(text))) return false;
        var expected = WordGuide(guide, null, new XElement(W + "rubyBase")).Element(W + "ruby")!;
        expected.Element(W + "rubyBase")!.ReplaceWith(new XElement(basis));
        return XNode.DeepEquals(ruby, InWordNamespace(expected, ns));
    }
}
