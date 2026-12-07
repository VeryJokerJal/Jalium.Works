using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookDataJoinKind { Inner, LeftOuter, RightOuter, FullOuter, LeftAnti, RightAnti, LeftSemi, RightSemi }
public enum WorkbookDataAggregateKind { CountRows, CountValues, Sum, Average, Minimum, Maximum }

/// <summary>Matches the step's columns to ordered keys in another materialized connection.</summary>
public sealed record WorkbookDataMergeOptions(Guid ConnectionId, ImmutableArray<string> RightKeys,
    WorkbookDataJoinKind JoinKind = WorkbookDataJoinKind.LeftOuter)
{
    /// <summary>When omitted, includes all non-key columns from the right input.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<string> ExpandColumns { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Prefix { get; init; }
}

public sealed record WorkbookDataAggregate(string Name, WorkbookDataAggregateKind Kind, string? Column = null);

public sealed record WorkbookDataPivotOptions(string ValueColumn, WorkbookDataAggregateKind? Aggregate = null)
{
    /// <summary>When omitted, derives the pivot columns in first-seen order.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<string> Values { get; init; }
}

public sealed record WorkbookDataUnpivotOptions(string AttributeColumn, string ValueColumn, bool OtherColumns = false);

/// <summary>The materialized input used by a step. It contains no runtime binding.</summary>
public sealed record WorkbookDataReferenceVersion(Guid ConnectionId, string OutputSha256, DateTimeOffset ObservedAt);

public static partial class WorkbookDataConnections
{
    private const int MaximumExpressionLength = 4096;

    internal static void ValidateStep(WorkbookDataStep? step)
    {
        if (step is null || !ValidNames(step.Columns, allowEmpty: true) ||
            step.Kind != WorkbookDataStepKind.ConvertColumn && step.Type != WorkbookDataType.Blank ||
            step.Kind != WorkbookDataStepKind.Append && step.AppendConnectionId is not null ||
            step.Kind != WorkbookDataStepKind.Merge && step.Merge is not null ||
            step.Kind != WorkbookDataStepKind.Group && !step.Aggregates.IsDefault ||
            step.Kind != WorkbookDataStepKind.Pivot && step.Pivot is not null ||
            step.Kind != WorkbookDataStepKind.Unpivot && step.Unpivot is not null ||
            step.Kind != WorkbookDataStepKind.AddColumn && step.Expression is not null)
            throw new InvalidDataException("查询步骤选项与类型不一致。");

        bool valid = step.Kind switch
        {
            WorkbookDataStepKind.SelectColumns => !step.Columns.IsEmpty,
            WorkbookDataStepKind.ConvertColumn => step.Columns.Length == 1 &&
                step.Type is WorkbookDataType.Number or WorkbookDataType.Boolean or WorkbookDataType.Text,
            WorkbookDataStepKind.Append => step.Columns.IsEmpty && step.AppendConnectionId is { } target && target != Guid.Empty,
            WorkbookDataStepKind.Merge => step.Merge is { } merge && merge.ConnectionId != Guid.Empty &&
                !step.Columns.IsEmpty && ValidNames(merge.RightKeys) && step.Columns.Length == merge.RightKeys.Length &&
                Enum.IsDefined(merge.JoinKind) && (merge.ExpandColumns.IsDefault || ValidNames(merge.ExpandColumns, allowEmpty: true)) &&
                (merge.Prefix is null || ValidText(merge.Prefix, 255)) &&
                (KeepsBothSides(merge.JoinKind) || merge.ExpandColumns.IsDefault && merge.Prefix is null),
            WorkbookDataStepKind.Group => !step.Aggregates.IsDefaultOrEmpty &&
                step.Columns.Length + step.Aggregates.Length <= MaximumColumns &&
                step.Aggregates.All(ValidAggregate) &&
                ValidNames([.. step.Columns, .. step.Aggregates.Select(item => item.Name)]),
            WorkbookDataStepKind.Pivot => step.Columns.Length == 1 && step.Pivot is { } pivot &&
                ValidName(pivot.ValueColumn) && !StringComparer.OrdinalIgnoreCase.Equals(step.Columns[0], pivot.ValueColumn) &&
                (pivot.Aggregate is null || Enum.IsDefined(pivot.Aggregate.Value)) &&
                (pivot.Values.IsDefault || ValidNames(pivot.Values)),
            WorkbookDataStepKind.Unpivot => step.Unpivot is { } unpivot &&
                ValidNames([unpivot.AttributeColumn, unpivot.ValueColumn]) && (!step.Columns.IsEmpty || unpivot.OtherColumns),
            WorkbookDataStepKind.AddColumn => step.Columns.Length == 1 && !string.IsNullOrWhiteSpace(step.Expression) &&
                ValidText(step.Expression, MaximumExpressionLength),
            _ => false
        };
        if (!valid) throw new InvalidDataException("查询步骤参数无效。");
    }

    private static bool ValidNames(ImmutableArray<string> items, bool allowEmpty = false) =>
        !items.IsDefault && (allowEmpty || !items.IsEmpty) && items.Length <= MaximumColumns &&
        items.All(ValidName) && items.Distinct(StringComparer.OrdinalIgnoreCase).Count() == items.Length;

    private static bool ValidAggregate(WorkbookDataAggregate? item) => item is not null && ValidName(item.Name) &&
        Enum.IsDefined(item.Kind) && (item.Kind == WorkbookDataAggregateKind.CountRows ? item.Column is null : ValidName(item.Column));

    private static bool KeepsBothSides(WorkbookDataJoinKind kind) => kind is
        WorkbookDataJoinKind.Inner or WorkbookDataJoinKind.LeftOuter or WorkbookDataJoinKind.RightOuter or WorkbookDataJoinKind.FullOuter;

    internal static IEnumerable<Guid> ReferencedConnections(WorkbookDataConnectionDefinition definition)
    {
        foreach (var step in definition.Steps)
        {
            if (step.AppendConnectionId is { } appended) yield return appended;
            if (step.Merge is { } merged) yield return merged.ConnectionId;
        }
    }

    private static bool ReachesConnection(ImmutableArray<WorkbookDataConnection> connections, Guid first, Guid target)
    {
        var seen = new HashSet<Guid>();
        var pending = new Stack<Guid>();
        pending.Push(first);
        while (pending.TryPop(out Guid id))
        {
            if (id == target) return true;
            if (!seen.Add(id)) continue;
            if (connections.FirstOrDefault(item => item.Definition.Id == id) is { } entry)
                foreach (var child in ReferencedConnections(entry.Definition))
                    pending.Push(child);
        }
        return false;
    }

    private static void ValidateReferenceVersions(WorkbookDataConnectionDefinition definition, ImmutableArray<WorkbookDataReferenceVersion> versions)
    {
        var expected = ReferencedConnections(definition).ToHashSet();
        if (!versions.IsDefault)
            foreach (var version in versions)
                if (version is null || !expected.Remove(version.ConnectionId) || !ValidHash(version.OutputSha256))
                    throw new InvalidDataException("查询引用的版本记录无效。");
        if (expected.Count != 0) throw new InvalidDataException("查询缺少引用版本，请重新预览。");
    }

    private static (WorkbookDataConnection Connection, Worksheet Sheet) ValidateLoadedReference(WorkbookDocument workbook, Guid owner,
        Guid reference, CancellationToken token, WorkbookDataReferenceVersion? expected = null)
    {
        if (ReachesConnection(workbook.DataConnections, reference, owner))
            throw new InvalidDataException("数据连接引用形成了循环。请选择其他连接。");
        var entry = workbook.DataConnections.FirstOrDefault(item => item.Definition.Id == reference)
            ?? throw new InvalidDataException("引用的连接已移除。请重新选择连接。");
        if (expected is not null && (entry.OutputSha256 != expected.OutputSha256 || entry.ObservedAt != expected.ObservedAt))
            throw new InvalidDataException("引用的连接已更新，请重新预览。");
        var sheet = workbook.Sheets.First(item => item.Id == entry.Definition.WorksheetId);
        if (entry.OutputSha256 != Fingerprint(sheet, entry.OutputRange, token))
            throw new InvalidDataException($"「{entry.Definition.Name}」的加载结果已编辑。请恢复该连接的单元格值或选择其他连接。");
        return (entry, sheet);
    }

    private sealed class QueryReferences(WorkbookDocument workbook, Guid owner)
    {
        private readonly Dictionary<Guid, (QueryData Table, WorkbookDataReferenceVersion Version)> _tables = [];

        internal ImmutableArray<WorkbookDataReferenceVersion> Versions =>
            _tables.Count == 0 ? default : [.. _tables.Values.Select(item => item.Version)];

        internal QueryData Read(Guid id, CancellationToken token)
        {
            if (_tables.TryGetValue(id, out var cached)) return cached.Table;

            var (entry, sheet) = ValidateLoadedReference(workbook, owner, id, token);
            var range = entry.OutputRange;
            var rows = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>(range.Bottom - range.Top);
            for (int row = range.Top + 1; row <= range.Bottom; row++)
            {
                token.ThrowIfCancellationRequested();
                var values = ImmutableArray.CreateBuilder<FormulaValue>(entry.OutputSchema.Length);
                for (int column = range.Left; column <= range.Right; column++)
                {
                    var cell = sheet.Cells.GetValueOrDefault(new(row, column));
                    values.Add(string.IsNullOrEmpty(cell?.Input) ? FormulaValue.Blank : FormulaValue.FromCell(cell));
                }
                rows.Add(values.MoveToImmutable());
            }
            var table = new QueryData([.. entry.OutputSchema.Select(column => column.Name)], rows.MoveToImmutable(),
                FirstSourceRow: 1, [.. entry.OutputSchema.Select(column => column.Type)]);
            _tables.Add(id, (table, new(id, entry.OutputSha256, entry.ObservedAt)));
            return table;
        }
    }
}
