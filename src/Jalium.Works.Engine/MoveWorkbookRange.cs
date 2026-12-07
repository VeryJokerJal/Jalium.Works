using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Moves a rectangular selection between two workbook sessions.</summary>
public sealed record MoveWorkbookRange(Guid SourceSheetId, CellRange Source, Guid DestinationSheetId, CellAddress Destination,
    Guid MoveId, bool AllowOverwrite = false)
{
    /// <summary>Checks the two current revisions and reports what the destination area contains.</summary>
    public WorksheetRangeMovePreview Preview(DocumentSession source, DocumentSession destination, long sourceRevision, long destinationRevision)
        => DocumentSession.PreviewWorkbookMove(source, destination, this, sourceRevision, destinationRevision);

    /// <summary>Commits both workbook revisions together. Undo and redo also operate on both workbooks.</summary>
    public WorkbookRangeMoveResult Apply(DocumentSession source, DocumentSession destination, long sourceRevision, long destinationRevision)
        => DocumentSession.ExecuteWorkbookMove(source, destination, this, sourceRevision, destinationRevision);

    internal WorkbookRangeMovePlan Prepare(WorkbookDocument source, WorkbookDocument destination)
    {
        if (!Source.Start.IsValid || !Source.End.IsValid || !Destination.IsValid || Source.Count > 20_000 || MoveId == Guid.Empty)
            throw new InvalidDataException("移动区域无效，或超出 20,000 个单元格预算。");
        var last = new CellAddress(Destination.Row + Source.Bottom - Source.Top, Destination.Column + Source.Right - Source.Left);
        if (!last.IsValid) throw new ArgumentOutOfRangeException(nameof(Destination), "移动区域超出工作表边界。");
        var area = new CellRange(Destination, last);
        var from = source.Sheets[DocumentValidation.IndexOf(source.Sheets, sheet => sheet.Id == SourceSheetId)];
        var to = destination.Sheets[DocumentValidation.IndexOf(destination.Sheets, sheet => sheet.Id == DestinationSheetId)];
        GuardWorkbook(source, from, Source);
        GuardWorkbook(destination, to, area);
        if (source.Sheets.Any(sheet => sheet.PivotTables.Any(pivot => pivot.Definition.Source.SheetId == from.Id &&
                pivot.Definition.Source.Range.Intersects(Source)) ||
            sheet.SparklineGroups.Any(group => group.Members.Any(line => line.SourceSheetId == from.Id && line.Source.Intersects(Source)))))
            throw new InvalidOperationException("剪切区域被透视表或迷你图用作数据来源。请先调整对应的数据区域。");

        int occupied = to.Cells.Count(pair => area.Contains(pair.Key));
        int objects = to.Notes.Keys.Concat(to.CommentThreads.Keys).Count(area.Contains) +
            to.Merges.Count(item => area.Intersects(item.Range)) + to.ArrayFormulas.Count(item => area.Intersects(item.Range)) +
            to.ConditionalFormats.Count(rule => rule.Areas.Any(area.Intersects)) + to.Validations.Count(rule => area.Intersects(rule.Range));
        var movement = new WorksheetRangeTranslation(from.Id, from.Name, Source, to.Id, to.Name, area, AcrossWorkbooks: true);
        return new(this, source, destination, from, to, movement, new(area, occupied, objects));
    }

    private static void GuardWorkbook(WorkbookDocument workbook, Worksheet sheet, CellRange range)
    {
        if (sheet.IsChartSheet) throw new InvalidOperationException("图表工作表不包含可移动的单元格。");
        if (sheet.Protection is not null)
            throw new SpreadsheetProtectionException("取消工作表保护后才能跨工作簿移动单元格。", sheet.Id);
        WorkbookDataTables.GuardRegion(sheet, range);
        WorkbookPivots.GuardDestination(sheet, range);
        if (sheet.Tables.Any(table => table.Range.Intersects(range)) ||
            WorkbookSparklines.Destinations(sheet).Any(range.Contains))
            throw new InvalidOperationException("跨工作簿移动区域不能包含表格或迷你图单元格。");
        foreach (var merge in sheet.Merges)
            if (Cuts(merge.Range)) throw new WorksheetMergeException(merge.Range, "请移动或覆盖完整的合并区域。");
        foreach (var array in sheet.ArrayFormulas)
            if (Cuts(array.Range)) throw new WorksheetArrayEditException(array.Range, "请移动或覆盖完整的固定数组区域。");
        foreach (var spill in new WorkbookCalculation(workbook).Spills(sheet.Id))
            if (!spill.IsBlocked && spill.Range is { } footprint && Cuts(footprint))
                throw new WorksheetSpillEditException(spill.Anchor, spill);

        bool Cuts(CellRange item) => item.Intersects(range) && !WorksheetRangeTranslation.Contains(range, item);
    }
}

public sealed record WorkbookRangeMoveResult(long SourceRevision, long DestinationRevision, bool Changed, WorksheetRangeMovePreview Preview);

internal sealed class WorkbookRangeMovePlan(MoveWorkbookRange command, WorkbookDocument source, WorkbookDocument destination,
    Worksheet from, Worksheet to, WorksheetRangeTranslation map, WorksheetRangeMovePreview preview)
{
    internal WorksheetRangeMovePreview Preview => preview;

    internal (WorkbookDocument Source, WorkbookDocument Destination) Apply(string? sourcePath, string? destinationPath)
    {
        if (preview.RequiresConfirmation && !command.AllowOverwrite) throw new WorksheetRangeOverwriteException(preview);
        var formulas = new WorkbookTransferFormulas(source, destination, sourcePath, destinationPath, map, command.MoveId);
        var nextSource = RewriteWorkbook(source, from, map.Source, receiving: false);
        var nextDestination = RewriteWorkbook(destination, to, map.Destination, receiving: true);
        (nextSource, nextDestination) = formulas.Complete(nextSource, nextDestination);

        return (Track(source, nextSource), Track(destination, nextDestination));

        WorkbookDocument RewriteWorkbook(WorkbookDocument book, Worksheet touched, CellRange area, bool receiving)
        {
            var changed = book.Sheets.Select(sheet => RewriteSheet(sheet, sheet.Id == touched.Id)).ToImmutableArray();
            var names = formulas.RewriteNames(receiving);
            var people = receiving ? ImportPeople(changed) : book.CommentPeople;
            return changed.SequenceEqual(book.Sheets) && names.SequenceEqual(book.DefinedNames) && people == book.CommentPeople
                ? book : book with { Sheets = changed, DefinedNames = names, CommentPeople = people };

            Worksheet RewriteSheet(Worksheet sheet, bool selected)
            {
                string Rewrite(string formula) => formulas.Rewrite(formula, receiving, sheet.Name);
                string Move(string formula) => formulas.Move(formula, from.Name, to.Name);
                var cells = sheet.Cells.ToBuilder();
                foreach (var (address, cell) in sheet.Cells)
                {
                    if (selected && area.Contains(address)) cells.Remove(address);
                    else if (cell.IsFormula)
                    {
                        var formula = Rewrite(cell.Input);
                        if (formula != cell.Input) cells[address] = ClearCache(cell, formula);
                    }
                }
                var notes = sheet.Notes;
                var threads = sheet.CommentThreads;
                var merges = sheet.Merges;
                var arrays = sheet.ArrayFormulas;
                if (selected)
                {
                    notes = RemoveArea(notes, area);
                    threads = RemoveArea(threads, area);
                    merges = [.. merges.Where(item => !item.Range.Intersects(area))];
                    arrays = [.. arrays.Where(item => !item.Range.Intersects(area))];
                    if (receiving)
                    {
                        foreach (var (address, cell) in from.Cells)
                        {
                            if (!map.Source.Contains(address)) continue;
                            var rebased = cell.IsFormula ? ClearCache(cell, Move(cell.Input)) : cell;
                            cells[map.AtDestination(address)] = WorkbookTransferStyle.Materialize(source, destination, rebased);
                        }
                        notes = notes.AddRange(from.Notes.Where(item => map.Source.Contains(item.Key))
                            .Select(item => KeyValuePair.Create(map.AtDestination(item.Key), item.Value)));
                        threads = threads.AddRange(from.CommentThreads.Where(item => map.Source.Contains(item.Key))
                            .Select(item => KeyValuePair.Create(map.AtDestination(item.Key), item.Value)));
                        merges = merges.AddRange(from.Merges.Where(item => map.Source.Intersects(item.Range))
                            .Select(item => item with { Range = map.AtDestination(item.Range) }));
                        arrays = arrays.AddRange(from.ArrayFormulas.Where(item => map.Source.Intersects(item.Range))
                            .Select(item => item with { Range = map.AtDestination(item.Range),
                                ImportedResults = item.ImportedResults.ToImmutableDictionary(pair => map.AtDestination(pair.Key), pair => pair.Value) }));
                    }
                }
                var conditions = ConditionRules(sheet, selected ? area : null, selected && receiving, Rewrite, Move);
                var validations = ValidationRules(sheet, selected ? area : null, selected && receiving, Rewrite, Move);
                var tables = sheet.Tables.Select(table =>
                {
                    var columns = table.Columns.Select(column =>
                    {
                        string? calculated = column.CalculatedFormula is { } formula ? Rewrite(formula) : null;
                        string? totals = column.TotalsFormula is { } sum ? Rewrite(sum) : null;
                        return calculated == column.CalculatedFormula && totals == column.TotalsFormula ? column :
                            column with { CalculatedFormula = calculated, TotalsFormula = totals };
                    }).ToImmutableArray();
                    return columns.SequenceEqual(table.Columns) ? table : table with { Columns = columns };
                }).ToImmutableArray();
                var updated = sheet with
                {
                    Cells = cells.ToImmutable(), Notes = notes, CommentThreads = threads,
                    Merges = KeepOriginal(sheet.Merges, merges), ArrayFormulas = KeepOriginal(sheet.ArrayFormulas, arrays),
                    ConditionalFormats = conditions, Validations = validations, Tables = KeepOriginal(sheet.Tables, tables)
                };
                if (selected && !receiving) updated = WorkbookScenarios.MoveInputs(updated, map);
                return WorkbookCharts.RewriteSources(updated == sheet ? sheet : updated, Rewrite);
            }
        }
    }

    private ImmutableArray<WorksheetConditionalFormat> ConditionRules(Worksheet sheet, CellRange? removed, bool receiving,
        Func<string, string> rewrite, Func<string, string> move)
    {
        var result = ImmutableArray.CreateBuilder<WorksheetConditionalFormat>();
        if (receiving)
            foreach (var rule in from.ConditionalFormats)
            {
                var areas = rule.Areas.Select(area => CopyWorksheetConditionalFormats.Intersection(area, map.Source)).OfType<CellRange>().ToImmutableArray();
                if (areas.IsEmpty) continue;
                var anchored = CopyWorksheetConditionalFormats.Reanchor(rule, areas);
                var condition = WorksheetConditionalFormats.RewriteFormulas(anchored.Condition, move);
                result.Add(anchored with { Id = TransferredId(rule.Id, "format", 0), Condition = condition, Areas = [.. areas.Select(map.AtDestination)] });
            }
        foreach (var rule in sheet.ConditionalFormats)
        {
            var areas = removed is { } area ? rule.Areas.SelectMany(item => CopyWorksheetConditionalFormats.Except(item, area)).ToImmutableArray() : rule.Areas;
            if (areas.IsEmpty) continue;
            var anchored = areas.SequenceEqual(rule.Areas) ? rule : CopyWorksheetConditionalFormats.Reanchor(rule, areas);
            var condition = WorksheetConditionalFormats.RewriteFormulas(anchored.Condition, rewrite);
            result.Add(condition == anchored.Condition ? anchored : anchored with { Condition = condition });
        }
        return KeepOriginal(sheet.ConditionalFormats, result.ToImmutable());
    }

    private ImmutableArray<WorksheetValidation> ValidationRules(Worksheet sheet, CellRange? removed, bool receiving,
        Func<string, string> rewrite, Func<string, string> move)
    {
        var result = ImmutableArray.CreateBuilder<WorksheetValidation>();
        foreach (var rule in sheet.Validations)
        {
            if (removed is not { } area || !area.Intersects(rule.Range))
            {
                result.Add(WorksheetValidationRules.Rewrite(rule, rewrite));
                continue;
            }
            int index = 0;
            foreach (var remaining in CopyWorksheetConditionalFormats.Except(rule.Range, area))
            {
                var part = Reanchor(rule, remaining, rewrite);
                result.Add(index++ == 0 ? part : part with { Id = TransferredId(rule.Id, "validation-part", index) });
            }
        }
        if (receiving)
            foreach (var rule in from.Validations)
                if (CopyWorksheetConditionalFormats.Intersection(rule.Range, map.Source) is { } area)
                    result.Add(Reanchor(rule, area, move) with { Id = TransferredId(rule.Id, "validation", 0), Range = map.AtDestination(area) });

        return KeepOriginal(sheet.Validations, result.ToImmutable());

        static WorksheetValidation Reanchor(WorksheetValidation rule, CellRange area, Func<string, string> relocate)
            => WorksheetValidationRules.Rewrite(rule with { Range = area }, formula =>
                relocate(WorkbookReferences.Relocate(formula, area.Top - rule.Range.Top, area.Left - rule.Range.Left)));
    }

    private ImmutableDictionary<Guid, WorksheetCommentPerson> ImportPeople(ImmutableArray<Worksheet> updated)
    {
        var people = destination.CommentPeople.ToBuilder();
        foreach (var (address, thread) in updated.First(sheet => sheet.Id == to.Id).CommentThreads)
        {
            if (!map.Destination.Contains(address)) continue;
            foreach (var message in thread.Replies.Prepend(thread.Root))
            {
                Add(message.PersonId);
                foreach (var mention in message.Mentions) Add(mention.PersonId);
            }
        }
        return people.ToImmutable();

        void Add(Guid id)
        {
            var person = source.CommentPeople[id];
            if (people.TryGetValue(id, out var existing) && existing != person)
                throw new InvalidOperationException("工作簿已有相同标识的其他批注人员，无法移动该批注。");
            people[id] = person;
        }
    }

    private Guid TransferredId(Guid id, string category, int segment)
        => StableIds.From(command.MoveId.ToString("N"), $"{category}:{id:N}:{segment}");

    private static ImmutableDictionary<CellAddress, T> RemoveArea<T>(ImmutableDictionary<CellAddress, T> dictionary, CellRange area)
        => dictionary.RemoveRange(dictionary.Keys.Where(area.Contains));

    private static ImmutableArray<T> KeepOriginal<T>(ImmutableArray<T> original, ImmutableArray<T> changed)
        => changed.SequenceEqual(original) ? original : changed;

    private static WorkbookDocument Track(WorkbookDocument original, WorkbookDocument next)
        => ReferenceEquals(original, next) ? original : WorkbookCoordinateHistory.Untracked(original, next);

    private static Cell ClearCache(Cell cell, string formula) => cell with { Input = formula, ImportedCache = null, ImportedCacheKind = null };
}
