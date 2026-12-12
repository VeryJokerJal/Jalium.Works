using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorksheetSelectionCriterion
{
    Constants, Formulas, Blanks, Errors, VisibleCells, Annotations, DataValidation, ConditionalFormatting,
    LastUsedCell, CurrentRegion, CurrentArray
}

public sealed record WorksheetLocation(Guid SheetId, WorksheetSelection Selection);

/// <summary>Statistics over the union of a selection. Counts refer to cells and numeric statistics use numeric results only.</summary>
public sealed record WorksheetSelectionSummary(long CellCount, long IncludedCells, long Count, long NumberCount, long ErrorCount,
    double? Sum, double? Average, double? Minimum, double? Maximum, bool UsesCachedValues);

public sealed partial class WorkbookCalculation
{
    public WorksheetSelectionSummary SummarizeSelection(Guid sheetId, WorksheetSelection selection, bool includeHidden = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var sheet = NavigationSheet(sheetId);
        var rows = includeHidden ? WorksheetRowVisibility.All : CompleteRows(sheetId);
        var columns = includeHidden ? WorksheetColumnVisibility.All : GetColumnVisibility(sheetId);
        long nonempty = 0, numbers = 0, errors = 0;
        double minimum = double.PositiveInfinity, maximum = double.NegativeInfinity;
        double scale = 0, sum = 0, correction = 0;
        bool cached = false;
        foreach (var address in SelectionAddresses(sheet, selection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!rows.IsVisible(address.Row) || !columns.IsVisible(address.Column)) continue;
            var inspected = Inspect(sheetId, address);
            var value = inspected.DisplayValue;
            cached |= inspected.ImportedStaleValue.HasValue;
            if (value.Kind == FormulaValueKind.Blank) continue;
            nonempty++;
            if (value.Kind == FormulaValueKind.Error) errors++;
            if (value.Kind != FormulaValueKind.Number) continue;

            numbers++;
            double number = value.Number;
            minimum = Math.Min(minimum, number);
            maximum = Math.Max(maximum, number);
            double magnitude = Math.Abs(number);
            if (magnitude > scale)
            {
                sum *= scale / magnitude;
                correction *= scale / magnitude;
                scale = magnitude;
            }
            if (scale == 0) continue;
            double normalized = number / scale;
            double combined = sum + normalized;
            correction += Math.Abs(sum) >= Math.Abs(normalized)
                ? (sum - combined) + normalized : (normalized - combined) + sum;
            sum = combined;
        }
        double total = (sum + correction) * scale;
        return new(selection.CellCount, selection.VisibleCount(rows, columns), nonempty, numbers, errors,
            numbers > 0 && double.IsFinite(total) ? total : null, numbers > 0 ? ((sum + correction) / numbers) * scale : null,
            numbers > 0 ? minimum : null, numbers > 0 ? maximum : null, cached);
    }

    public WorksheetLocation LocateWorksheetSelection(Guid contextSheetId, string address) =>
        LocateWorksheetSelection(contextSheetId, address, default);

    public WorksheetLocation LocateWorksheetSelection(Guid contextSheetId, string address, CellAddress anchor)
        => LocateWorksheetSelection(contextSheetId, address, anchor, WorkbookReferenceStyle.A1);

    public WorksheetLocation LocateWorksheetSelection(Guid contextSheetId, string address, CellAddress anchor, WorkbookReferenceStyle referenceStyle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (address.Length > 32_767) throw new ArgumentException("名称框地址过长。", nameof(address));
        if (!anchor.IsValid) throw new ArgumentOutOfRangeException(nameof(anchor));
        if (!Enum.IsDefined(referenceStyle)) throw new ArgumentOutOfRangeException(nameof(referenceStyle));
        if (referenceStyle == WorkbookReferenceStyle.R1C1)
        {
            if (!WorkbookReferences.TryFromR1C1("=" + address, anchor, out var canonical))
                throw new ArgumentException("请输入 R1C1 地址、行列范围或区域名称。", nameof(address));
            address = canonical[1..];
        }
        var active = NavigationSheet(contextSheetId);
        Worksheet? destination = null;
        var ranges = ImmutableArray.CreateBuilder<CellRange>();
        foreach (var entry in SplitSelectionAddress(address))
        {
            var target = destination ?? active;
            string term = entry;
            int bang = term.LastIndexOf('!');
            if (bang >= 0 && term.IndexOf('!') == bang && !term.Contains('('))
            {
                string qualifier = term[..bang].Trim();
                if (qualifier.Length >= 2 && qualifier[0] == '\'' && qualifier[^1] == '\'')
                    qualifier = qualifier[1..^1].Replace("''", "'", StringComparison.Ordinal);
                if (qualifier != WorkbookNames.WorkbookQualifier)
                {
                    if (_names.TryGetValue(qualifier, out var namedSheet))
                    {
                        target = namedSheet;
                        term = term[(bang + 1)..].Trim();
                    }
                    else if (!qualifier.Contains(' ')) throw new ArgumentException($"找不到工作表「{qualifier}」。", nameof(address));
                }
            }
            if (TrySelectionRange(term, out var range))
            {
                Add(target, range);
                continue;
            }
            var reference = ResolveSelectionName(destination ?? active, entry, anchor);
            if (reference is { AreaCount: 0, Value.Text: "#NULL!" })
                throw new ArgumentException("这些区域没有交集。请检查工作表和行列范围。", nameof(address));
            if (reference.AreaCount == 0)
                throw new ArgumentException("请输入单元格、行列范围或引用区域的名称。", nameof(address));
            foreach (var resolved in reference.Areas())
            {
                if (resolved.Sheet is { } name && !_names.TryGetValue(name, out target!))
                    throw new ArgumentException("请输入单元格、行列范围或引用区域的名称。", nameof(address));
                Add(target, resolved.Range);
            }
        }
        return new((destination ?? active).Id, WorksheetSelection.Create(ranges));

        void Add(Worksheet target, CellRange range)
        {
            if (!target.IsVisible || target.IsChartSheet) throw new ArgumentException("请选择可见的数据工作表。", nameof(address));
            if (destination is not null && destination.Id != target.Id)
                throw new ArgumentException("一次请选择同一工作表中的区域。", nameof(address));
            destination = target;
            ranges.Add(range);
        }
    }

    public WorksheetSelection SelectSpecialCells(Guid sheetId, WorksheetSelection selection, CellAddress anchor,
        WorksheetSelectionCriterion criterion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!anchor.IsValid) throw new ArgumentOutOfRangeException(nameof(anchor));
        var sheet = NavigationSheet(sheetId);
        if (criterion == WorksheetSelectionCriterion.LastUsedCell)
        {
            var last = UsedBounds(sheet).End;
            return WorksheetSelection.Single(new(last, last));
        }
        if (criterion == WorksheetSelectionCriterion.CurrentRegion)
            return WorksheetSelection.Single(CurrentRegion(sheet, anchor, cancellationToken));
        if (criterion == WorksheetSelectionCriterion.CurrentArray)
        {
            var array = sheet.ArrayFormulaAt(anchor)?.Range ?? SpillAt(sheetId, anchor)?.Range;
            return array is { } range ? WorksheetSelection.Single(range) : WorksheetSelection.Empty;
        }

        var scope = selection.CellCount > 1 ? selection : WorksheetSelection.Single(UsedBounds(sheet));
        return criterion switch
        {
            WorksheetSelectionCriterion.VisibleCells => FilterVisible(sheet.Id, scope),
            WorksheetSelectionCriterion.Annotations => scope.Intersect(WorksheetSelection.Create(
                sheet.Notes.Keys.Concat(sheet.CommentThreads.Keys).Select(Point))),
            WorksheetSelectionCriterion.DataValidation => scope.Intersect(WorksheetSelection.Create(sheet.Validations.Select(rule => rule.Range))),
            WorksheetSelectionCriterion.ConditionalFormatting => scope.Intersect(WorksheetSelection.Create(sheet.ConditionalFormats.SelectMany(rule => rule.Areas))),
            WorksheetSelectionCriterion.Constants or WorksheetSelectionCriterion.Formulas or WorksheetSelectionCriterion.Blanks or WorksheetSelectionCriterion.Errors =>
                MatchCells(sheet, scope, criterion, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(criterion))
        };
    }

    internal CellAddress LastSelectionCell(Guid sheetId) => UsedBounds(NavigationSheet(sheetId)).End;

    internal CellAddress NavigateDataEdge(Guid sheetId, CellAddress start, WorksheetAxis axis, int direction,
        WorksheetAxisVisibility visibility, int limit)
    {
        var sheet = NavigationSheet(sheetId);
        bool row = axis == WorksheetAxis.Row;
        int Coordinate(CellAddress address) => row ? address.Row : address.Column;
        bool SameLine(CellAddress address) => row ? address.Column == start.Column : address.Row == start.Row;
        int last = visibility.CountBefore(limit) - 1;
        if (last < 0) return start;
        int origin = visibility.CountBefore(Coordinate(start));
        var cells = PlacedAddresses(sheet).Where(address => SameLine(address) && Coordinate(address) < limit &&
                visibility.IsVisible(Coordinate(address)) && IsOccupied(sheet, address))
            .Select(address => visibility.CountBefore(Coordinate(address))).ToHashSet();
        int adjacent = origin + direction;
        int target = origin;
        if (cells.Contains(origin) && cells.Contains(adjacent))
        {
            while (cells.Contains(target + direction)) target += direction;
        }
        else if (direction < 0) target = cells.Where(index => index < origin).DefaultIfEmpty(0).Max();
        else target = cells.Where(index => index > origin).DefaultIfEmpty(last).Min();
        int coordinate = visibility.IndexAt(Math.Clamp(target, 0, last));
        return row ? start with { Row = coordinate } : start with { Column = coordinate };
    }

    private Worksheet NavigationSheet(Guid id) =>
        _sheets.TryGetValue(id, out var sheet) && !sheet.IsChartSheet ? sheet :
            throw new ArgumentException("找不到数据工作表。", nameof(id));

    private WorksheetRowVisibility CompleteRows(Guid sheetId) => GetRowVisibility(sheetId) is { IsComplete: true } rows
        ? rows : throw new InvalidOperationException("筛选计算尚未完成，无法确定可见选区。");

    private NameResolution ResolveSelectionName(Worksheet sheet, string name, CellAddress anchor)
    {
        lock (_gate)
        {
            if (name.Contains('#')) EnsureSpillPlan();
            _remaining = EvaluationBudget;
            try
            {
                return Function.ResolveReferences(new FormulaParser(name).Parse(), new Evaluation(this, sheet, anchor));
            }
            catch (FormulaSyntaxException) { return NameResolution.Error("#NAME?"); }
        }
    }

    private static IEnumerable<string> SplitSelectionAddress(string input)
    {
        int start = 0, bracket = 0, parentheses = 0;
        bool quoted = false, literal = false;
        for (int index = 0; index <= input.Length; index++)
        {
            if (index < input.Length)
            {
                char c = input[index];
                if (c == '\'' && bracket == 0 && !literal) quoted = !quoted;
                if (c == '"' && bracket == 0 && !quoted) literal = !literal;
                if (quoted || literal) continue;
                if (c == '[') bracket++;
                if (c == ']') bracket--;
                if (bracket != 0) continue;
                if (c == '(') parentheses++;
                if (c == ')') parentheses--;
                if (parentheses != 0 || c is not (',' or ';')) continue;
            }
            string piece = input[start..index].Trim();
            if (piece.Length == 0 || quoted || literal || bracket != 0 || parentheses != 0)
                throw new ArgumentException("名称框中包含无法识别的区域。", nameof(input));
            yield return piece;
            start = index + 1;
        }
    }

    private static bool TrySelectionRange(string term, out CellRange range)
    {
        if (WorksheetPrintSettings.TryParseArea(term, out range)) return true;
        if (!term.Contains(':')) return false;
        if (WorksheetPrintSpan.TryParseRows(term, out var rows))
        {
            range = new(new(rows.First, 0), new(rows.Last, CellAddress.ColumnCount - 1));
            return true;
        }
        if (!WorksheetPrintSpan.TryParseColumns(term, out var columns)) return false;
        range = new(new(0, columns.First), new(CellAddress.RowCount - 1, columns.Last));
        return true;
    }

    private IEnumerable<CellAddress> PlacedAddresses(Worksheet sheet) =>
        sheet.Cells.Keys.Union(CalculatedDestinations(sheet.Id));

    private IEnumerable<CellAddress> SelectionAddresses(Worksheet sheet, WorksheetSelection selection) =>
        selection.IsEmpty ? [] :
        selection.CellCount <= 256 || selection.CellCount < sheet.Cells.Count / 4
            ? selection.Addresses()
            : PlacedAddresses(sheet).Where(selection.Contains);

    private bool IsOccupied(Worksheet sheet, CellAddress address) =>
        sheet.Cells.GetValueOrDefault(address) is { Input.Length: > 0 } || IsCalculatedDestination(sheet.Id, address);

    private CellRange UsedBounds(Worksheet sheet)
    {
        int top = CellAddress.RowCount, left = CellAddress.ColumnCount, bottom = 0, right = 0;
        foreach (var address in PlacedAddresses(sheet)) Add(address);
        foreach (var merge in sheet.Merges)
        {
            Add(merge.Range.Start);
            Add(merge.Range.End);
        }
        return top == CellAddress.RowCount ? new(default, default) : new(new(top, left), new(bottom, right));

        void Add(CellAddress address)
        {
            top = Math.Min(top, address.Row);
            bottom = Math.Max(bottom, address.Row);
            left = Math.Min(left, address.Column);
            right = Math.Max(right, address.Column);
        }
    }

    private WorksheetSelection FilterVisible(Guid sheetId, WorksheetSelection scope)
    {
        var rows = CompleteRows(sheetId);
        var columns = GetColumnVisibility(sheetId);
        if (!rows.Hidden.IsEmpty)
            scope = scope.Except(WorksheetSelection.Create(rows.Hidden.Select(row =>
                new CellRange(new(row, 0), new(row, CellAddress.ColumnCount - 1)))));
        if (!columns.Hidden.IsEmpty)
            scope = scope.Except(WorksheetSelection.Create(columns.Hidden.Select(column =>
                new CellRange(new(0, column), new(CellAddress.RowCount - 1, column)))));
        return scope;
    }

    private WorksheetSelection MatchCells(Worksheet sheet, WorksheetSelection scope, WorksheetSelectionCriterion criterion,
        CancellationToken cancellationToken)
    {
        var matches = WorksheetSelection.Create(Matches().Take(DocumentValidation.MaximumCells + 1).OrderBy(range => range.Start));
        return criterion == WorksheetSelectionCriterion.Blanks ? scope.Except(matches) : matches;

        IEnumerable<CellRange> Matches()
        {
            foreach (var address in SelectionAddresses(sheet, scope))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cell = sheet.Cells.GetValueOrDefault(address);
                bool selected = criterion switch
                {
                    WorksheetSelectionCriterion.Formulas => cell?.IsFormula == true,
                    WorksheetSelectionCriterion.Constants => cell is { IsFormula: false, Input.Length: > 0 } &&
                        !IsCalculatedDestination(sheet.Id, address),
                    WorksheetSelectionCriterion.Blanks => IsOccupied(sheet, address),
                    WorksheetSelectionCriterion.Errors => Inspect(sheet.Id, address).DisplayValue.Kind == FormulaValueKind.Error,
                    _ => false
                };
                if (selected) yield return Point(address);
            }
            if (criterion == WorksheetSelectionCriterion.Blanks)
                foreach (var merge in sheet.Merges.Where(merge => scope.Intersects(merge.Range)))
                    yield return merge.Range;
        }
    }

    private CellRange CurrentRegion(Worksheet sheet, CellAddress anchor, CancellationToken cancellationToken)
    {
        var data = PlacedAddresses(sheet).Where(address =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return IsOccupied(sheet, address);
        }).ToArray();
        var rows = data.ToLookup(address => address.Row, address => address.Column);
        var columns = data.ToLookup(address => address.Column, address => address.Row);
        int top = anchor.Row, bottom = top, left = anchor.Column, right = left;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = (top, bottom, left, right);
            if (rows[top - 1].Any(column => column >= left && column <= right)) top--;
            if (rows[bottom + 1].Any(column => column >= left && column <= right)) bottom++;
            if (columns[left - 1].Any(row => row >= top && row <= bottom)) left--;
            if (columns[right + 1].Any(row => row >= top && row <= bottom)) right++;
            if (before == (top, bottom, left, right)) return new(new(top, left), new(bottom, right));
        }
    }

    private static CellRange Point(CellAddress address) => new(address, address);
}
