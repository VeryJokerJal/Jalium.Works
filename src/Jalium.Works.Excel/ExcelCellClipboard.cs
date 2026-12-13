using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>A cell paste prepared against one destination revision.</summary>
public sealed class WorksheetCellPastePreview
{
    internal WorksheetCellPastePreview(DocumentSnapshot snapshot, Guid sheetId, Guid operationId, CellRange range,
        int writtenCells, EditBatch edit)
        => (Snapshot, SheetId, OperationId, Range, WrittenCells, Edit) = (snapshot, sheetId, operationId, range, writtenCells, edit);

    internal DocumentSnapshot Snapshot { get; }
    internal Guid OperationId { get; }
    internal EditBatch Edit { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public long Revision => Snapshot.Revision;
    public Guid SheetId { get; }
    public CellRange Range { get; }
    public int WrittenCells { get; }
    public ImmutableArray<WorksheetPastedName> ImportedNames { get; init; } = [];
    public int ConvertedDateCells { get; init; }
}

public static partial class ExcelSdk
{
    /// <summary>Captures the selected cells at one revision, omitting hidden rows and columns by default.</summary>
    public static WorksheetCellClipboard CopyCells(WorksSession session, Guid sheetId, CellRange selection,
        bool visibleOnly = true, long? revision = null)
    {
        var calculation = ReadCalculation(session, revision);
        return CopyCells(SheetForOutline(calculation.SourceWorkbook, sheetId), selection, calculation, visibleOnly);
    }

    internal static WorksheetCellClipboard CopyCells(Worksheet sheet, CellRange selection, WorkbookCalculation calculation, bool visibleOnly = true)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        if (!selection.Start.IsValid || !selection.End.IsValid) throw new ArgumentOutOfRangeException(nameof(selection));
        var visibleRows = visibleOnly ? calculation.GetRowVisibility(sheet.Id) : WorksheetRowVisibility.All;
        var visibleColumns = visibleOnly ? calculation.GetColumnVisibility(sheet.Id) : WorksheetColumnVisibility.All;
        if (!visibleRows.IsComplete) throw new InvalidOperationException("无法计算筛选后的可见选区。");
        int firstRow = visibleRows.CountBefore(selection.Top), firstColumn = visibleColumns.CountBefore(selection.Left);
        int rowCount = visibleRows.CountBefore(selection.Bottom + 1) - firstRow;
        int columnCount = visibleColumns.CountBefore(selection.Right + 1) - firstColumn;
        if (rowCount == 0 || columnCount == 0) throw new InvalidOperationException("选区没有可复制的单元格。");
        if ((long)rowCount * columnCount > WorksheetCellClipboard.MaximumCells)
            throw new InvalidDataException("一次最多可复制 20,000 个单元格。");
        ImmutableArray<int> rows = [.. Enumerable.Range(firstRow, rowCount).Select(visibleRows.RowAt)];
        ImmutableArray<int> columns = [.. Enumerable.Range(firstColumn, columnCount).Select(visibleColumns.ColumnAt)];
        var bounds = new CellRange(new(rows[0], columns[0]), new(rows[^1], columns[^1]));
        var merges = sheet.Merges.Where(merge => WorksheetCellClipboard.ContainsWhole(merge.Range, rows, columns)).ToImmutableArray();
        var spills = calculation.Spills(sheet.Id).Where(spill => !spill.IsBlocked && spill.Range is { Count: > 1 } range &&
            WorksheetCellClipboard.ContainsWhole(range, rows, columns) && WorksheetProtectionPolicy.CanShowFormula(sheet, spill.Anchor))
            .ToDictionary(spill => spill.Anchor, spill => spill.Range!.Value);
        var rules = sheet.ConditionalFormats.Where(rule => rule.Areas.Any(area => area.Intersects(bounds))).ToImmutableArray();
        var cells = ImmutableArray.CreateBuilder<WorksheetClipboardCell>(rowCount * columnCount);
        foreach (int row in rows)
        foreach (int column in columns)
        {
            var address = new CellAddress(row, column);
            var source = sheet.Cells.GetValueOrDefault(address);
            var baseStyle = source?.Style?.NamedStyle is null ? source?.Style : calculation.BaseCellStyle(sheet.Id, address);
            var style = CopyStyle(baseStyle, null);
            if (sheet.MergeAt(address) is { } merge && merge.Anchor != address)
            {
                cells.Add(new(style is null ? null : new Cell("", Style: style), FormulaValue.Blank));
                continue;
            }
            var calculated = calculation.Inspect(sheet.Id, address).DisplayValue;
            var cell = new WorksheetClipboardCell(source is null ? null : source with { Style = style }, calculated);
            var spill = calculation.SpillAt(sheet.Id, address);
            bool copySpill = spill is { IsBlocked: false } && spills.ContainsKey(spill.Anchor);
            bool partialSpill = spill is { IsBlocked: false, Range.Count: > 1 } && !copySpill &&
                (address != spill.Anchor || rowCount != 1 || columnCount != 1);
            if (sheet.ArrayFormulaAt(address) is not null || !WorksheetProtectionPolicy.CanShowFormula(sheet, address) || partialSpill ||
                !copySpill && (source is null or { Input.Length: 0 }))
                cell = cell with { Source = cell.Materialize(style) };
            cells.Add(cell);
        }
        var selectedCells = cells.MoveToImmutable();
        var packet = new WorksheetCellClipboard(rows, columns, selectedCells, merges, rules,
            [.. spills.Values.OrderBy(range => range.Start)], calculation.DateSystem)
        {
            SourceWorkbookId = calculation.WorkbookId, SourceFontTheme = calculation.FontTheme,
            SourceCellPalette = calculation.CellPalette, SourceSheetName = sheet.Name,
            DefinedNames = WorksheetClipboardNames.Capture(calculation.SourceWorkbook, sheet, selectedCells, rules)
        };
        packet.Validate();
        return packet;
    }

    public static WorksheetCellPastePreview PreviewPasteCells(WorksSession session, Guid sheetId, CellAddress destination,
        WorksheetCellClipboard source, WorksheetCellPasteOptions options = default, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteCells(session.GetSnapshot(revision), sheetId, destination, source, options);
    }

    /// <summary>Applies the cell edit, merge layout and conditional formatting in one undoable command.</summary>
    public static EditResult PasteCells(WorksSession session, WorksheetCellPastePreview preview)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, preview.OperationId, "excel.cells.paste", [preview.Edit]));
    }

    internal static WorksheetCellPastePreview PreviewPasteCells(DocumentSnapshot snapshot, Guid sheetId, CellAddress destination,
        WorksheetCellClipboard source, WorksheetCellPasteOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate();
        if (!Enum.IsDefined(options.Mode)) throw new ArgumentOutOfRangeException(nameof(options));
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("粘贴目标需要是工作簿。", nameof(snapshot));
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        var sheet = SheetForOutline(workbook, sheetId);
        var map = WorksheetClipboardMap.Create(workbook, sheetId, destination, source, options);
        return PlanWorksheetCellPaste(snapshot, sheet, map, source, options);
    }

    private static WorksheetCellPastePreview PlanWorksheetCellPaste(DocumentSnapshot snapshot, Worksheet sheet,
        WorksheetClipboardMap map, WorksheetCellClipboard source, WorksheetCellPasteOptions options, bool grouped = false)
    {
        var workbook = WorksheetManagement.Workbook(snapshot.Document);
        var sheetId = sheet.Id;
        var edits = ImmutableArray.CreateBuilder<DocumentEdit>();
        var operationId = Guid.NewGuid();
        bool copyFormats = options.Mode is WorksheetCellPasteMode.All or WorksheetCellPasteMode.Formats;
        bool convertDates = !options.PreserveDateSerials && source.DateSystem != workbook.DateSystem;
        int convertedDates = 0;
        var newMerges = copyFormats ? PrepareMerges(sheet, source, map, edits) : [];
        var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        var flattened = FlattenedSpills(source, map, options);
        var names = new WorksheetClipboardNames(workbook, sheet, source, grouped);
        for (int row = 0; row < source.Rows.Length; row++)
        for (int column = 0; column < source.Columns.Length; column++)
        {
            var cell = source.At(row, column);
            if (options.SkipBlanks && cell.IsBlank) continue;
            var address = map.DestinationAt(row, column);
            var origin = new CellAddress(source.Rows[row], source.Columns[column]);
            var previous = sheet.Cells.GetValueOrDefault(address);
            var style = copyFormats ? CopyStyle(StyleAtDestination(cell.Source?.Style, source, workbook), previous?.Style) : previous?.Style;
            bool pasteValue = options.Mode == WorksheetCellPasteMode.Values || flattened.Contains(origin);
            Cell? result;
            if (options.Mode == WorksheetCellPasteMode.Formats)
                result = WithStyle(previous, style);
            else if (convertDates && (pasteValue || cell.Source is not { IsFormula: true }) &&
                WorksheetNumberFormatting.UsesCalendarDate(cell.Calculated, cell.Source?.Style))
            {
                if (!WorkbookCalendar.TryConvertSerial(cell.Calculated.Number, source.DateSystem, workbook.DateSystem, out double date))
                    throw WorksSdk.Error("EXCEL_PASTE_DATE_RANGE", source.SourceSheetName is { } name ? $"{name}!{origin}" : origin.ToString(),
                        $"源单元格 {origin} 的日期无法在目标日期系统中表示。可在选择性粘贴中勾选「保留源日期序列值」。",
                        "保留源日期序列值，或调整日期后重试。");
                result = FormulaValue.Numeric(date).ToCell(style);
                convertedDates++;
            }
            else if (pasteValue)
                result = cell.Materialize(style);
            else
            {
                result = CopyInput(cell.Source, style, map, origin, address, names);
                if (result?.RichText is { } rich)
                    result = result with { RichText = !copyFormats ? null :
                        source.SourceWorkbookId == workbook.Id ? rich : CopyForeignCharacters(rich, source) };
            }
            if (result != previous) changes.Add(address, result);
        }
        if (changes.Count != 0) edits.Add(new SetCells(sheetId, changes.ToImmutable()));
        foreach (var merge in newMerges) edits.Add(new SetWorksheetMerge(sheetId, merge));
        if (copyFormats) AddConditionalRules(sheet, source, map, edits, operationId, names);
        return new(snapshot, sheetId, operationId, map.Bounds, changes.Count, new EditBatch([.. names.Edits, .. edits]))
        {
            ImportedNames = names.Changes,
            ConvertedDateCells = convertedDates
        };
    }

    private static Cell? WithStyle(Cell? cell, CellStyle? style)
    {
        if (cell is null || cell.Input.Length == 0 && cell.ValueKind == CellValueKind.Auto)
            return style is null ? null : new Cell("", Style: style);
        return cell with { Style = style };
    }

    private static Cell? CopyInput(Cell? cell, CellStyle? style, WorksheetClipboardMap map, CellAddress origin,
        CellAddress destination, WorksheetClipboardNames names) =>
        cell is { IsFormula: true }
            ? cell with { Input = names.Rewrite(map.Relocate(cell.Input, origin, destination)), Style = style, ImportedCache = null, ImportedCacheKind = null }
            : WithStyle(cell, style);

    private static CellStyle? StyleAtDestination(CellStyle? source, WorksheetCellClipboard clipboard, WorkbookDocument workbook)
    {
        if (source is null) return null;
        if (clipboard.SourceWorkbookId != workbook.Id) return CopyForeignFont(source, clipboard);
        if (source.NamedStyle is not { } named) return source;
        return WorksheetNamedStyles.Find(workbook, named.Name) is { } loaded
            ? WorksheetNamedStyles.Resolve(source, loaded) : source with { NamedStyle = null };
    }

    private static CellStyle? CopyStyle(CellStyle? source, CellStyle? destination)
    {
        var link = source?.NamedStyle;
        if (link is not null) link = link with { Inherited = link.Inherited & ~WorksheetStyleParts.Protection };
        var style = (source ?? new CellStyle()) with
        {
            Locked = destination?.Locked, HiddenFormula = destination?.HiddenFormula == true, NamedStyle = link
        };
        return style == new CellStyle() ? null : style;
    }

    private static CellStyle CopyForeignFont(CellStyle source, WorksheetCellClipboard clipboard)
    {
        var font = source.FontDetails;
        if (font is null) return source with { NamedStyle = null };
        var theme = clipboard.SourceFontTheme ?? WorkbookFontTheme.Default;
        string? family = theme.Resolve(font.Theme, font.ThemeScript) ?? source.FontFamily;
        var color = font.Color is { } reference && reference is not { Source: WorksheetColorSource.Automatic, Tint: 0 }
            ? (clipboard.SourceCellPalette ?? WorkbookCellPalette.Default).Resolve(reference) : source.Color;
        var direct = font with { Theme = WorksheetThemeFontRole.None, ThemeScript = null,
            Color = font.Color is { Source: WorksheetColorSource.Automatic, Tint: 0 } ? font.Color : null };
        return source with { NamedStyle = null, FontFamily = family, Color = color, FontDetails = direct.IsDefault ? null : direct };
    }

    private static WorksheetRichText CopyForeignCharacters(WorksheetRichText text, WorksheetCellClipboard clipboard)
    {
        var theme = clipboard.SourceFontTheme ?? WorkbookFontTheme.Default;
        var colors = clipboard.SourceCellPalette ?? WorkbookCellPalette.Default;
        return WorksheetRichText.Join(text.Runs.Select(run =>
        {
            if (run.Style is not { } style) return run;
            return run with { Style = style with
            {
                FontFamily = style.Theme is { } role ? theme.Resolve(role) ?? style.FontFamily : style.FontFamily,
                Theme = style.Theme is null ? null : WorksheetThemeFontRole.None,
                Color = style.Color is { Source: not WorksheetColorSource.Automatic } color
                    ? new(WorksheetColorSource.Rgb, colors.Resolve(color)) : style.Color
            } };
        }));
    }

    private static HashSet<CellAddress> FlattenedSpills(WorksheetCellClipboard source, WorksheetClipboardMap map,
        WorksheetCellPasteOptions options)
    {
        var flattened = new HashSet<CellAddress>();
        if (options.Mode is WorksheetCellPasteMode.Values or WorksheetCellPasteMode.Formats) return flattened;
        foreach (var range in source.CompleteSpills)
        {
            if (!options.Transpose && map.Project(range).Length == 1) continue;
            for (int row = range.Top; row <= range.Bottom; row++)
            for (int column = range.Left; column <= range.Right; column++) flattened.Add(new(row, column));
        }
        return flattened;
    }

    private static ImmutableArray<WorksheetMerge> PrepareMerges(Worksheet sheet, WorksheetCellClipboard source, WorksheetClipboardMap map,
        ImmutableArray<DocumentEdit>.Builder edits)
    {
        var wanted = new HashSet<CellRange>();
        foreach (var merge in source.Merges)
        {
            var areas = map.Project(merge.Range);
            if (areas.Length != 1) throw new WorksheetMergeException(merge.Range, "合并区域需要连续的目标行列。请选择其他位置。");
            wanted.Add(areas[0]);
        }
        int removed = 0;
        foreach (var merge in sheet.Merges)
        {
            if (!map.Overlaps(merge.Range) || wanted.Remove(merge.Range)) continue;
            if (map.Bounds.Count == 1 && map.Bounds.Start == merge.Anchor) continue;
            if (!map.Contains(merge.Range))
                throw new WorksheetMergeException(merge.Range, "目标选区只能覆盖完整的合并区域。请选择其他位置。");
            edits.Add(new DeleteWorksheetMerge(sheet.Id, merge.Id));
            removed++;
        }
        if (sheet.Merges.Length - removed + wanted.Count > WorksheetMerges.MaximumMerges)
            throw new InvalidDataException("粘贴后的合并区域超出工作表预算。");
        return [.. wanted.OrderBy(range => range.Start).Select(range => new WorksheetMerge(Guid.NewGuid(), range))];
    }

    private static void AddConditionalRules(Worksheet sheet, WorksheetCellClipboard source, WorksheetClipboardMap map,
        ImmutableArray<DocumentEdit>.Builder edits, Guid operationId, WorksheetClipboardNames names)
    {
        if (source.ConditionalFormats.IsEmpty && sheet.ConditionalFormats.IsEmpty) return;
        var rules = ImmutableArray.CreateBuilder<WorksheetConditionalFormat>();
        foreach (var rule in source.ConditionalFormats)
        {
            var areas = map.ProjectRule(rule.Areas);
            if (areas.IsEmpty) continue;
            var copied = rule.Condition is FormulaCondition condition
                ? rule with { Condition = condition with { Formula = names.Rewrite(condition.Formula) } } : rule;
            if (copied.Condition is FormulaCondition && map.HasGaps)
            {
                foreach (var area in areas) AddRule(copied, [area], $":{area.Start}");
            }
            else AddRule(copied, areas, "");
        }
        foreach (var rule in sheet.ConditionalFormats)
        {
            if (!rule.Areas.Any(map.Overlaps)) { rules.Add(rule); continue; }
            var remainingAreas = ImmutableArray.CreateBuilder<CellRange>();
            foreach (var original in rule.Areas)
            {
                ImmutableArray<CellRange> remaining = [original];
                foreach (var removed in map.CoveredAreas(original))
                {
                    remaining = [.. remaining.SelectMany(area => CopyWorksheetConditionalFormats.Except(area, removed))];
                    if (remaining.Length > WorksheetConditionalFormats.MaximumAreas) break;
                }
                remainingAreas.AddRange(remaining);
                if (remainingAreas.Count > WorksheetConditionalFormats.MaximumAreas)
                    throw new InvalidDataException("粘贴会把目标条件格式拆分成过多区域。请选择连续区域或仅粘贴内容。");
            }
            if (remainingAreas.Count != 0) rules.Add(CopyWorksheetConditionalFormats.Reanchor(rule, remainingAreas.ToImmutable()));
        }
        var updated = rules.ToImmutable();
        if (updated.SequenceEqual(sheet.ConditionalFormats)) return;
        WorksheetConditionalFormats.Validate(updated);
        edits.Add(new SetWorksheetConditionalFormats(sheet.Id, updated));

        void AddRule(WorksheetConditionalFormat rule, ImmutableArray<CellRange> areas, string suffix)
        {
            if (rules.Count == WorksheetConditionalFormats.MaximumRules)
                throw new InvalidDataException("粘贴后的条件格式超出规则数量。请选择连续目标或仅粘贴内容。");
            var id = StableIds.From(operationId.ToString("N"), $"conditional:{rule.Id:N}{suffix}");
            if (rule.Condition is not FormulaCondition formula || !map.Transpose && !map.HasGaps)
            {
                rules.Add(CopyWorksheetConditionalFormats.Reanchor(rule, areas) with { Id = id });
                return;
            }
            var original = new CellAddress(rule.Areas[0].Top, rule.Areas[0].Left);
            var origin = map.OriginAt(areas[0].Start);
            string input = WorkbookReferences.Relocate(formula.Formula, origin.Row - original.Row, origin.Column - original.Column);
            var condition = formula with { Formula = map.Relocate(input, origin, areas[0].Start) };
            rules.Add(rule with { Id = id, Areas = areas, Condition = condition });
        }
    }
}
