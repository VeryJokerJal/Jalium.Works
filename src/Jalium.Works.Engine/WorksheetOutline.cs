using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>A native worksheet outline group, with inclusive zero-based positions.</summary>
public readonly record struct WorksheetOutlineGroup(WorksheetAxis Axis, int First, int Last, int Level, bool Collapsed = false);

public sealed record WorksheetOutline(ImmutableArray<WorksheetOutlineGroup> Groups, bool SummaryBelow = true,
    bool SummaryRight = true, bool ShowSymbols = true)
{
    public static WorksheetOutline Empty { get; } = new([]);
    internal const int MaximumGroups = 2048;
    internal const int MaximumGroupPositions = 250_000;

    public WorksheetOutline Group(WorksheetAxis axis, int first, int last)
    {
        if (Groups.Any(group => group.Axis == axis && group.First == first && group.Last == last))
            throw new ArgumentException("该行列范围已有分组。");
        int level = 1 + Groups.Where(group => group.Axis == axis && group.First <= first && group.Last >= last)
            .Select(group => group.Level).DefaultIfEmpty(0).Max();
        var revised = Groups.Select(group => group.Axis == axis && first <= group.First && last >= group.Last
            ? group with { Level = group.Level + 1 } : group)
            .Append(new WorksheetOutlineGroup(axis, first, last, level));
        return Checked(revised);
    }

    public WorksheetOutline Ungroup(WorksheetOutlineGroup group)
    {
        Find(group);
        return Checked(Groups.Where(candidate => !SameGroup(candidate, group)).Select(candidate =>
            candidate.Axis == group.Axis && candidate.Level > group.Level && candidate.First >= group.First && candidate.Last <= group.Last
                ? candidate with { Level = candidate.Level - 1 } : candidate));
    }

    public WorksheetOutline SetCollapsed(WorksheetOutlineGroup group, bool collapsed)
    {
        int index = Find(group);
        if (Groups[index].Collapsed == collapsed) return this;
        return Checked(Groups.SetItem(index, Groups[index] with { Collapsed = collapsed }));
    }

    private int Find(WorksheetOutlineGroup group)
    {
        for (int i = 0; i < Groups.Length; i++)
            if (SameGroup(Groups[i], group)) return i;
        throw new ArgumentException("当前大纲中没有该分组。", nameof(group));
    }

    private static bool SameGroup(WorksheetOutlineGroup left, WorksheetOutlineGroup right) =>
        left.Axis == right.Axis && left.First == right.First && left.Last == right.Last && left.Level == right.Level;

    /// <summary>Returns the adjacent summary row or column coordinate for a native group.</summary>
    public int SummaryPosition(WorksheetOutlineGroup group) =>
        (group.Axis == WorksheetAxis.Row ? SummaryBelow : SummaryRight) ? group.Last + 1 : group.First - 1;

    private WorksheetOutline Checked(IEnumerable<WorksheetOutlineGroup> groups)
    {
        var outline = this with { Groups = [.. groups.OrderBy(group => group.Axis).ThenBy(group => group.Level).ThenBy(group => group.First)] };
        Validate(outline, []);
        return outline;
    }

    internal WorksheetOutline Rebase(WorksheetStructureChange change)
    {
        if (!Groups.Any(group => group.Axis == change.Axis)) return this;
        var groups = ImmutableArray.CreateBuilder<WorksheetOutlineGroup>();
        foreach (var group in Groups)
        {
            if (group.Axis != change.Axis) groups.Add(group);
            else if (change.Reorder is { } rotation)
                foreach (var (first, last) in rotation.MapAreas(group.First, group.Last))
                    groups.Add(group with { First = first, Last = last });
            else if (change.MoveRange(group.First, group.Last) is { } range)
                groups.Add(group with { First = range.First, Last = range.Last });
        }
        // Removing the row/column separating two adjacent groups joins their native outline segment.
        var joined = ImmutableArray.CreateBuilder<WorksheetOutlineGroup>();
        foreach (var group in groups.OrderBy(group => group.Axis).ThenBy(group => group.Level).ThenBy(group => group.First))
        {
            if (joined.Count > 0 && joined[^1] is var previous && previous.Axis == group.Axis &&
                previous.Level == group.Level && previous.Last + 1 == group.First)
            {
                joined[^1] = previous with { Last = group.Last, Collapsed = previous.Collapsed && group.Collapsed };
            }
            else joined.Add(group);
        }
        var rebased = this with { Groups = joined.ToImmutable() };
        return rebased with { Groups = [.. rebased.Groups.Select(group => group.Collapsed && !rebased.CanCollapse(group)
            ? group with { Collapsed = false } : group)] };
    }

    internal ImmutableArray<int> CollapsedPositions(WorksheetAxis axis) => [.. Groups
        .Where(group => group.Axis == axis && group.Collapsed).SelectMany(group => Enumerable.Range(group.First, group.Last - group.First + 1))
        .Distinct().Order()];

    public bool CanCollapse(WorksheetOutlineGroup group)
    {
        int summary = SummaryPosition(group);
        return summary >= 0 && summary < Limit(group.Axis) &&
            Groups.Where(peer => peer.Axis == group.Axis && peer.First <= summary && peer.Last >= summary)
                .Select(peer => peer.Level).DefaultIfEmpty(0).Max() == group.Level - 1;
    }

    internal static int Limit(WorksheetAxis axis) => axis == WorksheetAxis.Row ? CellAddress.RowCount : CellAddress.ColumnCount;

    internal static void Validate(WorksheetOutline? outline, ImmutableArray<int> manualColumns)
    {
        if (manualColumns.IsDefault || manualColumns.Length >= CellAddress.ColumnCount ||
            manualColumns.Where((column, index) => column < 0 || column >= CellAddress.ColumnCount ||
                (index > 0 && column <= manualColumns[index - 1])).Any())
            throw new InvalidDataException("隐藏列的位置无效。");
        if (outline is null) return;
        var groups = outline.Groups;
        if (groups.IsDefault || groups.Length > MaximumGroups ||
            groups.Any(group => !Enum.IsDefined(group.Axis) || group.Level is < 1 or > 7 ||
                group.First < 0 || group.Last < group.First || group.Last >= Limit(group.Axis)) ||
            groups.Sum(group => (long)group.Last - group.First + 1) > MaximumGroupPositions)
            throw new InvalidDataException("大纲分组坐标、层级或数量超出限制。");

        foreach (var siblings in groups.GroupBy(group => (group.Axis, group.Level)))
        {
            int last = -2;
            foreach (var group in siblings.OrderBy(group => group.First))
            {
                if (group.First <= last + 1 || group.Level > 1 && !groups.Any(parent => parent.Axis == group.Axis &&
                    parent.Level == group.Level - 1 && parent.First <= group.First && parent.Last >= group.Last))
                    throw new InvalidDataException("大纲需要分离的同层区间和连续的嵌套层级。");
                if (group.Collapsed && !outline.CanCollapse(group))
                    throw new InvalidDataException("此范围需要一个独立的汇总位置才能折叠。");
                last = group.Last;
            }
        }
    }
}

/// <summary>Atomically changes worksheet groups, collapse state and outline settings.</summary>
public sealed record SetWorksheetOutline(Guid SheetId, WorksheetOutline? Outline) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        WorksheetOutline.Validate(Outline, sheet.ManuallyHiddenColumns);
        if (sheet.Outline == Outline || sheet.Outline is { } previous && Outline is { } next &&
            previous.SummaryBelow == next.SummaryBelow && previous.SummaryRight == next.SummaryRight &&
            previous.ShowSymbols == next.ShowSymbols && previous.Groups.SequenceEqual(next.Groups))
            return workbook;
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Outline = Outline }) };
    }
}
