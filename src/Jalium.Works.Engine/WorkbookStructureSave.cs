using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorksheetStructureSource(int LastRow, int LastColumn, int LastDrawingRow, int LastDrawingColumn,
    string? DrawingPart, ImmutableArray<string> ChartParts, ImmutableDictionary<Guid, string> Tables, CompatibilityNotice? GridBlock)
{
    internal int? DrawingAppendOrder { get; init; }
}

internal sealed record WorkbookStructureSave(ImmutableArray<WorkbookStructureOperation> Operations, WorkbookDocument Baseline,
    WorkbookPackageLayout Layout, bool UpdateCaches, ImmutableDictionary<Guid, WorkbookStructuralSharedPatch> SharedFormulas)
{
    internal static WorkbookStructureSave? ForChanges(WorkbookDocument original, WorkbookDocument current, WorkbookPackageLayout source,
        WorkbookWorksheetRename? rename, WorkbookWorksheetRemoval? removal,
        out WorkbookWorksheetSave? tail, out CompatibilityNotice? blocked)
    {
        tail = null;
        blocked = null;
        var baseline = WorkbookCellEdits.StructuralBase(current) ?? current;
        var lineage = WorkbookStructureEdits.Between(original, baseline);
        var operations = lineage.Where(operation => operation is not WorkbookSheetRename).ToImmutableArray();
        if (operations.IsEmpty)
        {
            if (!lineage.IsEmpty) return null;
            var savedBase = WorkbookCellEdits.StructuralBase(original) ?? original;
            if (!ReferenceEquals(baseline, savedBase) && WorkbookStructureEdits.HasCoordinateEdits(baseline) ||
                WorkbookStructureEdits.Between(current, savedBase).Any(operation => operation is not WorkbookSheetRename))
                blocked = BlockGrid("工作簿", "无法从当前源文件连续重放结构编辑。");
            return null;
        }
        if (removal is not null)
        {
            if (operations.OfType<WorkbookRegionEdit>().Any(region =>
                    removal.Removed.Contains(region.Map.SourceId) != removal.Removed.Contains(region.Map.DestinationId)))
            {
                blocked = WorkbookWorksheetRemoval.Blocked("工作簿", "区域移动跨越待删除的工作表，需要单独保留移动后的原生内容。");
                return null;
            }
            operations = [.. operations.Where(operation => operation switch
            {
                WorkbookAxisEdit axis => !removal.Removed.Contains(axis.Sheet),
                WorkbookRegionEdit region => !removal.Removed.Contains(region.Map.SourceId),
                _ => true
            })];
            if (operations.IsEmpty) return null;
            baseline = removal.Project(baseline);
            original = removal.Baseline;
            source = removal.Layout;
        }
        if (rename is not null)
        {
            original = rename.Baseline;
            source = rename.Layout;
            var names = original.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
            operations = operations.Select(operation => operation is WorkbookRegionEdit region
                ? new WorkbookRegionEdit(region.Map with
                {
                    SourceName = names.GetValueOrDefault(region.Map.SourceId, region.Map.SourceName),
                    DestinationName = names.GetValueOrDefault(region.Map.DestinationId, region.Map.DestinationName)
                }) : operation).ToImmutableArray();
        }

        blocked = source.StructureReferenceBlock;
        if (blocked is not null) return null;
        if (!source.CanPreserveIdentity || !source.CanChangeFormulas || source.Worksheets.Count != original.Sheets.Length ||
            !baseline.Sheets.Select(sheet => sheet.Id).ToHashSet().SetEquals(source.Worksheets.Keys))
        {
            blocked = BlockReference("工作簿", "源文件的计算链或对象标识无法随结构编辑安全更新。");
            return null;
        }
        if (original.Sheets.Any(sheet => sheet.Cells.Values.Any(cell => cell.IsFormula &&
            !WorkbookReferences.CanRemapNativeStructureFormula(cell.Input))))
        {
            blocked = BlockReference("工作簿", "源单元格包含三维区域或多个工作表端点的引用。");
            return null;
        }

        var sheets = source.Worksheets.ToBuilder();
        foreach (var operation in operations)
        {
            if (operation is WorkbookRegionEdit region)
            {
                blocked = RemapRegion(region.Map, sheets);
                if (blocked is not null) return null;
                continue;
            }
            var (sheetId, change) = (WorkbookAxisEdit)operation;
            var sheet = sheets[sheetId];
            var native = sheet.Structure;
            string location = original.Sheets.First(item => item.Id == sheetId).Name;
            blocked = native.GridBlock;
            if (blocked is not null) return null;
            if (!sheet.OrderedCoordinates || change.Axis == WorksheetAxis.Column && !sheet.OrderedColumnRanges)
            {
                blocked = BlockGrid(location, "源行列的坐标无效或重叠。");
                return null;
            }
            if (sheet.ProtectedCells.Any(address => change.MoveCoordinate(change.Coordinate(address)) != change.Coordinate(address)))
            {
                blocked = BlockGrid(location, "选中的结构编辑会移动带有扩展数据的原生单元格。");
                return null;
            }
            bool rows = change.Axis == WorksheetAxis.Row;
            int last = rows ? native.LastRow : native.LastColumn;
            int lastDrawing = rows ? native.LastDrawingRow : native.LastDrawingColumn;
            if (change.Insert && (last >= 0 && change.MoveCoordinate(last) is null ||
                lastDrawing >= 0 && change.MoveCoordinate(lastDrawing) is null))
            {
                blocked = BlockGrid(location, "插入会将源格式记录或绘图锚点推到工作表边界之外。");
                return null;
            }

            int next = LastCoordinate(last);
            int nextDrawing = lastDrawing < 0 ? -1 : change.Reorder is not null ? LastCoordinate(lastDrawing) :
                change.MoveCoordinate(lastDrawing) ?? change.Index;
            native = rows ? native with { LastRow = next, LastDrawingRow = nextDrawing }
                : native with { LastColumn = next, LastDrawingColumn = nextDrawing };
            sheets[sheetId] = sheet with
            {
                RichTextCells = Remap(sheet.RichTextCells),
                UnsupportedRichTextCells = Remap(sheet.UnsupportedRichTextCells),
                Structure = native
            };

            int LastCoordinate(int maximum)
            {
                if (maximum < 0) return -1;
                if (change.Reorder is { } move) return move.MapAreas(0, maximum).Max(area => area.Last);
                return change.MoveCoordinate(maximum) ?? (change.Index - 1);
            }

            ImmutableHashSet<CellAddress> Remap(ImmutableHashSet<CellAddress> addresses)
            {
                if (addresses.IsEmpty) return addresses;
                var result = ImmutableHashSet.CreateBuilder<CellAddress>();
                foreach (var address in addresses)
                    if (change.MoveCoordinate(change.Coordinate(address)) is { } position)
                        result.Add(change.At(address, position));
                return result.ToImmutable();
            }
        }

        var tableParts = source.Worksheets.Values.SelectMany(sheet => sheet.Structure.Tables).ToDictionary();
        var shared = ImmutableDictionary.CreateBuilder<Guid, WorkbookStructuralSharedPatch>();
        for (int index = 0; index < baseline.Sheets.Length; index++)
        {
            var worksheet = baseline.Sheets[index];
            var sourceSheet = sheets[worksheet.Id];
            var parts = worksheet.Tables.ToImmutableDictionary(table => table.Id, table => tableParts[table.Id]);
            if (WorkbookStructuralSharedPatch.ForChanges(original.Sheets[index], worksheet, sourceSheet.SharedFormulas, operations) is { } patch)
            {
                sourceSheet = sourceSheet with { SharedFormulas = patch.Layout };
                shared.Add(worksheet.Id, patch);
            }
            sheets[worksheet.Id] = sourceSheet with { Structure = sourceSheet.Structure with { Tables = parts } };
        }
        int formulaCount = baseline.Sheets.Sum(sheet => sheet.Cells.Values.Count(cell => cell.IsFormula));
        var layout = source with { Worksheets = sheets.ToImmutable(), FormulaCount = formulaCount };
        if (!ReferenceEquals(baseline, current))
        {
            tail = WorkbookWorksheetSave.ForChanges(baseline, current, layout, out blocked);
            if (tail is null)
            {
                blocked ??= BlockGrid("工作簿", "行列编辑后的内容无法与源结构一同更新。");
                return null;
            }
        }

        bool updateCaches = formulaCount > 0 && formulaCount <= 20_000 && current.CalculationMode != WorkbookCalculationMode.Manual &&
            !source.HostCalculation && current.ExternalLinks.IsEmpty;
        return new(operations, baseline, layout, updateCaches, shared.ToImmutable());
    }

    private static CompatibilityNotice? RemapRegion(WorksheetRangeTranslation map,
        ImmutableDictionary<Guid, WorksheetPackageLayout>.Builder sheets)
    {
        var source = sheets[map.SourceId];
        var target = sheets[map.DestinationId];
        if ((source.Structure.GridBlock ?? target.Structure.GridBlock) is { } blocked) return blocked;
        if (source.ProtectedCells.Any(map.Source.Contains) || target.ProtectedCells.Any(map.Destination.Contains))
            return BlockGrid(map.SourceName, "移动区域涉及含扩展数据的原生单元格。");
        var (sourceRich, targetRich) = MoveAddresses(source.RichTextCells, target.RichTextCells);
        var (sourceUnsupported, targetUnsupported) = MoveAddresses(source.UnsupportedRichTextCells, target.UnsupportedRichTextCells);
        sheets[map.SourceId] = source with { RichTextCells = sourceRich, UnsupportedRichTextCells = sourceUnsupported };
        sheets[map.DestinationId] = target with
        {
            RichTextCells = targetRich, UnsupportedRichTextCells = targetUnsupported,
            Structure = target.Structure with
            {
                LastRow = Math.Max(target.Structure.LastRow, map.Destination.Bottom),
                LastColumn = Math.Max(target.Structure.LastColumn, map.Destination.Right)
            }
        };
        return null;

        (ImmutableHashSet<CellAddress> Source, ImmutableHashSet<CellAddress> Target) MoveAddresses(
            ImmutableHashSet<CellAddress> from, ImmutableHashSet<CellAddress> to)
        {
            var retained = from.Where(address => !map.Source.Contains(address)).ToImmutableHashSet();
            var destination = (map.SameSheet ? retained : to).Where(address => !map.Destination.Contains(address))
                .Concat(from.Where(map.Source.Contains).Select(map.AtDestination)).ToImmutableHashSet();
            return (retained, destination);
        }
    }

    internal static CompatibilityNotice BlockReference(string location, string reason)
        => new("XLS-PACKAGE-STRUCTURE-REFERENCES", location, CompatibilityImpact.PotentialLoss,
            reason + " 结构编辑需要另存副本，源文件随原件保留。");

    internal static CompatibilityNotice BlockGrid(string location, string reason)
        => new("XLS-PACKAGE-STRUCTURE-GRID", location, CompatibilityImpact.PotentialLoss,
            reason + " 结构编辑需要另存副本，源文件随原件保留。");
}
