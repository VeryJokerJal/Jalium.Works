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
        private ImmutableArray<string> _calculationChoices = ["新建计算字段"], _calculationReferences = [];
        private int _calculationIndex, _calculationReferenceIndex = -1;
        private string _calculationName = "", _calculationExpression = "=";
        private bool _calculationOpen;

        public WorksCommand CalculationOptions { get; }
        public WorksCommand SaveCalculation { get; }
        public WorksCommand DeleteCalculation { get; }
        public WorksCommand InsertCalculationReference { get; }
        public ImmutableArray<string> CalculationChoices => _calculationChoices;
        public ImmutableArray<string> CalculationReferences => _calculationReferences;
        public Visibility CalculationButtonVisibility => UiState.Visible(_cache is not null);
        public Visibility CalculationVisibility => UiState.Visible(CalculationOpen && _cache is not null);
        public Visibility DeleteCalculationVisibility => UiState.Visible(EditingCalculation);
        public bool EditingCalculation => CalculationIndex > 0;
        public string SaveCalculationLabel => EditingCalculation ? "更新公式" : "添加到值区域";

        public bool CalculationOpen
        {
            get => _calculationOpen;
            private set { if (Set(ref _calculationOpen, value)) Notify(nameof(CalculationVisibility)); }
        }

        public int CalculationIndex
        {
            get => _calculationIndex;
            set
            {
                if (value < 0 || value > _calculatedFields.Length || !Set(ref _calculationIndex, value)) return;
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
            PublishCalculatedFields(definition?.CalculatedFields ?? [], 0);
        }

        private void PublishCalculatedFields(ImmutableArray<WorkbookPivotCalculatedField> fields, int index)
        {
            _calculatedFields = fields;
            Set(ref _calculationChoices, ["新建计算字段", .. fields.Select(field => field.Name)], nameof(CalculationChoices));
            Set(ref _calculationIndex, index, nameof(CalculationIndex));
            LoadCalculationDraft();
            Notify(nameof(CalculationButtonVisibility));
            Notify(nameof(CalculationVisibility));
        }

        private void LoadCalculationDraft()
        {
            var field = EditingCalculation ? _calculatedFields[CalculationIndex - 1] : null;
            CalculationName = field?.Name ?? "";
            CalculationExpression = field?.Formula ?? "=";
            Set(ref _calculationReferences, _cache is { } cache
                ? cache.Fields.AddRange(_calculatedFields.Where(other => other != field).Select(other => other.Name)) : [],
                nameof(CalculationReferences));
            CalculationReferenceIndex = _calculationReferences.IsEmpty ? -1 : 0;
            Notify(nameof(EditingCalculation));
            Notify(nameof(SaveCalculationLabel));
            Notify(nameof(DeleteCalculationVisibility));
            RequeryCalculationOptions();
        }

        private void RequeryCalculationOptions()
        {
            CalculationOptions.Requery();
            SaveCalculation.Requery();
            DeleteCalculation.Requery();
            InsertCalculationReference.Requery();
        }

        private bool CanSaveCalculation() => _cache is not null && !string.IsNullOrWhiteSpace(CalculationName) &&
            CalculationExpression.Trim() is { Length: > 0 } expression && expression != "=";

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
                if (!remove && !EditingCalculation && before.CalculatedFields.Any(field =>
                    string.Equals(field.Name, CalculationName.Trim(), StringComparison.OrdinalIgnoreCase)))
                    throw new WorksheetPivotException("此计算字段已存在。请从列表选择它进行编辑。");
                var next = WorkbookPivots.ConfigureCalculatedField(before, source, CalculationName,
                    remove ? null : CalculationExpression, addToValues: !EditingCalculation);
                _fieldCache = WorkbookPivots.LayoutCache(next, source);
                _fieldLayout = PivotFieldLayout.From(next);
                ResetAxisDraft(next);
                int index = remove ? 0 : next.CalculatedFields.IndexOf(next.CalculatedFields.First(field =>
                    string.Equals(field.Name, CalculationName.Trim(), StringComparison.OrdinalIgnoreCase))) + 1;
                PublishCalculatedFields(next.CalculatedFields, index);
                PublishFieldLayout(remove ? FirstSourceField : new PivotFieldLocation(PivotFieldArea.Source,
                    _fieldCache.FirstCalculatedField + index - 1));
                Status = remove ? "已从布局移除计算字段。" : "已更新计算字段。应用透视表以更新工作表。";
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }
    }
}
