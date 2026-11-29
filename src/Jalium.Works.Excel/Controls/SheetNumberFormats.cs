using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class NumberFormatTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Worksheet? _sheet;
        private WorksheetSelection? _selection;
        private string _code = "General", _preview = "", _previewLabel = "示例";
        private Brush? _previewBrush;
        private bool _open, _supported;

        internal NumberFormatTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (_open) { Close(); return; }
                owner.CommitPendingInput();
                owner._tools.Decoration.Close();
                owner._tools.FontStyles.Close();
                _open = true;
                NotifyState();
                RefreshSelection(force: true);
            }, () => owner.ActiveSheet is not null);
            UsePreset = new(value =>
            {
                Code = value switch
                {
                    "Whole" => "0",
                    "Grouped" => "#,##0",
                    "Accounting" => WorksheetNumberFormatting.BuiltInCode(44)!,
                    "Fraction" => "# ??/??",
                    "Scientific" => "0.00E+00",
                    "Sections" => "#,##0.00;[Red](#,##0.00);\"—\";@",
                    _ => Code
                };
            });
            Apply = new(() =>
            {
                if (!owner.TryCommitPendingInput()) return;
                if (owner.ActiveSheet is not { } sheet || owner._grid is not { } grid) return;
                var selection = grid.SelectionSet;
                if (owner.HasSheetGroup) owner.ApplyGroupCells(selection.CellCount, (_, member) => ExcelSdk.PrepareNumberFormat(member, selection, Code));
                else owner.Execute(ExcelSdk.PrepareNumberFormat(sheet, selection, Code));
            }, () => _supported && owner.CanEdit && (_sheet?.Protection is null or { AllowFormatting: true }) &&
                _selection is { } selection && selection.CellCount <= ExcelSdk.MaximumFormattedCells);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UsePreset { get; }
        public WorksCommand Apply { get; }
        public bool IsOpen => _open;
        public Visibility PanelVisibility => UiState.Visible(_open);
        public Visibility ErrorVisibility => UiState.Visible(!_supported);
        public Visibility PlainPreviewVisibility => UiState.Visible(_previewBrush is null);
        public Visibility ColoredPreviewVisibility => UiState.Visible(_previewBrush is not null);
        public string Preview => _preview;
        public string PreviewLabel => _previewLabel;
        public Brush? PreviewBrush => _previewBrush;

        public string Code
        {
            get => _code;
            set
            {
                if (Set(ref _code, value)) RenderPreview();
            }
        }

        internal void RefreshSelection(bool force = false)
        {
            Toggle.Requery();
            if (!_open || _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            bool changed = force || sheet.Id != _sheet?.Id || _selection != grid.SelectionSet;
            _sheet = sheet;
            _selection = grid.SelectionSet;
            if (changed) Code = WorksheetNumberFormatting.GetCode(sheet.Cells.GetValueOrDefault(grid.Anchor)?.Style);
            RenderPreview();
        }

        internal void Close()
        {
            if (!_open) return;
            _open = false;
            _sheet = null;
            _selection = null;
            NotifyState();
        }

        private void NotifyState()
        {
            Notify(nameof(IsOpen));
            Notify(nameof(PanelVisibility));
        }

        private void RenderPreview()
        {
            _supported = WorksheetNumberFormatting.SupportsCode(Code);
            Notify(nameof(ErrorVisibility));
            Apply.Requery();
            var value = FormulaValue.Blank;
            string label = "示例";
            var dates = _owner._workbook?.DateSystem ?? WorkbookDateSystem.Excel1900;
            if (_sheet is { } sheet && _owner._grid is { } grid && _owner._calculation is { } calculation)
            {
                value = calculation.Inspect(sheet.Id, grid.Anchor).DisplayValue;
                if (value.Kind != FormulaValueKind.Blank) label = $"{grid.Anchor} 预览";
            }
            if (value.Kind == FormulaValueKind.Blank) value = FormulaValue.Numeric(1234.56);
            var preview = _supported ? value.Present(WorksheetNumberFormatting.ApplyCode(new(), Code), culture: null, dates) : new("—");
            _preview = preview.Text;
            _previewLabel = label;
            _previewBrush = preview.Color is { } color ? UiState.Brush(color) : null;
            Notify(nameof(Preview));
            Notify(nameof(PreviewLabel));
            Notify(nameof(PreviewBrush));
            Notify(nameof(PlainPreviewVisibility));
            Notify(nameof(ColoredPreviewVisibility));
        }
    }
}
