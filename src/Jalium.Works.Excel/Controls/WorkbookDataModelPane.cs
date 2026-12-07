using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>Templateable workbook data model pane.</summary>
public sealed class WorkbookDataModelPane : Control
{
    static WorkbookDataModelPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkbookDataModelPane),
        new FrameworkPropertyMetadata(typeof(WorkbookDataModelPane)));
}

public partial class ExcelEditor
{
    private sealed class DataModelTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private WorkbookDataModel _model = WorkbookDataModel.Empty;
        private ImmutableArray<WorkbookModelField> _fields = [];
        private ImmutableArray<ModelVisualRow> _result = [];
        private CancellationTokenSource? _request;
        private bool _open, _active = true;
        private int _section, _table = -1, _field = -1, _relation, _from = -1, _to = -1, _cardinality, _direction;
        private int _calculationKind, _calculationType = 2, _measure = -1, _group, _filter;
        private int _analysisVersion;
        private string _sourceName = "", _relationName = "", _calculationName = "", _expression = "", _filterValue = "", _status = "";

        internal DataModelTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (_open) Close();
                else
                {
                    _owner._tools.DataConnections.Close();
                    _open = true;
                    Notify(nameof(IsOpen)); Notify(nameof(Visibility));
                    Requery();
                }
            }, () => owner._workbook is not null);
            ShowSection = new(value =>
            {
                int section = value switch { "tables" => 0, "relationships" => 1, "calculations" => 2, "analysis" => 3, _ => -1 };
                if (section < 0 || !Set(ref _section, section)) return;
                Notify(nameof(Tables)); Notify(nameof(Relationships)); Notify(nameof(Calculations)); Notify(nameof(Analysis));
                Notify(nameof(TablesCurrent)); Notify(nameof(RelationshipsCurrent)); Notify(nameof(CalculationsCurrent)); Notify(nameof(AnalysisCurrent));
                Status = "";
            });
            UseSelection = new(() => ImportSelection(), () => CanWrite && owner._grid is not null && owner.ActiveSheet is { IsChartSheet: false });
            ChooseFile = new(() => _ = owner.Dispatcher.BeginInvoke(PickFile), () => CanWrite);
            ToggleKey = new(ChangeKey, () => CanWrite && CurrentColumn is not null);
            SaveRelation = new(ApplyRelation, () => CanWrite && IsField(_from) && IsField(_to) && _from != _to);
            RemoveRelation = new(DeleteRelation, () => CanWrite && CurrentRelation is not null);
            SaveCalculation = new(ApplyCalculation, () => CanWrite && SelectedTable is not null &&
                !string.IsNullOrWhiteSpace(CalculationName) && !string.IsNullOrWhiteSpace(Expression));
            RunQuery = new(Analyze, () => !Busy && SelectedTable is not null && _measure >= 0 && _measure < _model.Measures.Length);
            Audit = new(Validate, () => !Busy && !_model.IsEmpty);
            Cancel = new(() => _request?.Cancel(), () => Busy);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand ShowSection { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand ChooseFile { get; }
        public WorksCommand ToggleKey { get; }
        public WorksCommand SaveRelation { get; }
        public WorksCommand RemoveRelation { get; }
        public WorksCommand SaveCalculation { get; }
        public WorksCommand RunQuery { get; }
        public WorksCommand Audit { get; }
        public WorksCommand Cancel { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public bool TablesCurrent => _section == 0;
        public bool RelationshipsCurrent => _section == 1;
        public bool CalculationsCurrent => _section == 2;
        public bool AnalysisCurrent => _section == 3;
        public Visibility Tables => UiState.Visible(TablesCurrent);
        public Visibility Relationships => UiState.Visible(RelationshipsCurrent);
        public Visibility Calculations => UiState.Visible(CalculationsCurrent);
        public Visibility Analysis => UiState.Visible(AnalysisCurrent);
        public Visibility ColumnTypeVisibility => UiState.Visible(_calculationKind == 0);
        public Visibility BusyVisibility => UiState.Visible(Busy);
        public Visibility ResultVisibility => UiState.Visible(!_result.IsEmpty);
        public Visibility StatusVisibility => UiState.Visible(Status.Length != 0);
        public string Summary => $"{_model.Tables.Length:N0} 张表   ·   {_model.Relationships.Length:N0} 条关系   ·   {_model.Measures.Length:N0} 个度量";
        public string TableSummary => SelectedTable is { } table ? $"{table.RowCount:N0} 行　{table.Columns.Length:N0} 列" : "从选区或分隔文件加载数据表";
        public IReadOnlyList<string> TableNames => _model.Tables.Select(table => table.Name).ToArray();
        public IReadOnlyList<string> ColumnNames => SelectedTable?.Columns.Select(column => column.Name).ToArray() ?? [];
        public IReadOnlyList<string> FieldNames => _fields.Select(Label).ToArray();
        public IReadOnlyList<string> RelationNames => ["新建关系", .. _model.Relationships.Select(relation => relation.Name)];
        public IReadOnlyList<string> MeasureNames => _model.Measures.Select(measure => measure.Name).ToArray();
        public IReadOnlyList<string> GroupNames => ["不分组", .. FieldNames, .. _model.Hierarchies.Select(hierarchy => "层次 · " + hierarchy.Name)];
        public IReadOnlyList<string> FilterNames => ["全部数据", .. FieldNames];
        public IReadOnlyList<ModelVisualRow> ResultRows => _result;
        public IReadOnlyList<ModelVisualRow> ColumnRows => SelectedTable?.Columns.Select(column => new ModelVisualRow(
            column.Name, TypeLabel(column.Type) + (column.IsKey ? " · 键" : "") + (column.Expression is null ? "" : " · 计算列"))).ToArray() ?? [];
        public IReadOnlyList<ModelVisualRow> CalculationRows => SelectedTable is { } table
            ? [.. table.Columns.Where(column => column.Expression is not null).Select(column => new ModelVisualRow(column.Name, column.Expression!)),
               .. _model.Measures.Where(measure => measure.TableId == table.Id).Select(measure => new ModelVisualRow(measure.Name, measure.Expression)),
               .. _model.Hierarchies.Where(hierarchy => hierarchy.TableId == table.Id).Select(hierarchy =>
                    new ModelVisualRow(hierarchy.Name, string.Join(" › ", hierarchy.Levels.Select(id => table.Columns.First(column => column.Id == id).Name))))]
            : [];
        public string SourceName { get => _sourceName; set => Set(ref _sourceName, value ?? ""); }
        public string RelationName { get => _relationName; set => Set(ref _relationName, value ?? ""); }
        public string CalculationName { get => _calculationName; set { if (Set(ref _calculationName, value ?? "")) Requery(); } }
        public string Expression { get => _expression; set { if (Set(ref _expression, value ?? "")) Requery(); } }
        public string FilterValue { get => _filterValue; set { if (Set(ref _filterValue, value ?? "")) ResetAnalysis(); } }
        public string ExpressionLabel => _calculationKind == 2 ? "层级列名（用逗号分隔）" : "DAX 表达式";
        public string Status
        {
            get => _status;
            private set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }
        public int TableIndex
        {
            get => _table;
            set { if (Set(ref _table, value)) { FieldIndex = -1; ResetAnalysis(); NotifyTable(); } }
        }
        public int FieldIndex { get => _field; set { if (Set(ref _field, value)) Requery(); } }
        public int FromIndex { get => _from; set { if (Set(ref _from, value)) Requery(); } }
        public int ToIndex { get => _to; set { if (Set(ref _to, value)) Requery(); } }
        public int Cardinality { get => _cardinality; set => Set(ref _cardinality, value); }
        public int Direction { get => _direction; set => Set(ref _direction, value); }
        public bool Active { get => _active; set => Set(ref _active, value); }
        public int CalculationKind
        {
            get => _calculationKind;
            set { if (Set(ref _calculationKind, value)) { Notify(nameof(ColumnTypeVisibility)); Notify(nameof(ExpressionLabel)); } }
        }
        public int CalculationType { get => _calculationType; set => Set(ref _calculationType, value); }
        public int MeasureIndex { get => _measure; set { if (Set(ref _measure, value)) { ResetAnalysis(); Requery(); } } }
        public int GroupIndex { get => _group; set { if (Set(ref _group, value)) ResetAnalysis(); } }
        public int FilterIndex
        {
            get => _filter;
            set { if (Set(ref _filter, value)) { ResetAnalysis(); Notify(nameof(FilterValueVisibility)); } }
        }
        public Visibility FilterValueVisibility => UiState.Visible(_filter > 0);
        public int RelationIndex
        {
            get => _relation;
            set
            {
                if (!Set(ref _relation, value)) return;
                var item = CurrentRelation;
                RelationName = item?.Name ?? "";
                FromIndex = item is null ? -1 : _fields.IndexOf(item.From);
                ToIndex = item is null ? -1 : _fields.IndexOf(item.To);
                Cardinality = (int)(item?.Cardinality ?? WorkbookModelCardinality.OneToMany);
                Direction = (int)(item?.Direction ?? WorkbookModelFilterDirection.FromTo);
                Active = item?.Active ?? true;
                Requery();
            }
        }

        private bool Busy => _request is not null;
        private bool CanWrite => _open && !Busy && _owner.CanEditStructure;
        private WorkbookModelTable? SelectedTable => _table >= 0 && _table < _model.Tables.Length ? _model.Tables[_table] : null;
        private WorkbookModelColumn? CurrentColumn => SelectedTable is { } table && _field >= 0 && _field < table.Columns.Length ? table.Columns[_field] : null;
        private WorkbookModelRelationship? CurrentRelation => _relation > 0 && _relation <= _model.Relationships.Length ? _model.Relationships[_relation - 1] : null;
        private bool IsField(int index) => index >= 0 && index < _fields.Length;

        internal void Refresh(DocumentSnapshot snapshot)
        {
            var model = (snapshot.Document as WorkbookDocument)?.DataModel ?? WorkbookDataModel.Empty;
            if (ReferenceEquals(model, _model)) { Requery(); return; }
            var tableId = SelectedTable?.Id;
            var relationId = CurrentRelation?.Id;
            _model = model;
            _fields = [.. model.Tables.SelectMany(table => table.Columns.Select(column => new WorkbookModelField(table.Id, column.Id)))];
            _result = [];
            Notify(nameof(Summary)); Notify(nameof(TableNames)); Notify(nameof(FieldNames)); Notify(nameof(RelationNames));
            Notify(nameof(MeasureNames)); Notify(nameof(GroupNames)); Notify(nameof(FilterNames));
            Notify(nameof(ResultRows)); Notify(nameof(ResultVisibility));
            int tableIndex = Array.FindIndex(model.Tables.ToArray(), table => table.Id == tableId);
            TableIndex = tableIndex >= 0 ? tableIndex : model.Tables.IsEmpty ? -1 : 0;
            RelationIndex = Array.FindIndex(model.Relationships.ToArray(), relation => relation.Id == relationId) + 1;
            if (_measure < 0 || _measure >= model.Measures.Length) MeasureIndex = model.Measures.IsEmpty ? -1 : 0;
            if (_group >= GroupNames.Count) GroupIndex = 0;
            if (_filter >= FilterNames.Count) FilterIndex = 0;
            NotifyTable();
        }

        internal void Close()
        {
            if (!_open) return;
            _request?.Cancel();
            _open = false;
            Notify(nameof(IsOpen)); Notify(nameof(Visibility));
            Status = "";
            Requery();
        }

        private void NotifyTable()
        {
            Notify(nameof(TableSummary)); Notify(nameof(ColumnNames)); Notify(nameof(ColumnRows)); Notify(nameof(CalculationRows));
            Requery();
        }

        private void Requery()
        {
            foreach (var command in new[] { Toggle, UseSelection, ChooseFile, ToggleKey, SaveRelation, RemoveRelation,
                SaveCalculation, RunQuery, Audit, Cancel }) command.Requery();
        }

        private void ImportSelection()
        {
            if (_owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet || !_owner.TryCommitPendingInput() ||
                _owner.Session?.Snapshot is not { Document: WorkbookDocument book } snapshot) return;
            var range = grid.Selection;
            string name = string.IsNullOrWhiteSpace(SourceName) ? sheet.Name : SourceName.Trim();
            _ = RunAsync(snapshot, token => WorkbookModels.ImportRange(book, sheet.Id, range, name, token), AcceptTable);
        }

        private void PickFile()
        {
            if (!CanWrite || Window.GetWindow(_owner) is not { } window || !_owner.TryCommitPendingInput()) return;
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "加载模型数据表",
                Filter = "分隔数据 (*.csv;*.tsv)|*.csv;*.tsv",
                CheckFileExists = true
            };
            if (picker.ShowDialog(window) != true || _owner.Session?.Snapshot is not { } snapshot) return;
            string path = picker.FileName;
            string name = string.IsNullOrWhiteSpace(SourceName) ? Path.GetFileNameWithoutExtension(path) : SourceName.Trim();
            char separator = Path.GetExtension(path).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
            _ = RunAsync(snapshot, token => WorkbookModels.ImportDelimited(name,
                File.ReadAllText(path, new UTF8Encoding(false, true)), separator, cancellationToken: token), AcceptTable);
        }

        private void AcceptTable(WorkbookModelTable table)
        {
            var previous = _model.Tables.FirstOrDefault(item => item.Name.Equals(table.Name, StringComparison.OrdinalIgnoreCase));
            var updated = table;
            if (previous is not null)
            {
                var columns = table.Columns.Select(column =>
                {
                    var existing = previous.Columns.FirstOrDefault(item => item.Expression is null &&
                        item.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase));
                    return existing is null ? column : column with { Id = existing.Id, IsKey = existing.IsKey };
                });
                updated = table with { Id = previous.Id, Columns = [.. columns, .. previous.Columns.Where(item => item.Expression is not null)] };
            }
            Commit(_model with { Tables = previous is null ? _model.Tables.Add(updated) : _model.Tables.Replace(previous, updated) },
                $"「{updated.Name}」已加载 {updated.RowCount:N0} 行。");
            TableIndex = Array.FindIndex(_model.Tables.ToArray(), item => item.Id == updated.Id);
            SourceName = "";
        }

        private void ChangeKey()
        {
            if (SelectedTable is not { } table || CurrentColumn is not { } column) return;
            TryEdit(() => Commit(_model with
            {
                Tables = _model.Tables.Replace(table, table with { Columns = table.Columns.Replace(column, column with { IsKey = !column.IsKey }) })
            }, column.IsKey ? "已取消列键约束。" : "已验证并标记列键。"));
        }

        private void ApplyRelation()
        {
            if (!IsField(_from) || !IsField(_to) || Cardinality < 0 || Direction < 0) return;
            var from = _fields[_from];
            var to = _fields[_to];
            var previous = CurrentRelation;
            string name = string.IsNullOrWhiteSpace(RelationName)
                ? $"{_model.Tables.First(table => table.Id == from.TableId).Name} → {_model.Tables.First(table => table.Id == to.TableId).Name}"
                : RelationName.Trim();
            var relation = new WorkbookModelRelationship(previous?.Id ?? Guid.NewGuid(), name, from, to,
                (WorkbookModelCardinality)Cardinality, (WorkbookModelFilterDirection)Direction, Active);
            TryEdit(() =>
            {
                Commit(_model with { Relationships = previous is null ? _model.Relationships.Add(relation) :
                    _model.Relationships.Replace(previous, relation) }, "关系已保存。");
                RelationIndex = Array.FindIndex(_model.Relationships.ToArray(), item => item.Id == relation.Id) + 1;
            });
        }

        private void DeleteRelation()
        {
            if (CurrentRelation is { } relation)
                TryEdit(() => Commit(_model with { Relationships = _model.Relationships.Remove(relation) }, "关系已移除。"));
        }

        private void ApplyCalculation()
        {
            if (SelectedTable is not { } table) return;
            TryEdit(() =>
            {
                string name = CalculationName.Trim();
                var updated = _calculationKind switch
                {
                    0 => PutColumn(table, name),
                    1 => PutMeasure(table, name),
                    2 => PutHierarchy(table, name),
                    _ => throw new InvalidOperationException("请选择计算类型。")
                };
                Commit(updated, $"「{name}」已保存。");
                CalculationName = "";
                Expression = "";
            });
        }

        private WorkbookDataModel PutColumn(WorkbookModelTable table, string name)
        {
            var previous = table.Columns.FirstOrDefault(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (previous is { Expression: null }) throw new InvalidOperationException("计算列无法覆盖数据列。");
            var column = new WorkbookModelColumn(previous?.Id ?? Guid.NewGuid(), name, (WorkbookModelType)(CalculationType + 1), [])
                { Expression = Expression.Trim(), IsKey = previous?.IsKey == true };
            return _model with { Tables = _model.Tables.Replace(table, table with
            {
                Columns = previous is null ? table.Columns.Add(column) : table.Columns.Replace(previous, column)
            }) };
        }

        private WorkbookDataModel PutMeasure(WorkbookModelTable table, string name)
        {
            var previous = _model.Measures.FirstOrDefault(measure => measure.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            var measure = new WorkbookModelMeasure(previous?.Id ?? Guid.NewGuid(), table.Id, name, Expression.Trim(), previous?.NumberFormat);
            return _model with { Measures = previous is null ? _model.Measures.Add(measure) : _model.Measures.Replace(previous, measure) };
        }

        private WorkbookDataModel PutHierarchy(WorkbookModelTable table, string name)
        {
            var previous = _model.Hierarchies.FirstOrDefault(hierarchy => hierarchy.TableId == table.Id &&
                hierarchy.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            var fields = Expression.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var hierarchy = new WorkbookModelHierarchy(previous?.Id ?? Guid.NewGuid(), table.Id, name,
                [.. fields.Select(field => table.Field(field).ColumnId)]);
            return _model with { Hierarchies = previous is null ? _model.Hierarchies.Add(hierarchy) : _model.Hierarchies.Replace(previous, hierarchy) };
        }

        private void ResetAnalysis()
        {
            _analysisVersion++;
            if (_result.IsEmpty) return;
            _result = [];
            Notify(nameof(ResultRows)); Notify(nameof(ResultVisibility));
            if (AnalysisCurrent) Status = "";
        }

        private void Analyze()
        {
            if (_owner.Session?.Snapshot is not { } snapshot || SelectedTable is not { } table || _measure < 0 ||
                _measure >= _model.Measures.Length) return;
            TryEdit(() =>
            {
                var model = _model;
                var measure = model.Measures[_measure];
                ImmutableArray<WorkbookModelField> fields = _group <= 0 ? [] : _group <= _fields.Length
                    ? [_fields[_group - 1]] : WorkbookModels.ExpandHierarchy(model, model.Hierarchies[_group - _fields.Length - 1].Id);
                ImmutableArray<WorkbookModelFilter> filters = [];
                if (_filter > 0 && _filter <= _fields.Length)
                {
                    var field = _fields[_filter - 1];
                    var column = model.Tables.First(item => item.Id == field.TableId).Columns.First(item => item.Id == field.ColumnId);
                    filters = [new(field, [WorkbookModels.ParseLiteral(column.Type, FilterValue)])];
                }
                var query = new WorkbookModelQuery(table.Id, fields, [measure.Id], filters, MaximumGroups: 120);
                int requested = _analysisVersion;
                _ = RunAsync(snapshot, token => WorkbookModels.Query(model, query, token), result =>
                {
                    if (requested != _analysisVersion)
                    {
                        Status = "请按当前条件重新计算。";
                        return;
                    }
                    _result = [new("总计", DisplayMeasure(result.Totals[0], measure.NumberFormat)),
                        .. result.Rows.Where(row => !row.Key.IsEmpty)
                            .Select(row => new ModelVisualRow(string.Join(" / ", row.Key.Select(Display)), DisplayMeasure(row.Values[0], measure.NumberFormat)))];
                    Notify(nameof(ResultRows)); Notify(nameof(ResultVisibility));
                    Status = $"{result.MatchingRows:N0} 行符合条件，{result.Rows.Length:N0} 组{(result.Truncated ? "（预览前 120 组）" : "")}。";
                });
            });
        }

        private void Validate()
        {
            if (_owner.Session?.Snapshot is not { } snapshot) return;
            var model = _model;
            _ = RunAsync(snapshot, token => WorkbookModels.Validate(model, token), validation =>
                Status = validation.Issues.IsEmpty ? "所有关系和列键已通过校验。" :
                    string.Join("\n", validation.Issues.Select(issue => issue.Message)));
        }

        private void Commit(WorkbookDataModel model, string message)
        {
            if (_owner.Session is not { } session || !_owner.CanEditStructure) return;
            session.Execute(new SetWorkbookDataModel(model), "Desktop");
            Status = message;
        }

        private async Task RunAsync<T>(DocumentSnapshot snapshot, Func<CancellationToken, T> work, Action<T> complete)
        {
            if (Busy) return;
            using var request = new CancellationTokenSource();
            _request = request;
            var session = _owner.Session;
            Status = "正在处理模型…";
            Notify(nameof(BusyVisibility));
            Requery();
            try
            {
                var result = await Task.Run(() => work(request.Token), request.Token);
                if (request.IsCancellationRequested || !_open || !ReferenceEquals(session, _owner.Session)) return;
                if (_owner.Session!.Snapshot.Revision != snapshot.Revision) { Status = "工作簿已修改，请重新执行。"; return; }
                complete(result);
            }
            catch (OperationCanceledException) { if (_open) Status = "已取消。"; }
            catch (Exception error) when (ModelError(error)) { Status = error.Message; }
            finally { _request = null; Notify(nameof(BusyVisibility)); Requery(); }
        }

        private void TryEdit(Action action)
        {
            try { action(); }
            catch (Exception error) when (ModelError(error)) { Status = error.Message; }
        }

        private static bool ModelError(Exception error) =>
            error is InvalidOperationException or ArgumentException or FormatException or ArithmeticException or IOException or InvalidDataException;

        private string Label(WorkbookModelField field)
        {
            var table = _model.Tables.First(item => item.Id == field.TableId);
            return $"{table.Name} · {table.Columns.First(item => item.Id == field.ColumnId).Name}";
        }

        private static string Display(WorkbookModelValue value) => value.IsBlank ? "（空白）" : value.Type == WorkbookModelType.DecimalNumber
            ? value.GetNumber().ToString("G12", CultureInfo.CurrentCulture) : value.ToString();

        private static string DisplayMeasure(WorkbookModelValue value, string? format)
        {
            if (string.IsNullOrEmpty(format) || !value.IsNumeric) return Display(value);
            try
            {
                return value.Type switch
                {
                    WorkbookModelType.WholeNumber => value.GetInteger().ToString(format, CultureInfo.CurrentCulture),
                    WorkbookModelType.Currency => value.GetCurrency().ToString(format, CultureInfo.CurrentCulture),
                    _ => value.GetNumber().ToString(format, CultureInfo.CurrentCulture)
                };
            }
            catch (FormatException) { return Display(value); }
        }

        private static string TypeLabel(WorkbookModelType type) => type switch
        {
            WorkbookModelType.Text => "文本", WorkbookModelType.WholeNumber => "整数",
            WorkbookModelType.DecimalNumber => "小数", WorkbookModelType.Currency => "定点货币",
            WorkbookModelType.Boolean => "逻辑值", WorkbookModelType.DateTime => "日期时间", _ => ""
        };
    }

    private sealed record ModelVisualRow(string Title, string Detail);
}
