using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookWorksheetCopySave(WorkbookWorksheetCopy Copy, Worksheet Baseline, WorksheetCopySource Source,
    int SourceIndex, int Index, string? SourceTabColor, ImmutableDictionary<string, string> Parts, ImmutableArray<WorkbookDefinedName> Definitions,
    ImmutableDictionary<string, Guid> Identities, Func<string, string> Rewrite)
{
    internal static CompatibilityNotice Notice { get; } = new("XLS-PACKAGE-WORKSHEET-COPY", "工作表副本",
        CompatibilityImpact.Information, "保存将在原包写入独立的工作表、关联部件和局部名称。");

    internal static CompatibilityNotice Blocked(string sheet, string detail) =>
        new("XLS-PACKAGE-WORKSHEET-COPY-DEPENDENCY", sheet, CompatibilityImpact.PotentialLoss, detail);

    internal static Worksheet? Project(WorkbookWorksheetCopy copy, Worksheet native, Worksheet target,
        IReadOnlyDictionary<Guid, string> currentNames, out Func<string, string> rewrite, out ImmutableArray<WorkbookDefinedName> definitions)
    {
        var creationNames = copy.SheetNames.Add(copy.Copy.Id, copy.Copy.Name);
        var toCreation = currentNames.Where(item => creationNames.TryGetValue(item.Key, out var name) && item.Value != name)
            .ToDictionary(item => item.Value, item => creationNames[item.Key], StringComparer.OrdinalIgnoreCase);
        var toCurrent = creationNames.Where(item => currentNames.TryGetValue(item.Key, out var name) && item.Value != name)
            .ToDictionary(item => item.Value, item => currentNames[item.Key], StringComparer.OrdinalIgnoreCase);
        string CreationReferences(string formula) => WorkbookReferences.RenameSheetQualifiers(formula, toCreation.GetValueOrDefault);
        string CurrentReferences(string formula) => WorkbookReferences.RenameSheetQualifiers(formula, toCurrent.GetValueOrDefault);
        rewrite = formula => CurrentReferences(copy.References.Rewrite(CreationReferences(formula)));
        definitions = [.. copy.Definitions.Select(definition =>
        {
            string formula = CurrentReferences(definition.Formula);
            return formula == definition.Formula ? definition : definition with { Formula = formula };
        })];

        var source = WorkbookWorksheetRename.MatchCollections(WorkbookReferences.RewriteWorksheetFormulas(native, CreationReferences), copy.Source);
        var draft = copy.Source;
        if (source with
        {
            Name = draft.Name, Cells = draft.Cells, Visibility = draft.Visibility, TabColor = draft.TabColor,
            FrozenPane = draft.FrozenPane, SplitView = draft.SplitView, Viewport = draft.Viewport, ChartSheetView = draft.ChartSheetView,
            RightToLeft = draft.RightToLeft, RowHeights = draft.RowHeights, AutomaticRowHeights = draft.AutomaticRowHeights,
            ColumnWidths = draft.ColumnWidths, ManuallyHiddenRows = draft.ManuallyHiddenRows,
            ManuallyHiddenColumns = draft.ManuallyHiddenColumns, PrintSettings = draft.PrintSettings
        } != draft) return null;

        var template = copy.Copy with
        {
            Cells = source.Cells == draft.Cells ? copy.Copy.Cells : WorkbookReferences.RewriteCellFormulas(source.Cells, copy.References.Rewrite),
            Visibility = target.Visibility, TabColor = target.TabColor, FrozenPane = target.FrozenPane, SplitView = target.SplitView,
            Viewport = target.Viewport, ChartSheetView = target.ChartSheetView, RightToLeft = target.RightToLeft,
            RowHeights = native.RowHeights, AutomaticRowHeights = native.AutomaticRowHeights, ColumnWidths = native.ColumnWidths,
            ManuallyHiddenRows = native.ManuallyHiddenRows, ManuallyHiddenColumns = native.ManuallyHiddenColumns,
            PrintSettings = native.PrintSettings
        };
        var projected = WorkbookWorksheetRename.MatchCollections(
            WorkbookReferences.RewriteWorksheetFormulas(template, CurrentReferences) with { Name = target.Name }, target);
        return projected == target ? target : projected;
    }

    internal WorksheetPackageLayout Relocate(WorksheetPackageLayout native)
    {
        var structure = native.Structure;
        var tablePaths = Copy.Names.Where(change => change.Kind == WorksheetCopyNameKind.Table &&
                structure.Tables.ContainsKey(change.OriginalId))
            .ToImmutableDictionary(change => change.CopyId, change => Parts[structure.Tables[change.OriginalId]]);
        var shared = native.SharedFormulas;
        return native with
        {
            Part = Parts[native.Part],
            SharedFormulas = shared with
            {
                Groups = shared.Groups.ToImmutableDictionary(pair => pair.Key, pair =>
                    pair.Value with { NativeFormula = Rewrite(pair.Value.NativeFormula) })
            },
            Structure = structure with
            {
                DrawingPart = structure.DrawingPart is { } drawing ? Parts.GetValueOrDefault(drawing) : null,
                ChartParts = [.. structure.ChartParts.Where(Parts.ContainsKey).Select(part => Parts[part])],
                Tables = tablePaths
            }
        };
    }

    internal static ImmutableDictionary<string, Guid> CopyIdentities(WorkbookWorksheetCopy copy, int from, int to,
        IReadOnlyDictionary<string, Guid> source)
    {
        var result = ImmutableDictionary.CreateBuilder<string, Guid>(StringComparer.Ordinal);
        result[$"sheet:{to}"] = copy.Copy.Id;
        foreach (var (key, value) in source)
        {
            if (!WorkbookWorksheetTabsEdit.TryOrdinal(key, out _, out int end, out int index) || index != from) continue;
            var kind = key[..key.IndexOf(':')];
            if (kind == "sheet")
            {
                if (end == key.Length) continue;
                var label = key[(end + 1)..].Split(':');
                kind = label[0] switch
                {
                    "chart" when label.Length == 4 && label[2] == "series" &&
                        source.TryGetValue(key[..key.LastIndexOf(":series:", StringComparison.Ordinal)], out var chart) =>
                        "series:" + chart.ToString("N"),
                    "drawing" when label is ["drawing", "passthrough", _] => "nativeDrawing",
                    "conditional" => "condition",
                    _ => label[0]
                };
            }
            if (kind == "cse") kind = "array";
            string destination = WorkbookWorksheetTabsEdit.ReindexKey(key, from, to);
            result[destination] = copy.CopyIdentity(kind, value);
        }
        return result.ToImmutable();
    }
}
