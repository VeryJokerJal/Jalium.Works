namespace Jalium.Works.Engine;

public readonly record struct WorksheetSearchProgress(int ScannedCells, int TotalCells);
public readonly record struct WorksheetSearchResult(long Revision, Guid SheetId, CellAddress? Address, int MatchCount);

public static class WorksheetSearch
{
    /// <summary>Finds the next visible match in populated cells, wrapping to the first match.</summary>
    public static WorksheetSearchResult FindNext(DocumentSnapshot snapshot, Guid sheetId, string query,
        CellAddress after, IProgress<WorksheetSearchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrEmpty(query);
        if (!after.IsValid) throw new ArgumentOutOfRangeException(nameof(after));
        if (snapshot.Document is not WorkbookDocument workbook || workbook.Sheets.FirstOrDefault(sheet => sheet.Id == sheetId) is not { } sheet)
            throw new ArgumentException("当前文档不包含指定的工作表。", nameof(sheetId));

        cancellationToken.ThrowIfCancellationRequested();
        int total = sheet.Cells.Count;
        progress?.Report(new(0, total));
        cancellationToken.ThrowIfCancellationRequested();
        var calculation = new WorkbookCalculation(workbook);
        var visibility = calculation.GetRowVisibility(sheetId, cancellationToken);
        CellAddress? first = null, next = null;
        int scanned = 0, count = 0;
        foreach (var (address, cell) in sheet.Cells)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (visibility.IsVisible(address.Row) && Matches(address, cell))
            {
                count++;
                if (first is null || address.CompareTo(first.Value) < 0) first = address;
                if (address.CompareTo(after) > 0 && (next is null || address.CompareTo(next.Value) < 0)) next = address;
            }
            scanned++;
            if (progress is not null && scanned % 8_192 == 0 && scanned < total)
                progress.Report(new(scanned, total));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (total != 0) progress?.Report(new(total, total));
        return new(snapshot.Revision, sheetId, next ?? first, count);

        bool Matches(CellAddress address, Cell cell)
        {
            if (cell.Input.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            bool formatted = cell.IsFormula || cell.Style is { NumberFormatCode: not null } or { BuiltInNumberFormatId: not null } ||
                cell.Style?.NumberFormat is CellNumberFormat.Date or CellNumberFormat.Time or CellNumberFormat.DateTime;
            return formatted && calculation.Inspect(sheetId, address).DisplayValue.Display(cell.Style, culture: null, calculation.DateSystem)
                .Contains(query, StringComparison.OrdinalIgnoreCase);
        }
    }
}
