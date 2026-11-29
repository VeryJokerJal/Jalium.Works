using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class DecorationTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Worksheet? _sheet;
        private WorksheetSelection? _selection;
        private CellAddress _anchor;
        private CellStyle _style = new();
        private WorkbookCellPalette _palette = WorkbookCellPalette.Default;
        private bool _open, _loading;
        private int _fillChoice, _lineChoice;
        private ExcelBorderPlacement _placement;
        private string _error = "";

        internal DecorationTools(ExcelEditor owner)
        {
            _owner = owner;
            BorderColor = new("#294C50", DraftChanged);
            BaseColor = new("#E5F2EB", DraftChanged);
            PatternColor = new("#76A18C", DraftChanged);
            Toggle = new(TogglePane, () => owner.ActiveSheet is { IsChartSheet: false });
            Commit = new(Apply, () => CanFormat && _selection is { IsEmpty: false, CellCount: <= ExcelSdk.MaximumFormattedCells } &&
                (_placement != ExcelBorderPlacement.None || _fillChoice != 0));
            ChoosePlacement = new(value =>
            {
                if (value is not string name || !Enum.TryParse<ExcelBorderPlacement>(name, out var placement)) return;
                Placement = (_placement & placement) == placement ? _placement & ~placement : _placement | placement;
            }, _ => CanFormat);
            ClearOutline = new(() =>
            {
                LineChoice = 0;
                Placement = ExcelBorderPlacement.All;
            }, () => CanFormat);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Commit { get; }
        public WorksCommand ChoosePlacement { get; }
        public WorksCommand ClearOutline { get; }
        public DecorationColorInput BorderColor { get; }
        public DecorationColorInput BaseColor { get; }
        public DecorationColorInput PatternColor { get; }
        public bool IsOpen => _open;
        public Visibility PanelVisibility => UiState.Visible(_open);
        public bool CanFormat => _open && _owner.CanEdit && _sheet?.Protection is null or { AllowFormatting: true };
        public Visibility BorderColorVisibility => UiState.Visible(LineChoice != 0);
        public Visibility FillColorVisibility => UiState.Visible(FillChoice >= 2);
        public Visibility PatternColorVisibility => UiState.Visible(FillChoice > 2);
        public string BaseColorLabel => FillChoice > 2 ? "背景颜色" : "填充颜色";
        public bool Top => Has(ExcelBorderPlacement.Top);
        public bool Right => Has(ExcelBorderPlacement.Right);
        public bool Bottom => Has(ExcelBorderPlacement.Bottom);
        public bool Left => Has(ExcelBorderPlacement.Left);
        public bool InsideHorizontal => Has(ExcelBorderPlacement.InsideHorizontal);
        public bool InsideVertical => Has(ExcelBorderPlacement.InsideVertical);
        public bool DiagonalDown => Has(ExcelBorderPlacement.DiagonalDown);
        public bool DiagonalUp => Has(ExcelBorderPlacement.DiagonalUp);
        public string SelectionLabel => _selection is not { IsEmpty: false } selection ? "" :
            selection.Areas.Length == 1 ? selection.Areas[0].ToString() : $"{selection.Areas.Length} 个区域 · {selection.CellCount:N0} 格";
        public Visibility ProtectionNote => UiState.Visible(!CanFormat);
        public Visibility ErrorVisibility => UiState.Visible(Error.Length != 0);
        public string Error
        {
            get => _error;
            private set { if (Set(ref _error, value)) Notify(nameof(ErrorVisibility)); }
        }

        public int FillChoice
        {
            get => _fillChoice;
            set
            {
                if (value < 0 || value > (int)WorksheetFillPattern.Gray0625 + 1 || !Set(ref _fillChoice, value)) return;
                Notify(nameof(FillColorVisibility));
                Notify(nameof(PatternColorVisibility));
                Notify(nameof(BaseColorLabel));
                DraftChanged();
            }
        }

        public int LineChoice
        {
            get => _lineChoice;
            set
            {
                if (value is < 0 or > 13 || !Set(ref _lineChoice, value)) return;
                Notify(nameof(BorderColorVisibility));
                DraftChanged();
            }
        }

        private ExcelBorderPlacement Placement
        {
            get => _placement;
            set
            {
                if (_placement == value) return;
                _placement = value;
                Notify(nameof(Top)); Notify(nameof(Right)); Notify(nameof(Bottom)); Notify(nameof(Left));
                Notify(nameof(InsideHorizontal)); Notify(nameof(InsideVertical));
                Notify(nameof(DiagonalDown)); Notify(nameof(DiagonalUp));
                DraftChanged();
            }
        }

        public CellDecorationSample Sample
        {
            get
            {
                var change = TryDecoration(out var draft) ? draft : default;
                var style = change.ChangeFill
                    ? _style with { Fill = null, PatternFill = change.Fill }
                    : _style;
                if (_sheet is not { } sheet || _selection is not { IsEmpty: false } selection)
                    return new(style, change.Placement, change.Border, _palette, 1, 1);
                var area = selection.Areas[0];
                var first = new CellAddress(area.Top, area.Left);
                var last = new CellAddress(area.Bottom, area.Right);
                var merge = sheet.MergeAt(first);
                bool singleMerge = merge?.Range.Contains(last) == true;
                int rows = !singleMerge && area.Top < area.Bottom ? 2 : 1;
                int columns = !singleMerge && area.Left < area.Right ? 2 : 1;
                var start = WorksheetCellDecorationDrawing.CellBorders(sheet, first) ?? new();
                var end = WorksheetCellDecorationDrawing.CellBorders(sheet, last);
                style = style with { Borders = start with { Right = end?.Right, Bottom = end?.Bottom } };
                var insideHorizontal = rows > 1 && (merge is null || merge.Range.Bottom < area.Bottom) ? start.Bottom : null;
                var insideVertical = columns > 1 && (merge is null || merge.Range.Right < area.Right) ? start.Right : null;
                return new(style, change.Placement, change.Border, _palette, rows, columns, insideHorizontal, insideVertical);
            }
        }

        internal void RefreshSelection(bool force = false)
        {
            Toggle.Requery();
            if (!_open || _owner.ActiveSheet is not { IsChartSheet: false } sheet || _owner._grid is not { } grid) return;
            var style = sheet.Cells.GetValueOrDefault(grid.Anchor)?.Style ?? new CellStyle();
            var edges = WorksheetCellDecorationDrawing.CellBorders(sheet, grid.Anchor);
            if (style.Borders != edges) style = style with { Borders = edges };
            var palette = _owner._workbook?.CellPalette ?? WorkbookCellPalette.Default;
            bool reload = force || _sheet?.Id != sheet.Id || _anchor != grid.Anchor || _style != style || _palette != palette ||
                _selection?.Areas.SequenceEqual(grid.SelectionSet.Areas) != true;
            _sheet = sheet;
            _selection = grid.SelectionSet;
            _anchor = grid.Anchor;
            _style = style;
            _palette = palette;
            if (reload)
            {
                _loading = true;
                var border = style.Borders?.Top ?? style.Borders?.Bottom ?? style.Borders?.Left ?? style.Borders?.Right ?? style.Borders?.Diagonal;
                FillChoice = 0;
                LineChoice = border is null ? 1 : (int)border.Line + 1;
                Placement = ExcelBorderPlacement.None;
                BorderColor.Load(border?.Color, palette);
                if (style.PatternFill is { } fill)
                {
                    BaseColor.Load(fill.Pattern == WorksheetFillPattern.Solid ? fill.Foreground : fill.Background, palette);
                    PatternColor.Load(fill.Foreground, palette);
                }
                else
                {
                    BaseColor.Load(style.Fill is null ? null : new(WorksheetColorSource.Rgb, style.Fill), palette);
                    PatternColor.Load(null, palette);
                }
                _loading = false;
                Notify(nameof(SelectionLabel));
                DraftChanged();
            }
            Notify(nameof(CanFormat));
            Notify(nameof(ProtectionNote));
            BorderColor.RefreshAccess(CanFormat);
            BaseColor.RefreshAccess(CanFormat);
            PatternColor.RefreshAccess(CanFormat);
            ChoosePlacement.Requery();
            ClearOutline.Requery();
            Commit.Requery();
        }

        private void TogglePane()
        {
            if (_open) { Close(); _owner.FocusCurrentSheet(); return; }
            if (!_owner.TryCommitPendingInput()) return;
            var tools = _owner._tools;
            tools.Alignment.Close();
            tools.FontStyles.Close();
            tools.NumberFormats.Close();
            tools.Search.Close(restoreFocus: false);
            tools.Protection.Close();
            tools.Validation.Close();
            tools.FormatToolsOpen = false;
            _open = true;
            NotifyPane();
            RefreshSelection(force: true);
        }

        internal void Close()
        {
            if (!_open) return;
            _open = false;
            _sheet = null;
            _selection = null;
            NotifyPane();
        }

        private void NotifyPane() { Notify(nameof(IsOpen)); Notify(nameof(PanelVisibility)); }
        private bool Has(ExcelBorderPlacement side) => (_placement & side) != 0;

        private void DraftChanged()
        {
            if (_loading) return;
            Error = "";
            Notify(nameof(Sample));
            Commit.Requery();
        }

        private bool TryDecoration(out ExcelCellDecoration change)
        {
            change = default;
            WorksheetCellBorder? border = null;
            if (_placement != ExcelBorderPlacement.None && LineChoice > 0)
            {
                if (!BorderColor.TryColor(out var color)) return false;
                border = new((WorksheetBorderLine)(LineChoice - 1), color);
            }
            WorksheetPatternFill? fill = null;
            if (FillChoice >= 2)
            {
                if (!BaseColor.TryColor(out var background)) return false;
                if (FillChoice == 2) fill = new(WorksheetFillPattern.Solid, background);
                else
                {
                    if (!PatternColor.TryColor(out var foreground)) return false;
                    fill = new((WorksheetFillPattern)(FillChoice - 1), foreground, background);
                }
            }
            change = new(_placement, border, FillChoice != 0, fill);
            return true;
        }

        private void Apply()
        {
            if (!_owner.TryCommitPendingInput() || _sheet is not { } sheet || _selection is not { } selection) return;
            if (!TryDecoration(out var change))
            {
                Error = "请输入六位十六进制颜色、0 到 65 的索引或 −100 到 100 的色调百分比。";
                return;
            }
            try
            {
                if (_owner.HasSheetGroup)
                    _owner.ApplyGroupCells(selection.CellCount, (_, member) => ExcelSdk.PrepareCellDecoration(member, selection, _palette, change));
                else _owner.Execute(ExcelSdk.PrepareCellDecoration(sheet, selection, _palette, change));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { Error = error.Message; }
        }
    }

    private sealed class DecorationColorInput : Bindable
    {
        private readonly string _fallback;
        private readonly Action _changed;
        private readonly string _tintFormat;
        private WorkbookCellPalette _palette = WorkbookCellPalette.Default;
        private int _source;
        private string _code, _index = "0", _tint = "0";
        private bool _enabled;

        internal DecorationColorInput(string fallback, Action changed, string tintFormat = "0.########")
        {
            _code = _fallback = fallback;
            _changed = changed;
            _tintFormat = tintFormat;
        }

        public int Source
        {
            get => _source;
            set
            {
                if (value is < 0 or > 14 || !Set(ref _source, value)) return;
                Notify(nameof(CodeVisibility)); Notify(nameof(IndexVisibility));
                Change();
            }
        }

        public string Code { get => _code; set { if (Set(ref _code, value)) Change(); } }
        public string Index { get => _index; set { if (Set(ref _index, value)) Change(); } }
        public string Tint { get => _tint; set { if (Set(ref _tint, value)) Change(); } }
        public bool IsEnabled => _enabled;
        public bool IsReadOnly => !_enabled;
        public Visibility CodeVisibility => UiState.Visible(Source == 0);
        public Visibility IndexVisibility => UiState.Visible(Source == 2);
        public Brush Swatch => UiState.Brush(TryColor(out var color) ? _palette.Resolve(color) : _fallback);

        internal void RefreshAccess(bool enabled)
        {
            if (_enabled == enabled) return;
            _enabled = enabled;
            Notify(nameof(IsEnabled)); Notify(nameof(IsReadOnly));
        }

        internal void Load(WorksheetCellColor? color, WorkbookCellPalette palette)
        {
            _palette = palette;
            Source = color?.Source switch
            {
                WorksheetColorSource.Automatic => 1,
                WorksheetColorSource.Indexed => 2,
                WorksheetColorSource.Theme => color.Index + 3,
                _ => 0
            };
            Code = color?.Rgb ?? _fallback;
            Index = (color?.Index ?? 0).ToString(CultureInfo.CurrentCulture);
            Tint = ((color?.Tint ?? 0) * 100).ToString(_tintFormat, CultureInfo.CurrentCulture);
            Notify(nameof(Swatch));
        }

        internal bool TryColor(out WorksheetCellColor? color)
        {
            color = null;
            if (!double.TryParse(Tint, NumberStyles.Float, CultureInfo.CurrentCulture, out double percent) ||
                percent is not (>= -100 and <= 100)) return false;
            double tint = percent / 100;
            color = Source switch
            {
                0 when WorksheetCellColor.Normalize(Code.Trim()) is { } rgb => new(WorksheetColorSource.Rgb, rgb, Tint: tint),
                1 => new(WorksheetColorSource.Automatic, Tint: tint),
                2 when int.TryParse(Index, out int index) && index is >= 0 and <= 65 => new(WorksheetColorSource.Indexed, Index: index, Tint: tint),
                >= 3 => new(WorksheetColorSource.Theme, Index: Source - 3, Tint: tint),
                _ => null
            };
            return color is not null;
        }

        private void Change() { Notify(nameof(Swatch)); _changed(); }
    }
}
