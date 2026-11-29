using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Moves a contiguous set of rows or columns before a zero-based boundary in the original worksheet.</summary>
public sealed record MoveWorksheetAxis(Guid SheetId, WorksheetAxis Axis, int Index, int Count, int InsertBefore) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
        => new WorksheetStructureChange(Axis, Index, Count, Insert: false, InsertBefore: InsertBefore).Apply(document, SheetId);
}

internal readonly record struct WorksheetAxisMove(int Index, int Count, int InsertBefore)
{
    private int End => Index + Count;
    private bool IsForward => InsertBefore > End;
    private int StartAffected => Math.Min(Index, InsertBefore);
    private int Split => IsForward ? End : Index;
    private int EndAffected => Math.Max(End, InsertBefore);

    internal bool IsIdentity => InsertBefore >= Index && InsertBefore <= End;

    internal int Map(int coordinate)
    {
        if (coordinate < StartAffected || coordinate >= EndAffected || IsIdentity) return coordinate;
        return coordinate < Split ? coordinate + EndAffected - Split : coordinate - (Split - StartAffected);
    }

    internal int Unmap(int coordinate)
    {
        if (coordinate < StartAffected || coordinate >= EndAffected || IsIdentity) return coordinate;
        int split = StartAffected + EndAffected - Split;
        return coordinate < split ? coordinate + Split - StartAffected : coordinate - (EndAffected - Split);
    }

    // A reference range follows Excel's insert-cut rules at the cut edges. Exact coverage,
    // such as a conditional-format area, follows the individual cells instead.
    internal (int First, int Last) MapReference(int first, int last)
    {
        int low = Math.Min(first, last), high = Math.Max(first, last);
        int start = Map(low), end = Map(high);
        if (IsForward && low >= Index && low < End && high >= End)
        {
            if (high < InsertBefore || low == Index) start = Index;
        }
        else if (!IsForward && low < Index && high >= Index && high < End)
        {
            if (low >= InsertBefore || high == End - 1) end = End - 1;
        }
        return first <= last ? (start, end) : (end, start);
    }

    internal bool IsTranslation(int first, int last)
    {
        if (IsIdentity) return true;
        int low = Math.Min(first, last), high = Math.Max(first, last);
        return low < StartAffected ? high < StartAffected :
            low < Split ? high < Split : low >= EndAffected || high < EndAffected;
    }

    internal ImmutableArray<(int First, int Last)> MapAreas(int first, int last)
    {
        if (IsTranslation(first, last)) return [(Map(first), Map(last))];
        var areas = ImmutableArray.CreateBuilder<(int First, int Last)>(4);
        Add(first, StartAffected - 1, 0);
        Add(Split, EndAffected - 1, StartAffected - Split);
        Add(StartAffected, Split - 1, EndAffected - Split);
        Add(EndAffected, last, 0);
        return areas.ToImmutable();

        void Add(int from, int to, int offset)
        {
            int start = Math.Max(first, from), end = Math.Min(last, to);
            if (start > end) return;
            start += offset;
            end += offset;
            if (areas.Count != 0 && areas[^1].Last + 1 == start)
                areas[^1] = (areas[^1].First, end);
            else areas.Add((start, end));
        }
    }
}
