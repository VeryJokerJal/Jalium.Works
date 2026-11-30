using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookSharedFormulaGroup(uint Index, CellAddress Anchor, CellRange Range, string NativeFormula,
    ImmutableArray<CellAddress> Members)
{
    internal string At(CellAddress address) =>
        WorkbookReferences.Relocate("=" + NativeFormula, address.Row - Anchor.Row, address.Column - Anchor.Column)[1..];
}

internal readonly record struct SharedFormulaAnchorPatch(uint Index, string Formula, CellRange? Range);

internal sealed record WorksheetSharedFormulas(
    ImmutableDictionary<uint, WorkbookSharedFormulaGroup> Groups, ImmutableDictionary<CellAddress, uint> Members)
{
    internal static WorksheetSharedFormulas Empty { get; } = new(
        ImmutableDictionary<uint, WorkbookSharedFormulaGroup>.Empty, ImmutableDictionary<CellAddress, uint>.Empty);

    internal static WorksheetSharedFormulas Create(IEnumerable<WorkbookSharedFormulaGroup> groups)
    {
        var index = ImmutableDictionary.CreateBuilder<uint, WorkbookSharedFormulaGroup>();
        var members = ImmutableDictionary.CreateBuilder<CellAddress, uint>();
        foreach (var group in groups)
        {
            index.Add(group.Index, group);
            foreach (var address in group.Members) members.Add(address, group.Index);
        }
        return new(index.ToImmutable(), members.ToImmutable());
    }

}

internal sealed record WorkbookStructuralSharedPatch(WorksheetSharedFormulas Layout,
    ImmutableHashSet<uint> Expanded, ImmutableDictionary<CellAddress, SharedFormulaAnchorPatch> Anchors)
{
    internal static WorkbookStructuralSharedPatch? ForChanges(Worksheet before, Worksheet after,
        WorksheetSharedFormulas source, ImmutableArray<WorkbookStructureOperation> operations)
    {
        if (source.Groups.IsEmpty) return null;
        var kept = new List<WorkbookSharedFormulaGroup>(source.Groups.Count);
        var expanded = ImmutableHashSet.CreateBuilder<uint>();
        var anchors = ImmutableDictionary.CreateBuilder<CellAddress, SharedFormulaAnchorPatch>();
        foreach (var group in source.Groups.Values)
        {
            if (Project(group) is not { } projected)
            {
                expanded.Add(group.Index);
                continue;
            }
            kept.Add(projected);
            if (projected != group) anchors.Add(projected.Anchor, new(projected.Index, projected.NativeFormula, projected.Range));
        }
        return expanded.Count == 0 && anchors.Count == 0 ? null :
            new(WorksheetSharedFormulas.Create(kept), expanded.ToImmutable(), anchors.ToImmutable());

        WorkbookSharedFormulaGroup? Project(WorkbookSharedFormulaGroup group)
        {
            var range = group.Range;
            foreach (var operation in operations)
            {
                if (operation is WorkbookAxisEdit(var sheet, var change) && sheet == before.Id)
                {
                    int first = change.Coordinate(range.Start), last = change.Coordinate(range.End);
                    if (change.MoveCoordinate(first) is not { } start || change.MoveCoordinate(last) is not { } end ||
                        last - first != end - start || change.Reorder is { } move && !move.IsTranslation(first, last))
                        return null;
                    range = new(change.At(range.Start, start), change.At(range.End, end));
                }
                else if (operation is WorkbookRegionEdit(var region) &&
                    (region.SourceId == before.Id && region.Source.Intersects(range) ||
                     region.DestinationId == before.Id && region.Destination.Intersects(range)))
                {
                    if (!region.SameSheet || !WorksheetRangeTranslation.Contains(region.Source, range)) return null;
                    range = region.AtDestination(range);
                }
            }

            if (range == group.Range && group.Members.All(address =>
                before.Cells.GetValueOrDefault(address)?.Input == after.Cells.GetValueOrDefault(address)?.Input))
                return group;
            int rows = range.Top - group.Range.Top, columns = range.Left - group.Range.Left;
            var master = Translate(group.Anchor);
            if (after.Cells.GetValueOrDefault(master) is not { IsFormula: true } cell) return null;
            var relocate = WorkbookReferences.PrepareSharedFormula(cell.Input);
            foreach (var original in group.Members)
            {
                var address = Translate(original);
                if (after.Cells.GetValueOrDefault(address) is not { IsFormula: true } follower ||
                    follower.Input != relocate(address.Row - master.Row, address.Column - master.Column))
                    return null;
            }
            string expression = cell.Input == before.Cells[group.Anchor].Input ? group.NativeFormula :
                WorkbookReferences.FutureFunctions(cell.Input[1..], toOpenXml: true);
            return group with { Anchor = master, Range = range, NativeFormula = expression,
                Members = rows == 0 && columns == 0 ? group.Members : [.. group.Members.Select(Translate)] };

            CellAddress Translate(CellAddress address) => new(address.Row + rows, address.Column + columns);
        }
    }
}

internal sealed record WorkbookSharedFormulaPatch(WorksheetSharedFormulas Layout,
    ImmutableDictionary<CellAddress, SharedFormulaAnchorPatch> Anchors)
{
    internal static WorkbookSharedFormulaPatch? ForChanges(WorksheetSharedFormulas source, ImmutableArray<WorkbookCellPatch> changes)
    {
        if (source.Groups.IsEmpty) return null;
        var edited = changes.Where(item => item.Content && source.Members.ContainsKey(item.Address))
            .Select(item => item.Address).ToHashSet();
        if (edited.Count == 0) return null;
        var changed = edited.Select(address => source.Members[address]).ToHashSet();
        var groups = source.Groups.ToBuilder();
        var anchors = ImmutableDictionary.CreateBuilder<CellAddress, SharedFormulaAnchorPatch>();
        foreach (uint index in changed)
        {
            var group = groups[index];
            var remaining = group.Members.Where(address => !edited.Contains(address)).ToImmutableArray();
            if (remaining.IsEmpty)
            {
                groups.Remove(index);
                continue;
            }
            if (!edited.Contains(group.Anchor))
            {
                groups[index] = group with { Members = remaining };
                continue;
            }
            var anchor = remaining[0];
            string expression = group.At(anchor);
            var relocation = WorkbookReferences.PrepareSharedFormula("=" + expression);
            var original = WorkbookReferences.PrepareSharedFormula("=" + group.NativeFormula);
            if (remaining.Length == 1 || remaining.Any(address =>
                relocation(address.Row - anchor.Row, address.Column - anchor.Column) !=
                original(address.Row - group.Anchor.Row, address.Column - group.Anchor.Column)))
            {
                groups.Remove(index);
                foreach (var address in remaining)
                    anchors.Add(address, new(index, original(address.Row - group.Anchor.Row, address.Column - group.Anchor.Column)[1..], null));
                continue;
            }
            var range = new CellRange(new(remaining.Min(cell => cell.Row), remaining.Min(cell => cell.Column)),
                new(remaining.Max(cell => cell.Row), remaining.Max(cell => cell.Column)));
            groups[index] = group with { Anchor = anchor, Range = range, NativeFormula = expression, Members = remaining };
            anchors.Add(anchor, new(index, expression, range));
        }
        return new(WorksheetSharedFormulas.Create(groups.Values), anchors.ToImmutable());
    }
}
