using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string WorksheetSortExtension = "{E05E43E0-9E37-4B4F-AD95-B76DBDE2CD16}";
    private static readonly XNamespace SortSettingsXml = "https://works.jalium.app/worksheet-sort/1";

    private static WorksheetSortState? ReadWorksheetSort(XElement? element, FilterImportContext filters, CellRange? filterRange,
        string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (element is null) return null;
        if (TryReadWorksheetSort(element, filters, filterRange, out var state)) return state;
        notices.Add(Loss("XLS-SORT", part, "部分排序设置需要在原文件中保留。单元格保持当前顺序。"));
        return null;
    }

    private static bool TryReadWorksheetSort(XElement element, FilterImportContext filters, CellRange? filterRange,
        out WorksheetSortState? state)
    {
        state = null;
        if (!HasOnlyAttributes(element, "ref", "caseSensitive", "columnSort", "sortMethod") ||
            Attr(element, "ref") is not { } reference || !ParseCellRange(reference, out var data)) return false;
        bool columns = Flag(element, "columnSort");
        var orientation = columns ? WorksheetSortOrientation.Columns : WorksheetSortOrientation.Rows;
        var order = Attr(element, "sortMethod") switch
        {
            "stroke" => WorksheetSortTextOrder.Stroke,
            "pinYin" => WorksheetSortTextOrder.Pinyin,
            _ => WorksheetSortTextOrder.Regional
        };
        if (Attr(element, "sortMethod") is not (null or "none" or "stroke" or "pinYin")) return false;
        var options = new WorksheetSortOptions(orientation, order, MatchCase: Flag(element, "caseSensitive"));
        var extension = Child(element, "extLst");
        if (Items(extension, "ext").Take(2).ToArray() is [var entry] &&
            Attr(entry, "uri") == WorksheetSortExtension && entry.Element(SortSettingsXml + "options") is { } metadata)
        {
            string? text = Attr(metadata, "textOrder");
            if (text is not null && !Enum.TryParse(text, out order)) return false;
            options = options with { TextOrder = order, CultureName = Attr(metadata, "culture") };
        }
        else if (extension is not null) return false;

        var keys = ImmutableArray.CreateBuilder<SheetSortKey>();
        foreach (var node in element.Elements())
        {
            if (node == extension) continue;
            var condition = node.Name == element.Name.Namespace + "sortCondition" ? node : ReadX14Choice(node, "sortCondition");
            if (keys.Count >= SortRows.MaximumKeys || condition is null || condition.HasElements ||
                !HasOnlyAttributes(condition, "ref", "sortBy", "descending", "customList", "dxfId", "iconSet", "iconId") ||
                Attr(condition, "ref") is not { } fieldReference || !ParseCellRange(fieldReference, out var field))
                return false;

            // Excel can record only the visible extent when the boundary records are filtered out.
            if (!columns && filterRange is { } filter && data.Top > filter.Top && data.Bottom <= filter.Bottom &&
                field.Top > filter.Top && field.Bottom <= filter.Bottom && data.Left == filter.Left && data.Right == filter.Right)
                data = new(new(Math.Min(data.Top, field.Top), data.Left), new(Math.Max(data.Bottom, field.Bottom), data.Right));
            if (!data.Contains(field.Start) || !data.Contains(field.End) ||
                (columns ? field.Top != field.Bottom : field.Left != field.Right)) return false;
            var key = new SheetSortKey(columns ? field.Top : field.Left, Flag(condition, "descending") ? SortDirection.Descending : SortDirection.Ascending);
            switch (Attr(condition, "sortBy"))
            {
                case null or "value":
                    if (Attr(condition, "dxfId") is not null || Attr(condition, "iconSet") is not null || Attr(condition, "iconId") is not null)
                        return false;
                    key = key with { CustomList = Attr(condition, "customList")?.Split(',').ToImmutableArray() ?? [] };
                    break;
                case "cellColor" or "fontColor":
                    if (filters.ReadDifferentialColor(Integer(Attr(condition, "dxfId"), -1), Attr(condition, "sortBy") == "fontColor") is not { } color)
                        return false;
                    key = key with { Appearance = color };
                    break;
                case "icon":
                    string? icon = Attr(condition, "iconSet");
                    var set = icon is null or "NoIcons" ? WorksheetIconSet.Arrows : WorksheetIconSets.Read(icon);
                    int? id = Attr(condition, "iconId") is { } iconId ? Integer(iconId, -1) : null;
                    if (set is null || (icon is null or "NoIcons") && id is not null ||
                        WorksheetIconSets.IsExtended(set.Value) && condition.Name.Namespace != SparklineXml) return false;
                    key = key with { Appearance = new WorksheetIconFilter(set.Value, id) };
                    break;
                default:
                    return false;
            }
            keys.Add(key);
        }

        if (extension?.Descendants(SortSettingsXml + "numericText").FirstOrDefault()?.Value is { } numeric)
            foreach (string field in numeric.Split(','))
            {
                if (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out int key) || key >= keys.Count) return false;
                keys[key] = keys[key] with { TreatNumericTextAsNumber = true };
            }

        var configured = new WorksheetSortState(data, keys.ToImmutable(), options);
        if (!WorksheetSorting.Valid(configured)) return false;
        state = configured;
        return true;
    }

    private static XElement? WriteWorksheetSort(WorksheetSortState? state, IReadOnlyDictionary<WorksheetColorFilter, int> colors)
    {
        if (state is null) return null;
        var range = state.Range;
        var options = state.Options;
        bool columns = options.Orientation == WorksheetSortOrientation.Columns;
        var numeric = state.Keys.Select((key, index) => (key, index)).Where(item => item.key.TreatNumericTextAsNumber)
            .Select(item => item.index.ToString(CultureInfo.InvariantCulture)).ToArray();
        var metadata = numeric.Length > 0 || options.CultureName is not null || options.TextOrder == WorksheetSortTextOrder.Ordinal
            ? new XElement(S + "extLst", new XElement(S + "ext", new XAttribute("uri", WorksheetSortExtension),
                new XElement(SortSettingsXml + "options", new XAttribute("textOrder", options.TextOrder),
                    options.CultureName is { } culture ? new XAttribute("culture", culture) : null,
                    numeric.Length == 0 ? null : new XElement(SortSettingsXml + "numericText", string.Join(',', numeric)))))
            : null;
        string? sortMethod = options.TextOrder switch
        {
            WorksheetSortTextOrder.Pinyin => "pinYin",
            WorksheetSortTextOrder.Stroke => "stroke",
            _ => null
        };
        return new XElement(S + "sortState",
            columns ? new XAttribute("columnSort", 1) : null,
            options.MatchCase ? new XAttribute("caseSensitive", 1) : null,
            sortMethod is null ? null : new XAttribute("sortMethod", sortMethod),
            new XAttribute("ref", FilterRangeText(range)), state.Keys.Select(WriteKey), metadata);

        XElement WriteKey(SheetSortKey key)
        {
            var field = columns ? new CellRange(new(key.Column, range.Left), new(key.Column, range.Right))
                : new CellRange(new(range.Top, key.Column), new(range.Bottom, key.Column));
            bool extended = key.Appearance is WorksheetIconFilter target && WorksheetIconSets.IsExtended(target.Set);
            var condition = new XElement((extended ? SparklineXml : S) + "sortCondition", new XAttribute("ref", FilterRangeText(field)),
                key.Direction == SortDirection.Descending ? new XAttribute("descending", 1) : null);
            switch (key.Appearance)
            {
                case WorksheetColorFilter color:
                    condition.Add(new XAttribute("sortBy", color.Target == WorksheetFilterVisualKind.FillColor ? "cellColor" : "fontColor"),
                        new XAttribute("dxfId", colors[color]));
                    break;
                case WorksheetIconFilter icon:
                    condition.Add(new XAttribute("sortBy", "icon"), new XAttribute("iconSet", WorksheetIconSets.Token(icon.Set)),
                        icon.Index is { } index ? new XAttribute("iconId", index) : null);
                    break;
                default:
                    if (!key.CustomList.IsEmpty) condition.Add(new XAttribute("customList", string.Join(',', key.CustomList)));
                    break;
            }
            return extended ? WriteX14Choice(condition) : condition;
        }
    }

    private static XElement WriteSortColorDifferential(WorksheetColorFilter color)
        => color.Target == WorksheetFilterVisualKind.FillColor ? WriteColorFilterDifferential(color)
            : new XElement(S + "dxf", new XElement(S + "font", new XElement(S + "color",
                color.Color is { } rgb ? new XAttribute("rgb", "FF" + rgb[1..].ToUpperInvariant()) : new XAttribute("auto", 1))));
}
