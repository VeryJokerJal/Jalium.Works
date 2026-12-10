using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Formats a canonical workbook formula using the requested language and separators.</summary>
    public static string LocalizeFormula(string formula, WorksheetFormulaLocale locale,
        WorkbookDocument? workbook = null, Guid? sheetId = null) =>
        WorkbookCalculation.LocalizeFormula(formula, locale, workbook, sheetId);

    /// <summary>Converts localized formula text for storage. Pass worksheet context to preserve its defined names.</summary>
    public static bool TryCanonicalFormula(string formula, WorksheetFormulaLocale locale, out string canonical,
        WorkbookDocument? workbook = null, Guid? sheetId = null) =>
        WorkbookCalculation.TryCanonicalFormula(formula, locale, out canonical, workbook, sheetId);

    /// <summary>Formats a formula for the requested language and reference style at its worksheet cell.</summary>
    public static string LocalizeFormula(string formula, WorksheetFormulaLocale locale, WorkbookReferenceStyle referenceStyle,
        CellAddress address, WorkbookDocument? workbook = null, Guid? sheetId = null)
    {
        ValidateReferenceStyle(referenceStyle, address);
        string localized = LocalizeFormula(formula, locale, workbook, sheetId);
        return referenceStyle == WorkbookReferenceStyle.R1C1
            ? WorkbookReferences.ToR1C1(localized, address, locale == WorksheetFormulaLocale.DeDe) : localized;
    }

    /// <summary>Resolves localized references against the edited cell and returns canonical workbook input.</summary>
    public static bool TryCanonicalFormula(string formula, WorksheetFormulaLocale locale, WorkbookReferenceStyle referenceStyle,
        CellAddress address, out string canonical, WorkbookDocument? workbook = null, Guid? sheetId = null)
    {
        ValidateReferenceStyle(referenceStyle, address);
        canonical = formula;
        if (referenceStyle == WorkbookReferenceStyle.R1C1 &&
            !WorkbookReferences.TryFromR1C1(formula, address, locale == WorksheetFormulaLocale.DeDe, out formula))
            return false;
        if (!TryCanonicalFormula(formula, locale, out var translated, workbook, sheetId) ||
            referenceStyle == WorkbookReferenceStyle.R1C1 && formula.StartsWith('=') && !WorkbookCalculation.IsFormulaSyntaxValid(translated))
            return false;
        canonical = translated;
        return true;
    }

    /// <summary>Returns the reference style stored for the requested revision.</summary>
    public static WorkbookReferenceStyle GetReferenceStyle(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).ReferenceStyle;

    /// <summary>Changes the workbook's reference style in a revision-checked, undoable edit.</summary>
    public static EditResult SetReferenceStyle(WorksSession session, WorkbookReferenceStyle referenceStyle, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.referenceStyle",
            [new SetWorkbookReferenceStyle(referenceStyle)]));
    }

    /// <summary>Reads a formula at the requested revision in the requested locale, or null for a nonformula cell.</summary>
    public static string? GetLocalizedFormula(WorksSession session, Guid sheetId, CellAddress address,
        WorksheetFormulaLocale locale, long? revision = null) =>
        ReadCellFormula(session, sheetId, address, locale, WorkbookReferenceStyle.A1, revision);

    /// <summary>Reads a cell formula using the workbook's saved reference style and the selected language.</summary>
    public static string? GetCellFormula(WorksSession session, Guid sheetId, CellAddress address,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs, long? revision = null) =>
        ReadCellFormula(session, sheetId, address, locale, null, revision);

    private static string? ReadCellFormula(WorksSession session, Guid sheetId, CellAddress address, WorksheetFormulaLocale locale,
        WorkbookReferenceStyle? referenceStyle, long? revision)
    {
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var workbook = GetDocument(session, revision);
        var sheet = SheetForOutline(workbook, sheetId);
        var cell = sheet.Cells.GetValueOrDefault(address);
        return cell is { IsFormula: true } && WorksheetProtectionPolicy.CanShowFormula(sheet, address)
            ? LocalizeFormula(cell.Input, locale, referenceStyle ?? workbook.ReferenceStyle, address, workbook, sheetId) : null;
    }

    /// <summary>Stores a localized formula as a canonical, revision-checked cell edit.</summary>
    public static EditResult SetLocalizedFormula(WorksSession session, Guid sheetId, CellAddress address,
        string formula, WorksheetFormulaLocale locale, long? expectedRevision = null) =>
        ApplyCellFormula(session, sheetId, address, formula, locale, WorkbookReferenceStyle.A1, expectedRevision);

    /// <summary>Writes a formula in the workbook's saved reference style and the selected language.</summary>
    public static EditResult SetCellFormula(WorksSession session, Guid sheetId, CellAddress address, string formula,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs, long? expectedRevision = null) =>
        ApplyCellFormula(session, sheetId, address, formula, locale, null, expectedRevision);

    private static EditResult ApplyCellFormula(WorksSession session, Guid sheetId, CellAddress address, string formula,
        WorksheetFormulaLocale locale, WorkbookReferenceStyle? referenceStyle, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(formula);
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var sheet = SheetForOutline(workbook, sheetId);
        if (!formula.StartsWith('=') ||
            !TryCanonicalFormula(formula, locale, referenceStyle ?? workbook.ReferenceStyle, address, out var canonical, workbook, sheetId))
            throw new ArgumentException("请输入符合当前语言和引用样式、以 = 开头的公式。", nameof(formula));
        var previous = sheet.Cells.GetValueOrDefault(address);
        var cell = new Cell(canonical, Style: previous?.Style);
        var edit = new SetCells(sheetId, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, cell));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.formula", [edit]));
    }

    private static void ValidateReferenceStyle(WorkbookReferenceStyle referenceStyle, CellAddress address)
    {
        if (!Enum.IsDefined(referenceStyle)) throw new ArgumentOutOfRangeException(nameof(referenceStyle));
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
    }
}
