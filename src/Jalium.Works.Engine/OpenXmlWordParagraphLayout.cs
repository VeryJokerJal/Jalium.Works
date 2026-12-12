using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static bool IsWordParagraphLayout(string name) => name is "tabs" or "spacing" or "ind" or "bidi";

    private static TextParagraphLayout? ReadWordParagraphLayout(XElement? properties, ref bool unsupported, bool numberingLevel = false)
    {
        var ind = Child(properties, "ind");
        var space = Child(properties, "spacing");
        var tabList = Child(properties, "tabs");
        var direction = Child(properties, "bidi");
        if (ind is null && space is null && tabList is null && direction is null) return null;
        bool? rightToLeft = null;
        if (direction is not null)
        {
            rightToLeft = Attr(direction, "val") switch
            {
                null or "1" or "true" or "on" => true,
                "0" or "false" or "off" => false,
                _ => null
            };
            if (rightToLeft is null || direction.HasElements ||
                direction.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.LocalName != "val") ||
                properties!.Elements(direction.Name).Skip(1).Any())
                unsupported = true;
        }
        if (ind?.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.LocalName is not
            ("left" or "start" or "right" or "end" or "firstLine" or "hanging")) == true ||
            space?.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.LocalName is not
            ("before" or "after" or "line" or "lineRule")) == true)
            unsupported = true;

        Func<double, bool> indent = numberingLevel ? TextNumbering.ValidLevelIndent : TextParagraphLayout.ValidIndent;
        var left = ReadTwips(Attr(ind, "start") ?? Attr(ind, "left"), indent, ref unsupported);
        var right = ReadTwips(Attr(ind, "end") ?? Attr(ind, "right"), indent, ref unsupported);
        var first = Attr(ind, "hanging") is { } hanging ? -ReadTwips(hanging, NonNegativeIndent, ref unsupported)
            : ReadTwips(Attr(ind, "firstLine"), NonNegativeIndent, ref unsupported);
        var before = ReadTwips(Attr(space, "before"), TextParagraphLayout.ValidSpace, ref unsupported);
        var after = ReadTwips(Attr(space, "after"), TextParagraphLayout.ValidSpace, ref unsupported);
        TextLineSpacing? leading = null;
        if (Attr(space, "line") is { } line)
        {
            var rule = Attr(space, "lineRule") switch
            {
                null or "auto" => TextLineSpacingRule.Multiple, "atLeast" => TextLineSpacingRule.AtLeast,
                "exact" => TextLineSpacingRule.Exact, _ => (TextLineSpacingRule?)null
            };
            if (rule.HasValue && OptionalInt(line) is { } amount && new TextLineSpacing(rule.Value,
                amount / (rule == TextLineSpacingRule.Multiple ? 240d : 20d)) is { } parsed && TextParagraphLayout.ValidLeading(parsed))
                leading = parsed;
            else
                unsupported = true;
        }

        var tabs = new Dictionary<double, TextTabStop>();
        if (tabList is not null)
            foreach (var item in tabList.Elements())
            {
                string? alignment = Attr(item, "val");
                string? leader = Attr(item, "leader");
                var align = alignment switch
                {
                    "left" or "start" => TextTabAlignment.Left, "right" or "end" => TextTabAlignment.Right,
                    "center" => TextTabAlignment.Center, "decimal" => TextTabAlignment.Decimal, "bar" => TextTabAlignment.Bar,
                    "clear" => TextTabAlignment.Clear, "num" => TextTabAlignment.Number, _ => (TextTabAlignment?)null
                };
                var fill = leader switch
                {
                    null or "none" => TextTabLeader.None, "dot" => TextTabLeader.Dot, "hyphen" => TextTabLeader.Hyphen,
                    "underscore" => TextTabLeader.Underline, "heavy" => TextTabLeader.Heavy, "middleDot" => TextTabLeader.MiddleDot,
                    _ => (TextTabLeader?)null
                };
                if (item.Name.LocalName != "tab" || align is null || fill is null ||
                    Attr(item, "pos") is not { } raw || ReadTwips(raw,
                        align == TextTabAlignment.Number ? indent : TextParagraphLayout.ValidIndent, ref unsupported) is not { } at ||
                    tabs.Count >= TextParagraphLayout.TabLimit && !tabs.ContainsKey(at))
                {
                    unsupported = true;
                    continue;
                }
                tabs[at] = new(at, align.Value, align.Value == TextTabAlignment.Clear ? TextTabLeader.None : fill.Value);
            }

        var layout = new TextParagraphLayout(left, right, first, before, after, leading)
        {
            RightToLeft = rightToLeft,
            Tabs = tabs.Values.OrderBy(stop => stop.Position).ToImmutableArray()
        };
        return layout == TextParagraphLayout.Empty ? null : layout;

        bool NonNegativeIndent(double points) => points >= 0 && indent(points);
    }

    private static double? ReadTwips(string? value, Func<double, bool> valid, ref bool unsupported)
    {
        if (value is null) return null;
        if (OptionalInt(value) is { } twips && valid(twips / 20d)) return twips / 20d;
        unsupported = true;
        return null;
    }

    private static double? ReadWordDefaultTabWidth(XElement? settings, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        bool unsupported = false;
        var value = ReadTwips(Attr(Child(settings, "defaultTabStop"), "val"), TextParagraphLayout.ValidDefaultTab, ref unsupported);
        if (unsupported) notices.Add(Loss("DOC-TAB-INTERVAL", part, "无法使用原生默认制表位间距。"));
        return value;
    }

    private static XElement? WriteWordDirection(TextParagraphLayout? layout) =>
        layout?.RightToLeft is { } rtl ? StyleProperty("bidi", rtl ? "1" : "0") : null;

    private static XElement? WriteWordTabs(TextParagraphLayout? layout) => layout is null || layout.Tabs.IsEmpty ? null :
        new XElement(W + "tabs", layout.Tabs.OrderBy(stop => stop.Position).Select(stop => new XElement(W + "tab",
            new XAttribute(W + "val", stop.Alignment switch
            {
                TextTabAlignment.Center => "center", TextTabAlignment.Right => "right", TextTabAlignment.Decimal => "decimal",
                TextTabAlignment.Bar => "bar", TextTabAlignment.Clear => "clear", TextTabAlignment.Number => "num", _ => "left"
            }),
            stop.Leader == TextTabLeader.None ? null : new XAttribute(W + "leader", stop.Leader switch
            {
                TextTabLeader.Dot => "dot", TextTabLeader.Hyphen => "hyphen", TextTabLeader.Underline => "underscore",
                TextTabLeader.Heavy => "heavy", _ => "middleDot"
            }), TwipAttribute("pos", stop.Position))));

    private static XElement? WriteWordSpacing(TextParagraphLayout? layout, double? fallbackBefore = null, double? fallbackAfter = null)
    {
        var spacing = layout?.LineSpacing;
        var node = new XElement(W + "spacing", TwipAttribute("before", layout?.SpaceBefore ?? fallbackBefore),
            TwipAttribute("after", layout?.SpaceAfter ?? fallbackAfter),
            spacing is null ? null : new XAttribute(W + "line", (int)Math.Round(spacing.Value *
                (spacing.Rule == TextLineSpacingRule.Multiple ? 240 : 20), MidpointRounding.AwayFromZero)),
            spacing is null ? null : new XAttribute(W + "lineRule", spacing.Rule switch
            {
                TextLineSpacingRule.AtLeast => "atLeast", TextLineSpacingRule.Exact => "exact", _ => "auto"
            }));
        return node.HasAttributes ? node : null;
    }

    private static XElement? WriteWordParagraphIndent(TextParagraphLayout? layout, TextListAssignment? list = null)
    {
        double? first = layout?.FirstLineIndent;
        var ind = new XElement(W + "ind", TwipAttribute("left", layout?.LeftIndent ?? list?.TextIndent),
            TwipAttribute("right", layout?.RightIndent),
            first is null ? TwipAttribute("hanging", list?.HangingIndent) :
            first is < 0 ? TwipAttribute("hanging", -first) : TwipAttribute("firstLine", first));
        return ind.HasAttributes ? ind : null;
    }

    private static XAttribute? TwipAttribute(string name, double? value) => value is { } points
        ? new XAttribute(W + name, (int)Math.Round(points * 20, MidpointRounding.AwayFromZero)) : null;
}
