using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class FontStyleTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Worksheet? _sheet;
        private WorkbookDocument? _book;
        private WorksheetSelection? _selection;
        private CellAddress _anchor;
        private CellStyle _raw = new(), _appearance = new();
        private WorksheetCellColor? _loadedColor;
        private string _family = "", _points = "11", _styleName = "", _error = "", _diagnostic = "", _preview = "";
        private WorksheetThemeFontRole _loadedRole;
        private int _role, _underline, _baseline, _selected;
        private bool _open, _loading, _bold, _italic, _strikeThrough;
        private WorksheetStyleParts _parts = WorksheetStyleParts.Font;
        private IReadOnlyList<FontStyleOption> _choices = [];

        internal FontStyleTools(ExcelEditor owner)
        {
            _owner = owner;
            Color = new("#24392F", DraftChanged, "0.##");
            Toggle = new(TogglePane, () => owner.ActiveSheet is { IsChartSheet: false });
            ApplyFont = new(() => Apply((book, sheet, selection) =>
                ExcelSdk.PrepareCellFont(book, sheet, selection, ReadFontChange())), () => CanFormat);
            RestoreFont = new(() => Apply((book, sheet, selection) =>
                ExcelSdk.PrepareClearCellFormat(book, sheet, selection, WorksheetStyleParts.Font)), () => CanFormat);
            ApplyNamed = new(() => Apply((book, sheet, selection) => ExcelSdk.PrepareNamedCellStyle(book, sheet, selection,
                SelectedOption?.Name)), () => CanFormat && SelectedOption is not null);
            SaveNamed = new(SaveDefinition, () => CanFormat && StyleName.Length != 0 && _parts != WorksheetStyleParts.None);
            DeleteNamed = new(() =>
            {
                if (SelectedOption?.Name is { } name) owner.Execute(new SetWorksheetNamedStyle(name, null));
            }, () => CanFormat && SelectedOption?.Name is not null);
            TogglePart = new(value =>
            {
                if (value is string name && Enum.TryParse<WorksheetStyleParts>(name, out var part) && WorksheetNamedStyles.ValidParts(part))
                    Parts = _parts ^ part;
            }, _ => CanFormat);
            ToggleEffect = new(value =>
            {
                if (value is "Bold") Bold = !Bold;
                else if (value is "Italic") Italic = !Italic;
                else if (value is "Strike") StrikeThrough = !StrikeThrough;
            }, _ => CanFormat);
            InspectFont = new(Inspect, () => _open && _sheet is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand ApplyFont { get; }
        public WorksCommand RestoreFont { get; }
        public WorksCommand ApplyNamed { get; }
        public WorksCommand SaveNamed { get; }
        public WorksCommand DeleteNamed { get; }
        public WorksCommand TogglePart { get; }
        public WorksCommand ToggleEffect { get; }
        public WorksCommand InspectFont { get; }
        public DecorationColorInput Color { get; }
        public bool IsOpen => _open;
        public bool CanFormat => _open && _owner.CanEdit && (_sheet?.Protection is null or { AllowFormatting: true }) &&
            _selection is { IsEmpty: false, CellCount: <= ExcelSdk.MaximumFormattedCells };
        public bool IsReadOnly => !CanFormat;
        public bool FamilyReadOnly => !CanFormat || Role != 0;
        public Visibility PanelVisibility => UiState.Visible(_open);
        public string Selection => _selection is not { IsEmpty: false } selected ? "" :
            selected.Areas.Length == 1 ? selected.Areas[0].ToString() : $"{selected.Areas.Length} 个区域 · {selected.CellCount:N0} 格";
        public string Inheritance => _raw.NamedStyle is not { } link ? "" :
            (link.Inherited & WorksheetStyleParts.Font) != 0 ? $"字体继承自 {link.Name}" : $"{link.Name} · 字体有直接覆盖";
        public Visibility InheritanceVisibility => UiState.Visible(Inheritance.Length != 0);
        public string Family { get => _family; set { if (Set(ref _family, value)) DraftChanged(); } }
        public string Points { get => _points; set { if (Set(ref _points, value)) DraftChanged(); } }
        public bool Bold { get => _bold; private set { if (Set(ref _bold, value)) DraftChanged(); } }
        public bool Italic { get => _italic; private set { if (Set(ref _italic, value)) DraftChanged(); } }
        public bool StrikeThrough { get => _strikeThrough; private set { if (Set(ref _strikeThrough, value)) DraftChanged(); } }
        public int Underline { get => _underline; set { if (value is >= 0 and <= 4 && Set(ref _underline, value)) DraftChanged(); } }
        public int Baseline { get => _baseline; set { if (value is >= 0 and <= 2 && Set(ref _baseline, value)) DraftChanged(); } }
        public int Role
        {
            get => _role;
            set
            {
                if (value is < 0 or > 2 || !Set(ref _role, value)) return;
                Notify(nameof(FamilyReadOnly));
                if (!_loading && value != 0)
                    Family = (_book?.FontTheme ?? WorkbookFontTheme.Default).Resolve((WorksheetThemeFontRole)value, CurrentScript) ?? Family;
                DraftChanged();
            }
        }
        public string StyleName { get => _styleName; set { if (Set(ref _styleName, value)) SaveNamed.Requery(); } }
        public IReadOnlyList<FontStyleOption> Choices => _choices;
        public int Selected
        {
            get => _selected;
            set
            {
                if (value < 0 || value >= _choices.Count || !Set(ref _selected, value)) return;
                UpdateDefinition();
            }
        }
        public bool IncludeFont => Includes(WorksheetStyleParts.Font);
        public bool IncludeNumber => Includes(WorksheetStyleParts.Number);
        public bool IncludeAlignment => Includes(WorksheetStyleParts.Alignment);
        public bool IncludeFill => Includes(WorksheetStyleParts.Fill);
        public bool IncludeBorder => Includes(WorksheetStyleParts.Border);
        public bool IncludeProtection => Includes(WorksheetStyleParts.Protection);
        public string Diagnostic { get => _diagnostic; private set { if (Set(ref _diagnostic, value)) Notify(nameof(DiagnosticVisibility)); } }
        public Visibility DiagnosticVisibility => UiState.Visible(Diagnostic.Length != 0);
        public string Error { get => _error; private set { if (Set(ref _error, value)) Notify(nameof(ErrorVisibility)); } }
        public Visibility ErrorVisibility => UiState.Visible(Error.Length != 0);
        public CellFontSample Sample
        {
            get
            {
                var style = _appearance;
                if (_book is not null && TryFontChange(out var font)) style = font.Apply(style, _book);
                return new(_preview.Length == 0 ? "项目计划 123" : _preview, style);
            }
        }

        private FontStyleOption? SelectedOption => _selected >= 0 && _selected < _choices.Count ? _choices[_selected] : null;
        private string? CurrentScript => _raw.FontDetails?.ThemeScript ?? _book?.GridFont?.ThemeScript;
        private bool Includes(WorksheetStyleParts part) => (_parts & part) != 0;
        private WorksheetStyleParts Parts
        {
            get => _parts;
            set
            {
                if (_parts == value) return;
                _parts = value;
                Notify(nameof(IncludeFont)); Notify(nameof(IncludeNumber)); Notify(nameof(IncludeAlignment));
                Notify(nameof(IncludeFill)); Notify(nameof(IncludeBorder)); Notify(nameof(IncludeProtection));
                SaveNamed.Requery();
            }
        }

        internal void RefreshSelection(bool force = false)
        {
            Toggle.Requery();
            if (!_open || _owner._workbook is not { } book || _owner._calculation is not { } calculation ||
                _owner.ActiveSheet is not { IsChartSheet: false } sheet || _owner._grid is not { } grid) return;
            var raw = sheet.Cells.GetValueOrDefault(grid.Anchor)?.Style ?? new CellStyle();
            bool reload = force || _book != book || _anchor != grid.Anchor || _sheet?.Id != sheet.Id ||
                _selection?.Areas.SequenceEqual(grid.SelectionSet.Areas) != true;
            _book = book; _sheet = sheet; _anchor = grid.Anchor; _selection = grid.SelectionSet; _raw = raw;
            if (reload)
            {
                _loading = true;
                _appearance = DocumentOutput.ResolveWorksheetFont(calculation.BaseCellStyle(sheet.Id, _anchor), calculation.GridFont) ?? new();
                _loadedRole = raw.FontDetails?.Theme ?? (raw.FontFamily is null ? book.GridFont?.Theme ?? WorksheetThemeFontRole.None : WorksheetThemeFontRole.None);
                Role = (int)_loadedRole;
                Family = _appearance.FontFamily ?? "";
                Points = (_appearance.PointSize ?? 11).ToString("0.##", CultureInfo.CurrentCulture);
                Bold = _appearance.Bold; Italic = _appearance.Italic;
                StrikeThrough = _appearance.FontDetails?.StrikeThrough == true;
                Underline = (int)(_appearance.FontDetails?.Underline ?? WorksheetUnderline.None);
                Baseline = (int)(_appearance.FontDetails?.Baseline ?? WorksheetFontBaseline.Baseline);
                Color.Load(raw.FontDetails?.Color ?? (raw.Color is { } rgb
                    ? new(WorksheetColorSource.Rgb, rgb) : book.GridFont?.Color ?? new(WorksheetColorSource.Automatic)), calculation.CellPalette);
                Color.TryColor(out _loadedColor);
                var value = calculation.Inspect(sheet.Id, _anchor).DisplayValue.Display(_appearance, culture: null, calculation.DateSystem);
                var preview = new StringInfo(value.ReplaceLineEndings(" "));
                _preview = preview.LengthInTextElements == 0 ? "" : preview.SubstringByTextElements(0, Math.Min(32, preview.LengthInTextElements));
                _choices = [new(null, "常规"), .. book.NamedCellStyles.Where(item => !item.Hidden || item.Name == raw.NamedStyle?.Name)
                    .OrderBy(item => item.Name, StringComparer.CurrentCulture).Select(item => new FontStyleOption(item.Name, item.Name))];
                Notify(nameof(Choices));
                _selected = Enumerable.Range(1, _choices.Count - 1).FirstOrDefault(index => _choices[index].Name == raw.NamedStyle?.Name);
                Notify(nameof(Selected));
                UpdateDefinition();
                Diagnostic = "";
                _loading = false;
                Notify(nameof(Selection)); Notify(nameof(Inheritance)); Notify(nameof(InheritanceVisibility));
                DraftChanged();
            }
            Notify(nameof(CanFormat)); Notify(nameof(IsReadOnly)); Notify(nameof(FamilyReadOnly));
            Color.RefreshAccess(CanFormat);
            ApplyFont.Requery(); RestoreFont.Requery(); ApplyNamed.Requery(); SaveNamed.Requery();
            DeleteNamed.Requery(); TogglePart.Requery(); ToggleEffect.Requery(); InspectFont.Requery();
        }

        private void TogglePane()
        {
            if (!_owner.TryCommitPendingInput()) return;
            if (_open) { Close(); _owner.FocusCurrentSheet(); return; }
            var tools = _owner._tools;
            tools.Alignment.Close(); tools.Decoration.Close(); tools.NumberFormats.Close();
            tools.Search.Close(restoreFocus: false); tools.Protection.Close(); tools.Validation.Close();
            tools.FormatToolsOpen = false;
            _open = true;
            Notify(nameof(IsOpen)); Notify(nameof(PanelVisibility));
            RefreshSelection(force: true);
        }

        internal void Close()
        {
            if (!_open) return;
            _open = false;
            _owner._tools.RichCells.Reset();
            _selection = null; _sheet = null; _book = null;
            Notify(nameof(IsOpen)); Notify(nameof(PanelVisibility));
        }

        private void UpdateDefinition()
        {
            var name = SelectedOption?.Name;
            StyleName = name ?? "";
            Parts = name is not null && _book is not null ? WorksheetNamedStyles.Find(_book, name)?.Parts ?? WorksheetStyleParts.Font : WorksheetStyleParts.Font;
            ApplyNamed.Requery(); DeleteNamed.Requery();
        }

        private void DraftChanged()
        {
            if (_loading) return;
            Error = "";
            Notify(nameof(Sample));
        }

        private bool TryFontChange(out ExcelCellFontChange change)
        {
            change = default;
            if (!double.TryParse(Points, NumberStyles.Float, CultureInfo.CurrentCulture, out double size) || size is not (>= 1 and <= 409) ||
                !Color.TryColor(out var color)) return false;
            var role = (WorksheetThemeFontRole)Role;
            var underline = (WorksheetUnderline)Underline;
            var baseline = (WorksheetFontBaseline)Baseline;
            string? family = Role == 0 && (role != _loadedRole || !StringComparer.OrdinalIgnoreCase.Equals(Family.Trim(), _appearance.FontFamily ?? ""))
                ? Family.Trim() : null;
            if (family is { Length: > 0 } && !WorksheetThemeFontFamily.ValidFamily(family)) return false;
            change = new(family, size == (_appearance.PointSize ?? 11) ? null : size,
                Bold == _appearance.Bold ? null : Bold, Italic == _appearance.Italic ? null : Italic,
                underline == (_appearance.FontDetails?.Underline ?? WorksheetUnderline.None) ? null : underline,
                StrikeThrough == (_appearance.FontDetails?.StrikeThrough == true) ? null : StrikeThrough,
                baseline == (_appearance.FontDetails?.Baseline ?? WorksheetFontBaseline.Baseline) ? null : baseline,
                role == _loadedRole ? null : role, role == _loadedRole ? null : CurrentScript, color != _loadedColor, color);
            return true;
        }

        private ExcelCellFontChange ReadFontChange() => TryFontChange(out var change) ? change :
            throw new ArgumentException("请检查字体名称、1 到 409 磅的字号和颜色输入。");

        private void Apply(Func<WorkbookDocument, Worksheet, WorksheetSelection, SetCells> prepare)
        {
            if (!_owner.TryCommitPendingInput() || _book is not { } book || _sheet is not { } sheet || _selection is not { } selection) return;
            try
            {
                if (_owner.HasSheetGroup) _owner.ApplyGroupCells(selection.CellCount, (workbook, member) => prepare(workbook, member, selection));
                else _owner.Execute(prepare(book, sheet, selection));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { Error = error.Message; }
        }

        private void SaveDefinition()
        {
            if (!_owner.TryCommitPendingInput() || _book is not { } book) return;
            try
            {
                string name = StyleName.Trim();
                var existing = WorksheetNamedStyles.Find(book, name);
                var source = existing is null ? _raw : WorksheetNamedStyles.Overlay(existing.Format, _raw, Parts & ~existing.Parts);
                var format = ReadFontChange().Apply(source, book) with { NamedStyle = null };
                var definition = new WorksheetNamedStyle(name, format, Parts, existing?.BuiltInId, existing?.Hidden ?? false);
                WorksheetNamedStyles.Validate(definition);
                _owner.Execute(new SetWorksheetNamedStyle(name, definition));
                int index = Enumerable.Range(1, _choices.Count - 1).FirstOrDefault(i => _choices[i].Name == name);
                if (index > 0) Selected = index;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException) { Error = error.Message; }
        }

        private void Inspect()
        {
            if (_sheet is not { } sheet || _owner._calculation is not { } calculation) return;
            try
            {
                var report = ExcelSdk.GetCellFontReport(sheet, calculation, _anchor);
                string families = string.Join("、", report.Fonts.Select(font => font.ResolvedFamily).Distinct().Take(4));
                bool substitute = report.Fonts.Any(font => font.HasDiagnostic);
                Diagnostic = $"{report.Address} · {(substitute ? "替代字体" : "实际字体")} {families} · {report.WidthPoints:0.#} × {report.RequiredHeightPoints:0.#} 磅";
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException) { Error = error.Message; }
        }
    }

    private sealed record FontStyleOption(string? Name, string Label);
}
