using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

[TemplatePart(Name = "PART_PivotCalculations", Type = typeof(FrameworkElement))]
public partial class ExcelEditor
{
    private void RevealPivotCalculations() => Dispatcher.BeginInvoke(() =>
    {
        if (GetTemplateChild("PART_PivotCalculations") is FrameworkElement { IsVisible: true } panel)
        {
            panel.UpdateLayout();
            panel.BringIntoView();
        }
    });

    private sealed partial class PivotTools
    {
        private ImmutableArray<WorkbookPivotCalculatedField> _calculatedFields = [];
        private ImmutableArray<WorkbookPivotCalculatedItem> _calculatedItems = [], _itemsInOwner = [];
        private ImmutableArray<int> _calculationOwnerFields = [];
        private ImmutableArray<string> _calculationChoices = ["新建计算字段"], _calculationReferences = [], _calculationOwners = [];
        private int _calculationIndex, _calculationMode, _calculationReferenceIndex = -1, _calculationOwnerIndex = -1;
        private string _calculationName = "", _calculationExpression = "=";
        private bool _calculationOpen;

        public WorksCommand CalculationOptions { get; }
        public WorksCommand SaveCalculation { get; }
        public WorksCommand DeleteCalculation { get; }
        public WorksCommand InsertCalculationReference { get; }
        public WorksCommand SolveEarlier { get; }
        public WorksCommand SolveLater { get; }
        public ImmutableArray<string> CalculationChoices => _calculationChoices;
        public ImmutableArray<string> CalculationReferences => _calculationReferences;
        public ImmutableArray<string> CalculationOwners => _calculationOwners;
        public Visibility CalculationButtonVisibility => UiState.Visible(_cache is not null);
        public Visibility CalculationVisibility => UiState.Visible(CalculationOpen && _cache is not null);
        public Visibility ItemOwnerVisibility => UiState.Visible(IsItemMode);
        public Visibility DeleteCalculationVisibility => UiState.Visible(EditingCalculation);
        public Visibility SolveOrderVisibility => UiState.Visible(SolveOrder >= 0 && _calculatedItems.Length > 1);
        public string SolveOrderText => SolveOrder >= 0 ? $"求解顺序 {SolveOrder + 1} / {_calculatedItems.Length}" : "";
        public bool EditingCalculation => CalculationIndex > 0;
        public string CalculationNameHint => IsItemMode ? "项目名称" : "字段名称";
        public string SaveCalculationLabel => EditingCalculation ? "更新公式" : IsItemMode ? "添加计算项" : "添加到值区域";
        private bool IsItemMode => _calculationMode == 1;
        private int OwnerField => (uint)_calculationOwnerIndex < (uint)_calculationOwnerFields.Length
            ? _calculationOwnerFields[_calculationOwnerIndex] : -1;
        private WorkbookPivotCalculatedItem? SelectedItem =>
            IsItemMode && EditingCalculation && CalculationIndex <= _itemsInOwner.Length ? _itemsInOwner[CalculationIndex - 1] : null;
        private int SolveOrder => SelectedItem is { } item ? _calculatedItems.IndexOf(item) : -1;

        public bool CalculationOpen
        {
            get => _calculationOpen;
            private set { if (Set(ref _calculationOpen, value)) Notify(nameof(CalculationVisibility)); }
        }

        public int CalculationMode
        {
            get => _calculationMode;
            set
            {
                if (value is < 0 or > 1 || !Set(ref _calculationMode, value)) return;
                UpdateCalculationOwners(preferSelection: true);
                PublishCalculationChoices(0);
            }
        }

        public int CalculationOwnerIndex
        {
            get => _calculationOwnerIndex;
            set
            {
                if ((uint)value >= (uint)_calculationOwnerFields.Length || !Set(ref _calculationOwnerIndex, value)) return;
                PublishCalculationChoices(0);
            }
        }

        public int CalculationIndex
        {
            get => _calculationIndex;
            set
            {
                if ((uint)value >= (uint)_calculationChoices.Length || !Set(ref _calculationIndex, value)) return;
                LoadCalculationDraft();
            }
        }

        public int CalculationReferenceIndex
        {
            get => _calculationReferenceIndex;
            set { if (Set(ref _calculationReferenceIndex, value)) InsertCalculationReference.Requery(); }
        }

        public string CalculationName
        {
            get => _calculationName;
            set { if (Set(ref _calculationName, value)) SaveCalculation.Requery(); }
        }

        public string CalculationExpression
        {
            get => _calculationExpression;
            set { if (Set(ref _calculationExpression, value)) SaveCalculation.Requery(); }
        }

        private void ToggleCalculationOptions()
        {
            CalculationOpen = !CalculationOpen;
            if (!CalculationOpen) return;
            AxisRulesOpen = DateOptionsOpen = ReportOptionsOpen = false;
            _owner.RevealPivotCalculations();
        }

        private void ResetCalculatedFields(WorkbookPivotDefinition? definition)
        {
            CalculationOpen = false;
            _calculatedFields = definition?.CalculatedFields ?? [];
            _calculatedItems = definition?.CalculatedItems ?? [];
            Set(ref _calculationMode, 0, nameof(CalculationMode));
            UpdateCalculationOwners();
            PublishCalculationChoices(0);
            Notify(nameof(CalculationButtonVisibility));
            Notify(nameof(CalculationVisibility));
        }

        private void UpdateCalculationOwners(bool preferSelection = false)
        {
            int current = OwnerField;
            int preferred = preferSelection && FieldSelection is { } selected && HasField(selected) ? _fieldLayout.FieldAt(selected) : current;
            var fields = _cache is { } source ? _fieldLayout.Rows.Concat(_fieldLayout.Columns)
                .Concat(_calculatedItems.Select(item => item.Field)).Where(field => (uint)field < (uint)source.Fields.Length &&
                    _fieldCache?.GroupedMembers.ContainsKey(field) != true && _fieldLayout.Filters.All(filter => filter.Field != field))
                .Distinct().ToImmutableArray() : [];
            var labels = fields.Select(field => (_fieldLayout.Rows.Contains(field) ? "行 · " :
                _fieldLayout.Columns.Contains(field) ? "列 · " : "") + _cache!.Fields[field]).ToImmutableArray();
            bool changed = !_calculationOwners.SequenceEqual(labels);
            int index = fields.IndexOf(preferred);
            if (index < 0 && !fields.IsEmpty) index = 0;
            _calculationOwnerFields = fields;
            if (changed) Set(ref _calculationOwners, labels, nameof(CalculationOwners));
            bool indexChanged = Set(ref _calculationOwnerIndex, index, nameof(CalculationOwnerIndex));
            if (changed && !indexChanged) Notify(nameof(CalculationOwnerIndex));
            if (IsItemMode && current != OwnerField) PublishCalculationChoices(0);
        }

        private void PublishCalculationChoices(int index)
        {
            _itemsInOwner = [.. _calculatedItems.Where(item => item.Field == OwnerField)];
            Set(ref _calculationChoices, IsItemMode ? ["新建计算项", .. _itemsInOwner.Select(item => item.Name)] :
                ["新建计算字段", .. _calculatedFields.Select(field => field.Name)], nameof(CalculationChoices));
            if (!Set(ref _calculationIndex, index, nameof(CalculationIndex))) Notify(nameof(CalculationIndex));
            LoadCalculationDraft();
        }

        private void LoadCalculationDraft()
        {
            var field = !IsItemMode && EditingCalculation ? _calculatedFields[CalculationIndex - 1] : null;
            var item = SelectedItem;
            CalculationName = item?.Name ?? field?.Name ?? "";
            CalculationExpression = item?.Formula ?? field?.Formula ?? "=";
            var references = IsItemMode ? OwnerReferences(item) : _cache is { } raw
                ? raw.Fields.AddRange(_calculatedFields.Where(other => other != field).Select(other => other.Name)) : [];
            Set(ref _calculationReferences, references, nameof(CalculationReferences));
            CalculationReferenceIndex = references.IsEmpty ? -1 : 0;
            Notify(nameof(EditingCalculation));
            Notify(nameof(ItemOwnerVisibility));
            Notify(nameof(CalculationNameHint));
            Notify(nameof(SaveCalculationLabel));
            Notify(nameof(DeleteCalculationVisibility));
            Notify(nameof(SolveOrderVisibility));
            Notify(nameof(SolveOrderText));
            RequeryCalculationOptions();
        }

        private ImmutableArray<string> OwnerReferences(WorkbookPivotCalculatedItem? selected)
        {
            if (_fieldCache is not { } cache || OwnerField < 0) return [];
            return [.. WorkbookPivots.MembersFor(cache, OwnerField, includeMissing: true).Select(WorkbookPivots.ItemOperandName)
                .Where(name => !string.Equals(name, selected?.Name, StringComparison.OrdinalIgnoreCase))];
        }

        private void RequeryCalculationOptions()
        {
            CalculationOptions.Requery();
            SaveCalculation.Requery();
            DeleteCalculation.Requery();
            InsertCalculationReference.Requery();
            SolveEarlier.Requery();
            SolveLater.Requery();
        }

        private bool CanSaveCalculation() => _cache is not null && (!IsItemMode || OwnerField >= 0) &&
            !string.IsNullOrWhiteSpace(CalculationName) && CalculationExpression.Trim() is { Length: > 0 } expression && expression != "=";

        private bool CanInsertCalculationReference() => (uint)CalculationReferenceIndex < (uint)_calculationReferences.Length;

        private void AppendCalculationReference()
        {
            if (!CanInsertCalculationReference()) return;
            var name = _calculationReferences[CalculationReferenceIndex].Replace("'", "''", StringComparison.Ordinal);
            CalculationExpression += $"'{name}'";
        }

        private void ChangeCalculation(bool remove)
        {
            if (_cache is not { } source || remove && !EditingCalculation) return;
            try
            {
                var before = Draft();
                string name = CalculationName.Trim();
                if (!remove && !EditingCalculation && _calculationChoices.Skip(1).Contains(name, StringComparer.OrdinalIgnoreCase))
                    throw new WorksheetPivotException("此名称已存在。请从列表选择它进行编辑。");
                string? formula = remove ? null : CalculationExpression;
                var next = IsItemMode ? WorkbookPivots.ConfigureCalculatedItem(before, source, OwnerField, name, formula) :
                    WorkbookPivots.ConfigureCalculatedField(before, source, name, formula, addToValues: !EditingCalculation);
                _fieldCache = WorkbookPivots.LayoutCache(next, source);
                _fieldLayout = PivotFieldLayout.From(next);
                _calculatedFields = next.CalculatedFields;
                _calculatedItems = next.CalculatedItems;
                ResetAxisDraft(next);
                var names = IsItemMode ? _calculatedItems.Where(item => item.Field == OwnerField).Select(item => item.Name)
                    : _calculatedFields.Select(field => field.Name);
                int index = remove ? 0 : Array.FindIndex(names.ToArray(), item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase)) + 1;
                PublishCalculationChoices(index);
                var focus = IsItemMode ? FieldSelection : remove ? FirstSourceField : new PivotFieldLocation(PivotFieldArea.Source,
                    _fieldCache.FirstCalculatedField + index - 1);
                PublishFieldLayout(focus);
                Status = remove ? "已从草稿中移除公式。应用透视表以更新工作表。" : "已更新公式。可预览后应用透视表。";
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private bool CanMoveCalculation(int offset) => SolveOrder is >= 0 and var current &&
            (uint)(current + offset) < (uint)_calculatedItems.Length;

        private void MoveCalculation(int offset)
        {
            if (!CanMoveCalculation(offset) || SelectedItem is not { } item) return;
            int index = SolveOrder;
            _calculatedItems = _calculatedItems.RemoveAt(index).Insert(index + offset, item);
            int selected = _calculatedItems.Where(member => member.Field == item.Field).ToImmutableArray().IndexOf(item);
            PublishCalculationChoices(selected + 1);
            ClearPivotPreview();
            Status = "已更新求解顺序。可预览后应用透视表。";
        }
    }
}
