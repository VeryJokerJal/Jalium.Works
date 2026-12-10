using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

// Present only on editing copies with a known address history. An ordinary
// imported or legacy workbook has no evidence about preceding coordinates.
internal sealed record WorkbookCoordinateHistory(Guid Revision, ImmutableArray<WorkbookCoordinateStep> Steps)
{
    private const int MaximumSteps = 128;
    private const int MaximumSortMoves = 65_536;

    internal static WorkbookDocument Initialize(WorkbookDocument book, string sha256)
    {
        if (book.Coordinates is not null) return book;
        Span<byte> input = stackalloc byte[48];
        book.Id.TryWriteBytes(input);
        Convert.FromHexString(sha256).CopyTo(input[16..]);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(input, digest);
        return book with { Coordinates = new(new Guid(digest[..16]), []) };
    }

    internal static WorkbookDocument Axis(WorkbookDocument before, WorkbookDocument after, Worksheet sheet,
        WorksheetStructureChange change) =>
        Append(before, after, new WorkbookAxisChange(sheet.Id, sheet.Name, change.Axis, change.Index, change.Count,
            change.Insert, change.InsertBefore));

    internal static WorkbookDocument Sort(WorkbookDocument before, WorkbookDocument after, Guid sheet,
        CellRange range, Dictionary<int, int> moves, bool columns)
    {
        if (before.Coordinates is null || moves.Count == 0) return after;
        WorkbookCoordinateEdit change = moves.Count > MaximumSortMoves
            ? new WorkbookSortBoundary(sheet, range) : new WorkbookRangeSort(sheet, range, columns,
                [.. moves.OrderBy(pair => pair.Key).Select(pair => new WorkbookSortPosition(pair.Key, pair.Value))]);
        return Append(before, after, change);
    }

    internal static WorkbookDocument Untracked(WorkbookDocument before, WorkbookDocument after) =>
        ReferenceEquals(before, after) ? after : Append(before, after, new WorkbookUnknownCoordinates());

    internal static WorkbookDocument AfterCommand(WorkbookDocument before, WorkbookDocument after, DocumentEdit edit)
    {
        if (before.Coordinates is null || ReferenceEquals(before, after) ||
            after.Coordinates?.Revision != before.Coordinates.Revision ||
            edit is SetCells or SetWorkbookCells or FillRange or RenameWorksheet or DeleteWorksheet or RenameWorkbookName ||
            WorkbookCellEdits.Between(before, after) is not null)
            return after;

        var original = before.Sheets.ToDictionary(sheet => sheet.Id);
        return after.Sheets.Any(sheet => original.TryGetValue(sheet.Id, out var prior) && !ReferenceEquals(prior.Cells, sheet.Cells))
            ? Untracked(before, after) : after;
    }

    private static WorkbookDocument Append(WorkbookDocument before, WorkbookDocument after, WorkbookCoordinateEdit edit)
    {
        if (before.Coordinates is not { } history) return after;
        var id = Guid.NewGuid();
        var latest = history.Steps.Add(new(history.Revision, id, edit));
        int first = latest.Length;
        int moves = 0;
        while (first > 0 && latest.Length - first < MaximumSteps)
        {
            moves += SortMoves(latest[first - 1]);
            if (moves > MaximumSortMoves) break;
            first--;
        }
        return after with { Coordinates = new(id, latest[first..]) };
    }

    internal static bool TryBetween(WorkbookDocument before, WorkbookDocument after,
        out ImmutableArray<WorkbookCoordinateStep> steps)
    {
        steps = [];
        if (before.Id != after.Id || before.Coordinates is not { } previous || after.Coordinates is not { } current)
            return false;
        if (previous.Revision == current.Revision) return true;
        for (int index = 0; index < current.Steps.Length; index++)
        {
            if (current.Steps[index].Previous != previous.Revision) continue;
            steps = current.Steps[index..];
            return true;
        }
        return false;
    }

    internal static void Validate(WorkbookCoordinateHistory history)
    {
        if (history.Revision == Guid.Empty || history.Steps.IsDefault || history.Steps.Length > MaximumSteps)
            throw InvalidHistory();
        var revisions = new HashSet<Guid> { history.Revision };
        Guid expected = history.Revision;
        int moves = 0;
        for (int index = history.Steps.Length - 1; index >= 0; index--)
        {
            var step = history.Steps[index];
            if (step is null || step.Revision != expected || step.Previous == Guid.Empty || !revisions.Add(step.Previous))
                throw InvalidHistory();
            expected = step.Previous;
            moves += SortMoves(step);
            if (moves > MaximumSortMoves || !Valid(step.Edit)) throw InvalidHistory();
        }
    }

    private static int SortMoves(WorkbookCoordinateStep step) =>
        step.Edit is WorkbookRangeSort { Moves.IsDefault: false } sort ? sort.Moves.Length : 0;

    private static bool Valid(WorkbookCoordinateEdit edit) => edit switch
    {
        WorkbookUnknownCoordinates => true,
        WorkbookAxisChange axis => axis.SheetId != Guid.Empty && !string.IsNullOrWhiteSpace(axis.Name) &&
            Enum.IsDefined(axis.Axis) && ValidAxis(axis),
        WorkbookSortBoundary sort => sort.SheetId != Guid.Empty && sort.Range.Start.IsValid && sort.Range.End.IsValid,
        WorkbookRangeSort sort => ValidSort(sort),
        _ => false
    };

    private static bool ValidAxis(WorkbookAxisChange axis)
    {
        int limit = axis.Axis == WorksheetAxis.Row ? CellAddress.RowCount : CellAddress.ColumnCount;
        return axis.Index >= 0 && axis.Index < limit && axis.Count >= 1 && axis.Count <= limit - axis.Index &&
            (axis.InsertBefore is not { } destination || !axis.Insert && destination >= 0 && destination <= limit);
    }

    private static bool ValidSort(WorkbookRangeSort sort)
    {
        if (sort.SheetId == Guid.Empty || !sort.Range.Start.IsValid || !sort.Range.End.IsValid || sort.Moves.IsDefaultOrEmpty)
            return false;
        int first = sort.Columns ? sort.Range.Left : sort.Range.Top;
        int last = sort.Columns ? sort.Range.Right : sort.Range.Bottom;
        var origins = new HashSet<int>();
        var destinations = new HashSet<int>();
        int previous = first - 1;
        foreach (var (origin, destination) in sort.Moves)
        {
            if (origin <= previous || origin > last || destination < first || destination > last ||
                !destinations.Add(destination) || origin == destination)
                return false;
            origins.Add(origin);
            previous = origin;
        }
        return origins.SetEquals(destinations);
    }

    private static InvalidDataException InvalidHistory() => new("工作簿行列变更记录无效。");
}

internal sealed record WorkbookCoordinateStep(Guid Previous, Guid Revision, WorkbookCoordinateEdit Edit);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(WorkbookAxisChange), "axis")]
[JsonDerivedType(typeof(WorkbookRangeSort), "sort")]
[JsonDerivedType(typeof(WorkbookSortBoundary), "sort-boundary")]
[JsonDerivedType(typeof(WorkbookUnknownCoordinates), "unknown")]
internal abstract record WorkbookCoordinateEdit;

internal sealed record WorkbookAxisChange(Guid SheetId, string Name, WorksheetAxis Axis, int Index, int Count,
    bool Insert, int? InsertBefore) : WorkbookCoordinateEdit
{
    internal WorksheetStructureChange Structure => new(Axis, Index, Count, Insert, InsertBefore);
}

internal sealed record WorkbookSortBoundary(Guid SheetId, CellRange Range) : WorkbookCoordinateEdit;
internal sealed record WorkbookUnknownCoordinates : WorkbookCoordinateEdit;
internal readonly record struct WorkbookSortPosition(int Origin, int Destination);

internal sealed record WorkbookRangeSort(Guid SheetId, CellRange Range, bool Columns,
    ImmutableArray<WorkbookSortPosition> Moves) : WorkbookCoordinateEdit
{
    internal CellAddress Translate(CellAddress address)
    {
        int coordinate = Columns ? address.Column : address.Row;
        int low = 0, high = Moves.Length - 1;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            var (before, after) = Moves[middle];
            if (coordinate == before)
                return Columns ? new(address.Row, after) : new(after, address.Column);
            if (coordinate < before) high = middle - 1;
            else low = middle + 1;
        }
        return address;
    }
}
