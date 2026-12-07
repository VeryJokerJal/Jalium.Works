using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class PivotTools
    {
        private static readonly string[] ReportForms = ["紧凑形式", "大纲形式", "表格形式"];
        private static readonly string[] RetentionModes = ["自动", "不保留", "最大", "自定义"];
        private int _retentionIndex;
        private string _retentionCount = "";
        private WorkbookPivotReportLayout? _savedReportLayout;
        private int _reportFormIndex = (int)WorkbookPivotReportForm.Tabular;
        private int _reportSubtotalIndex;
        private bool? _repeatReportLabels = true;
        private bool _reportChanged, _reportOptionsOpen;

        public WorksCommand ReportOptions { get; }
        public bool ReportOptionsOpen
        {
            get => _reportOptionsOpen;
            private set
            {
                if (Set(ref _reportOptionsOpen, value)) Notify(nameof(ReportOptionsVisibility));
            }
        }
        public Visibility ReportOptionsVisibility => UiState.Visible(ReportOptionsOpen);
        public IReadOnlyList<string> ReportLayouts => ReportForms;
        public bool CanRepeatReportLabels => ReportFormIndex != (int)WorkbookPivotReportForm.Compact;
        public bool CanPlaceSubtotalAbove => ReportFormIndex != (int)WorkbookPivotReportForm.Tabular;

        public IReadOnlyList<string> CacheRetentionModes => RetentionModes;
        public Visibility CacheRetentionCountVisibility => UiState.Visible(CacheRetentionIndex == 3);
        public int CacheRetentionIndex
        {
            get => _retentionIndex;
            set
            {
                if ((uint)value >= RetentionModes.Length || !Set(ref _retentionIndex, value)) return;
                Notify(nameof(CacheRetentionCountVisibility));
                ClearPivotPreview();
                Status = "";
            }
        }

        public string CacheRetentionCount
        {
            get => _retentionCount;
            set
            {
                if (!Set(ref _retentionCount, value)) return;
                ClearPivotPreview();
                Status = "";
            }
        }

        private void ResetMissingItems(int? limit)
        {
            Set(ref _retentionIndex, limit switch { null => 0, 0 => 1, WorkbookPivots.MaximumMissingItemsPerField => 2, _ => 3 },
                nameof(CacheRetentionIndex));
            Set(ref _retentionCount, _retentionIndex == 3 ? limit!.Value.ToString(CultureInfo.InvariantCulture) : "", nameof(CacheRetentionCount));
            Notify(nameof(CacheRetentionCountVisibility));
        }

        private int? DraftMissingItemsLimit() => CacheRetentionIndex switch
        {
            0 => null,
            1 => 0,
            2 => WorkbookPivots.MaximumMissingItemsPerField,
            _ => int.TryParse(CacheRetentionCount.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int count) &&
                count is >= 0 and <= WorkbookPivots.MaximumMissingItemsPerField
                ? count : throw new WorksheetPivotException("请输入 0 到 1,048,576 之间的每字段保留项目数。")
        };

        public int ReportFormIndex
        {
            get => _reportFormIndex;
            set
            {
                if ((uint)value >= ReportForms.Length || !Set(ref _reportFormIndex, value)) return;
                if (!CanPlaceSubtotalAbove && _reportSubtotalIndex == (int)WorkbookPivotSubtotalPosition.Top)
                    Set(ref _reportSubtotalIndex, (int)WorkbookPivotSubtotalPosition.Bottom, nameof(ReportSubtotalIndex));
                Notify(nameof(CanRepeatReportLabels));
                Notify(nameof(CanPlaceSubtotalAbove));
                ReportSettingsChanged();
            }
        }

        public int ReportSubtotalIndex
        {
            get => _reportSubtotalIndex;
            set
            {
                if (value < 0 || value > (int)WorkbookPivotSubtotalPosition.Bottom) return;
                if (value == (int)WorkbookPivotSubtotalPosition.Top && !CanPlaceSubtotalAbove)
                {
                    Notify(nameof(ReportSubtotalIndex));
                    return;
                }
                if (Set(ref _reportSubtotalIndex, value)) ReportSettingsChanged();
            }
        }

        public bool? RepeatReportLabels
        {
            get => _repeatReportLabels;
            set
            {
                if (CanRepeatReportLabels && Set(ref _repeatReportLabels, value)) ReportSettingsChanged();
            }
        }

        private void ResetReportOptions(WorkbookPivotReportLayout? layout)
        {
            _savedReportLayout = layout;
            Set(ref _reportFormIndex, (int)(layout?.Form ?? WorkbookPivotReportForm.Tabular), nameof(ReportFormIndex));
            bool? repeat = true;
            int subtotal = (int)WorkbookPivotSubtotalPosition.None;
            if (layout is not null)
            {
                var options = layout.RowFields.ToDictionary(item => item.Field);
                var labels = _fieldLayout.Rows.Select(field => options.GetValueOrDefault(field)?.RepeatLabel == true).Distinct().ToArray();
                repeat = labels.Length == 1 ? labels[0] : labels.Length == 0 ? false : null;
                var subtotals = _fieldLayout.Rows.Take(Math.Max(0, _fieldLayout.Rows.Length - 1))
                    .Select(field => options.GetValueOrDefault(field)?.Subtotal ?? WorkbookPivotSubtotalPosition.None).Distinct().ToArray();
                subtotal = subtotals.Length == 1 ? (int)subtotals[0] : subtotals.Length == 0 ? 0 : -1;
            }
            Set(ref _repeatReportLabels, repeat, nameof(RepeatReportLabels));
            Set(ref _reportSubtotalIndex, subtotal, nameof(ReportSubtotalIndex));
            Notify(nameof(CanRepeatReportLabels));
            Notify(nameof(CanPlaceSubtotalAbove));
            _reportChanged = false;
        }

        private WorkbookPivotReportLayout? DraftReportLayout()
        {
            if (!_reportChanged) return _savedReportLayout;
            var options = _savedReportLayout?.RowFields.ToDictionary(item => item.Field);
            var fields = ImmutableArray.CreateBuilder<WorkbookPivotRowFieldLayout>();
            for (int index = 0; index < _fieldLayout.Rows.Length; index++)
            {
                int field = _fieldLayout.Rows[index];
                var stored = options?.GetValueOrDefault(field);
                bool repeat = RepeatReportLabels ?? stored?.RepeatLabel ?? false;
                var subtotal = index == _fieldLayout.Rows.Length - 1 ? WorkbookPivotSubtotalPosition.None :
                    ReportSubtotalIndex >= 0 ? (WorkbookPivotSubtotalPosition)ReportSubtotalIndex :
                    stored?.Subtotal ?? WorkbookPivotSubtotalPosition.None;
                if (subtotal == WorkbookPivotSubtotalPosition.Top && !CanPlaceSubtotalAbove)
                    subtotal = WorkbookPivotSubtotalPosition.Bottom;
                if (repeat || subtotal != WorkbookPivotSubtotalPosition.None) fields.Add(new(field, repeat, subtotal));
            }
            return new((WorkbookPivotReportForm)ReportFormIndex) { RowFields = fields.ToImmutable() };
        }

        private void ReportSettingsChanged()
        {
            _reportChanged = true;
            ClearPivotPreview();
            Status = "";
        }

        private void ClearPivotPreview()
        {
            _details = null;
            DetailIndex = -1;
            PreviewRows.Clear();
            DetailRows.Clear();
            Notify(nameof(PreviewVisibility));
            Notify(nameof(DetailVisibility));
        }
    }
}
