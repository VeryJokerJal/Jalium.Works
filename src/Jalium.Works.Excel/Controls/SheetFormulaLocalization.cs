using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private readonly Dictionary<string, string> _localizedFormulas = new(StringComparer.Ordinal);
    private WorksheetFormulaLocale _formulaLocale;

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
            _tools.ArrayFormulas.RefreshFormulaLocale(previous);
            _tools.Names.RefreshFormulaLocale(previous);
            _tools.Search.Invalidate();
            foreach (var pane in _panes)
                if (pane.Visible) pane.Grid.RefreshFormulaPresentation();
            UpdateSelection();
        }
    }

    private string PresentFormula(string formula)
    {
        if (_formulaLocale != WorksheetFormulaLocale.DeDe) return formula;
        if (_localizedFormulas.TryGetValue(formula, out var localized)) return localized;
        localized = ExcelSdk.LocalizeFormula(formula, _formulaLocale, _workbook, _selectedSheet);
        if (_localizedFormulas.Count == 512) _localizedFormulas.Clear();
        _localizedFormulas[formula] = localized;
        return localized;
    }

    private bool CanonicalFormula(string formula, out string canonical) =>
        ExcelSdk.TryCanonicalFormula(formula, _formulaLocale, out canonical, _workbook, _selectedSheet);

    private string ChangeFormulaLocale(string formula, WorksheetFormulaLocale previous, Guid? scope) =>
        ExcelSdk.TryCanonicalFormula(formula, previous, out var canonical, _workbook, scope)
            ? ExcelSdk.LocalizeFormula(canonical, _formulaLocale, _workbook, scope) : formula;
}
