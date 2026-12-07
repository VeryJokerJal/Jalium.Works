using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorkbookModelIssueCode
{
    InvalidObject, DuplicateName, InvalidColumnData, InvalidReference, IncompatibleTypes, BlankKey,
    DuplicateKey, UnmatchedForeignKey, AmbiguousRelationship, InvalidExpression, CircularCalculation
}

public sealed record WorkbookModelIssue(WorkbookModelIssueCode Code, string Message,
    Guid? ObjectId = null, int? RowNumber = null, bool IsError = true);

public sealed record WorkbookModelValidation(ImmutableArray<WorkbookModelIssue> Issues)
{
    public bool IsValid => !Issues.Any(issue => issue.IsError);
}

public sealed class WorkbookModelException(WorkbookModelIssue issue) : InvalidOperationException(issue.Message)
{
    public WorkbookModelIssue Issue { get; } = issue;
}

public static partial class WorkbookModels
{
    /// <summary>Checks saved model data, relationships, hierarchies and calculation definitions.</summary>
    public static WorkbookModelValidation Validate(WorkbookDataModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        var issues = SchemaIssues(model, preparing: false, cancellationToken);
        if (issues.Any(issue => issue.IsError)) return new(issues.ToImmutable());
        var schema = new WorkbookModelSchema(model);
        ValidateKeys(schema, issues, cancellationToken);
        try { _ = new WorkbookModelFormulas(schema); }
        catch (WorkbookModelException error) { issues.Add(error.Issue); }
        return new(issues.ToImmutable());
    }

    internal static void RequireValid(WorkbookModelValidation result)
    {
        if (result.Issues.FirstOrDefault(issue => issue.IsError) is { } issue)
            throw new WorkbookModelException(issue);
    }

    private static ImmutableArray<WorkbookModelIssue>.Builder SchemaIssues(WorkbookDataModel model, bool preparing,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var issues = ImmutableArray.CreateBuilder<WorkbookModelIssue>();
        if (model.Tables.IsDefault || model.Relationships.IsDefault || model.Measures.IsDefault || model.Hierarchies.IsDefault)
        {
            issues.Add(new(WorkbookModelIssueCode.InvalidObject, "模型缺少表、关系、度量或层次集合。"));
            return issues;
        }

        var tables = new Dictionary<Guid, WorkbookModelTable>();
        var fields = new Dictionary<WorkbookModelField, WorkbookModelColumn>();
        var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in model.Tables)
        {
            token.ThrowIfCancellationRequested();
            if (table is null || !CheckObject(table.Id, table.Name, tables, table, tableNames, "表", issues)) continue;
            if (table.Columns.IsDefaultOrEmpty || !table.Columns.Any(column => column is { Expression: null }))
            {
                issues.Add(new(WorkbookModelIssueCode.InvalidColumnData, $"表 {table.Name} 需要至少一个数据列。", table.Id));
                continue;
            }
            var columnIds = new Dictionary<Guid, WorkbookModelColumn>();
            var columnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int rows = table.RowCount;
            foreach (var column in table.Columns)
            {
                if (column is null)
                {
                    issues.Add(new(WorkbookModelIssueCode.InvalidObject, $"表 {table.Name} 中存在无效列。", table.Id));
                    continue;
                }
                if (!CheckObject(column.Id, column.Name, columnIds, column, columnNames, "列", issues)) continue;
                fields.Add(new(table.Id, column.Id), column);
                if (column.Type == WorkbookModelType.Blank || !Enum.IsDefined(column.Type) ||
                    (!preparing || column.Expression is null) && !ValidColumn(column, rows, token))
                    issues.Add(new(WorkbookModelIssueCode.InvalidColumnData,
                        $"列 {table.Name}[{column.Name}] 的存储与声明的类型或行数不一致。", column.Id));
            }
        }
        if (model.Tables.Any(table => table is null))
            issues.Add(new(WorkbookModelIssueCode.InvalidObject, "模型中存在缺失的表。"));

        var relations = new Dictionary<Guid, WorkbookModelRelationship>();
        var relationNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = tables.Keys.ToDictionary(id => id, _ => new List<Guid>());
        foreach (var relation in model.Relationships)
        {
            token.ThrowIfCancellationRequested();
            if (relation is null)
            {
                issues.Add(new(WorkbookModelIssueCode.InvalidObject, "模型中存在缺失的关系。"));
                continue;
            }
            if (!CheckObject(relation.Id, relation.Name, relations, relation, relationNames, "关系", issues)) continue;
            if (!fields.TryGetValue(relation.From, out var from) || !fields.TryGetValue(relation.To, out var to) ||
                relation.From.TableId == relation.To.TableId || !Enum.IsDefined(relation.Cardinality) ||
                !Enum.IsDefined(relation.Direction))
            {
                issues.Add(new(WorkbookModelIssueCode.InvalidReference, $"关系 {relation.Name} 需要两张不同表中的有效列。", relation.Id));
                continue;
            }
            if (from.Type != to.Type)
            {
                issues.Add(new(WorkbookModelIssueCode.IncompatibleTypes,
                    $"关系 {relation.Name} 两端的键类型不同（{from.Type} 与 {to.Type}）。", relation.Id));
                continue;
            }
            if (!relation.Active) continue;
            var path = ExistingPath(paths, relation.From.TableId, relation.To.TableId);
            if (path.Count != 0)
            {
                var names = string.Join(" → ", path.Select(id => tables[id].Name));
                issues.Add(new(WorkbookModelIssueCode.AmbiguousRelationship,
                    $"启用关系 {relation.Name} 会形成第二条关系路径。现有路径为 {names}。", relation.Id));
                continue;
            }
            paths[relation.From.TableId].Add(relation.To.TableId);
            paths[relation.To.TableId].Add(relation.From.TableId);
        }
        var measures = new Dictionary<Guid, WorkbookModelMeasure>();
        var measureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var measure in model.Measures)
        {
            if (measure is null || !CheckObject(measure.Id, measure.Name, measures, measure, measureNames, "度量", issues))
            {
                if (measure is null) issues.Add(new(WorkbookModelIssueCode.InvalidObject, "模型中存在缺失的度量。"));
                continue;
            }
            if (!tables.TryGetValue(measure.TableId, out var table))
                issues.Add(new(WorkbookModelIssueCode.InvalidReference, $"度量 {measure.Name} 的主表不存在。", measure.Id));
            else if (!table.Columns.IsDefaultOrEmpty && table.Columns.Any(column =>
                column is not null && StringComparer.OrdinalIgnoreCase.Equals(column.Name, measure.Name)))
                issues.Add(new(WorkbookModelIssueCode.DuplicateName, $"度量 {measure.Name} 和主表中的列同名。", measure.Id));
        }
        var hierarchyIds = new HashSet<Guid>();
        var hierarchyNames = tables.Keys.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var hierarchy in model.Hierarchies)
        {
            if (hierarchy is null || hierarchy.Id == Guid.Empty || !hierarchyIds.Add(hierarchy.Id) ||
                !ValidName(hierarchy.Name) || !hierarchyNames.TryGetValue(hierarchy.TableId, out var names) || !names.Add(hierarchy.Name))
            {
                issues.Add(new(WorkbookModelIssueCode.InvalidObject, "模型层次的名称、标识或所属表无效。", hierarchy?.Id));
                continue;
            }
            if (hierarchy.Levels.IsDefaultOrEmpty || hierarchy.Levels.Distinct().Count() != hierarchy.Levels.Length ||
                hierarchy.Levels.Any(level => !fields.ContainsKey(new(hierarchy.TableId, level))))
                issues.Add(new(WorkbookModelIssueCode.InvalidReference,
                    $"层次 {hierarchy.Name} 需要所属表中不重复的有效列。", hierarchy.Id));
        }
        return issues;
    }

    private static bool CheckObject<T>(Guid id, string name, Dictionary<Guid, T> ids, T entry, HashSet<string> names,
        string kind, ImmutableArray<WorkbookModelIssue>.Builder issues)
    {
        if (id == Guid.Empty || !ValidName(name) || !ids.TryAdd(id, entry))
        {
            issues.Add(new(WorkbookModelIssueCode.InvalidObject, $"模型{kind}的名称或标识无效。", id));
            return false;
        }
        if (!names.Add(name))
        {
            issues.Add(new(WorkbookModelIssueCode.DuplicateName, $"模型{kind}名称 {name} 重复。", id));
            return false;
        }
        return true;
    }

    private static bool ValidName(string? name) => name is { Length: > 0 and <= 100 } &&
        !string.IsNullOrWhiteSpace(name) && name.Trim().Length == name.Length && !name.Any(char.IsControl) && TextNotes.SafeBody(name);

    private static bool ValidColumn(WorkbookModelColumn column, int rows, CancellationToken token)
    {
        if (column.Data.IsDefault || column.Count != rows ||
            !column.BlankWords.IsDefaultOrEmpty && column.BlankWords.Length > ((rows + 63L) >> 6) ||
            column.Type != WorkbookModelType.Text && !column.TextDictionary.IsDefaultOrEmpty) return false;
        if (!column.BlankWords.IsDefaultOrEmpty && column.BlankWords.Length == ((rows + 63L) >> 6) && (rows & 63) != 0 &&
            (column.BlankWords[^1] >> (rows & 63)) != 0) return false;
        if (!column.TextDictionary.IsDefaultOrEmpty &&
            column.TextDictionary.Any(text => text is null || !TextNotes.SafeBody(text))) return false;
        for (int row = 0; row < rows; row++)
        {
            if ((row & 4095) == 0) token.ThrowIfCancellationRequested();
            if (column.IsBlankAt(row)) continue;
            long value = column.Data[row];
            bool valid = column.Type switch
            {
                WorkbookModelType.Text => value >= 0 && !column.TextDictionary.IsDefault && value < column.TextDictionary.Length,
                WorkbookModelType.DecimalNumber => double.IsFinite(BitConverter.Int64BitsToDouble(value)),
                WorkbookModelType.Boolean => value is 0 or 1,
                WorkbookModelType.DateTime => value >= 0 && value <= DateTime.MaxValue.Ticks,
                _ => true
            };
            if (!valid) return false;
        }
        return true;
    }

    private static List<Guid> ExistingPath(Dictionary<Guid, List<Guid>> graph, Guid start, Guid end)
    {
        var previous = new Dictionary<Guid, Guid> { [start] = Guid.Empty };
        var next = new Queue<Guid>();
        next.Enqueue(start);
        while (next.TryDequeue(out Guid table))
        {
            if (table == end)
            {
                var path = new List<Guid>();
                for (Guid current = table; current != Guid.Empty; current = previous[current]) path.Add(current);
                path.Reverse();
                return path;
            }
            foreach (Guid adjacent in graph[table])
                if (previous.TryAdd(adjacent, table)) next.Enqueue(adjacent);
        }
        return [];
    }

    private static void ValidateKeys(WorkbookModelSchema schema, ImmutableArray<WorkbookModelIssue>.Builder issues,
        CancellationToken token)
    {
        var sets = new Dictionary<WorkbookModelField, ModelKeySet>();
        ModelKeySet Keys(WorkbookModelField field)
        {
            if (sets.TryGetValue(field, out var result)) return result;
            var column = schema.Fields[field];
            var values = new HashSet<WorkbookModelValue>(WorkbookModelValueComparer.Instance);
            int duplicate = 0, blank = 0;
            for (int row = 0; row < column.Count; row++)
            {
                if ((row & 4095) == 0) token.ThrowIfCancellationRequested();
                var key = column.GetValue(row);
                if (key.IsBlank && blank == 0) blank = row + 1;
                if (!values.Add(key) && duplicate == 0) duplicate = row + 1;
            }
            result = new(values, duplicate, blank);
            sets.Add(field, result);
            return result;
        }

        void CheckKey(WorkbookModelField field, Guid requirement, bool noBlank)
        {
            var keys = Keys(field);
            if (keys.FirstDuplicate != 0)
                issues.Add(new(WorkbookModelIssueCode.DuplicateKey, $"键列 {schema.Label(field)} 的第 {keys.FirstDuplicate} 行含重复值。",
                    requirement, keys.FirstDuplicate));
            if (noBlank && keys.FirstBlank != 0)
                issues.Add(new(WorkbookModelIssueCode.BlankKey, $"键列 {schema.Label(field)} 的第 {keys.FirstBlank} 行为空。",
                    requirement, keys.FirstBlank));
        }

        void CheckMatches(WorkbookModelField foreign, WorkbookModelField unique, WorkbookModelRelationship relation)
        {
            var keys = Keys(unique);
            var column = schema.Fields[foreign];
            int count = 0, first = 0;
            for (int row = 0; row < column.Count; row++)
            {
                if ((row & 4095) == 0) token.ThrowIfCancellationRequested();
                if (keys.Values.Contains(column.GetValue(row))) continue;
                if (first == 0) first = row + 1;
                count++;
            }
            if (count != 0)
                issues.Add(new(WorkbookModelIssueCode.UnmatchedForeignKey,
                    $"关系 {relation.Name} 中的 {count:N0} 个值缺少对应键，分析时归入空白成员。", relation.Id, first, false));
        }

        foreach (var (field, column) in schema.Fields)
            if (column.IsKey) CheckKey(field, column.Id, noBlank: true);
        foreach (var relation in schema.Model.Relationships)
        {
            if (relation.Cardinality is WorkbookModelCardinality.OneToMany or WorkbookModelCardinality.OneToOne)
            {
                CheckKey(relation.From, relation.Id, noBlank: false);
                CheckMatches(relation.To, relation.From, relation);
            }
            if (relation.Cardinality is WorkbookModelCardinality.ManyToOne or WorkbookModelCardinality.OneToOne)
            {
                CheckKey(relation.To, relation.Id, noBlank: false);
                CheckMatches(relation.From, relation.To, relation);
            }
        }
    }

    private sealed record ModelKeySet(HashSet<WorkbookModelValue> Values, int FirstDuplicate, int FirstBlank);
}

internal sealed class WorkbookModelSchema
{
    internal WorkbookModelSchema(WorkbookDataModel model)
    {
        Model = model;
        Tables = model.Tables.ToDictionary(table => table.Id);
        Fields = model.Tables.SelectMany(table => table.Columns.Select(column =>
            KeyValuePair.Create(new WorkbookModelField(table.Id, column.Id), column))).ToDictionary();
        Measures = model.Measures.ToDictionary(measure => measure.Id);
        Hierarchies = model.Hierarchies.ToDictionary(hierarchy => hierarchy.Id);
    }

    internal WorkbookDataModel Model { get; }
    internal Dictionary<Guid, WorkbookModelTable> Tables { get; }
    internal Dictionary<WorkbookModelField, WorkbookModelColumn> Fields { get; }
    internal Dictionary<Guid, WorkbookModelMeasure> Measures { get; }
    internal Dictionary<Guid, WorkbookModelHierarchy> Hierarchies { get; }

    internal string Label(WorkbookModelField field) => $"{Tables[field.TableId].Name}[{Fields[field].Name}]";
}
