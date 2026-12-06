using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

[TemplatePart(Name = "PART_PivotValueOptions", Type = typeof(FrameworkElement))]
public partial class ExcelEditor
{
    private void RevealPivotValueOptions() => Dispatcher.BeginInvoke(() =>
    {
        if (GetTemplateChild("PART_PivotValueOptions") is FrameworkElement { IsVisible: true } options)
        {
            options.UpdateLayout();
            options.BringIntoView();
        }
    });

    private sealed partial class PivotTools
    {
        private static readonly string[] PercentageBadges = ["", "总计 %", "行 %", "列 %", "父级行 %", "父级列 %", "父级 %"];
        private ImmutableArray<int> _baseFields = [];
        private ImmutableArray<string> _baseLabels = [];
        private int _valueDisplayIndex = -1, _baseFieldIndex = -1;

        public WorksCommand DuplicateValue { get; }
        public ImmutableArray<string> BaseFields => _baseLabels;
        public bool HasBaseFields => !_baseFields.IsEmpty;
        public Visibility BaseFieldVisibility => UiState.Visible(ValueDisplayIndex == (int)WorkbookPivotValueDisplay.PercentOfParentTotal);

        public int ValueDisplayIndex
        {
            get => _valueDisplayIndex;
            set
            {
                if (_updatingFieldOptions || value == _valueDisplayIndex || value < 0 ||
                    value >= PercentageBadges.Length || PlacedSelection is not { Area: PivotFieldArea.Value } selected) return;
                var display = (WorkbookPivotValueDisplay)value;
                if (display == WorkbookPivotValueDisplay.PercentOfParentTotal && !HasBaseFields)
                {
                    Status = "请先在行或列区域放入基准字段。";
                    Notify(nameof(ValueDisplayIndex));
                    return;
                }
                int? baseField = display == WorkbookPivotValueDisplay.PercentOfParentTotal ? _baseFields[0] : null;
                UpdateSelectedValue(selected, display, baseField);
            }
        }

        public int BaseFieldIndex
        {
            get => _baseFieldIndex;
            set
            {
                if (_updatingFieldOptions || value == _baseFieldIndex || (uint)value >= _baseFields.Length ||
                    ValueDisplayIndex != (int)WorkbookPivotValueDisplay.PercentOfParentTotal ||
                    PlacedSelection is not { Area: PivotFieldArea.Value } selected) return;
                UpdateSelectedValue(selected, WorkbookPivotValueDisplay.PercentOfParentTotal, _baseFields[value]);
            }
        }

        private void UpdateSelectedValue(PivotFieldLocation selected, WorkbookPivotValueDisplay display, int? baseField)
        {
            _fieldLayout = _fieldLayout.ShowValuesAs(selected.Index, display, baseField);
            PublishFieldLayout(selected);
            if (display == WorkbookPivotValueDisplay.PercentOfParentTotal) _owner.RevealPivotValueOptions();
            Status = "";
        }

        private void UpdateValueOptions()
        {
            WorkbookPivotMeasure? measure = PlacedSelection is { Area: PivotFieldArea.Value } selected ? _fieldLayout.Values[selected.Index] : null;
            _baseFields = _fieldLayout.Rows.AddRange(_fieldLayout.Columns);
            ImmutableArray<string> labels = _fieldCache is { } cache
                ? [.. _baseFields.Select(field => (_fieldLayout.Rows.Contains(field) ? "行 · " : "列 · ") + cache.Fields[field])]
                : [];
            bool listChanged = !_baseLabels.SequenceEqual(labels) && Set(ref _baseLabels, labels, nameof(BaseFields));
            Set(ref _valueDisplayIndex, measure is null ? -1 : (int)measure.ValueDisplay, nameof(ValueDisplayIndex));
            if (!Set(ref _baseFieldIndex, measure?.BaseField is { } field ? _baseFields.IndexOf(field) : -1, nameof(BaseFieldIndex)) &&
                listChanged) Notify(nameof(BaseFieldIndex));
            Notify(nameof(HasBaseFields));
            Notify(nameof(BaseFieldVisibility));
        }

        private bool CanDuplicateValue() => _fieldCache is not null && PlacedSelection is { Area: PivotFieldArea.Value } &&
            _fieldLayout.Values.Length < WorkbookPivots.MaximumMeasures;

        private void DuplicateSelectedValue()
        {
            if (_fieldCache is not { } cache || PlacedSelection is not { Area: PivotFieldArea.Value } selected || !CanDuplicateValue()) return;
            _fieldLayout = _fieldLayout.DuplicateValue(cache, selected.Index);
            PublishFieldLayout(selected with { Index = selected.Index + 1 });
            Status = "";
        }

        private static string ValueTileDetail(WorkbookPivotMeasure measure, bool calculated) => measure.IsPercentage
            ? PercentageBadges[(int)measure.ValueDisplay] : calculated ? "计算字段" : AggregateNames[(int)measure.Aggregate];

        private IEnumerable<string> FormatValuePreview(WorkbookPivots.ProjectionState state, WorkbookPivotDefinition definition)
        {
            var result = state.Projection;
            var dateSystem = _owner._workbook?.DateSystem ?? WorkbookDateSystem.Excel1900;
            int used = 0;
            for (int row = state.FilterRows; row < result.Rows.Length && used < 10; row++)
            {
                var values = result.Rows[row];
                var labels = new List<string>();
                for (int column = 0; column < values.Length && labels.Count < 8; column++)
                {
                    var value = values[column];
                    if (value.Kind == FormulaValueKind.Blank) continue;
                    var address = new CellAddress(result.Range.Top + row, result.Range.Left + column);
                    if (value.Kind == FormulaValueKind.Number && state.Coordinates.TryGetValue(address, out var point) &&
                        definition.Measures[point.Measure] is { HasValueNumberFormat: true } measure &&
                        WorksheetNumberFormatting.TryPresentCode(value, WorksheetNumberFormatting.GetCode(measure.ValueNumberStyle()),
                            CultureInfo.CurrentCulture, dateSystem, out var formatted))
                        labels.Add(formatted.Text);
                    else if (WorkbookPivots.DateLabelFormat(state, definition, address, value) is { } format &&
                        WorksheetNumberFormatting.TryPresentCode(value, WorksheetNumberFormatting.GetCode(new(NumberFormat: format)),
                            CultureInfo.CurrentCulture, dateSystem, out var date))
                        labels.Add(date.Text);
                    else labels.Add(Display(value));
                }
                if (labels.Count == 0) continue;
                used++;
                yield return string.Join("  ·  ", labels);
            }
        }
    }
}
