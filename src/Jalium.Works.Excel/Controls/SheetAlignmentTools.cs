using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class AlignmentTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Worksheet? _sheet;
        private WorksheetSelection? _selection;
        private CellAddress _anchor;
        private CellStyle _style = new();
        private bool _open;
        private int _horizontal, _vertical, _fit, _orientation;
        private string _indent = "0", _angle = "0";
        private string _error = "";

        internal AlignmentTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (_open) { Close(); return; }
                if (!owner.TryCommitPendingInput()) return;
                owner._tools.FormatToolsOpen = false;
                owner._tools.Decoration.Close();
                owner._tools.FontStyles.Close();
                owner._tools.Search.Close(restoreFocus: false);
                owner._tools.Protection.Close();
                owner._tools.Validation.Close();
                _open = true;
                NotifyPane();
                RefreshSelection(force: true);
            }, () => owner.ActiveSheet is { IsChartSheet: false });
            Commit = new(Apply, () => CanFormat && _selection is { IsEmpty: false, CellCount: <= ExcelSdk.MaximumFormattedCells });
            FitRowHeight = new(() => FitDimension(WorksheetAxis.Row), () => CanFormat && _selection is { IsEmpty: false });
            FitColumnWidth = new(() => FitDimension(WorksheetAxis.Column), () => CanFormat && _selection is { IsEmpty: false });
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Commit { get; }
        public WorksCommand FitRowHeight { get; }
        public WorksCommand FitColumnWidth { get; }
        public bool IsOpen => _open;
        public Visibility PanelVisibility => UiState.Visible(_open);
        public Visibility AngleVisibility => UiState.Visible(Orientation == 1);
        public bool CanFormat => _open && _owner.CanEdit && _sheet?.Protection is null or { AllowFormatting: true };
        public bool IsReadOnly => !CanFormat;
        public string SelectionLabel => _selection?.Areas.Length > 1
            ? $"{_selection.Areas.Length} 个区域 · {_selection.CellCount:N0} 格"
            : _selection is { IsEmpty: false } value ? value.Areas[0].ToString() : "";

        public int Horizontal
        {
            get => _horizontal;
            set { if (value is >= 0 and <= 7 && Set(ref _horizontal, value)) Error = ""; }
        }
        public int Vertical
        {
            get => _vertical;
            set { if (value is >= 0 and <= 4 && Set(ref _vertical, value)) Error = ""; }
        }
        public int Fit
        {
            get => _fit;
            set { if (value is >= 0 and <= 2 && Set(ref _fit, value)) Error = ""; }
        }
        public int Orientation
        {
            get => _orientation;
            set
            {
                if (value is < 0 or > 2 || !Set(ref _orientation, value)) return;
                Notify(nameof(AngleVisibility));
                Error = "";
            }
        }
        public string Indent { get => _indent; set { if (Set(ref _indent, value)) Error = ""; } }
        public string Angle { get => _angle; set { if (Set(ref _angle, value)) Error = ""; } }
        public string Error
        {
            get => _error;
            private set { if (Set(ref _error, value)) Notify(nameof(ErrorVisibility)); }
        }
        public Visibility ErrorVisibility => UiState.Visible(Error.Length != 0);

        internal void RefreshSelection(bool force = false)
        {
            Toggle.Requery();
            if (!_open || _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            var style = sheet.Cells.GetValueOrDefault(grid.Anchor)?.Style ?? new CellStyle();
            bool changed = force || _sheet?.Id != sheet.Id || _anchor != grid.Anchor ||
                _selection?.Areas.SequenceEqual(grid.SelectionSet.Areas) != true || style != _style;
            _sheet = sheet;
            _selection = grid.SelectionSet;
            _anchor = grid.Anchor;
            _style = style;
            if (changed)
            {
                Horizontal = (int)style.HorizontalAlignment;
                Vertical = (int)style.VerticalAlignment;
                Fit = FitChoice(style);
                Orientation = style.TextRotation switch { 0 => 0, CellStyle.StackedTextRotation => 2, _ => 1 };
                Angle = (Orientation == 1 ? style.TextRotation : 45).ToString(CultureInfo.CurrentCulture);
                Indent = style.Indent.ToString(CultureInfo.CurrentCulture);
                Error = "";
                Notify(nameof(SelectionLabel));
            }
            Notify(nameof(CanFormat));
            Notify(nameof(IsReadOnly));
            Commit.Requery();
            FitRowHeight.Requery();
            FitColumnWidth.Requery();
        }

        internal void Close()
        {
            if (!_open) return;
            _open = false;
            _sheet = null;
            _selection = null;
            NotifyPane();
        }

        private void NotifyPane()
        {
            Notify(nameof(IsOpen));
            Notify(nameof(PanelVisibility));
        }

        private void Apply()
        {
            if (!_owner.TryCommitPendingInput() || _sheet is not { } sheet || _selection is not { } selection) return;
            if (!int.TryParse(Indent, NumberStyles.Integer, CultureInfo.CurrentCulture, out int indent) || indent is < 0 or > 250)
            {
                Error = "缩进请输入 0 到 250 的整数。";
                return;
            }
            int rotation = 0;
            if (Orientation == 2) rotation = CellStyle.StackedTextRotation;
            else if (Orientation == 1 && (!int.TryParse(Angle, NumberStyles.Integer, CultureInfo.CurrentCulture, out rotation) ||
                rotation is < -90 or > 90))
            {
                Error = "旋转角度请输入 −90 到 90 的整数。";
                return;
            }
            var horizontal = (CellHorizontalAlignment)Horizontal;
            var vertical = (CellVerticalAlignment)Vertical;
            bool fitChanged = FitChoice(_style) != Fit;
            var alignment = new ExcelCellAlignment(horizontal == _style.HorizontalAlignment ? null : horizontal,
                vertical == _style.VerticalAlignment ? null : vertical, indent == _style.Indent ? null : indent,
                fitChanged ? Fit == 1 : null, fitChanged ? Fit == 2 : null, rotation == _style.TextRotation ? null : rotation);
            try
            {
                if (_owner.HasSheetGroup)
                    _owner.ApplyGroupCells(selection.CellCount, (_, member) => ExcelSdk.PrepareCellAlignment(member, selection, alignment));
                else
                    _owner.Execute(ExcelSdk.PrepareCellAlignment(sheet, selection, alignment));
            }
            catch (InvalidOperationException problem) { Error = problem.Message; }
        }

        private void FitDimension(WorksheetAxis axis)
        {
            if (_selection is { } selection) _owner.ChangeWorksheetDimension(new(axis, selection, null));
        }

        private static int FitChoice(CellStyle style) => style.WrapText ? 1 : style.ShrinkToFit ? 2 : 0;
    }
}
