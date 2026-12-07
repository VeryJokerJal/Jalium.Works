using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>Templateable editor for a workbook connection's ordered query steps.</summary>
public sealed class WorkbookQueryStepsPane : Control
{
    static WorkbookQueryStepsPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkbookQueryStepsPane),
        new FrameworkPropertyMetadata(typeof(WorkbookQueryStepsPane)));
}

public partial class ExcelEditor
{
    private sealed partial class DataConnectionTools
    {
        public QueryStepEditor Steps { get; }

        public sealed class QueryStepEditor : Bindable
        {
            private static readonly ImmutableArray<string> StepNames =
                ["保留列", "转换类型", "追加查询", "合并查询", "分组汇总", "透视列", "逆透视列", "自定义列"];
            private static readonly ImmutableArray<string> AggregateNames = ["行数", "非空计数", "求和", "平均值", "最小值", "最大值"];
            private static readonly ImmutableArray<string> PivotNames = ["不汇总", .. AggregateNames];

            private readonly DataConnectionTools _owner;
            private ImmutableArray<WorkbookDataConnection> _references = [];
            private int _index, _kind, _reference, _join = (int)WorkbookDataJoinKind.LeftOuter, _convert, _pivotAggregate;
            private bool _loading, _otherColumns;
            private string _columns = "", _rightKeys = "", _expand = "", _prefix = "", _valueColumn = "", _fixedValues = "";
            private string _attribute = "属性", _value = "值", _expression = "";

            internal QueryStepEditor(DataConnectionTools owner)
            {
                _owner = owner;
                Save = new(SaveDraft, () => CanWrite && (_index > 0 || owner._steps.Length < WorkbookDataConnections.MaximumSteps));
                Remove = new(() => owner.SetSteps(owner._steps.RemoveAt(_index - 1), Math.Min(_index, owner._steps.Length - 1)),
                    () => CanWrite && _index > 0);
                Up = new(() => Move(-1), () => CanWrite && _index > 1);
                Down = new(() => Move(1), () => CanWrite && _index > 0 && _index < owner._steps.Length);
                AddAggregate = new(() => Aggregates.Add(new AggregateEditor(this, new("", WorkbookDataAggregateKind.CountRows))),
                    () => CanWrite && Aggregates.Count < WorkbookDataConnections.MaximumColumns);
                Aggregates.CollectionChanged += (_, _) => Requery();
            }

            public WorksCommand Save { get; }
            public WorksCommand Remove { get; }
            public WorksCommand Up { get; }
            public WorksCommand Down { get; }
            public WorksCommand AddAggregate { get; }
            public ObservableCollection<AggregateEditor> Aggregates { get; } = [];
            public ImmutableArray<string> StepOptions { get; private set; } = ["新建步骤"];
            public ImmutableArray<string> KindOptions => StepNames;
            public ImmutableArray<string> ReferenceOptions => ["选择已加载的连接", .. _references.Select(item => item.Definition.Name)];
            public ImmutableArray<string> JoinOptions { get; } =
                ["内部连接", "左外连接", "右外连接", "全外连接", "左反连接", "右反连接", "左半连接", "右半连接"];
            public ImmutableArray<string> TypeOptions { get; } = ["数值", "布尔", "文本"];
            public ImmutableArray<string> AggregateOptions => AggregateNames;
            public ImmutableArray<string> PivotOptions => PivotNames;
            public string SaveText => _index == 0 ? "添加步骤" : "更新步骤";
            public Visibility ExistingVisibility => UiState.Visible(_index > 0);
            public Visibility ColumnsVisibility => UiState.Visible(Kind != WorkbookDataStepKind.Append);
            public Visibility ConvertVisibility => UiState.Visible(Kind == WorkbookDataStepKind.ConvertColumn);
            public Visibility ReferenceVisibility => UiState.Visible(Kind is WorkbookDataStepKind.Append or WorkbookDataStepKind.Merge);
            public Visibility MergeVisibility => UiState.Visible(Kind == WorkbookDataStepKind.Merge);
            public Visibility ExpandVisibility => UiState.Visible(Kind == WorkbookDataStepKind.Merge && _join <= (int)WorkbookDataJoinKind.FullOuter);
            public Visibility GroupVisibility => UiState.Visible(Kind == WorkbookDataStepKind.Group);
            public Visibility PivotVisibility => UiState.Visible(Kind == WorkbookDataStepKind.Pivot);
            public Visibility UnpivotVisibility => UiState.Visible(Kind == WorkbookDataStepKind.Unpivot);
            public Visibility ExpressionVisibility => UiState.Visible(Kind == WorkbookDataStepKind.AddColumn);

            public string ColumnLabel => Kind switch
            {
                WorkbookDataStepKind.ConvertColumn => "要转换的列",
                WorkbookDataStepKind.Merge => "左侧键，按顺序填写",
                WorkbookDataStepKind.Group => "分组列，留空汇总全部",
                WorkbookDataStepKind.Pivot => "透视成列名的字段",
                WorkbookDataStepKind.Unpivot when OtherColumns => "保留列，转换其余列",
                WorkbookDataStepKind.Unpivot => "要逆透视的列",
                WorkbookDataStepKind.AddColumn => "新列名称",
                _ => "要保留的列"
            };

            public string AvailableColumns
            {
                get
                {
                    if (_owner._preview is not { } plan) return "";
                    var schema = _index > 0 && _index <= plan.Steps.Length
                        ? plan.Steps[_index - 1].InputSchema : plan.OutputSchema;
                    return "可用列 · " + string.Join("、", schema.Take(8).Select(column => column.Name)) + (schema.Length > 8 ? " …" : "");
                }
            }

            public Visibility AvailableColumnsVisibility => UiState.Visible(_owner._preview is not null && Kind != WorkbookDataStepKind.Append);
            public int StepIndex
            {
                get => _index;
                set
                {
                    if (!_loading && value >= 0 && value <= _owner._steps.Length && value != _index)
                        Load(value);
                }
            }
            public int KindIndex
            {
                get => _kind;
                set
                {
                    if (!_loading && value >= 0 && value < StepNames.Length && Set(ref _kind, value))
                        NotifyKind();
                }
            }
            public int ReferenceIndex { get => _reference; set { if (!_loading && value >= 0 && value <= _references.Length) Set(ref _reference, value); } }
            public int JoinIndex
            {
                get => _join;
                set { if (value >= 0 && value < JoinOptions.Length && Set(ref _join, value)) Notify(nameof(ExpandVisibility)); }
            }
            public int TypeIndex { get => _convert; set { if (value >= 0 && value < TypeOptions.Length) Set(ref _convert, value); } }
            public int PivotAggregate { get => _pivotAggregate; set { if (value >= 0 && value < PivotOptions.Length) Set(ref _pivotAggregate, value); } }
            public bool OtherColumns { get => _otherColumns; set { if (Set(ref _otherColumns, value)) Notify(nameof(ColumnLabel)); } }
            public string Columns { get => _columns; set => Set(ref _columns, value ?? ""); }
            public string RightKeys { get => _rightKeys; set => Set(ref _rightKeys, value ?? ""); }
            public string Expand { get => _expand; set => Set(ref _expand, value ?? ""); }
            public string Prefix { get => _prefix; set => Set(ref _prefix, value ?? ""); }
            public string ValueColumn { get => _valueColumn; set => Set(ref _valueColumn, value ?? ""); }
            public string FixedValues { get => _fixedValues; set => Set(ref _fixedValues, value ?? ""); }
            public string Attribute { get => _attribute; set => Set(ref _attribute, value ?? ""); }
            public string Value { get => _value; set => Set(ref _value, value ?? ""); }
            public string Expression { get => _expression; set => Set(ref _expression, value ?? ""); }

            private bool CanWrite => _owner.CanWrite && _owner._reading is null;
            private WorkbookDataStepKind Kind => (WorkbookDataStepKind)_kind;
            private Guid? SelectedReference => _reference > 0 && _reference <= _references.Length
                ? _references[_reference - 1].Definition.Id : null;

            internal void RefreshReferences()
            {
                Guid? previous = SelectedReference;
                Guid? current = _owner.Selected?.Definition.Id;
                _references = [.. _owner._connections.Where(item => item.Definition.Id != current)];
                _loading = true;
                Notify(nameof(ReferenceOptions));
                SetReference(previous);
                _loading = false;
            }

            internal void Load(int index, bool stepsChanged = false)
            {
                _loading = true;
                _index = Math.Clamp(index, 0, _owner._steps.Length);
                var step = _index == 0 ? new WorkbookDataStep(WorkbookDataStepKind.SelectColumns, []) : _owner._steps[_index - 1];
                _kind = (int)step.Kind;
                Columns = Kind == WorkbookDataStepKind.Pivot || Kind == WorkbookDataStepKind.ConvertColumn || Kind == WorkbookDataStepKind.AddColumn
                    ? step.Columns.FirstOrDefault() ?? "" : FormatNames(step.Columns);
                RightKeys = FormatNames(step.Merge?.RightKeys ?? default);
                Expand = FormatNames(step.Merge?.ExpandColumns ?? default);
                Prefix = step.Merge?.Prefix ?? "";
                JoinIndex = (int)(step.Merge?.JoinKind ?? WorkbookDataJoinKind.LeftOuter);
                TypeIndex = step.Type switch { WorkbookDataType.Boolean => 1, WorkbookDataType.Text => 2, _ => 0 };
                ValueColumn = step.Pivot?.ValueColumn ?? "";
                FixedValues = FormatNames(step.Pivot?.Values ?? default);
                PivotAggregate = step.Pivot?.Aggregate is { } aggregate ? 1 + (int)aggregate : 0;
                Attribute = step.Unpivot?.AttributeColumn ?? "属性";
                Value = step.Unpivot?.ValueColumn ?? "值";
                OtherColumns = step.Unpivot?.OtherColumns ?? false;
                Expression = step.Expression ?? "";
                SetReference(step.AppendConnectionId ?? step.Merge?.ConnectionId);
                Aggregates.Clear();
                if (!step.Aggregates.IsDefaultOrEmpty)
                    foreach (var item in step.Aggregates) Aggregates.Add(new(this, item));
                if (Aggregates.Count == 0) Aggregates.Add(new(this, new("", WorkbookDataAggregateKind.CountRows)));

                if (stepsChanged)
                {
                    ImmutableArray<string> options = ["新建步骤", .. _owner._steps.Select((item, position) => $"{position + 1}. {StepName(item)}")];
                    if (!StepOptions.AsSpan().SequenceEqual(options.AsSpan()))
                    {
                        StepOptions = options;
                        Notify(nameof(StepOptions));
                    }
                }
                Notify(nameof(StepIndex));
                Notify(nameof(KindIndex));
                Notify(nameof(SaveText));
                Notify(nameof(ExistingVisibility));
                NotifyKind();
                _loading = false;
                Requery();
            }

            private void SetReference(Guid? id)
            {
                int index = _references.IndexOf(_references.FirstOrDefault(item => item.Definition.Id == id)!);
                _reference = index + 1;
                Notify(nameof(ReferenceIndex));
            }

            private void NotifyKind()
            {
                Notify(nameof(ColumnsVisibility)); Notify(nameof(ConvertVisibility)); Notify(nameof(ReferenceVisibility));
                Notify(nameof(MergeVisibility)); Notify(nameof(ExpandVisibility)); Notify(nameof(GroupVisibility));
                Notify(nameof(PivotVisibility)); Notify(nameof(UnpivotVisibility)); Notify(nameof(ExpressionVisibility)); Notify(nameof(ColumnLabel));
                RefreshSchema();
            }

            internal void RefreshSchema()
            {
                Notify(nameof(AvailableColumns));
                Notify(nameof(AvailableColumnsVisibility));
            }

            internal void Requery()
            {
                Save.Requery(); Remove.Requery(); Up.Requery(); Down.Requery(); AddAggregate.Requery();
                foreach (var item in Aggregates) item.Remove.Requery();
            }

            internal static string StepName(WorkbookDataStep step) => StepNames[(int)step.Kind];

            private void Move(int offset)
            {
                int from = _index - 1, to = from + offset;
                var steps = _owner._steps;
                _owner.SetSteps(steps.RemoveAt(from).Insert(to, steps[from]), to + 1);
            }

            private void SaveDraft()
            {
                try
                {
                    var step = BuildDraft();
                    WorkbookDataConnections.ValidateStep(step);
                    var result = _index == 0 ? _owner._steps.Add(step) : _owner._steps.SetItem(_index - 1, step);
                    _owner.SetSteps(result, _index == 0 ? result.Length : _index);
                    _owner.Status = "查询步骤已更新。重新预览可查看结果。";
                }
                catch (Exception error) when (error is InvalidDataException or FormatException or ArgumentException)
                {
                    _owner.Status = error.Message;
                }
            }

            private WorkbookDataStep BuildDraft()
            {
                Guid Reference() => SelectedReference ?? throw new InvalidDataException("请选择一个已加载的连接。");
                var fields = Kind switch
                {
                    WorkbookDataStepKind.Append => ImmutableArray<string>.Empty,
                    WorkbookDataStepKind.ConvertColumn or WorkbookDataStepKind.Pivot or WorkbookDataStepKind.AddColumn
                        => [Columns.Trim()],
                    _ => ReadNames(Columns)
                };
                var step = new WorkbookDataStep(Kind, fields);
                bool expands = _join <= (int)WorkbookDataJoinKind.FullOuter;
                return Kind switch
                {
                    WorkbookDataStepKind.ConvertColumn => step with
                    {
                        Type = _convert switch { 1 => WorkbookDataType.Boolean, 2 => WorkbookDataType.Text, _ => WorkbookDataType.Number }
                    },
                    WorkbookDataStepKind.Append => step with { AppendConnectionId = Reference() },
                    WorkbookDataStepKind.Merge => step with
                    {
                        Merge = new(Reference(), ReadNames(RightKeys), (WorkbookDataJoinKind)_join)
                        {
                            ExpandColumns = !expands || string.IsNullOrWhiteSpace(Expand) ? default : ReadNames(Expand),
                            Prefix = expands && !string.IsNullOrEmpty(Prefix) ? Prefix : null
                        }
                    },
                    WorkbookDataStepKind.Group => step with { Aggregates = [.. Aggregates.Select(item => item.Build())] },
                    WorkbookDataStepKind.Pivot => step with
                    {
                        Pivot = new(ValueColumn.Trim(), _pivotAggregate == 0 ? null : (WorkbookDataAggregateKind)(_pivotAggregate - 1))
                        { Values = string.IsNullOrWhiteSpace(FixedValues) ? default : ReadNames(FixedValues) }
                    },
                    WorkbookDataStepKind.Unpivot => step with { Unpivot = new(Attribute.Trim(), Value.Trim(), OtherColumns) },
                    WorkbookDataStepKind.AddColumn => step with { Expression = Expression.Trim() },
                    _ => step
                };
            }

            private static ImmutableArray<string> ReadNames(string text)
            {
                var names = ImmutableArray.CreateBuilder<string>();
                bool quoted = false;
                int start = 0;
                for (int index = 0; index < text.Length; index++)
                {
                    char current = text[index];
                    if (current == '"') quoted = !quoted;
                    if (quoted || current is not (',' or '，')) continue;
                    AddName(text[start..index]);
                    start = index + 1;
                }
                if (quoted) throw new InvalidDataException("列名存在未闭合的双引号。");
                AddName(text[start..]);
                return names.ToImmutable();

                void AddName(string field)
                {
                    field = field.Trim();
                    if (field.Length == 0) return;
                    var values = DelimitedText.Read(field, ',').ToArray();
                    if (values.Length != 1) throw new InvalidDataException("请用逗号分隔各个列名。");
                    names.Add(values[0].Value);
                }
            }

            private static string FormatNames(ImmutableArray<string> names) => names.IsDefaultOrEmpty ? "" :
                string.Join(", ", names.Select(name => name.AsSpan().Trim().Length != name.Length
                    ? "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
                    : DelimitedText.Escape(name, name.Contains('，') ? '，' : ',')));

            public sealed class AggregateEditor : Bindable
            {
                private readonly QueryStepEditor _editor;
                private string _name, _column;
                private int _kind;
                internal AggregateEditor(QueryStepEditor editor, WorkbookDataAggregate value)
                {
                    _editor = editor;
                    _name = value.Name;
                    _column = value.Column ?? "";
                    _kind = (int)value.Kind;
                    Remove = new(() => editor.Aggregates.Remove(this), () => editor.CanWrite && editor.Aggregates.Count > 1);
                }

                public WorksCommand Remove { get; }
                public ImmutableArray<string> Options => _editor.AggregateOptions;
                public Visibility ColumnVisibility => UiState.Visible(_kind != 0);
                public string Name { get => _name; set => Set(ref _name, value ?? ""); }
                public string Column { get => _column; set => Set(ref _column, value ?? ""); }
                public int Kind { get => _kind; set { if (value >= 0 && value < Options.Length && Set(ref _kind, value)) Notify(nameof(ColumnVisibility)); } }
                internal WorkbookDataAggregate Build() => new(Name.Trim(), (WorkbookDataAggregateKind)_kind, _kind == 0 ? null : Column.Trim());
            }
        }
    }
}
