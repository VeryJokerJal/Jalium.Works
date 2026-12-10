using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private readonly Dictionary<(string Formula, CellAddress Origin, WorkbookReferenceStyle Style), string> _localizedFormulas = [];
    private WorksheetFormulaLocale _formulaLocale;
    private WorkbookReferenceStyle ReferenceStyle => _workbook?.ReferenceStyle ?? WorkbookReferenceStyle.A1;

    /// <summary>Gets or sets the formula language for this editor. Workbook formulas use canonical syntax.</summary>
    public WorksheetFormulaLocale FormulaLocale
    {
        get => _formulaLocale;
        set
        {
            if (value == _formulaLocale) return;
            if (value is not (WorksheetFormulaLocale.EnUs or WorksheetFormulaLocale.ZhCn or WorksheetFormulaLocale.DeDe))
                throw new ArgumentOutOfRangeException(nameof(value));
            if (!TryCommitPendingInput())
            {
                _tools.RefreshFormulaLocale();
                return;
            }
            var previous = _formulaLocale;
            _formulaLocale = value;
            _localizedFormulas.Clear();
            _tools.RefreshFormulaLocale();
            _tools.ArrayFormulas.RefreshFormulaPresentation(previous, ReferenceStyle);
            _tools.Names.RefreshFormulaPresentation(previous, ReferenceStyle);
            _tools.Validation.RefreshFormulaPresentation(previous, ReferenceStyle);
            _tools.Search.Invalidate();
            foreach (var pane in _panes)
                if (pane.Visible) pane.Grid.RefreshFormulaPresentation();
            UpdateSelection();
        }
    }

    private void ChangeReferenceStyle(WorkbookReferenceStyle style)
    {
        if (style != ReferenceStyle && CanEdit && TryCommitPendingInput())
            base.Execute(new SetWorkbookReferenceStyle(style));
        _tools.RefreshReferenceStyle();
    }

    private string PresentFormula(string formula, CellAddress origin, WorkbookReferenceStyle? referenceStyle = null)
    {
        var style = referenceStyle ?? ReferenceStyle;
        if (style == WorkbookReferenceStyle.A1 && _formulaLocale != WorksheetFormulaLocale.DeDe) return formula;
        var key = (formula, style == WorkbookReferenceStyle.A1 ? default : origin, style);
        if (_localizedFormulas.TryGetValue(key, out var localized)) return localized;
        localized = ExcelSdk.LocalizeFormula(formula, _formulaLocale, style, origin, _workbook, _selectedSheet);
        if (_localizedFormulas.Count == 512) _localizedFormulas.Clear();
        _localizedFormulas[key] = localized;
        return localized;
    }

    private bool CanonicalFormula(string formula, CellAddress origin, out string canonical, WorkbookReferenceStyle? referenceStyle = null) =>
        ExcelSdk.TryCanonicalFormula(formula, _formulaLocale, referenceStyle ?? ReferenceStyle, origin, out canonical, _workbook, _selectedSheet);

    private string ChangeFormulaPresentation(string formula, WorksheetFormulaLocale previousLocale, WorkbookReferenceStyle previousStyle,
        CellAddress origin, Guid? scope) =>
        ExcelSdk.TryCanonicalFormula(formula, previousLocale, previousStyle, origin, out var canonical, _workbook, scope)
            ? ExcelSdk.LocalizeFormula(canonical, _formulaLocale, ReferenceStyle, origin, _workbook, scope) : formula;
}
