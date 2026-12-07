using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetScenarioSet? ReadWorksheetScenarios(PackageReader package, XElement sheet, int index,
        string part, ref int total, ImmutableArray<CompatibilityNotice>.Builder notices, out bool canPatch)
    {
        var ns = sheet.Name.Namespace;
        var elements = sheet.Elements(ns + "scenarios").Take(2).ToArray();
        canPatch = elements.Length == 0;
        if (elements.Length == 0) return null;
        var group = elements[0];
        var scenarios = ImmutableArray.CreateBuilder<WorksheetScenario>();
        var ranges = ImmutableArray.CreateBuilder<CellRange>();
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool complete = elements.Length == 1 && HasOnlyAttributes(group, "current", "show", "sqref");
        foreach (string reference in (Attr(group, "sqref") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (ranges.Count == WorkbookScenarioAnalysis.MaximumResultCells || !WorksheetPrintSettings.TryParseArea(reference, out var area))
            {
                complete = false;
                break;
            }
            ranges.Add(area);
        }

        int ordinal = 0;
        var nativeIds = new Dictionary<int, Guid>();
        foreach (var element in group.Elements())
        {
            package.CheckCancellation();
            if (total >= WorkbookScenarios.MaximumScenarios)
            {
                complete = false;
                break;
            }
            int position = ordinal++;
            if (element.Name != ns + "scenario" || Attr(element, "name") is not { } name ||
                !HasOnlyAttributes(element, "name", "locked", "hidden", "count", "user", "comment") ||
                !ReadScenarioFlag(element, "locked", out bool locked) || !ReadScenarioFlag(element, "hidden", out bool hidden))
            {
                complete = false;
                continue;
            }
            var inputs = ImmutableArray.CreateBuilder<WorksheetScenarioInput>();
            bool valid = true;
            foreach (var input in element.Elements())
            {
                if (inputs.Count >= WorkbookScenarios.MaximumInputs || input.Name != ns + "inputCells" || input.HasElements ||
                    !HasOnlyAttributes(input, "r", "val", "numFmtId", "deleted", "undone") ||
                    !CellAddress.TryParse(Attr(input, "r") ?? "", out var address) || Attr(input, "val") is not { } val ||
                    !ReadScenarioFlag(input, "deleted", out bool deleted) || !ReadScenarioFlag(input, "undone", out bool undone))
                {
                    valid = false;
                    break;
                }
                uint? numberFormat = null;
                if (Attr(input, "numFmtId") is { } format)
                {
                    if (!uint.TryParse(format, NumberStyles.None, CultureInfo.InvariantCulture, out uint formatId))
                    {
                        valid = false;
                        break;
                    }
                    numberFormat = formatId;
                }
                inputs.Add(new(address, WorksheetScenarioInput.Parse(DecodeSpreadsheetString(val)))
                {
                    NativeNumberFormatId = numberFormat, Deleted = deleted, Undone = undone
                });
            }
            var id = package.Identity(ScenarioKey(index, position));
            var scenario = new WorksheetScenario(id, DecodeSpreadsheetString(name), inputs.ToImmutable())
            {
                Comment = Attr(element, "comment") is { } comment ? DecodeSpreadsheetString(comment) : null,
                Author = Attr(element, "user") is { } author ? DecodeSpreadsheetString(author) : null,
                Locked = locked, Hidden = hidden
            };
            if (!valid || Attr(element, "count") is { } count && Integer(count, -1) != inputs.Count ||
                !WorkbookScenarios.ValidDefinition(scenario) || ids.Contains(id) || !names.Add(scenario.Name))
            {
                complete = false;
                continue;
            }
            ids.Add(id);
            scenarios.Add(scenario);
            nativeIds.Add(position, id);
            total++;
        }
        var current = Pointer("current");
        var shown = Pointer("show");
        canPatch = complete && scenarios.Count > 0;
        if (!canPatch)
            notices.Add(Loss("XLS-SCENARIO-IMPORT", part, "部分原生方案、输入格或摘要范围无法载入。未转换的方案信息随源文件保留。"));
        return scenarios.Count == 0 ? null : new WorksheetScenarioSet(scenarios.ToImmutable(), current, shown)
        {
            SummaryRanges = ranges.ToImmutable()
        };

        Guid? Pointer(string attribute)
        {
            if (Attr(group, attribute) is not { } value) return null;
            if (nativeIds.TryGetValue(Integer(value, -1), out var id)) return id;
            complete = false;
            return null;
        }
    }

    private static bool ReadScenarioFlag(XElement element, string name, out bool value)
    {
        string? field = Attr(element, name);
        value = field is "1" or "true";
        return field is null or "1" or "0" or "true" or "false";
    }

    private static string ScenarioKey(int sheet, int scenario) => $"scenario:{sheet}:{scenario}";

    private static XElement? WriteWorksheetScenarios(XNamespace ns, WorksheetScenarioSet? state)
    {
        if (state is null) return null;
        var group = new XElement(ns + "scenarios");
        if (!state.SummaryRanges.IsEmpty) group.SetAttributeValue("sqref", string.Join(" ", state.SummaryRanges));
        for (int index = 0; index < state.Items.Length; index++)
        {
            var scenario = state.Items[index];
            if (scenario.Id == state.CurrentId) group.SetAttributeValue("current", index);
            if (scenario.Id == state.ShownId) group.SetAttributeValue("show", index);
            group.Add(new XElement(ns + "scenario", new XAttribute("name", EncodeSpreadsheetString(scenario.Name)),
                scenario.Locked ? new XAttribute("locked", 1) : null, scenario.Hidden ? new XAttribute("hidden", 1) : null,
                new XAttribute("count", scenario.Inputs.Length),
                scenario.Author is { } author ? new XAttribute("user", EncodeSpreadsheetString(author)) : null,
                scenario.Comment is { } comment ? new XAttribute("comment", EncodeSpreadsheetString(comment)) : null,
                scenario.Inputs.Select(input => new XElement(ns + "inputCells", new XAttribute("r", input.Address),
                    new XAttribute("val", EncodeSpreadsheetString(input.GetInputText())),
                    input.NativeNumberFormatId is { } format ? new XAttribute("numFmtId", format) : null,
                    input.Deleted ? new XAttribute("deleted", 1) : null, input.Undone ? new XAttribute("undone", 1) : null))));
        }
        return group;
    }

    private static void PatchWorksheetScenarios(XElement sheet, WorksheetScenarioSet? state)
    {
        var previous = Child(sheet, "scenarios");
        var replacement = WriteWorksheetScenarios(sheet.Name.Namespace, state);
        if (previous is not null)
        {
            if (replacement is null) previous.Remove();
            else previous.ReplaceWith(replacement);
        }
        else if (replacement is not null)
            InsertWorksheetStructureElement(sheet, replacement);
    }

    private static void PatchScenarioIdentities(XElement map, int sheet, WorksheetScenarioSet? state)
    {
        var prefix = $"scenario:{sheet}:";
        map.Elements(Id + "object").Where(item => Attr(item, "key")?.StartsWith(prefix, StringComparison.Ordinal) == true).Remove();
        if (state is null) return;
        for (int index = 0; index < state.Items.Length; index++)
            map.Add(new XElement(Id + "object", new XAttribute("key", ScenarioKey(sheet, index)), new XAttribute("id", state.Items[index].Id)));
    }

    internal static void PreviewScenarioValues(IEnumerable<Worksheet> sheets, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (sheets.SelectMany(sheet => sheet.ScenarioSet?.Items ?? []).SelectMany(scenario => scenario.Inputs)
            .Any(input => WorksheetScenarioInput.Parse(input.GetInputText()) != input.Value))
            notices.Add(Loss("XLS-SCENARIO-VALUES", "方案输入值", "Excel 会将数字或布尔字样的方案输入文本转为相应类型，并将空文本视为空白。JWORK 保留输入值的原始类型。"));
    }
}
