using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorksheetSparklineKind { Line, Column, WinLoss }
public enum WorksheetSparklineBlanks { Gap, Zero, Connect }
public enum WorksheetSparklineAxisMode { Individual, Group, Custom }

[Flags]
public enum WorksheetSparklinePoints { None = 0, Markers = 1, First = 2, Last = 4, High = 8, Low = 16, Negative = 32 }

public sealed record WorksheetSparklineAxis(WorksheetSparklineAxisMode Mode = WorksheetSparklineAxisMode.Individual, double? Value = null);

public sealed record WorksheetSparklineColors(string Series = "#21694F", string Negative = "#A64046", string Axis = "#63766F",
    string Markers = "#21694F", string First = "#3A658F", string Last = "#3A658F", string High = "#137A61", string Low = "#A64046");

/// <summary>A cell-local visualization of one contiguous row or column, optionally on another sheet.</summary>
public sealed record WorksheetSparkline(CellAddress Destination, Guid SourceSheetId, CellRange Source);

public sealed record WorksheetSparklineGroup(Guid Id, WorksheetSparklineKind Kind, ImmutableArray<WorksheetSparkline> Members)
{
    public WorksheetSparklineBlanks Blanks { get; init; }
    public WorksheetSparklinePoints Points { get; init; }
    public WorksheetSparklineAxis Minimum { get; init; } = new();
    public WorksheetSparklineAxis Maximum { get; init; } = new();
    public WorksheetSparklineColors Colors { get; init; } = new();
    public bool ShowAxis { get; init; }
    public bool IncludeHidden { get; init; }
    public bool RightToLeft { get; init; }
    public double LineWeight { get; init; } = .75;
}

public sealed record SetWorksheetSparklineGroup(Guid SheetId, WorksheetSparklineGroup Group) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        ArgumentNullException.ThrowIfNull(Group);
        if (!WorkbookSparklines.ValidGroup(Group)) throw new InvalidDataException("迷你图组设置无效。请检查数据范围、纵轴、颜色和线宽。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var prior = sheet.SparklineGroups.FirstOrDefault(group => group.Id == Group.Id);
        if (prior is not null && prior with { Members = Group.Members } == Group && prior.Members.SequenceEqual(Group.Members)) return workbook;
        var groups = prior is null ? sheet.SparklineGroups.Add(Group) : sheet.SparklineGroups.Replace(prior, Group);
        var sheets = workbook.Sheets.SetItem(index, sheet with { SparklineGroups = groups });
        WorkbookSparklines.Validate(sheets);
        return workbook with { Sheets = sheets };
    }
}

/// <summary>Removes one cell's visualization or an entire group. The worksheet cell contents are preserved.</summary>
public sealed record DeleteWorksheetSparklines(Guid SheetId, Guid GroupId, CellAddress? Destination = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var group = sheet.SparklineGroups.FirstOrDefault(group => group.Id == GroupId)
            ?? throw new InvalidDataException("找不到指定的迷你图组。");
        var groups = sheet.SparklineGroups;
        if (Destination is { } address)
        {
            var member = group.Members.FirstOrDefault(member => member.Destination == address)
                ?? throw new InvalidDataException("此单元格不属于指定迷你图组。");
            var remaining = group.Members.Remove(member);
            groups = remaining.IsEmpty ? groups.Remove(group) : groups.Replace(group, group with { Members = remaining });
        }
        else groups = groups.Remove(group);
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { SparklineGroups = groups }) };
    }
}

internal static class WorkbookSparklines
{
    internal const int MaximumGroups = 256;
    internal const int MaximumMembers = 2_000;
    internal const int MaximumSeries = 2_048;
    internal const int MaximumSourceCells = 250_000;
    private const WorksheetSparklinePoints AllPoints = WorksheetSparklinePoints.Markers | WorksheetSparklinePoints.First |
        WorksheetSparklinePoints.Last | WorksheetSparklinePoints.High | WorksheetSparklinePoints.Low | WorksheetSparklinePoints.Negative;

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        if (sheets.All(sheet => sheet.SparklineGroups.IsEmpty)) return;
        var sources = sheets.Select(sheet => sheet.Id).ToHashSet();
        var ids = new HashSet<Guid>();
        int memberCount = 0;
        long sourceCount = 0;
        foreach (var sheet in sheets)
        {
            var destinations = new HashSet<CellAddress>();
            foreach (var group in sheet.SparklineGroups)
            {
                if (!ValidGroup(group) || !ids.Add(group.Id) || ids.Count > MaximumGroups)
                    throw new InvalidDataException("迷你图组设置无效，或工作簿超出 256 组预算。");
                foreach (var member in group.Members)
                {
                    if (!ValidMember(member) || !sources.Contains(member.SourceSheetId) || !destinations.Add(member.Destination) ||
                        sheet.MergeAt(member.Destination) is { } merge && merge.Anchor != member.Destination)
                        throw new InvalidDataException("迷你图的目标必须是独立单元格或合并区域的左上单元格，源必须为工作簿内的一行或一列。");
                    sourceCount += member.Source.Count;
                    if (++memberCount > MaximumMembers || sourceCount > MaximumSourceCells)
                        throw new InvalidDataException("迷你图超出工作簿的数据点预算。");
                }
            }
        }
    }

    internal static bool ValidGroup(WorksheetSparklineGroup? group) => group is { Id: var id, Members.IsDefaultOrEmpty: false, Colors: { } colors } &&
        id != Guid.Empty && group.Members.Length <= MaximumMembers && Enum.IsDefined(group.Kind) && Enum.IsDefined(group.Blanks) &&
        (group.Points & ~AllPoints) == 0 && double.IsFinite(group.LineWeight) && group.LineWeight is >= 0 and <= 1584 &&
        ValidAxis(group.Minimum) && ValidAxis(group.Maximum) &&
        (group.Minimum.Value is not { } minimum || group.Maximum.Value is not { } maximum || minimum < maximum) &&
        ValidColor(colors.Series) && ValidColor(colors.Negative) && ValidColor(colors.Axis) && ValidColor(colors.Markers) &&
        ValidColor(colors.First) && ValidColor(colors.Last) && ValidColor(colors.High) && ValidColor(colors.Low);

    internal static bool ValidMember(WorksheetSparkline? member) => member is { Source: var range } && member.Destination.IsValid &&
        member.SourceSheetId != Guid.Empty && range.Start.IsValid && range.End.IsValid && range.Start.Row <= range.End.Row &&
        range.Start.Column <= range.End.Column && (range.Top == range.Bottom || range.Left == range.Right) && range.Count <= MaximumSeries;

    internal static bool ValidColor(string? color) => color is { Length: 7 or 9 } && color[0] == '#' &&
        color.AsSpan(1).IndexOfAnyExcept("0123456789ABCDEFabcdef") == -1;

    internal static IEnumerable<CellAddress> Destinations(Worksheet sheet) =>
        sheet.SparklineGroups.SelectMany(group => group.Members.Select(member => member.Destination));

    private static bool ValidAxis(WorksheetSparklineAxis? axis) => axis is not null && Enum.IsDefined(axis.Mode) &&
        (axis.Mode == WorksheetSparklineAxisMode.Custom ? axis.Value is { } value && double.IsFinite(value) : axis.Value is null);

    internal static Worksheet Rebase(Worksheet source, Guid editedSheet, WorksheetStructureChange change)
    {
        if (source.SparklineGroups.IsEmpty) return source;
        var groups = source.SparklineGroups;
        foreach (var group in source.SparklineGroups)
        {
            var members = group.Members;
            foreach (var member in group.Members)
            {
                var updated = member;
                if (source.Id == editedSheet)
                {
                    if (change.MoveCoordinate(change.Coordinate(member.Destination)) is not { } destination)
                    {
                        members = members.Remove(member);
                        continue;
                    }
                    if (destination != change.Coordinate(member.Destination)) updated = updated with { Destination = change.At(member.Destination, destination) };
                }
                if (member.SourceSheetId == editedSheet)
                {
                    if (change.MoveRange(change.Coordinate(member.Source.Start), change.Coordinate(member.Source.End)) is not { } area)
                        throw new InvalidDataException("此操作会删除仍在使用的迷你图数据区域。请先删除或调整迷你图。");
                    var range = new CellRange(change.At(member.Source.Start, area.First), change.At(member.Source.End, area.Last));
                    if (range != member.Source) updated = updated with { Source = range };
                }
                if (updated != member) members = members.Replace(member, updated);
            }
            if (members != group.Members) groups = members.IsEmpty ? groups.Remove(group) : groups.Replace(group, group with { Members = members });
        }
        return groups == source.SparklineGroups ? source : source with { SparklineGroups = groups };
    }
}
