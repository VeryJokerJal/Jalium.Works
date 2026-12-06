using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly string[] PivotDateFormats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];

    private static bool TryPivotDateTime(string? value, out DateTime timestamp) =>
        DateTime.TryParseExact(value, PivotDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp);

    private static ImmutableArray<WorkbookPivotDateGroup>? ReadPivotDateGroups(XElement[] fields, int sourceCount)
    {
        var result = ImmutableArray.CreateBuilder<WorkbookPivotDateGroup>();
        var grouped = new Dictionary<int, int>();
        for (int index = 0; index < fields.Length; index++)
        {
            bool original = index < sourceCount;
            var field = fields[index];
            if (PivotDefaultOn(Attr(field, "databaseField")) != original || Attr(field, "formula") is not null ||
                field.Elements().Any(child => child.Name.LocalName is not ("sharedItems" or "fieldGroup")) ||
                field.Elements(S + "sharedItems").Skip(1).Any() || field.Elements(S + "fieldGroup").Skip(1).Any())
                return null;
            var group = Child(field, "fieldGroup");
            if (Child(group, "rangePr") is not { } range)
            {
                if (!original || group is not null && (group.HasElements || Attr(group, "base") is not null)) return null;
                continue;
            }
            int source = Integer(Attr(group, "base"), -1);
            var unit = Attr(range, "groupBy") switch
            {
                "seconds" => WorkbookPivotDateUnit.Seconds,
                "minutes" => WorkbookPivotDateUnit.Minutes,
                "hours" => WorkbookPivotDateUnit.Hours,
                "days" => WorkbookPivotDateUnit.Days,
                "months" => WorkbookPivotDateUnit.Months,
                "quarters" => WorkbookPivotDateUnit.Quarters,
                "years" => WorkbookPivotDateUnit.Years,
                _ => (WorkbookPivotDateUnit?)null
            };
            if (unit is null || (uint)source >= (uint)sourceCount || original && source != index ||
                group!.Elements().Count() != 2 || Child(group, "groupItems") is not { } items ||
                Child(field, "sharedItems") is { HasElements: true } && !original ||
                Attr(range, "startNum") is not null || Attr(range, "endNum") is not null ||
                !TryPivotDateTime(Attr(range, "startDate"), out var start) ||
                !TryPivotDateTime(Attr(range, "endDate"), out var end))
                return null;

            var labels = ImmutableArray.CreateBuilder<string>();
            foreach (var item in items.Elements())
            {
                if (item.Name.LocalName != "s" || Attr(item, "v") is not { Length: > 0 and <= 255 } caption ||
                    labels.Count >= WorkbookPivots.MaximumCacheCells) return null;
                labels.Add(caption);
            }
            result.Add(new(source, unit.Value, Attr(field, "name") ?? "")
            {
                Start = PivotDefaultOn(Attr(range, "autoStart")) ? null : start,
                End = PivotDefaultOn(Attr(range, "autoEnd")) ? null : end,
                DayInterval = Integer(Attr(range, "groupInterval"), 1),
                InSourceField = original,
                SavedMembers = new(start, end, labels.ToImmutable())
            });
            grouped.Add(index, source);
        }

        for (int field = 0; field < fields.Length; field++)
        {
            if (Attr(Child(fields[field], "fieldGroup"), "par") is not { } parent) continue;
            int source = grouped.GetValueOrDefault(field, field);
            if (!grouped.TryGetValue(Integer(parent, -1), out int target) || source != target) return null;
        }
        return result.ToImmutable();
    }

    private static XElement WritePivotDateRange(WorkbookPivots.PivotDateField field, int? parent)
    {
        var group = field.Group;
        var members = field.Members;
        return new(S + "fieldGroup", parent is { } id ? new XAttribute("par", id) : null, new XAttribute("base", group.SourceField),
            new XElement(S + "rangePr",
                group.Start is null ? null : new XAttribute("autoStart", 0),
                group.End is null ? null : new XAttribute("autoEnd", 0),
                new XAttribute("groupBy", group.Unit.ToString().ToLowerInvariant()),
                new XAttribute("startDate", PivotDateText(members.Start)),
                new XAttribute("endDate", PivotDateText(members.End)),
                group.DayInterval > 1 ? new XAttribute("groupInterval", group.DayInterval) : null),
            CountedPivotElement("groupItems", members.Labels.Select(label => new XElement(S + "s", new XAttribute("v", label)))));
    }

    private static string PivotDateText(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    private static XElement WritePivotDateItem(FormulaValue value, WorkbookDateSystem system) =>
        value.Kind == FormulaValueKind.Number && WorkbookPivots.TryPivotDate(value.Number, system, out var date)
            ? new XElement(S + "d", new XAttribute("v", PivotDateText(date))) : WriteCacheValue(value);

    private static XElement WritePivotDateItems(IEnumerable<FormulaValue> values, WorkbookDateSystem system)
    {
        var items = values.Select(value => WritePivotDateItem(value, system)).ToArray();
        var kinds = items.Select(item => item.Name.LocalName).ToHashSet();
        bool containsDate = kinds.Contains("d");
        bool nonDate = kinds.Any(kind => kind is not ("d" or "m"));
        bool blank = kinds.Contains("m");
        return new(S + "sharedItems", new XAttribute("count", items.Length), new XAttribute("containsDate", containsDate ? 1 : 0),
            new XAttribute("containsNonDate", nonDate ? 1 : 0),
            new XAttribute("containsSemiMixedTypes", nonDate || blank ? 1 : 0),
            new XAttribute("containsMixedTypes", containsDate && nonDate ? 1 : 0),
            new XAttribute("containsString", kinds.Any(kind => kind is "s" or "e" or "b") ? 1 : 0),
            blank ? new XAttribute("containsBlank", 1) : null, items);
    }
}
