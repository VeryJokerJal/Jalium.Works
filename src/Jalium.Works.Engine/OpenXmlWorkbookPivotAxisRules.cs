using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using Operator = Jalium.Works.Engine.WorkbookPivotFilterOperator;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace PivotFilters2013 = "http://schemas.microsoft.com/office/spreadsheetml/2010/11/main";
    private const string PivotWholeDayExtension = "{0605FD5F-26C8-4aeb-8148-2DB25E43C511}";
    private const string PivotSortMeasure = "4294967294";
    private static readonly string[] LabelFilterSuffixes =
    [
        "Equal", "NotEqual", "LessThan", "LessThanOrEqual", "GreaterThan", "GreaterThanOrEqual", "Between", "NotBetween",
        "BeginsWith", "NotBeginsWith", "EndsWith", "NotEndsWith", "Contains", "NotContains"
    ];
    private static readonly string[] DateFilterSuffixes =
    [
        "Equal", "NotEqual", "OlderThan", "OlderThanOrEqual", "NewerThan", "NewerThanOrEqual", "Between", "NotBetween"
    ];

    private static WorkbookPivotAxisOptions? ReadPivotAxisOptions(XElement xml, WorkbookPivotDefinition definition,
        WorkbookPivotCache cache, XElement[] metadata, FormulaValue[][] members)
    {
        var axis = definition.RowFields.Concat(definition.ColumnFields).ToHashSet();
        var sorts = ImmutableArray.CreateBuilder<WorkbookPivotSort>();
        var hidden = ImmutableArray.CreateBuilder<WorkbookPivotMember>();
        var showAll = ImmutableArray.CreateBuilder<int>();
        for (int field = 0; field < metadata.Length; field++)
        {
            var pivotField = metadata[field];
            if (!axis.Contains(field)) continue;
            if (PivotDefaultOn(Attr(pivotField, "showAll"))) showAll.Add(field);
            foreach (var item in Items(Child(pivotField, "items"), "item"))
            {
                if (!PivotFlag(Attr(item, "h")) || Attr(item, "t") is not (null or "data")) continue;
                int index = Integer(Attr(item, "x"), -1);
                if ((uint)index >= (uint)members[field].Length || hidden.Count >= WorkbookPivots.MaximumCacheCells) return null;
                hidden.Add(new(field, members[field][index]));
            }

            var scope = Child(pivotField, "autoSortScope");
            string? direction = Attr(pivotField, "sortType");
            if (scope is null && direction is null or "manual") continue;
            if (direction is not ("ascending" or "descending")) return null;
            var sort = new WorkbookPivotSort(field, direction == "ascending" ? WorkbookPivotSortDirection.Ascending : WorkbookPivotSortDirection.Descending);
            if (scope is not null)
            {
                if (ReadPivotSortScope(scope, definition, cache, field, metadata, members) is not { } rank) return null;
                sort = sort with { Measure = rank.Measure, OppositeAxisPath = rank.Path };
            }
            sorts.Add(sort);
        }

        var labels = ImmutableArray.CreateBuilder<WorkbookPivotLabelFilter>();
        var dates = ImmutableArray.CreateBuilder<WorkbookPivotDateFilter>();
        var values = new List<(int Order, WorkbookPivotValueFilter Rule)>();
        if (Child(xml, "filters") is { } filters)
        {
            var ids = new HashSet<int>();
            foreach (var filter in filters.Elements())
            {
                int field = Integer(Attr(filter, "fld"), -1), order = Integer(Attr(filter, "evalOrder"), -1);
                int id = Integer(Attr(filter, "id"), -1), measure = Integer(Attr(filter, "iMeasureFld"), -1);
                string type = Attr(filter, "type") ?? "";
                if (filter.Name.LocalName != "filter" || !axis.Contains(field) || !ids.Add(id) || id < 0 || order < -1 ||
                    ids.Count > axis.Count * 2 || Attr(filter, "iMeasureHier") is not null || Attr(filter, "mpFld") is not null ||
                    PivotFlag(Attr(filter, "useMemberPropertyCaption")) || ReadPivotFilterColumn(filter) is not { } column ||
                    filter.Elements().Any(child => child.Name.LocalName is not ("autoFilter" or "extLst"))) return null;

                XElement? extension = Child(filter, "extLst");
                if (type.StartsWith("caption", StringComparison.Ordinal))
                {
                    int op = Array.IndexOf(LabelFilterSuffixes, type["caption".Length..]);
                    if (op < 0 || extension is not null || measure >= 0 ||
                        Attr(filter, "stringValue1") is not { } lower) return null;
                    var rule = new WorkbookPivotLabelFilter(field, (Operator)op, lower, Attr(filter, "stringValue2"));
                    var operands = ReadComparisonOperands(column, rule.Operator);
                    if (operands is not { } strings || strings.First != (WorkbookPivots.PivotLabelPattern(rule) ?? lower) ||
                        strings.Second != rule.Upper) return null;
                    labels.Add(rule);
                    continue;
                }
                if (type.StartsWith("date", StringComparison.Ordinal))
                {
                    int op = Array.IndexOf(DateFilterSuffixes, type["date".Length..]);
                    if (op < 0 || measure >= 0 || ReadComparisonOperands(column, (Operator)op) is not { } operands ||
                        !ReadPivotFilterDate(operands.First, cache.DateSystem, out var lower)) return null;
                    DateTime? upper = null;
                    if (operands.Second is { } end)
                    {
                        if (!ReadPivotFilterDate(end, cache.DateSystem, out var day)) return null;
                        upper = day;
                    }
                    bool wholeDays = false;
                    if (extension is not null)
                    {
                        if (OnlyChild(extension, "ext") is not { } ext || Attr(ext, "uri") != PivotWholeDayExtension ||
                            !ValidExtensionLeaf(ext, PivotFilters2013 + "pivotFilter", "useWholeDay")) return null;
                        wholeDays = PivotFlag(Attr(ext.Element(PivotFilters2013 + "pivotFilter"), "useWholeDay"));
                    }
                    dates.Add(new(field, (Operator)op, lower, upper) { WholeDays = wholeDays });
                    continue;
                }
                if (extension is not null || (uint)measure >= (uint)definition.Measures.Length) return null;
                string name = WorkbookPivots.Caption(definition.Measures[measure], cache.Fields);
                WorkbookPivotValueFilter? value = null;
                if (type is "count" or "percent" or "sum" && column is { Name.LocalName: "top10" } &&
                    PivotFinite(Attr(column, "val"), out double limit) && PivotFlag(Attr(column, "percent")) == (type == "percent"))
                {
                    var rank = (type, PivotDefaultOn(Attr(column, "top"))) switch
                    {
                        ("count", true) => Operator.TopCount, ("count", false) => Operator.BottomCount,
                        ("percent", true) => Operator.TopPercent, ("percent", false) => Operator.BottomPercent,
                        ("sum", true) => Operator.TopSum, _ => Operator.BottomSum
                    };
                    value = new(field, name, rank, limit);
                }
                else if (type.StartsWith("value", StringComparison.Ordinal) &&
                    Array.IndexOf(LabelFilterSuffixes, type["value".Length..]) is >= 0 and <= (int)Operator.NotBetween and var comparison &&
                    ReadComparisonOperands(column, (Operator)comparison) is { } operands && PivotFinite(operands.First, out double threshold))
                {
                    double? upper = null;
                    if (operands.Second is { } end)
                    {
                        if (!PivotFinite(end, out double limitUpper)) return null;
                        upper = limitUpper;
                    }
                    value = new(field, name, (Operator)comparison, threshold, upper);
                }
                if (value is null) return null;
                values.Add((order, value));
            }
        }

        return new()
        {
            Sorts = sorts.ToImmutable(), LabelFilters = labels.ToImmutable(), DateFilters = dates.ToImmutable(),
            ValueFilters = [.. values.OrderBy(item => item.Order < 0 ? int.MaxValue : item.Order).Select(item => item.Rule)],
            HiddenMembers = hidden.ToImmutable(), ShowItemsWithoutData = showAll.ToImmutable()
        };
    }

    private static (string Measure, ImmutableArray<FormulaValue> Path)? ReadPivotSortScope(XElement scope,
        WorkbookPivotDefinition definition, WorkbookPivotCache cache, int field, XElement[] metadata, FormulaValue[][] members)
    {
        if (OnlyChild(scope, "pivotArea") is not { } area || Attr(area, "type") is not (null or "normal") ||
            Attr(area, "field") is not null || Attr(area, "offset") is not null ||
            PivotFlag(Attr(area, "grandRow")) || PivotFlag(Attr(area, "grandCol")) ||
            OnlyChild(area, "references") is not { } references) return null;
        bool cacheIndex = PivotFlag(Attr(area, "cacheIndex"));
        var opposite = definition.RowFields.Contains(field) ? definition.ColumnFields : definition.RowFields;
        string? caption = null;
        var keys = new Dictionary<int, FormulaValue>();
        foreach (var reference in references.Elements())
        {
            if (reference.Name.LocalName != "reference" || OnlyChild(reference, "x") is not { } entry ||
                PivotFlag(Attr(reference, "relative")) || Integer(Attr(entry, "v"), 0) is not (>= 0 and var index)) return null;
            string? source = Attr(reference, "field");
            if (source is PivotSortMeasure or "-2")
            {
                if (caption is not null || (uint)index >= (uint)definition.Measures.Length) return null;
                caption = WorkbookPivots.Caption(definition.Measures[index], cache.Fields);
            }
            else
            {
                int other = Integer(source, -1);
                if (!opposite.Contains(other) || (uint)other >= (uint)members.Length) return null;
                int shared = index;
                if (!cacheIndex)
                {
                    var item = Items(Child(metadata[other], "items"), "item").ElementAtOrDefault(index);
                    if (item is null || Attr(item, "t") is not (null or "data")) return null;
                    shared = Integer(Attr(item, "x"), -1);
                }
                if ((uint)shared >= (uint)members[other].Length || !keys.TryAdd(other, members[other][shared])) return null;
            }
        }
        if (caption is null || !opposite.Take(keys.Count).All(keys.ContainsKey)) return null;
        return (caption, [.. opposite.Take(keys.Count).Select(key => keys[key])]);
    }

    private static XElement? ReadPivotFilterColumn(XElement rule)
    {
        var candidate = Child(rule, "autoFilter");
        if (!TryPivotRange(Attr(candidate, "ref"), out var range) || range.Count != 1 ||
            OnlyChild(candidate, "filterColumn") is not { } column || Attr(column, "colId") != "0")
            return null;
        return column.Elements().Take(2).ToArray() is [var filter] ? filter : null;
    }

    private static XElement? OnlyChild(XElement? parent, string name) =>
        parent?.Elements().Take(2).ToArray() is [var child] && child.Name.LocalName == name ? child : null;

    private static (string First, string? Second)? ReadComparisonOperands(XElement list, Operator op)
    {
        if (list.Name.LocalName == "filters" && op == Operator.Equal &&
            OnlyChild(list, "filter") is { } exact && Attr(exact, "val") is { } exactValue)
            return (exactValue, null);
        if (list.Name.LocalName != "customFilters") return null;
        var children = list.Elements().Take(3).ToArray();
        var expected = PivotComparisonOperators(op);
        if (children.Length != expected.Length || children.Any(item => item.Name.LocalName != "customFilter" || item.HasElements) ||
            children.Length > 1 && PivotFlag(Attr(list, "and")) != (op == Operator.Between)) return null;
        if (children.Select(item => Attr(item, "operator") ?? "equal").SequenceEqual(expected) &&
            Attr(children[0], "val") is { } value)
            return children.Length == 1 ? (value, null) : Attr(children[1], "val") is { } upper ? (value, upper) : null;
        return null;
    }

    private static string[] PivotComparisonOperators(Operator op) => op switch
    {
        Operator.NotEqual or Operator.NotBeginsWith or Operator.NotEndsWith or Operator.NotContains => ["notEqual"],
        Operator.Less => ["lessThan"], Operator.LessOrEqual => ["lessThanOrEqual"],
        Operator.Greater => ["greaterThan"], Operator.GreaterOrEqual => ["greaterThanOrEqual"],
        Operator.Between => ["greaterThanOrEqual", "lessThanOrEqual"],
        Operator.NotBetween => ["lessThan", "greaterThan"],
        _ => ["equal"]
    };

    private static bool PivotFinite(string? text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static bool ReadPivotFilterDate(string? text, WorkbookDateSystem system, out DateTime date)
    {
        date = default;
        return PivotFinite(text, out double value) && WorkbookPivots.TryPivotDate(value, system, out date);
    }

    private static XElement? WritePivotAxisFilters(WorkbookPivotDefinition definition, WorkbookPivotCache cache,
        ImmutableArray<WorkbookSlicerCriterion> slicers)
    {
        var options = definition.AxisOptions ?? new();
        var result = new List<XElement>();
        foreach (var label in options.LabelFilters)
        {
            var pattern = WorkbookPivots.PivotLabelPattern(label);
            var condition = pattern is null && label.Operator == Operator.Equal
                ? new XElement(S + "filters", new XElement(S + "filter", new XAttribute("val", label.Value)))
                : Comparisons(label.Operator, pattern ?? label.Value, label.Upper);
            result.Add(Filter(label.Field, "caption" + LabelFilterSuffixes[(int)label.Operator], condition,
                new XAttribute("stringValue1", label.Value),
                label.Upper is { } upper ? new XAttribute("stringValue2", upper) : null));
        }
        foreach (var date in options.DateFilters)
        {
            result.Add(Filter(date.Field, "date" + DateFilterSuffixes[(int)date.Operator],
                Comparisons(date.Operator, DateSerial(date.Value), date.Upper is { } upper ? DateSerial(upper) : null),
                extension: date.WholeDays ? new XElement(S + "extLst",
                    new XElement(S + "ext", new XAttribute("uri", PivotWholeDayExtension), new XAttribute(XNamespace.Xmlns + "x15", PivotFilters2013),
                        new XElement(PivotFilters2013 + "pivotFilter", new XAttribute("useWholeDay", 1)))) : null));
        }
        foreach (var value in options.ValueFilters)
        {
            int measure = Array.FindIndex(definition.Measures.ToArray(), candidate =>
                string.Equals(WorkbookPivots.Caption(candidate, cache.Fields), value.Measure, StringComparison.OrdinalIgnoreCase));
            string type;
            XElement condition;
            if (WorkbookPivots.IsComparisonOperator(value.Operator))
            {
                type = "value" + LabelFilterSuffixes[(int)value.Operator];
                condition = Comparisons(value.Operator, Number(value.Value), value.Upper is { } upper ? Number(upper) : null);
            }
            else
            {
                type = value.Operator switch
                {
                    Operator.TopCount or Operator.BottomCount => "count",
                    Operator.TopPercent or Operator.BottomPercent => "percent",
                    _ => "sum"
                };
                bool bottom = value.Operator is Operator.BottomCount or Operator.BottomPercent or Operator.BottomSum;
                condition = new(S + "top10", bottom ? new XAttribute("top", 0) : null,
                    type == "percent" ? new XAttribute("percent", 1) : null, new XAttribute("val", Number(value.Value)),
                    new XAttribute("filterVal", Number(value.Value)));
            }
            result.Add(Filter(value.Field, type, condition, new XAttribute("iMeasureFld", measure)));
        }

        foreach (var criterion in slicers)
            if (criterion.Dates is { } range && WorkbookSlicers.FieldIndex(cache.Fields, criterion.Field) is >= 0 and var field)
            {
                result.Add(Filter(field, "dateBetween",
                    Comparisons(Operator.Between, DateSerial(range.Start.ToDateTime(TimeOnly.MinValue)), DateSerial(range.End.ToDateTime(TimeOnly.MinValue))),
                    new XAttribute("name", criterion.Field),
                    extension: new XElement(S + "extLst", new XElement(S + "ext", new XAttribute("uri", PivotWholeDayExtension),
                        new XAttribute(XNamespace.Xmlns + "x15", PivotFilters2013),
                        new XElement(PivotFilters2013 + "pivotFilter", new XAttribute("useWholeDay", 1))))));
            }

        return result.Count == 0 ? null : CountedPivotElement("filters", result);

        XElement Filter(int field, string type, XElement condition, XAttribute? first = null, XAttribute? second = null, XElement? extension = null) =>
            new(S + "filter", new XAttribute("fld", field), new XAttribute("type", type), new XAttribute("evalOrder", -1),
                new XAttribute("id", result.Count + 1), first, second,
                new XElement(S + "autoFilter", new XAttribute("ref", "A1"),
                    new XElement(S + "filterColumn", new XAttribute("colId", 0), condition)), extension);

        string DateSerial(DateTime date)
        {
            WorkbookCalendar.TryGetSerial(DateOnly.FromDateTime(date), TimeOnly.FromDateTime(date), cache.DateSystem, out double value);
            return Number(value);
        }

        static string Number(double number) => number.ToString("R", CultureInfo.InvariantCulture);
        static XElement Comparisons(Operator op, string first, string? second)
        {
            var names = PivotComparisonOperators(op);
            return new(S + "customFilters", op == Operator.Between ? new XAttribute("and", 1) : null, Criterion(names[0], first),
                second is null ? null : Criterion(names[1], second));

            static XElement Criterion(string comparison, string operand) => new(S + "customFilter",
                comparison == "equal" ? null : new XAttribute("operator", comparison), new XAttribute("val", operand));
        }
    }

    private static XElement? WritePivotSortScope(WorkbookPivotSort? sort, WorkbookPivotDefinition definition,
        WorkbookPivotCache cache, Dictionary<FormulaValue, int>[] itemPositions)
    {
        if (sort?.Measure is not { } name) return null;
        int measure = Array.FindIndex(definition.Measures.ToArray(), candidate =>
            string.Equals(WorkbookPivots.Caption(candidate, cache.Fields), name, StringComparison.OrdinalIgnoreCase));
        var opposite = definition.RowFields.Contains(sort.Field) ? definition.ColumnFields : definition.RowFields;
        var items = new List<XElement> { Reference(PivotSortMeasure, measure) };
        for (int index = 0; index < sort.OppositeAxisPath.Length; index++)
        {
            int field = opposite[index];
            var key = sort.OppositeAxisPath[index];
            if (!itemPositions[field].TryGetValue(key, out int position))
            {
                var comparer = new WorkbookPivots.MemberComparer();
                position = itemPositions[field].First(item => comparer.Equals(item.Key, key)).Value;
            }
            items.Add(Reference(field.ToString(CultureInfo.InvariantCulture), position));
        }
        return new(S + "autoSortScope", new XElement(S + "pivotArea", new XAttribute("dataOnly", 0), new XAttribute("outline", 0),
            new XAttribute("fieldPosition", 0), CountedPivotElement("references", items)));

        static XElement Reference(string field, int item) => new(S + "reference", new XAttribute("field", field),
            new XAttribute("count", 1), new XAttribute("selected", 0), new XElement(S + "x", new XAttribute("v", item)));
    }
}
