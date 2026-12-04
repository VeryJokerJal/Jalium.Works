using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class PrintTools : Bindable
    {
        private static readonly WorksheetPrintSettings Defaults = new();
        private const int CustomPaperIndex = (int)WorksheetPaperSize.Legal + 1;
        private readonly ExcelEditor _owner;
        private Guid _sheetId;
        private WorksheetPrintSettings? _applied;
        private bool _open, _gridLines, _headings, _monochrome, _draft, _centerHorizontal, _centerVertical;
        private int _paper, _orientation, _scaleMode, _order;
        private string _scale = "100", _fitWidth = "1", _fitHeight = "1", _left = "", _right = "", _top = "", _bottom = "";
        private string _area = "", _repeatRows = "", _repeatColumns = "", _status = "", _summary = "";
        private string _headerMargin = "", _footerMargin = "", _firstPage = "";
        private string _paperWidth = "", _paperHeight = "";

        internal PrintTools(ExcelEditor owner)
        {
            _owner = owner;
            Bands = new PageBandTools(owner);
            Toggle = new(TogglePanel, () => owner.ActiveTab is not null);
            UseSelection = new(() => { if (owner._grid is { } grid) Area = string.Join(Environment.NewLine, grid.SelectionSet.Areas); },
                () => CanWrite && owner.ActiveSheet is not null && owner._grid is not null);
            Apply = new(ApplySettings, () => CanWrite);
            Reset = new(ResetSettings, () => CanWrite && _applied is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Reset { get; }
        public PageBandTools Bands { get; }
        public bool CanWrite => _owner.CanEdit && !_owner.HasSheetGroup && _owner.ActiveTab is not null;
        public Visibility GridOptionsVisibility => UiState.Visible(_owner.ActiveSheet is not null);
        public Visibility ChartOptionsVisibility => UiState.Visible(_owner.ActiveTab?.IsChartSheet == true);
        private WorksheetPrintSettings CurrentDefaults => _owner.ActiveTab?.IsChartSheet == true ? WorksheetChartSheets.DefaultPrinting : Defaults;
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public int Paper
        {
            get => _paper;
            set
            {
                if (Set(ref _paper, value)) Notify(nameof(CustomPaperVisibility));
            }
        }
        public Visibility CustomPaperVisibility => UiState.Visible(Paper == CustomPaperIndex);
        public string PaperWidth { get => _paperWidth; set => Set(ref _paperWidth, value); }
        public string PaperHeight { get => _paperHeight; set => Set(ref _paperHeight, value); }
        public int Orientation { get => _orientation; set => Set(ref _orientation, value); }
        public int Order { get => _order; set => Set(ref _order, value); }
        public int ScaleMode
        {
            get => _scaleMode;
            set
            {
                if (!Set(ref _scaleMode, value)) return;
                Notify(nameof(PercentVisibility));
                Notify(nameof(FitVisibility));
            }
        }
        public Visibility PercentVisibility => UiState.Visible(ScaleMode == 0);
        public Visibility FitVisibility => UiState.Visible(ScaleMode == 1);
        public string Scale { get => _scale; set => Set(ref _scale, value); }
        public string FitWidth { get => _fitWidth; set => Set(ref _fitWidth, value); }
        public string FitHeight { get => _fitHeight; set => Set(ref _fitHeight, value); }
        public string Left { get => _left; set => Set(ref _left, value); }
        public string Right { get => _right; set => Set(ref _right, value); }
        public string Top { get => _top; set => Set(ref _top, value); }
        public string Bottom { get => _bottom; set => Set(ref _bottom, value); }
        public string HeaderMargin { get => _headerMargin; set => Set(ref _headerMargin, value); }
        public string FooterMargin { get => _footerMargin; set => Set(ref _footerMargin, value); }
        public string FirstPage { get => _firstPage; set => Set(ref _firstPage, value); }
        public string Area { get => _area; set => Set(ref _area, value); }
        public string RepeatRows { get => _repeatRows; set => Set(ref _repeatRows, value); }
        public string RepeatColumns { get => _repeatColumns; set => Set(ref _repeatColumns, value); }
        public bool GridLines { get => _gridLines; set => Set(ref _gridLines, value); }
        public bool Headings { get => _headings; set => Set(ref _headings, value); }
        public bool Monochrome { get => _monochrome; set => Set(ref _monochrome, value); }
        public bool Draft { get => _draft; set => Set(ref _draft, value); }
        public bool CenterHorizontal { get => _centerHorizontal; set => Set(ref _centerHorizontal, value); }
        public bool CenterVertical { get => _centerVertical; set => Set(ref _centerVertical, value); }

        internal void Close() => IsOpen = false;

        internal void UpdateCommands()
        {
            Toggle.Requery();
            Apply.Requery();
            Reset.Requery();
            UseSelection.Requery();
            Notify(nameof(CanWrite));
            Notify(nameof(GridOptionsVisibility));
            Notify(nameof(ChartOptionsVisibility));
        }

        internal void Refresh()
        {
            if (_owner.ActiveTab is not { } sheet)
            {
                Close();
                UpdateCommands();
                return;
            }
            bool changed = _sheetId != sheet.Id || _applied != sheet.PrintSettings;
            _sheetId = sheet.Id;
            _applied = sheet.PrintSettings;
            var current = _applied ?? CurrentDefaults;
            var areas = current.PrintAreas;
            string coverage = sheet.IsChartSheet ? "整页图表" : areas.Length switch
            {
                0 => "使用区",
                1 => areas[0].ToString(),
                _ => $"{areas.Length} 个打印区域"
            };
            var (pageWidth, pageHeight) = current.PaperPoints();
            string paper = current.CustomPaper is null ? current.Paper.ToString() :
                $"{Millimeters(pageWidth / 72)} × {Millimeters(pageHeight / 72)} 毫米";
            string summary = $"{paper} · {(current.Orientation == WorksheetPageOrientation.Portrait ? "纵向" : "横向")} · {coverage}";
            Summary = sheet.Name + "  /  " + summary;
            if (IsOpen && changed) Load();
            UpdateCommands();
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); return; }
            _owner._tools.PageBreaks.Close();
            _owner._tools.SortOpen = false;
            _owner._tools.Names.Close();
            _owner._tools.Validation.Close();
            _owner._tools.Conditions.Close();
            _owner._tools.Filters.Close();
            _owner._tools.Tables.Close();
            _owner._tools.Cleanup.Close();
            _owner._tools.Charts.Close();
            _owner._tools.Sparklines.Close();
            _owner._tools.CloseAnnotations();
            _owner._tools.Audit.Close();
            _owner._tools.Outline.Close();
            Refresh();
            Load();
            IsOpen = true;
        }

        private void Load()
        {
            var current = _applied ?? CurrentDefaults;
            Paper = current.CustomPaper is null ? (int)current.Paper : CustomPaperIndex;
            var (width, height) = (current with { Orientation = WorksheetPageOrientation.Portrait }).PaperPoints();
            PaperWidth = Millimeters(width / 72);
            PaperHeight = Millimeters(height / 72);
            Orientation = (int)current.Orientation;
            Order = (int)current.PageOrder;
            ScaleMode = current.FitToPages ? 1 : 0;
            Scale = current.ScalePercent.ToString(CultureInfo.InvariantCulture);
            FitWidth = current.FitWidth.ToString(CultureInfo.InvariantCulture);
            FitHeight = current.FitHeight.ToString(CultureInfo.InvariantCulture);
            Left = Millimeters(current.Margins.Left);
            Right = Millimeters(current.Margins.Right);
            Top = Millimeters(current.Margins.Top);
            Bottom = Millimeters(current.Margins.Bottom);
            HeaderMargin = Millimeters(current.Margins.Header);
            FooterMargin = Millimeters(current.Margins.Footer);
            FirstPage = current.FirstPageNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
            Bands.Load(current.PageBands);
            Area = string.Join(Environment.NewLine, current.PrintAreas);
            RepeatRows = current.RepeatRows is { } rows ? FormattableString.Invariant($"{rows.First + 1}:{rows.Last + 1}") : "";
            RepeatColumns = current.RepeatColumns is { } columns ? $"{CellAddress.ColumnLabel(columns.First)}:{CellAddress.ColumnLabel(columns.Last)}" : "";
            GridLines = current.PrintGridLines;
            Headings = current.PrintHeadings;
            Monochrome = current.Monochrome;
            Draft = current.Draft;
            CenterHorizontal = current.CenterHorizontally;
            CenterVertical = current.CenterVertically;
            Status = "";
        }

        private void ApplySettings()
        {
            _owner.CommitPendingInput();
            if (_owner.ActiveTab is not { } sheet) return;
            var current = _applied ?? CurrentDefaults;
            WorksheetPaperDimensions? customPaper = null;
            if (Paper == CustomPaperIndex)
            {
                var (priorWidth, priorHeight) = (current with { Orientation = WorksheetPageOrientation.Portrait }).PaperPoints();
                if (!Measure(PaperWidth, priorWidth / 72, out double widthInches) ||
                    !Measure(PaperHeight, priorHeight / 72, out double heightInches) ||
                    new WorksheetPaperDimensions(widthInches * 25.4, heightInches * 25.4) is { IsValid: false })
                {
                    Status = "请输入有效的纸张宽度和高度，单位为毫米。";
                    return;
                }
                customPaper = new(widthInches * 25.4, heightInches * 25.4);
                if (current.CustomPaper is { } original &&
                    PaperWidth.Trim() == Millimeters(priorWidth / 72) && PaperHeight.Trim() == Millimeters(priorHeight / 72))
                    customPaper = original;
            }
            bool fit = ScaleMode == 1;
            int scale = current.ScalePercent, fitWidth = current.FitWidth, fitHeight = current.FitHeight;
            if (!fit && !TryCount(Scale, 10, 400, out scale))
            {
                Status = "请输入 10–400 的整数缩放比例。";
                return;
            }
            if (fit && (!TryCount(FitWidth, 0, 999, out fitWidth) || !TryCount(FitHeight, 0, 999, out fitHeight) || fitWidth == 0 && fitHeight == 0))
            {
                Status = "宽和高可填写 0–999 页，0 表示自动。请至少限制一项。";
                return;
            }
            var previous = current.Margins;
            if (!Measure(Left, previous.Left, out double left) || !Measure(Right, previous.Right, out double right) ||
                !Measure(Top, previous.Top, out double top) || !Measure(Bottom, previous.Bottom, out double bottom) ||
                !Measure(HeaderMargin, previous.Header, out double header) || !Measure(FooterMargin, previous.Footer, out double footer))
            {
                Status = "请以毫米输入非负的边距。";
                return;
            }
            if (!WorksheetPrintSettings.TryParseAreas(Area, out var areas))
            {
                Status = "请输入有效的单元格范围，多个区域用逗号或换行分隔。";
                return;
            }
            var rows = default(WorksheetPrintSpan);
            var columns = default(WorksheetPrintSpan);
            if (RepeatRows.Trim().Length != 0 && !WorksheetPrintSpan.TryParseRows(RepeatRows, out rows) ||
                RepeatColumns.Trim().Length != 0 && !WorksheetPrintSpan.TryParseColumns(RepeatColumns, out columns))
            {
                Status = "请输入标题行或列的范围，例如 1:3 或 A:B。";
                return;
            }
            int first = 0;
            if (FirstPage.Trim().Length != 0 && !TryCount(FirstPage, 1, 100_000, out first))
            {
                Status = "请输入 1–100,000 的起始页码，或留空自动编号。";
                return;
            }
            var settings = current with
            {
                Paper = customPaper is null ? (WorksheetPaperSize)Paper : current.Paper,
                CustomPaper = customPaper,
                Orientation = (WorksheetPageOrientation)Orientation,
                PageOrder = (WorksheetPageOrder)Order,
                Margins = previous with { Left = left, Right = right, Top = top, Bottom = bottom, Header = header, Footer = footer },
                FitToPages = fit, ScalePercent = scale, FitWidth = fitWidth, FitHeight = fitHeight,
                PrintAreas = areas,
                RepeatRows = RepeatRows.Trim().Length == 0 ? null : rows,
                RepeatColumns = RepeatColumns.Trim().Length == 0 ? null : columns,
                PrintGridLines = GridLines, PrintHeadings = Headings, Monochrome = Monochrome, Draft = Draft,
                CenterHorizontally = CenterHorizontal, CenterVertically = CenterVertical,
                FirstPageNumber = first == 0 ? null : first, PageBands = Bands.Build()
            };
            var (width, height) = settings.PaperPoints();
            if ((left + right) * 72 >= width || (top + bottom) * 72 >= height)
            {
                Status = "页边距超出所选纸张。请缩小页边距。";
                return;
            }
            if (WorksheetPrintSettings.SameValues(_applied, settings) || _owner.Execute(new SetWorksheetPrintSettings(sheet.Id, settings)))
            {
                Refresh();
                Status = "页面设置已应用。";
            }
        }

        private void ResetSettings()
        {
            if (_owner.ActiveTab is not { } sheet || !_owner.Execute(new SetWorksheetPrintSettings(sheet.Id, null))) return;
            Refresh();
            Status = "已恢复默认工作表版式。";
        }

        private static bool TryCount(string value, int min, int max, out int count) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) && count >= min && count <= max;

        private static string Millimeters(double inches) => (inches * 25.4).ToString("0.###", CultureInfo.CurrentCulture);

        private static bool Measure(string value, double previous, out double inches)
        {
            inches = previous;
            if (value.Trim() == Millimeters(previous)) return true;
            if ((!double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out var millimeters) &&
                !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out millimeters)) ||
                !double.IsFinite(millimeters) || millimeters < 0) return false;
            inches = millimeters / 25.4;
            return true;
        }
    }
}
