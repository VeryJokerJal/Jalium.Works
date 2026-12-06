using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private sealed partial class Writer
    {
        private readonly Dictionary<Guid, TextListInstance> _numbering = document.Lists.ToDictionary(item => item.Id);
        private readonly Dictionary<Guid, (int Count, string MostRecent)> _lists = [];

        private XElement WriteList(List<TextParagraph> paragraphs)
        {
            var list = _numbering[paragraphs[0].Numbering!.ListId];
            var previous = _lists.GetValueOrDefault(list.Id);
            string name = IdentityPrefix + list.Id.ToString("N");
            if (previous.Count != 0) name += "-" + previous.Count.ToString(CultureInfo.InvariantCulture);
            var root = new XElement(Text + "list", Attribute(XNamespace.Xml + "id", name),
                Attribute(Text + "style-name", ListStyleName(list)),
                Attribute(Text + "continue-list", previous.MostRecent));
            _lists[list.Id] = (previous.Count + 1, name);
            var levels = new XElement?[TextNumbering.LevelLimit];
            var items = new XElement?[TextNumbering.LevelLimit];
            levels[0] = root;
            foreach (var paragraph in paragraphs)
            {
                token.ThrowIfCancellationRequested();
                int depth = paragraph.Numbering!.Level;
                for (int index = 1; index <= depth; index++)
                {
                    if (levels[index] is not null) continue;
                    if (items[index - 1] is null) levels[index - 1]!.Add(items[index - 1] = new XElement(Text + "list-item"));
                    items[index - 1]!.Add(levels[index] = new XElement(Text + "list"));
                }
                items[depth] = new XElement(Text + "list-item", Paragraph(paragraph));
                levels[depth]!.Add(items[depth]);
                Array.Clear(levels, depth + 1, levels.Length - depth - 1);
                Array.Clear(items, depth + 1, items.Length - depth - 1);
            }
            return root;
        }

        private IEnumerable<XElement> ListStyles()
        {
            var templates = new TextListDefinitions(document);
            foreach (var style in document.ListStyles)
                yield return new XElement(Text + "list-style", Attribute(Style + "name", IdentityPrefix + style.Id.ToString("N")),
                    templates.ForStyle(style.Id)!.OfType<TextListLevel>().Select(ListLevel));
            // A per-instance ODF style keeps overridden starts and child levels inside one sequence.
            foreach (var list in document.Lists)
                if (!list.Overrides.IsEmpty)
                    yield return new XElement(Text + "list-style", Attribute(Style + "name", ListStyleName(list)),
                        templates.ForList(list.Id)!.OfType<TextListLevel>().Select(ListLevel));
        }

        private static string ListStyleName(TextListInstance list) => list.Overrides.IsEmpty
            ? IdentityPrefix + list.StyleId.ToString("N") : IdentityPrefix + list.Id.ToString("N") + "-levels";

        private XElement ListLevel(TextListLevel level)
        {
            var indent = level.Layout?.LeftIndent ?? level.TextIndent;
            var hanging = level.Layout?.FirstLineIndent ?? -level.HangingIndent;
            var properties = new XElement(Style + "list-level-properties",
                Attribute(Text + "list-level-position-and-space-mode", "label-alignment"),
                Attribute(Fo + "text-align", level.MarkerAlignment switch
                {
                    TextListAlignment.Right => "end", TextListAlignment.Center => "center", _ => "start"
                }),
                new XElement(Style + "list-level-label-alignment", LengthAttribute(Fo + "margin-left", indent),
                    LengthAttribute(Fo + "text-indent", hanging), Attribute(Text + "label-followed-by", level.Suffix switch
                    {
                        TextListSuffix.None => "nothing", TextListSuffix.Space => "space", _ => "listtab"
                    }), level.Suffix == TextListSuffix.Tab ? LengthAttribute(Text + "list-tab-stop-position", Math.Max(0, indent)) : null));
            if (level.PictureBullet is { } bullet)
            {
                properties.Add(LengthAttribute(Fo + "width", bullet.Width));
                properties.Add(LengthAttribute(Fo + "height", bullet.Height));
                return new XElement(Text + "list-level-style-image", Attribute(Text + "level", level.Level + 1),
                    Attribute(Link + "href", RegisterPictureResource(document.Assets[bullet.AssetId])),
                    Attribute(Link + "type", "simple"), Attribute(Link + "show", "embed"), Attribute(Link + "actuate", "onLoad"),
                    properties);
            }
            if (level.Format == TextListFormat.Bullet)
                return new XElement(Text + "list-level-style-bullet", Attribute(Text + "level", level.Level + 1),
                    Attribute(Text + "bullet-char", level.Pattern.Length == 0 ? "•" : level.Pattern[..(char.IsSurrogatePair(level.Pattern, 0) ? 2 : 1)]),
                    properties, level.MarkerFont is null ? null : new XElement(Style + "text-properties", Attribute(Fo + "font-family", level.MarkerFont)));
            var (prefix, suffix, display) = ListPattern(level);
            return new XElement(Text + "list-level-style-number", Attribute(Text + "level", level.Level + 1),
                Attribute(Style + "num-format", level.Format switch
                {
                    TextListFormat.None => "", TextListFormat.DecimalZero => "01", TextListFormat.LowerLetter => "a",
                    TextListFormat.UpperLetter => "A", TextListFormat.LowerRoman => "i", TextListFormat.UpperRoman => "I", _ => "1"
                }), prefix.Length == 0 ? null : Attribute(Style + "num-prefix", prefix),
                suffix.Length == 0 ? null : Attribute(Style + "num-suffix", suffix),
                display == 1 ? null : Attribute(Text + "display-levels", display), Attribute(Text + "start-value", level.Start),
                properties, level.MarkerFont is null ? null : new XElement(Style + "text-properties", Attribute(Fo + "font-family", level.MarkerFont)));
        }
    }

    private static (string Prefix, string Suffix, int Display) ListPattern(TextListLevel level)
    {
        string value = level.Pattern;
        int first = -1, last = -1, count = 0;
        for (int offset = 0; offset + 1 < value.Length; offset++)
        {
            if (value[offset] != '%' || value[offset + 1] is < '1' or > '9') continue;
            if (first == -1) first = offset;
            last = offset++;
            count++;
        }
        return first < 0 ? ("", value, 1) : (value[..first], value[(last + 2)..], Math.Clamp(count, 1, level.Level + 1));
    }
}
