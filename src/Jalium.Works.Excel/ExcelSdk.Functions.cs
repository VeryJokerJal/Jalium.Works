using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Versioned, invariant signatures with Works calculation and service capabilities.</summary>
    public static ImmutableArray<WorkbookFunctionDefinition> GetFunctionCatalog() => WorkbookFunctionCatalog.Functions;

    /// <summary>Returns the first syntax error in the original draft. Offsets include '=' and use UTF-16 code units.</summary>
    public static WorksheetFormulaDiagnostic? DiagnoseFormula(string formula,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs,
        WorkbookReferenceStyle referenceStyle = WorkbookReferenceStyle.A1, CellAddress address = default) =>
        WorkbookCalculation.DiagnoseFormula(formula, locale, referenceStyle, address);

    /// <summary>Parameter help for an uncommitted A1 or R1C1 draft. No recalculation or session change.</summary>
    public static WorksheetFormulaHint? GetFormulaHint(WorksSession session, Guid sheetId, string formula, int caretIndex,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs, long? revision = null)
    {
        var workbook = GetDocument(session, revision);
        if (!workbook.Sheets.Any(sheet => sheet.Id == sheetId)) throw new ArgumentException("Unknown worksheet.", nameof(sheetId));
        return WorkbookCalculation.GetFormulaHint(formula, caretIndex, locale, workbook, sheetId);
    }

    /// <summary>Inspect one immutable revision without calculating, refreshing data or accessing external services.</summary>
    public static WorkbookFunctionReport InspectFunctionCompatibility(WorksSession session,
        ExcelFunctionVersion target = ExcelFunctionVersion.Microsoft365, long? revision = null,
        CancellationToken cancellationToken = default) =>
        WorkbookFunctionCompatibility.Inspect(GetDocument(session, revision), target, cancellationToken);
}
