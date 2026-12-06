using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    internal static bool HasGroupedCalculatedItems(WorkbookPivotDefinition definition) =>
        !definition.DateGroups.IsEmpty && !definition.CalculatedItems.IsEmpty;

    private static ImmutableArray<WorkbookPivotCalculatedItem>? ReadPivotCalculatedItems(XElement root, FormulaValue[][] members,
        HashSet<(int Field, int Member)> marked)
    {
        var result = ImmutableArray.CreateBuilder<WorkbookPivotCalculatedItem>();
        if (Child(root, "calculatedItems") is not { } definitions) return marked.Count == 0 ? [] : null;
        foreach (var calculated in definitions.Elements())
        {
            if (calculated.Name != S + "calculatedItem" || Attr(calculated, "formula") is not { Length: > 0 and < 8192 } formula ||
                calculated.Elements().Take(2).ToArray() is not [var area] || area.Name != S + "pivotArea" ||
                !PivotFlag(Attr(area, "cacheIndex")) || Attr(area, "type") is not (null or "normal") || Attr(area, "offset") is not null ||
                PivotFlag(Attr(area, "grandRow")) || PivotFlag(Attr(area, "grandCol")) ||
                area.Elements().Take(2).ToArray() is not [var references] || references.Name != S + "references" ||
                references.Elements().Take(2).ToArray() is not [var reference] || reference.Name != S + "reference" ||
                PivotFlag(Attr(reference, "relative")) || reference.Elements().Take(2).ToArray() is not [var entry] ||
                entry.Name != S + "x") return null;
            int field = Integer(Attr(reference, "field"), -1);
            int index = Integer(Attr(entry, "v"), -1);
            if (!marked.Remove((field, index)) || members[field][index] is not { Kind: FormulaValueKind.Text, Text: { } name })
                return null;
            result.Add(new(field, name, formula.StartsWith('=') ? formula : "=" + formula));
        }
        return marked.Count == 0 ? result.ToImmutable() : null;
    }

    private static XElement? WritePivotCalculatedItems(ImmutableArray<WorkbookPivotCalculatedItem> items,
        Dictionary<FormulaValue, int>[] members) => items.IsEmpty ? null :
        CountedPivotElement("calculatedItems", items.Select(item =>
            new XElement(S + "calculatedItem", new XAttribute("formula", item.Formula[1..]),
                new XElement(S + "pivotArea", new XAttribute("cacheIndex", 1), new XAttribute("outline", 0),
                    new XAttribute("fieldPosition", 0), CountedPivotElement("references",
                    [
                        new XElement(S + "reference", new XAttribute("field", item.Field), new XAttribute("count", 1),
                            new XElement(S + "x", new XAttribute("v", members[item.Field][FormulaValue.String(item.Name)])))
                    ])))));

    private static XElement MarkCalculatedCacheItems(XElement shared, HashSet<FormulaValue>? items)
    {
        if (items is null) return shared;
        foreach (var member in shared.Elements(S + "s"))
            if (Attr(member, "v") is { } label && items.Contains(FormulaValue.String(label)))
                member.SetAttributeValue("f", 1);
        return shared;
    }
}
