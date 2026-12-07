using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public readonly record struct WorksheetRangeMovePreview(CellRange Destination, int OverwrittenCells, int OverwrittenObjects)
{
    public bool RequiresConfirmation => OverwrittenCells != 0 || OverwrittenObjects != 0;
}

public sealed class WorksheetRangeOverwriteException(WorksheetRangeMovePreview preview) :
    InvalidOperationException($"移动到 {preview.Destination} 会覆盖 {preview.OverwrittenCells} 个单元格和 {preview.OverwrittenObjects} 个对象。")
{
    public WorksheetRangeMovePreview Preview { get; } = preview;
}

/// <summary>Moves one rectangular selection within a workbook and follows its references in the same transaction.</summary>
public sealed record MoveWorksheetRange(Guid SourceSheetId, CellRange Source, Guid DestinationSheetId, CellAddress Destination,
    Guid MoveId, bool AllowOverwrite = false) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => SourceSheetId == DestinationSheetId ? [SourceSheetId] : [SourceSheetId, DestinationSheetId];

    public WorksheetRangeMovePreview Preview(WorkbookDocument workbook) => Prepare(workbook).Preview;

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? ApplyTo(workbook) : throw new InvalidOperationException("当前文档不是工作簿。");

    internal WorkbookDocument ApplyTo(WorkbookDocument workbook, ICollection<WorksheetValidationIssue>? validation = null)
    {
        var (map, preview, source) = Prepare(workbook);
        if (map.IsIdentity) return workbook;
        if (preview.RequiresConfirmation && !AllowOverwrite) throw new WorksheetRangeOverwriteException(preview);
        var movedTables = source.Tables.Where(table => WorksheetRangeTranslation.Contains(map.Source, table.Range)).ToArray();
        var localNames = map.SameSheet ? null : workbook.DefinedNames.Where(name => name.WorksheetId == map.SourceId)
            .Select(name => name.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var touched = new Dictionary<Guid, ImmutableDictionary<CellAddress, Cell?>>();
        var newSheets = workbook.Sheets.Select(RewriteSheet).ToImmutableArray();
        DocumentValidation.Sheets(newSheets);
        var names = workbook.DefinedNames.Select(definition =>
        {
            string? scope = definition.WorksheetId is { } sheet ? workbook.Sheets.First(item => item.Id == sheet).Name : null;
            string formula = WorkbookReferences.RewriteMove(definition.Formula, map, scope, scope);
            return formula == definition.Formula ? definition : definition with { Formula = formula };
        }).ToImmutableArray();
        var updated = workbook with { Sheets = newSheets, DefinedNames = names.SequenceEqual(workbook.DefinedNames) ? workbook.DefinedNames : names };
        foreach (var sheet in workbook.Sheets)
            if (touched.TryGetValue(sheet.Id, out var changes)) WorksheetValidationRules.CheckEdits(updated, sheet, changes, validation);
        updated = WorkbookCoordinateHistory.Untracked(workbook, updated);
        WorkbookStructureEdits.Record(workbook, updated, new WorkbookRegionEdit(map));
        return updated;

        Worksheet RewriteSheet(Worksheet sheet)
        {
            bool from = sheet.Id == map.SourceId, to = sheet.Id == map.DestinationId;
            var cells = sheet.Cells.ToBuilder();
            foreach (var (address, cell) in sheet.Cells)
            {
                if (!cell.IsFormula || from && map.Source.Contains(address) || to && map.Destination.Contains(address)) continue;
                var adjusted = RewriteCell(cell, sheet.Name, sheet.Name);
                if (adjusted != cell) cells[address] = adjusted;
            }
            var notes = sheet.Notes;
            var threads = sheet.CommentThreads;
            if (from || to)
            {
                var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
                var noteEdits = sheet.Notes.ToBuilder();
                var threadEdits = sheet.CommentThreads.ToBuilder();
                if (from)
                    foreach (var address in WorkbookLegacyArrays.Addresses(map.Source))
                        if (!to || !map.Destination.Contains(address)) Author(address, null, null, null);
                if (to)
                    foreach (var address in WorkbookLegacyArrays.Addresses(map.Destination))
                    {
                        var old = map.AtSource(address);
                        var item = source.Cells.GetValueOrDefault(old);
                        Author(address, item is { IsFormula: true } ? RewriteCell(item, source.Name, sheet.Name) : item,
                            source.Notes.GetValueOrDefault(old), source.CommentThreads.GetValueOrDefault(old));
                    }
                notes = noteEdits.ToImmutable();
                threads = threadEdits.ToImmutable();
                touched[sheet.Id] = changes.ToImmutable();

                void Author(CellAddress address, Cell? cell, WorksheetNote? note, WorksheetCommentThread? thread)
                {
                    if (cell != sheet.Cells.GetValueOrDefault(address)) changes[address] = cell;
                    if (cell is null) cells.Remove(address);
                    else cells[address] = cell;
                    if (note is null) noteEdits.Remove(address);
                    else noteEdits[address] = note;
                    if (thread is null) threadEdits.Remove(address);
                    else threadEdits[address] = thread;
                }
            }

            var merges = Transfer(sheet.Merges, source.Merges, item => item.Range, item => item with { Range = map.AtDestination(item.Range) });
            var arrays = Transfer(sheet.ArrayFormulas, source.ArrayFormulas, item => item.Range, item => item with
            {
                Range = map.AtDestination(item.Range),
                ImportedResults = item.ImportedResults.ToImmutableDictionary(pair => map.AtDestination(pair.Key), pair => pair.Value)
            });
            var conditions = MoveConditions(sheet, source, map, MoveId);
            var rules = sheet.Validations.Select(rule => WorksheetValidationRules.Rewrite(rule, RewriteLocal)).ToImmutableArray();
            var tables = sheet.Tables.Where(table => !from || to || !movedTables.Contains(table))
                .Select(table => from && movedTables.Contains(table) ? MoveTable(table) : RewriteTable(table, sheet.Name, sheet.Name));
            if (to && !from) tables = tables.Concat(movedTables.Select(MoveTable));
            var updatedTables = tables.ToImmutableArray();
            var pivots = sheet.PivotTables.Select(pivot =>
            {
                var old = pivot.Definition.Source;
                if (old.SheetId != map.SourceId || !WorksheetRangeTranslation.Contains(map.Source, old.Range)) return pivot;
                var location = new WorkbookPivotSource(map.DestinationId, map.AtDestination(old.Range));
                return pivot with { Definition = pivot.Definition with { Source = location }, Cache = pivot.Cache with
                { Records = [.. pivot.Cache.Records.Select(record => record with { Row = record.Row + map.RowOffset })] } };
            }).ToImmutableArray();
            var sparklines = MoveSparklines(sheet, source, map, MoveId);
            var next = sheet with { Cells = cells.ToImmutable(), Notes = notes, CommentThreads = threads,
                Merges = merges, ArrayFormulas = arrays, ConditionalFormats = conditions,
                Validations = rules.SequenceEqual(sheet.Validations) ? sheet.Validations : rules,
                PivotTables = pivots.SequenceEqual(sheet.PivotTables) ? sheet.PivotTables : pivots,
                Tables = updatedTables.SequenceEqual(sheet.Tables) ? sheet.Tables : updatedTables, SparklineGroups = sparklines };
            next = WorkbookScenarios.MoveInputs(next, map);
            return WorkbookCharts.RewriteSources(next == sheet ? sheet : next, RewriteLocal);

            string RewriteLocal(string formula) => WorkbookReferences.RewriteMove(formula, map, sheet.Name, sheet.Name);

            WorkbookTable MoveTable(WorkbookTable table)
            {
                var state = table.SortState;
                return RewriteTable(table, source.Name, sheet.Name) with
                {
                    Range = map.AtDestination(table.Range),
                    SortState = state is null ? null : state with
                    {
                        Range = map.AtDestination(state.Range),
                        Keys = [.. state.Keys.Select(key => key with { Column = key.Column + map.ColumnOffset })]
                    }
                };
            }

            WorkbookTable RewriteTable(WorkbookTable table, string before, string after)
            {
                var columns = table.Columns.Select(column => column with
                {
                    CalculatedFormula = Relink(column.CalculatedFormula),
                    TotalsFormula = Relink(column.TotalsFormula)
                }).ToImmutableArray();
                return columns.SequenceEqual(table.Columns) ? table : table with { Columns = columns };

                string? Relink(string? formula) => formula is null ? null :
                    WorkbookReferences.RewriteMove(formula, map, before, after, before == after ? null : localNames);
            }

            ImmutableArray<T> Transfer<T>(ImmutableArray<T> current, ImmutableArray<T> originals, Func<T, CellRange> range, Func<T, T> relocate)
            {
                if (!from && !to) return current;
                var items = current.Where(item => (!from || !range(item).Intersects(map.Source)) && (!to || !range(item).Intersects(map.Destination)));
                var moved = to ? items.Concat(originals.Where(item => WorksheetRangeTranslation.Contains(map.Source, range(item))).Select(relocate)) : items;
                var result = moved.ToImmutableArray();
                return result.SequenceEqual(current) ? current : result;
            }
        }

        Cell RewriteCell(Cell cell, string before, string after)
        {
            string formula = WorkbookReferences.RewriteMove(cell.Input, map, before, after,
                before == after ? null : localNames);
            return formula == cell.Input ? cell : cell with { Input = formula, ImportedCache = null, ImportedCacheKind = null };
        }
    }

    private (WorksheetRangeTranslation Map, WorksheetRangeMovePreview Preview, Worksheet Source) Prepare(WorkbookDocument workbook)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        if (!Source.Start.IsValid || !Source.End.IsValid || !Destination.IsValid || Source.Count > 20_000 || MoveId == Guid.Empty)
            throw new InvalidDataException("移动区域无效，或超出 20,000 个单元格预算。");
        var last = new CellAddress(Destination.Row + Source.Bottom - Source.Top, Destination.Column + Source.Right - Source.Left);
        if (!last.IsValid) throw new ArgumentOutOfRangeException(nameof(Destination), "移动区域超出工作表边界。");
        var source = workbook.Sheets[DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SourceSheetId)];
        var target = workbook.Sheets[DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == DestinationSheetId)];
        var destination = new CellRange(Destination, last);
        var map = new WorksheetRangeTranslation(source.Id, source.Name, Source, target.Id, target.Name, destination);
        if (map.IsIdentity) return (map, new(destination, 0, 0), source);
        WorksheetProtectionPolicy.CheckCommand(workbook, this);
        WorkbookDataTables.GuardRegion(source, Source);
        WorkbookDataTables.GuardRegion(target, destination);
        var moving = source.Tables.Where(table => WorksheetRangeTranslation.Contains(Source, table.Range)).ToArray();
        GuardRegion(source, Source, moveOrigin: true);
        GuardRegion(target, destination, moveOrigin: false);
        var calculation = new WorkbookCalculation(workbook);
        GuardShape(source.Id, Source, moveOrigin: true);
        GuardShape(target.Id, destination, moveOrigin: false);

        int cells = WorkbookLegacyArrays.Addresses(destination).Count(address =>
            (!map.SameSheet || !Source.Contains(address)) && target.Cells.GetValueOrDefault(address) is { Input.Length: > 0 });
        int objects = target.Notes.Keys.Concat(target.CommentThreads.Keys)
            .Count(address => destination.Contains(address) && (!map.SameSheet || !Source.Contains(address))) +
            target.Merges.Count(item => Replaces(item.Range)) + target.ArrayFormulas.Count(item => Replaces(item.Range)) +
            WorkbookSparklines.Destinations(target).Count(address => destination.Contains(address) && (!map.SameSheet || !Source.Contains(address)));
        return (map, new(destination, cells, objects), source);

        bool Replaces(CellRange range) => range.Intersects(destination) && (!map.SameSheet || !WorksheetRangeTranslation.Contains(Source, range));

        void GuardRegion(Worksheet sheet, CellRange range, bool moveOrigin)
        {
            WorkbookPivots.GuardDestination(sheet, range);
            foreach (var table in sheet.Tables)
            {
                if (!table.Range.Intersects(range) || ((moveOrigin || map.SameSheet) && moving.Contains(table))) continue;
                bool touchesBoundary = range.Top <= table.Range.Top || table.HasTotalsRow && range.Bottom >= table.Range.Bottom;
                if (touchesBoundary || !moveOrigin && moving.Any(item => map.AtDestination(item.Range).Intersects(table.Range)))
                    throw new InvalidOperationException("请移动完整表格，并选择不会覆盖其它表格的目标区域。");
            }
        }

        void GuardShape(Guid id, CellRange range, bool moveOrigin)
        {
            var sheet = moveOrigin ? source : target;
            foreach (var merge in sheet.Merges)
                if (Cuts(merge.Range)) throw new WorksheetMergeException(merge.Range, "请移动或覆盖完整的合并区域。");
            foreach (var array in sheet.ArrayFormulas)
                if (Cuts(array.Range)) throw new WorksheetArrayEditException(array.Range, "请移动或覆盖完整的固定数组区域。");
            foreach (var spill in calculation.Spills(id))
                if (!spill.IsBlocked && spill.Range is { } footprint && Cuts(footprint))
                    throw new WorksheetSpillEditException(spill.Anchor, spill);

            bool Cuts(CellRange item) => item.Intersects(range) && !WorksheetRangeTranslation.Contains(range, item) &&
                (moveOrigin || !map.SameSheet || !WorksheetRangeTranslation.Contains(Source, item));
        }
    }

    private static ImmutableArray<WorksheetConditionalFormat> MoveConditions(Worksheet sheet, Worksheet source,
        WorksheetRangeTranslation map, Guid moveId)
    {
        bool from = sheet.Id == map.SourceId, to = sheet.Id == map.DestinationId;
        var result = ImmutableArray.CreateBuilder<WorksheetConditionalFormat>();
        if (to)
            foreach (var rule in source.ConditionalFormats)
            {
                var overlap = rule.Areas.Select(area => CopyWorksheetConditionalFormats.Intersection(area, map.Source)).OfType<CellRange>().ToImmutableArray();
                if (overlap.IsEmpty) continue;
                var reanchored = CopyWorksheetConditionalFormats.Reanchor(rule, overlap);
                var condition = WorksheetConditionalFormats.RewriteFormulas(reanchored.Condition,
                    formula => WorkbookReferences.RewriteMove(formula, map, source.Name, sheet.Name));
                var id = rule.Areas.All(area => WorksheetRangeTranslation.Contains(map.Source, area)) ? rule.Id :
                    StableIds.From(moveId.ToString("N"), $"range:{rule.Id:N}");
                result.Add(reanchored with { Id = id, Condition = condition, Areas = [.. overlap.Select(map.AtDestination)] });
            }
        foreach (var rule in sheet.ConditionalFormats)
        {
            IEnumerable<CellRange> remaining = rule.Areas;
            if (from) remaining = remaining.SelectMany(area => CopyWorksheetConditionalFormats.Except(area, map.Source));
            if (to) remaining = remaining.SelectMany(area => CopyWorksheetConditionalFormats.Except(area, map.Destination));
            var areas = remaining.ToImmutableArray();
            if (areas.IsEmpty) continue;
            var clipped = areas.SequenceEqual(rule.Areas) ? rule : CopyWorksheetConditionalFormats.Reanchor(rule, areas);
            var condition = WorksheetConditionalFormats.RewriteFormulas(clipped.Condition,
                formula => WorkbookReferences.RewriteMove(formula, map, sheet.Name, sheet.Name));
            result.Add(condition == clipped.Condition ? clipped : clipped with { Condition = condition });
        }
        var updated = result.ToImmutable();
        return updated.SequenceEqual(sheet.ConditionalFormats) ? sheet.ConditionalFormats : updated;
    }

    private static ImmutableArray<WorksheetSparklineGroup> MoveSparklines(Worksheet sheet, Worksheet source,
        WorksheetRangeTranslation map, Guid moveId)
    {
        bool from = sheet.Id == map.SourceId, to = sheet.Id == map.DestinationId;
        var groups = ImmutableArray.CreateBuilder<WorksheetSparklineGroup>();
        foreach (var group in sheet.SparklineGroups)
        {
            var members = group.Members.Where(item => (!from || !map.Source.Contains(item.Destination)) &&
                (!to || !map.Destination.Contains(item.Destination))).Select(Relink).ToImmutableArray();
            if (!members.IsEmpty) groups.Add(members.SequenceEqual(group.Members) ? group : group with { Members = members });
        }
        if (to)
            foreach (var group in source.SparklineGroups)
            {
                var moved = group.Members.Where(item => map.Source.Contains(item.Destination))
                    .Select(item => Relink(item) with { Destination = map.AtDestination(item.Destination) }).ToImmutableArray();
                if (moved.IsEmpty) continue;
                var id = moved.Length == group.Members.Length ? group.Id : StableIds.From(moveId.ToString("N"), $"sparkline:{group.Id:N}");
                groups.Add(group with { Id = id, Members = moved });
            }
        var result = groups.ToImmutable();
        return result.SequenceEqual(sheet.SparklineGroups) ? sheet.SparklineGroups : result;

        WorksheetSparkline Relink(WorksheetSparkline sparkline) => sparkline.SourceSheetId == map.SourceId &&
            WorksheetRangeTranslation.Contains(map.Source, sparkline.Source)
            ? sparkline with { Source = map.AtDestination(sparkline.Source), SourceSheetId = map.DestinationId } : sparkline;
    }
}
